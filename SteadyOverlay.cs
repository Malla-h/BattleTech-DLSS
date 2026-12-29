using System;
using System.Runtime.InteropServices;
using BattleTech.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace BTScale
{
    // Range arcs, region borders, beams and the move cursor are projected onto the scene through the depth and normals textures. With DLSS
    // those are low-res and carry another jitter every frame, so the lines crawled on slopes and flickered against trees and rocks even
    // though the overlay itself is drawn at output resolution. For the duration of the game's overlay buffer these textures are swapped for
    // steady output-resolution versions, built on the GPU by BTDLSS.dll (Overlay.hlsl). Everything else keeps reading the originals.
    public static class SteadyOverlay
    {
        [DllImport("BTDLSS")] static extern int BTDLSS_GetOverlayStatus();
        [DllImport("BTDLSS")] static extern int BTDLSS_GetOverlayTiming(out ulong totalUs, out ulong count);

        [StructLayout(LayoutKind.Sequential)]
        struct OverlayData
        {
            public IntPtr depthLow, normLow, depthOut, normOut;
            public int lowW, lowH, outW, outH;
            public float jitterX, jitterY, zx, zy;
            public int restart;
        }

        static readonly int NormalsCopy = Shader.PropertyToID("_NormalsCopy"), GBuffer2 = Shader.PropertyToID("_CameraGBufferTexture2");
        static readonly int Size = Marshal.SizeOf(typeof(OverlayData));
        static RenderTexture depthLow, normLow, depthOut, normOut;
        static IntPtr ring;
        static int slot, lastFrame = -100;
        static bool failed, verified;
        static int verifyTries, nextVerify, emptyLooks;
        static string failure = "";

        // For the menu and the benchmark log.
        internal static string State
        {
            get
            {
                return failed ? "not running: " + failure : !Main.S.steadyOverlay ? "off" : !Usable || Time.frameCount - lastFrame > 2 ? "not running" : verified ? "running" : "waiting for a picture to check";
            }
        }

        // Camera movement: points in front of the camera when the history started, and where they were on screen.
        static readonly Vector3[] refWorld = new Vector3[8];
        static readonly Vector2[] refScreen = new Vector2[8];
        static bool refValid;
        static int frames, still, reports;

        internal static bool Usable { get { return Main.S.steadyOverlay && !failed && Dlss.Ready && !Main.S.jitterTransparents; } }

        static void Fail(string why) { failed = true; failure = why; Main.Log("Steady overlay switched off: " + why); }

        static void Ensure(ref RenderTexture rt, int w, int h, RenderTextureFormat f, bool uav, string name)
        {
            if (rt != null && rt.width == w && rt.height == h && rt.IsCreated()) return;
            if (rt != null) rt.Release();
            rt = new RenderTexture(w, h, 0, f, RenderTextureReadWrite.Linear)
            {
                name = "BTScale " + name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, useMipMap = false, enableRandomWrite = uav, hideFlags = HideFlags.DontSave
            };
            rt.Create();
            refValid = false;
        }

        static bool Project(ref Matrix4x4 vp, Vector3 p, out Vector2 s)
        {
            var c = vp * new Vector4(p.x, p.y, p.z, 1f);
            s = c.w > 0.01f ? new Vector2(c.x / c.w * 0.5f * Screen.width, c.y / c.w * 0.5f * Screen.height) : Vector2.zero;
            return c.w > 0.01f;
        }

        // True while the picture has moved less than a fraction of an output pixel since the history started.
        static bool CameraStill(Camera cam)
        {
            var vp = cam.nonJitteredProjectionMatrix * cam.worldToCameraMatrix;
            bool ok = refValid;
            for (int i = 0; ok && i < 8; i++)
            {
                Vector2 s;
                ok = Project(ref vp, refWorld[i], out s) && (s - refScreen[i]).sqrMagnitude < 0.15f * 0.15f;
            }
            if (ok) return true;
            var t = cam.transform;
            float ty = Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) * 0.9f, tx = ty * cam.aspect;
            refValid = true;
            for (int i = 0; i < 8; i++)
            {
                float z = (i & 4) == 0 ? 40f : 400f;
                refWorld[i] = t.position + t.rotation * new Vector3((i & 1) == 0 ? -tx * z : tx * z, (i & 2) == 0 ? -ty * z : ty * z, z);
                refValid &= Project(ref vp, refWorld[i], out refScreen[i]);
            }
            return false;
        }

        // Records the pass at the start of the buffer that runs right before the game's overlay buffer.
        internal static bool Record(CommandBuffer before, Camera cam)
        {
            if (!Usable) return false;
            try
            {
                if (ring == IntPtr.Zero)
                {
                    if (Dlss.StructSize(2) != Size) { Fail("BTDLSS.dll is from another version"); return false; }
                    ring = Marshal.AllocHGlobal(Size * 16);
                }
                int st = BTDLSS_GetOverlayStatus();
                if (st < 0) { Fail("native status " + st + ", see BTDLSS.log"); return false; }

                int w = cam.pixelWidth, h = cam.pixelHeight, ow = Screen.width, oh = Screen.height;
                Ensure(ref depthLow, w, h, RenderTextureFormat.RFloat, false, "overlay depth in");
                Ensure(ref normLow, w, h, RenderTextureFormat.ARGB2101010, false, "overlay normals in");
                Ensure(ref depthOut, ow, oh, RenderTextureFormat.RFloat, true, "overlay depth");
                Ensure(ref normOut, ow, oh, RenderTextureFormat.ARGB2101010, true, "overlay normals");

                bool stillNow = CameraStill(cam) && Time.frameCount - lastFrame <= 1;
                lastFrame = Time.frameCount;
                Report(stillNow);

                float n = cam.nearClipPlane, f = cam.farClipPlane;
                var d = new OverlayData
                {
                    depthLow = depthLow.GetNativeTexturePtr(), normLow = normLow.GetNativeTexturePtr(),
                    depthOut = depthOut.GetNativeTexturePtr(), normOut = normOut.GetNativeTexturePtr(),
                    lowW = w, lowH = h, outW = ow, outH = oh,
                    // The jittered picture is shifted by -JitterPx, so a pixel shows what belongs JitterPx further.
                    jitterX = Dlss.JitterPx.x, jitterY = Dlss.JitterPx.y,
                    zx = 1f / n - 1f / f, zy = 1f / f,            // reversed depth buffer: eye depth = 1 / (zx * d + zy)
                    restart = stillNow ? 0 : 1
                };
                var p = ring + (slot++ & 15) * Size;
                Marshal.StructureToPtr(d, p, false);

                before.Blit(BuiltinRenderTextureType.ResolvedDepth, depthLow);
                before.Blit(BuiltinRenderTextureType.GBuffer2, normLow);
                before.IssuePluginEventAndData(Dlss.EventFunc, 4, p);
                if (st != 1 || !verified) return false;         // first frames: only build the textures, Verify looks at them
                before.SetGlobalTexture(Ids.DepthTexture, depthOut);
                // _NormalsCopy, the copy of that buffer the decals read, is the game's own per-frame temporary: it reads as blank from this
                // buffer and its name is better left alone. The decals get the steady normals through BlockFor instead.
                before.SetGlobalTexture(GBuffer2, normOut);
                return true;
            }
            catch (Exception e) { Fail(e.Message); return false; }
        }

        // The rest of the frame gets the low-res data back (exact copies of what was bound).
        internal static void Restore(CommandBuffer after)
        {
            after.SetGlobalTexture(Ids.DepthTexture, depthLow);
            after.SetGlobalTexture(GBuffer2, normLow);
        }

        static readonly System.Collections.Generic.HashSet<BTUIDecal> withNormals = new System.Collections.Generic.HashSet<BTUIDecal>();
        static readonly System.Reflection.MethodInfo SetupBlock = HarmonyLib.AccessTools.Method(typeof(BTDecal), "SetupPropertyBlock");

        // Replaces the property block read when the game records its overlay decals: adds the steady normals, or takes them out again.
        public static MaterialPropertyBlock BlockFor(BTDecal decal)
        {
            var ui = decal as BTUIDecal;
            if (ui == null) return decal.DecalPropertyBlock;
            bool on = verified && Usable && ElemFullRes.Active && normOut != null && Time.frameCount - lastFrame <= 1;
            if (on)
            {
                decal.DecalPropertyBlock.SetTexture(NormalsCopy, normOut);
                withNormals.Add(ui);
            }
            else if (withNormals.Remove(ui))
            {
                // A block cannot drop a single texture. The game refills the rest itself: sheet values here, the radar pulse every frame.
                decal.DecalPropertyBlock = new MaterialPropertyBlock();
                SetupBlock.Invoke(decal, null);
            }
            return decal.DecalPropertyBlock;
        }

        static string Classes(Color[] c)
        {
            var n = new int[4]; int up = 0;
            foreach (var p in c) { n[Mathf.Clamp(Mathf.RoundToInt(p.a * 3f), 0, 3)]++; if (p.g > 0.5f) up++; }
            return n[0] + "/" + n[1] + "/" + n[2] + "/" + n[3] + " up " + up;
        }

        // Looks again while the textures are in use: the input must still be the game's data and not something of ours.
        static int checkAt = -1;
        static void Recheck()
        {
            if (checkAt < 0) checkAt = Time.frameCount + 120;
            if (Time.frameCount != checkAt) return;
            Main.Log("Steady overlay in use: surface classes in " + Classes(Small(normLow)) + ", out " + Classes(Small(normOut)));
        }

        static Color[] Small(Texture t)
        {
            var rt = RenderTexture.GetTemporary(96, 54, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            var old = RenderTexture.active;
            Graphics.Blit(t, rt);
            RenderTexture.active = rt;
            var tex = new Texture2D(96, 54, TextureFormat.RGBAFloat, false, true);
            tex.ReadPixels(new Rect(0, 0, 96, 54), 0, 0, false);
            var c = tex.GetPixels();
            RenderTexture.active = old;
            RenderTexture.ReleaseTemporary(rt);
            UnityEngine.Object.Destroy(tex);
            return c;
        }

        // Once, before the textures are used: our input must equal the game's own depth, and the result must follow it.
        internal static void Verify(RenderTexture gameDepth)
        {
            if (verified && Usable && lastFrame == Time.frameCount) { Recheck(); return; }
            if (verified || !Usable || lastFrame != Time.frameCount || gameDepth == null || BTDLSS_GetOverlayStatus() != 1 || !Scaler.InCombat || Time.frameCount < nextVerify) return;
            nextVerify = Time.frameCount + 30;
            try
            {
                var a = Small(gameDepth); var b = Small(depthLow); var c = Small(depthOut); var n = Small(normLow); var o = Small(normOut);
                int seen = 0, same = 0, follows = 0, nz = 0, nf = 0;
                for (int i = 0; i < a.Length; i++)
                {
                    if (a[i].r > 0f) seen++;
                    if (Mathf.Abs(a[i].r - b[i].r) <= 1e-5f) same++;
                    if (Mathf.Abs(c[i].r - b[i].r) <= 0.05f * b[i].r + 1e-6f) follows++;
                    if (n[i].r + n[i].g + n[i].b > 0f) nz++;
                    if (Mathf.Abs(o[i].a - n[i].a) < 0.1f && Mathf.Abs(o[i].g - n[i].g) < 0.25f) nf++;
                }
                int all = a.Length;
                string info = "depth present " + seen + ", copy equal " + same + ", result follows " + follows + ", normals " + nz + ", result follows " + nf + " of " + all;
                bool good = seen > all / 4 && same > all * 0.98f && follows > all * 0.7f && nz > all / 4 && nf > all * 0.6f;
                // Still loading: the camera already renders, but there is nothing in front of it yet. That says nothing about the textures.
                if (seen <= all / 4 && same > all * 0.98f) { if (emptyLooks++ == 0) Main.Log("Steady overlay: no picture yet, checking again later"); return; }
                if (good) { verified = true; Main.Log("Steady overlay on: " + info); }
                else if (++verifyTries >= 5) Fail("self-check failed: " + info);
                else Main.Log("Steady overlay self-check, try " + verifyTries + ": " + info);
            }
            catch (Exception e) { Fail("self-check: " + e.Message); }
        }

        static void Report(bool stillNow)
        {
            frames++;
            if (stillNow) still++;
            if (frames < 1800 || reports >= 8) return;
            ulong us, cnt;
            BTDLSS_GetOverlayTiming(out us, out cnt);
            Main.Log("Steady overlay: camera still in " + (100 * still / frames) + " % of frames, GPU " + (cnt > 0 ? (us / (double)cnt / 1000.0).ToString("F2") : "?") + " ms");
            frames = still = 0; reports++;
        }
    }
}
