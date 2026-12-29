using System;
using System.IO;
using System.Reflection;
using BattleTech.Rendering;
using BattleTech.Rendering.UI;
using HarmonyLib;
using UnityEngine;

namespace BTScale
{
    [Serializable]
    public class Settings
    {
        public string quality = "Quality";     // one of Main.QualityNames
        public string shipQuality = "Same";    // the same, for the scenes between missions; "Same" follows quality
        public string preset = "K";            // one of Main.PresetNames
        public int mipLevel = 0;               // index into MipBias.Levels: 0 full, 1 two thirds, 2 a third, 3 off
        public bool dlss = true;
        public bool jitterTransparents = false; // jitter transparents/VFX too: better for DLSS on particles, but mech outlines then wobble
        public bool fullResOutlines = true;     // render mech outlines / move cursor / mission boundary at output resolution
        public bool steadyOverlay = true;       // project those lines onto steady output-resolution depth, so they do not flicker on trees and slopes
        public bool showStatus = true;          // the status text at the top left of the combat view (a "DLSS is unavailable" warning is always shown)
        public bool debug = false;             // developer tools: sign-flip keys, stage captures, screenshots, calibration
        // Hotkeys. Only the menu is bound by default: players use F1-F6, F8 and F9 for quick save/load and unit selection.
        // Any of these accepts a Unity KeyCode name ("F7", "Insert", ...) or "None" to leave it unbound. Everything is also in the F11 menu.
        public string menuKey = "F11";
        public string toggleKey = "None";      // whole render pipeline on/off
        public string dlssKey = "None";        // DLSS on/off
        public string hideUiKey = "None";      // hide the whole game UI (and this mod's text) for clean screenshots
    }

    public static class Main
    {
        internal static string Dir;
        internal static Settings S = new Settings();

        // NVIDIA's standard ratios, NGX PerfQuality_Value in the third column.
        internal static readonly string[] QualityNames = { "DLAA", "Ultra Quality", "Quality", "Balanced", "Performance", "Ultra Performance" };
        internal static readonly float[] QualityRatio = { 1f, 0.77f, 0.6667f, 0.58f, 0.5f, 0.3333f };
        // Ultra Quality uses the Quality value: this NGX rejects its own UltraQuality value (0xBAD00010, unsupported parameter),
        // but accepts any render size in range, so the 77% size still applies.
        internal static readonly int[] QualityNgx = { 5, 2, 2, 1, 0, 3 };
        internal static readonly string[] PresetNames = { "Default", "J", "K", "L", "M" };
        internal static readonly int[] PresetValue = { 0, 10, 11, 12, 13 };

        internal static string UserPath { get { return Path.Combine(Dir, "BTScale.user.json"); } }

        // "None", empty or an unknown name means unbound.
        internal static KeyCode ParseKey(string name)
        {
            if (string.IsNullOrEmpty(name)) return KeyCode.None;
            try { return (KeyCode)Enum.Parse(typeof(KeyCode), name, true); } catch { return KeyCode.None; }
        }

        internal static string KeyLabel(string name) { return ParseKey(name) == KeyCode.None ? "unbound" : name; }

        internal static int QualityIndex
        {
            get { int i = Array.IndexOf(QualityNames, S.quality); return i < 0 ? 2 : i; }
        }
        internal static int PresetIndex
        {
            get { int i = Array.IndexOf(PresetNames, S.preset); return i < 0 ? 2 : i; }
        }
        // -1 when the scenes between missions follow the mission setting.
        internal static int ShipQualityIndex { get { return Array.IndexOf(QualityNames, S.shipQuality); } }
        // The mode that applies to what is on screen right now.
        internal static int ActiveQualityIndex { get { return Scaler.InSim && ShipQualityIndex >= 0 ? ShipQualityIndex : QualityIndex; } }
        internal static float Ratio { get { return QualityRatio[ActiveQualityIndex]; } }

        internal static void ApplyToRuntime()
        {
            Dlss.Enabled = S.dlss;
            Dlss.Quality = QualityNgx[ActiveQualityIndex];
            Dlss.Preset = PresetValue[PresetIndex];
            MipBias.SetLevel(S.mipLevel);
        }

        internal static void Save()
        {
            try { File.WriteAllText(UserPath, JsonUtility.ToJson(S, true)); Log("Settings saved"); } catch (Exception e) { Log("Save failed: " + e.Message); }
        }

        public static void Init(string directory, string settingsJSON)
        {
            Dir = directory;
            RotateLog("BTScale.log");
            RotateLog("BTDLSS.log");
            try { if (!string.IsNullOrEmpty(settingsJSON)) JsonUtility.FromJsonOverwrite(settingsJSON, S); } catch { }
            try { if (File.Exists(UserPath)) JsonUtility.FromJsonOverwrite(File.ReadAllText(UserPath), S); } catch { }
            S.mipLevel = Mathf.Clamp(S.mipLevel, 0, 3);
            ApplyToRuntime();
            try
            {
                var harmony = new Harmony("btscale");
                harmony.PatchAll(Assembly.GetExecutingAssembly());
                CamPatches.Apply(harmony,
                    typeof(BattleTech.CameraControl),
                    typeof(BattleTech.MouseRotation),
                    typeof(BattleTech.Rendering.RegionRenderer),
                    typeof(UnityEngine.EventSystems.PhysicsRaycaster));
                Log("Harmony patches applied");
            }
            catch (Exception e) { Log("PatchAll failed: " + e); }
            var go = new GameObject("BTScale");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<Scaler>();
            go.AddComponent<MipBias>();
            go.AddComponent<Menu>();
            go.AddComponent<Bench>();
        }

        // Logs are per session: the previous one is kept as .old, and a session stops logging past a size cap.
        const long LogCap = 2 * 1024 * 1024;
        static long logBytes;
        static bool logCapped;

        internal static void RotateLog(string name)
        {
            try
            {
                var p = Path.Combine(Dir, name);
                if (File.Exists(p))
                {
                    var old = p + ".old";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(p, old);
                }
            }
            catch { }
        }

        internal static void Log(string msg)
        {
            if (logCapped) return;
            try
            {
                var line = DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + "\n";
                if ((logBytes += line.Length) > LogCap) { logCapped = true; line += "-- log size cap reached, further messages dropped --\n"; }
                File.AppendAllText(Path.Combine(Dir, "BTScale.log"), line);
            }
            catch { }
        }
    }

    // Owns the low-resolution target of the camera being scaled: the combat camera, or one of the two cameras used between missions.
    public class Scaler : MonoBehaviour
    {
        internal static RenderTexture LowRT;
        internal static RenderTexture FinalRT;
        internal static bool Enabled = true;
        internal static bool SkipUI;

        KeyCode key = KeyCode.None, dlssKey = KeyCode.None, hideUiKey = KeyCode.None;
        // Renderers whose skipUI flag we set; only those get it cleared again (there are two cameras between missions).
        static readonly System.Collections.Generic.HashSet<BTPostProcess> skipForced = new System.Collections.Generic.HashSet<BTPostProcess>();
        string status = "";
        Camera presentCam;
        int stableFrames, shotCount;
        float nextStatusAt;
        bool dlssBroken;                              // DLSS is on but cannot run; the warning text is then shown even when showStatus is off

        void Awake()
        {
            key = Main.ParseKey(Main.S.toggleKey);
            dlssKey = Main.ParseKey(Main.S.dlssKey);
            hideUiKey = Main.ParseKey(Main.S.hideUiKey);

            // Presents FinalRT to the screen. A camera with no target gets a correct full-screen viewport and clear.
            var go = new GameObject("BTScale Present");
            go.transform.SetParent(transform, false);
            presentCam = go.AddComponent<Camera>();
            presentCam.cullingMask = 0;
            // Just above the combat camera (-10): the Presenter blit covers the whole screen, and cameras that draw
            // straight to the screen (loading and menu UI) must still render after it, as they do in vanilla.
            presentCam.clearFlags = CameraClearFlags.Nothing;
            presentCam.depth = -9.5f;
            presentCam.allowHDR = false;
            presentCam.allowMSAA = false;
            presentCam.useOcclusionCulling = false;
            presentCam.renderingPath = RenderingPath.Forward;
            presentCam.enabled = false;
            go.AddComponent<Presenter>();
        }

        internal static RenderTexture GetFinalRT()
        {
            int w = Screen.width, h = Screen.height;
            if (FinalRT == null || FinalRT.width != w || FinalRT.height != h)
            {
                if (FinalRT != null) FinalRT.Release();
                FinalRT = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                FinalRT.name = "BTScale FinalRT " + w + "x" + h;
                FinalRT.Create();
                Main.Log("Created " + FinalRT.name);
            }
            return FinalRT;
        }

        // Camera.main and component lookups are not free and this runs several times per frame, so they are cached and
        // re-checked about once a second (the combat camera can gain components while a mission loads).
        static Camera mainCam;
        static int mainCamFrame = -1000;
        static bool combatCam, simCam;
        static BattleTech.Rendering.BTPostProcess cachedBtpp;
        static UnityEngine.PostProcessing.PostProcessingBehaviour cachedPpb;

        internal static Camera MainCam
        {
            get
            {
                bool valid = mainCam != null && mainCam.isActiveAndEnabled;
                if ((!valid && mainCamFrame != Time.frameCount) || Time.frameCount - mainCamFrame > 60)
                {
                    mainCam = Camera.main;
                    // Ship exterior, store and hiring hall: the game switches the room camera off and a second one on, with its own tag.
                    if (mainCam == null)
                    {
                        var space = GameObject.FindGameObjectWithTag("SpaceCamera");
                        mainCam = space != null ? space.GetComponent<Camera>() : null;
                    }
                    mainCamFrame = Time.frameCount;
                    combatCam = FindCombat(mainCam);
                    cachedBtpp = mainCam != null ? mainCam.GetComponent<BattleTech.Rendering.BTPostProcess>() : null;
                    simCam = !combatCam && cachedBtpp != null && (cachedBtpp.simGame || cachedBtpp.isSpace) && !cachedBtpp.portraitCam;
                    cachedPpb = mainCam != null ? mainCam.GetComponent<UnityEngine.PostProcessing.PostProcessingBehaviour>() : null;
                }
                return mainCam;
            }
        }

        // The combat camera is the main camera that carries RenderTrees. The main menu uses another setup and is left alone.
        static bool FindCombat(Camera c)
        {
            if (c == null) return false;
            foreach (var comp in c.GetComponents<Component>())
                if (comp != null && comp.GetType().Name == "RenderTrees") return true;
            return false;
        }

        static bool IsCombatCamera(Camera c) { return c != null && c == MainCam && combatCam; }
        internal static bool InCombat { get { return IsCombatCamera(MainCam); } }
        internal static bool InSim { get { return MainCam != null && simCam; } }

        // Camera currently rendering into LowRT, and the post-processing stack that got our jitter function.
        internal static Camera Attached;
        static UnityEngine.PostProcessing.PostProcessingBehaviour jitteredPpb;

        static void Detach()
        {
            if (jitteredPpb != null) jitteredPpb.jitteredMatrixFunc = null;
            jitteredPpb = null;
            if (Attached != null && LowRT != null && Attached.targetTexture == LowRT)
            {
                Attached.targetTexture = null;
                Main.Log("Camera '" + Attached.name + "' restored to screen");
            }
            Attached = null;
        }

        // Between missions DLSS needs the game's post-processing stack with TAA on this camera (it takes over that step), and the game
        // switches the stack off in some views. Returns null when the view can be scaled, otherwise why not.
        static string SimBlocker(Camera cam)
        {
            if (cam.targetTexture != null && cam.targetTexture != LowRT) return "camera renders to a texture";
            if (Time.frameCount - StarmapRenderer_Update.VisibleFrame < 3) return "star map";     // flat map, clicks are in camera pixels
            var p = cachedPpb;
            if (p == null) return "no post-processing stack";
            if (!p.isActiveAndEnabled) return "post-processing stack switched off";
            if (!p.useAntiAliasing) return "anti-aliasing is off in the game options";
            var aa = p.profile != null ? p.profile.antialiasing : null;
            if (aa == null || !aa.enabled || aa.settings.method != UnityEngine.PostProcessing.AntialiasingModel.Method.Taa) return "no TAA in this view's profile";
            return null;
        }
        string lastSimNote = "";

        internal static bool Active(Camera c)
        {
            return c != null && LowRT != null && c.targetTexture == LowRT;
        }

        void DebugKeys(bool ctrl)
        {
            if (!ctrl && Input.GetKeyDown(KeyCode.F7)) { Capture.Armed = true; Main.Log("Capture armed"); }
            if (ctrl && Input.GetKeyDown(KeyCode.F1)) { Dlss.MvSx = -Dlss.MvSx; Main.Log("MvSx=" + Dlss.MvSx); }
            if (ctrl && Input.GetKeyDown(KeyCode.F2)) { Dlss.MvSy = -Dlss.MvSy; Main.Log("MvSy=" + Dlss.MvSy); }
            if (ctrl && Input.GetKeyDown(KeyCode.F3)) { Dlss.JitSx = -Dlss.JitSx; Main.Log("JitSx=" + Dlss.JitSx); }
            if (ctrl && Input.GetKeyDown(KeyCode.F4)) { Dlss.JitSy = -Dlss.JitSy; Main.Log("JitSy=" + Dlss.JitSy); }
            if (ctrl && Input.GetKeyDown(KeyCode.F5)) { Dlss.NoJitter = !Dlss.NoJitter; Main.Log("NoJitter=" + Dlss.NoJitter); }
            if (ctrl && Input.GetKeyDown(KeyCode.F6)) MipBias.Cycle();
            if (ctrl && Input.GetKeyDown(KeyCode.F8)) { Dlss.OutlineSign = -Dlss.OutlineSign; Main.Log("OutlineSign=" + Dlss.OutlineSign); }
            if (ctrl && Input.GetKeyDown(KeyCode.F10)) Calib.Start();
            if (ctrl && Input.GetKeyDown(KeyCode.F9)) { Main.S.fullResOutlines = !Main.S.fullResOutlines; Main.Log("fullResOutlines=" + Main.S.fullResOutlines); }
            // Ctrl+F7: full-resolution screenshot of exactly what is on screen, named by rendering mode, for offline comparison.
            if (ctrl && Input.GetKeyDown(KeyCode.F7))
            {
                string mode = !(Enabled && LowRT != null && Camera.main != null && Camera.main.targetTexture == LowRT) ? "native" : (Dlss.Ready ? "dlss" : "bilinear");
                string file = Path.Combine(Main.Dir, "shot_" + mode + "_" + (++shotCount) + ".png");
                ScreenCapture.CaptureScreenshot(file);
                Main.Log("Screenshot requested: " + file);
            }
        }

        void Update()
        {
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            // User keys. Plain keys must not fire when the same key is pressed together with Ctrl.
            if (!ctrl && key != KeyCode.None && Input.GetKeyDown(key)) { Enabled = !Enabled; Main.Log("Toggled, Enabled=" + Enabled); }
            if (!ctrl && hideUiKey != KeyCode.None && Input.GetKeyDown(hideUiKey)) SkipUI = !SkipUI;
            if (!ctrl && dlssKey != KeyCode.None && Input.GetKeyDown(dlssKey)) { Dlss.Enabled = !Dlss.Enabled; Main.S.dlss = Dlss.Enabled; Dlss.Retry(); Main.Log("DLSS enabled=" + Dlss.Enabled); }

            // Developer tools, hidden unless "debug": true is set in mod.json or BTScale.user.json.
            //   F7 stage capture, Ctrl+F1..F4 motion-vector/jitter sign flips (settled at -1,-1), Ctrl+F5 no jitter,
            //   Ctrl+F6 mip level, Ctrl+F7 4K screenshot, Ctrl+F8 outline shift direction, Ctrl+F9 outline unjitter, Ctrl+F10 calibration.
            if (Main.S.debug) DebugKeys(ctrl);

            var cam = MainCam;
            bool combat = combatCam, sim = cam != null && simCam;
            var pp = cachedBtpp;
            bool loading = pp != null && pp.loadingCam;
            // Wait for the camera to settle (and the loading screen to end) before redirecting its output.
            if ((combat || sim) && !loading) stableFrames++; else stableFrames = 0;
            string blocker = sim ? SimBlocker(cam) : null;
            if (sim && stableFrames > 30)
            {
                string simNote = "Between-missions camera '" + cam.name + "' depth " + cam.depth + ": " + (blocker ?? "scaled");
                if (simNote != lastSimNote) { lastSimNote = simNote; Main.Log(simNote); }
            }
            // If DLSS is on but cannot run (missing runtime file, unsupported setting...), show the normal renderer, not a blurry low-res stretch.
            dlssBroken = Dlss.Enabled && Dlss.Failed;
            bool want = Enabled && stableFrames > 30 && !dlssBroken && blocker == null;
            if (Attached != null && (!want || Attached != cam)) Detach();
            if (presentCam.enabled != want) presentCam.enabled = want;
            // Always right after the camera it presents (see Awake); the cameras used between missions may have another depth.
            if (want && presentCam.depth != cam.depth + 0.5f) presentCam.depth = cam.depth + 0.5f;

            // Our own jitter for DLSS; the game's stays untouched whenever DLSS is not running.
            // Hide UI (works with or without the render-scale pipeline). The flag is the game's own; write it only while we are the ones
            // holding it, so the game's own use of it (its debug fly camera) is never overwritten.
            if (SkipUI) { if (pp != null && !pp.skipUI) { pp.skipUI = true; skipForced.Add(pp); } }
            else if (skipForced.Count > 0) { foreach (var f in skipForced) if (f != null) f.skipUI = false; skipForced.Clear(); }

            var ppb = cachedPpb;
            if (ppb != null)
            {
                Func<Vector2, Matrix4x4> jf = (want && Dlss.Ready) ? (Func<Vector2, Matrix4x4>)Dlss.JitterMatrix : null;
                if (ppb.jitteredMatrixFunc != jf) ppb.jitteredMatrixFunc = jf;
                jitteredPpb = jf != null ? ppb : null;
            }

            if (want)
            {
                Dlss.Quality = Main.QualityNgx[Main.ActiveQualityIndex];    // missions and the ship can use different modes
                int w = Mathf.Max(64, Mathf.RoundToInt(Screen.width * Main.Ratio) & ~1);
                int h = Mathf.Max(64, Mathf.RoundToInt(Screen.height * Main.Ratio) & ~1);
                if (LowRT == null || LowRT.width != w || LowRT.height != h)
                {
                    if (LowRT != null && cam.targetTexture == LowRT) cam.targetTexture = null;
                    if (LowRT != null) LowRT.Release();
                    LowRT = new RenderTexture(w, h, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                    LowRT.name = "BTScale LowRT " + w + "x" + h;
                    LowRT.Create();
                    Main.Log("Created " + LowRT.name);
                }
                if (cam.targetTexture != LowRT)
                {
                    cam.targetTexture = LowRT;
                    if (Attached != cam) Dlss.CameraChanged();
                    Attached = cam;
                    Main.Log("Camera '" + cam.name + "' now renders to " + LowRT.name + " (pixel " + cam.pixelWidth + "x" + cam.pixelHeight + ")");
                }
                if (Time.unscaledTime >= nextStatusAt)     // building this string every frame allocates for nothing
                {
                    nextStatusAt = Time.unscaledTime + 0.25f;
                    status = "BTScale ON " + LowRT.width + "x" + LowRT.height + " -> " + Screen.width + "x" + Screen.height + " (menu: " + Main.KeyLabel(Main.S.menuKey) + ") | " + Dlss.Describe();
                }
            }
            else
            {
                status = (!combat && !sim) || (blocker != null && Enabled && !dlssBroken) ? ""
                    : dlssBroken ? "BTScale: DLSS is unavailable, so the normal renderer is used. Open the menu (" + Main.KeyLabel(Main.S.menuKey) + ") for details."
                    : "BTScale OFF (menu: " + Main.KeyLabel(Main.S.menuKey) + ")";
            }
        }

        // The game can swap cameras after our Update. The old camera then no longer renders, and presenting its last image would cover the new one.
        void LateUpdate()
        {
            if (Attached == null || Attached.isActiveAndEnabled) return;
            Detach();
            presentCam.enabled = false;
        }

        void OnGUI()
        {
            if (status.Length == 0 || SkipUI) return;
            if (!Main.S.showStatus && !dlssBroken) return;
            GUI.Label(new Rect(10, 6, 700, 24), status);
        }
    }

    public class Presenter : MonoBehaviour
    {
        void OnRenderImage(RenderTexture src, RenderTexture dst)
        {
            Graphics.Blit(Scaler.FinalRT != null ? (Texture)Scaler.FinalRT : src, dst);
        }
    }

    // Upscale the world at the last moment: BTPostProcess (bloom, exposure, UI composite, final blit) runs at full resolution
    // on an upscaled copy of its input and writes into FinalRT, which the Presenter camera puts on the screen.
    [HarmonyPatch(typeof(BTPostProcess), "OnRenderImage")]
    static class BTPostProcess_OnRenderImage
    {
        internal class State { public RenderTexture Up, ElemComp, ElemOrig; }
        static readonly int ElemId = Ids.ElementUI;

        static void Prefix(BTPostProcess __instance, ref RenderTexture source, ref RenderTexture destination, out State __state)
        {
            __state = null;
            try
            {
                var cam = __instance.GetComponent<Camera>();
                if (!Scaler.Active(cam)) return;
                // DLSS path: the PostProcessing stack already produced a full-resolution image. Otherwise stretch the low-res one.
                bool fromDlss = Dlss.MidRT != null && Dlss.MidFrame == Time.frameCount;
                RenderTexture up;
                if (fromDlss) up = Dlss.MidRT;
                else
                {
                    var d = source.descriptor;
                    d.width = Screen.width; d.height = Screen.height;
                    d.depthBufferBits = 0; d.msaaSamples = 1;
                    up = RenderTexture.GetTemporary(d);
                    up.filterMode = FilterMode.Bilinear;
                    Graphics.Blit(source, up);
                }
                __state = new State { Up = fromDlss ? null : up };

                // gameUIRT (mech outlines, move cursor) is camera-sized. The composite maps every UI texture assuming it is
                // screen-sized, so hand it a stretched screen-sized copy for the duration of the pass.
                // Combat only: there is no such overlay between missions.
                var em = Scaler.InCombat ? HBS.LazySingletonBehavior<ElementManager>.Instance : null;
                var elem = em != null ? em.gameUIRT : null;
                if (elem != null && Calib.Left > 0) Calib.Sample(elem, fromDlss);
                if (elem != null && (elem.width != Screen.width || elem.height != Screen.height))
                {
                    var ec = RenderTexture.GetTemporary(Screen.width, Screen.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                    ec.filterMode = FilterMode.Bilinear;
                    ec.wrapMode = TextureWrapMode.Clamp;
                    // The outlines are drawn with the jittered camera but never go through DLSS, so they would visibly wobble.
                    // Sample them shifted by this frame's jitter to cancel it.
                    Vector2 shift = Vector2.zero;
                    // Only needed when transparents are jittered: in vanilla the outlines are drawn unjittered and need no correction.
                    if (fromDlss && Main.S.jitterTransparents) shift = Dlss.OutlineSign * new Vector2(Dlss.JitterPx.x / elem.width, Dlss.JitterPx.y / elem.height);
                    Graphics.Blit(elem, ec, Vector2.one, shift);
                    Shader.SetGlobalTexture(ElemId, ec);
                    __state.ElemComp = ec;
                    __state.ElemOrig = elem;
                }
                if (Capture.Armed) Capture.Begin(source, up);
                // The composite maps the UI with the built-in _ScreenParams, which still holds the low-res camera size here
                // (Unity only sets it per camera). Post/UI shaders that turn pixel positions into UVs need the real size.
                Ids.SetScreenSizeGlobals(Screen.width, Screen.height);
                source = up;
                destination = Scaler.GetFinalRT();
            }
            catch (Exception e) { Main.Log("BTPostProcess prefix failed: " + e); }
        }

        static Exception Finalizer(State __state, Exception __exception)
        {
            if (__state != null && Capture.Armed) Capture.End();
            if (__state != null)
            {
                if (__state.ElemComp != null)
                {
                    Shader.SetGlobalTexture(ElemId, __state.ElemOrig);
                    RenderTexture.ReleaseTemporary(__state.ElemComp);
                }
                if (__state.Up != null) RenderTexture.ReleaseTemporary(__state.Up);
            }
            if (__exception != null) Main.Log("BTPostProcess.OnRenderImage threw: " + __exception);
            return __exception;
        }
    }

    // The UI render target is sized from the main camera. Keep it at screen size while the world renders low-res.
    [HarmonyPatch(typeof(UICameraRenderer), "CheckRT")]
    static class UICameraRenderer_CheckRT
    {
        static bool Prefix(ref bool __result)
        {
            if (Scaler.Attached == null) return true;
            int w = Screen.width, h = Screen.height;
            var rtField = AccessTools.Field(typeof(UICameraRenderer), "_mainUIRT");
            var rt = (RenderTexture)rtField.GetValue(null);
            __result = false;
            if (rt == null || !rt.IsCreated() || rt.width != w || rt.height != h || rt.antiAliasing != BTCustomRenderer.UIMSAA)
            {
                UnityEngine.Object.DestroyImmediate(rt);
                var n = new RenderTexture(w, h, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                n.name = "Main UI RT " + w + "x" + h;
                n.filterMode = FilterMode.Bilinear;
                n.wrapMode = TextureWrapMode.Clamp;
                n.anisoLevel = 0;
                n.useMipMap = false;
                n.hideFlags = HideFlags.DontSave;
                n.antiAliasing = BTCustomRenderer.UIMSAA;
                rtField.SetValue(null, n);
                n.Create();
                Shader.SetGlobalTexture(UICameraRenderer.mainUI_ID, n);
                __result = true;
                Main.Log("UI RT recreated at screen size: " + n.name);
            }
            return false;
        }
    }
}
