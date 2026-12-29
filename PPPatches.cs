using System;
using BattleTech.Rendering;
using HarmonyLib;
using UnityEngine;
using UnityEngine.PostProcessing;

namespace BTScale
{
    // Shader property ids, looked up once instead of hashing a string every frame.
    static class Ids
    {
        public static readonly int ScreenParams = Shader.PropertyToID("_ScreenParams");
        public static readonly int ScreenSize = Shader.PropertyToID("_ScreenSize");
        public static readonly int BTScreenWidth = Shader.PropertyToID("_BTScreenWidth");
        public static readonly int BTScreenHeight = Shader.PropertyToID("_BTScreenHeight");
        public static readonly int MotionVectors = Shader.PropertyToID("_CameraMotionVectorsTexture");
        public static readonly int DepthTexture = Shader.PropertyToID("_CameraDepthTexture");
        public static readonly int ElementUI = Shader.PropertyToID("_BT_ElementUI");

        // Tell shaders that read the built-in / HBS screen size that the rest of the frame works at output resolution.
        public static void SetScreenSizeGlobals(float sw, float sh)
        {
            Shader.SetGlobalVector(ScreenParams, new Vector4(sw, sh, 1f + 1f / sw, 1f + 1f / sh));
            Shader.SetGlobalVector(ScreenSize, new Vector4(sw, sh, 1f / sw, 1f / sh));
            Shader.SetGlobalFloat(BTScreenWidth, sw);
            Shader.SetGlobalFloat(BTScreenHeight, sh);
        }
    }

    // DLSS replaces the PostProcessing stack's TAA step. From there on the stack (bloom, DOF, uber) runs at output resolution,
    // its result lands in Dlss.MidRT, and the BTPostProcess patch takes that as its source.
    [HarmonyPatch(typeof(PostProcessingBehaviour), "OnRenderImage")]
    static class PP_OnRenderImage
    {
        internal static bool WantOut;
        static readonly System.Reflection.FieldInfo TaaField = AccessTools.Field(typeof(PostProcessingBehaviour), "m_Taa");
        static bool flagsLogged;
        static readonly System.Reflection.FieldInfo DofField = AccessTools.Field(typeof(PostProcessingBehaviour), "m_DepthOfField");
        static Material dofMaterial;
        static PostProcessingBehaviour dofOwner;            // stack whose depth of field we run ourselves this frame
        static float dofFade;

        // Depth of field runs before DLSS. The stack runs it afterwards, on the output-size image but with a focus mask made from the
        // low-res depth, which leaves blocky, glowing outlines around whoever is in focus. Done first, DLSS smooths those edges as well.
        // Returns a temporary the caller releases, or null when there is nothing to do.
        internal static RenderTexture ApplyDof(RenderTexture color)
        {
            if (dofOwner == null) return null;
            var dof = DofField.GetValue(dofOwner) as DepthOfFieldComponent;
            if (dof == null) return null;
            if (dofMaterial == null) dofMaterial = new Material(Shader.Find("Hidden/Post FX/Uber Shader")) { hideFlags = HideFlags.DontSave };
            dofMaterial.shaderKeywords = null;
            dofMaterial.SetTexture("_AutoExposure", GraphicsUtils.whiteTexture);
            // No temporal smoothing of the mask: colour and depth carry the same jitter here, and DLSS does the smoothing.
            dof.Prepare(color, dofMaterial, false, Vector2.zero, 0f, dofOwner.transform, dofOwner.dofTarget, dofFade);
            var d = color.descriptor;
            d.depthBufferBits = 0;
            var rt = RenderTexture.GetTemporary(d);
            Graphics.Blit(color, rt, dofMaterial, 0);
            return rt;
        }

        static void Prefix(PostProcessingBehaviour __instance, RenderTexture source, ref RenderTexture destination)
        {
            WantOut = false;
            dofOwner = null;
            try
            {
                var cam = __instance.GetComponent<Camera>();
                if (!Scaler.Active(cam)) return;
                if (!flagsLogged)
                {
                    flagsLogged = true;
                    Main.Log("Game post flags: useHalfVFX=" + __instance.useHalfVFX + " useMotionBlur=" + __instance.useMotionBlur + " useAmbientOcclusion=" + __instance.useAmbientOcclusion
                        + " useSSR=" + __instance.useSSR + " useAntiAliasing=" + __instance.useAntiAliasing);
                }
                Dlss.Tick(source.width, source.height, Screen.width, Screen.height, source);
                if (!Dlss.Ready) return;
                var taa = TaaField.GetValue(__instance) as TaaComponent;
                if (taa == null || !taa.active || !__instance.useAntiAliasing || BTScreenShot.screenshotInProgress) return;
                destination = Dlss.MidRT;
                Dlss.MidFrame = Time.frameCount;
                WantOut = true;
                var dof = DofField.GetValue(__instance) as DepthOfFieldComponent;
                if (dof != null && dof.active && __instance.dofFade > 0f)
                {
                    dofOwner = __instance;
                    dofFade = __instance.dofFade;
                    __instance.dofFade = 0f;                // keeps the stack from doing it a second time; put back in the finalizer
                }
            }
            catch (Exception e) { Main.Log("PP prefix failed: " + e); }
        }

        static Exception Finalizer(Exception __exception)
        {
            WantOut = false;
            if (dofOwner != null) { dofOwner.dofFade = dofFade; dofOwner = null; }
            if (__exception != null) Main.Log("PostProcessingBehaviour.OnRenderImage threw: " + __exception);
            return __exception;
        }
    }

    // The TAA's output buffer is the first temporary the stack asks for. Hand it the DLSS output instead.
    [HarmonyPatch(typeof(RenderTextureFactory), "Get", new[] { typeof(RenderTexture) })]
    static class RTFactory_Get
    {
        static bool Prefix(RenderTexture baseRenderTexture, ref RenderTexture __result)
        {
            if (!PP_OnRenderImage.WantOut || baseRenderTexture == null || Dlss.OutRT == null) return true;
            PP_OnRenderImage.WantOut = false;
            __result = Dlss.OutRT;
            return false;
        }
    }

    // The game resets its own TAA history on camera cuts (scripted camera sequences snapping to their start, the player camera being
    // restored after one) and on mood/profile changes. DLSS keeps its own history, so it needs the same signal.
    [HarmonyPatch(typeof(TaaComponent), "ResetHistory")]
    static class Taa_ResetHistory
    {
        static void Postfix()
        {
            if (Dlss.Ready) Dlss.RequestReset("game reset its temporal history (camera cut or scene change)");
        }
    }

    // The star map is a flat picture sized from the main camera, and its clicks are read in that camera's pixels: no scaling while it is up.
    [HarmonyPatch(typeof(BattleTech.StarmapRenderer), "Update")]
    static class StarmapRenderer_Update
    {
        internal static int VisibleFrame = -1000;
        static void Postfix(BattleTech.StarmapRenderer __instance) { if (__instance.StarmapVisible) VisibleFrame = Time.frameCount; }
    }

    [HarmonyPatch(typeof(TaaComponent), "Render")]
    static class Taa_Render
    {
        static bool Prefix(RenderTexture source, RenderTexture destination)
        {
            if (destination == null || destination != Dlss.OutRT || !Dlss.Ready) return true;
            RenderTexture focused = null;
            try
            {
                focused = PP_OnRenderImage.ApplyDof(source);
                if (focused != null) source = focused;
                // Everything after this point works at output resolution; shaders reading the built-in screen size must agree.
                Ids.SetScreenSizeGlobals(Screen.width, Screen.height);

                var mv = Shader.GetGlobalTexture(Ids.MotionVectors) as RenderTexture;
                var depth = Shader.GetGlobalTexture(Ids.DepthTexture) as RenderTexture;
                SteadyOverlay.Verify(depth);
                if (Capture.Armed) Capture.DumpMotion(mv, source.width);
                if (!Dlss.Evaluate(source, depth, mv, destination, source.width, source.height))
                    Graphics.Blit(source, destination);      // inputs missing this frame: plain stretch
            }
            catch (Exception e)
            {
                Main.Log("DLSS evaluate path failed: " + e);
                Graphics.Blit(source, destination);
            }
            finally { if (focused != null) RenderTexture.ReleaseTemporary(focused); }
            return false;
        }
    }
}
