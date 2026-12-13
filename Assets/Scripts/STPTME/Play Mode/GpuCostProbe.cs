using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

/// <summary>
/// GPU cost probe. In play mode, standing still: F9 = Hi-Z run (baseline with Hi-Z off,
/// count only, cull, trees hidden), Shift+F9 = full sweep (render features, terrain shader
/// switches, Hi-Z, hidden stages). Steps through the configurations, holds each one for a warm-up plus a
/// measuring window, and logs one table of median GPU ms per configuration and its delta
/// against the baseline. Every change is reverted after its step (and on disable), including
/// the SSAO feature toggle, which lives on the URP asset and would otherwise persist.
/// Self-bootstraps; no scene setup needed.
/// </summary>
public class GpuCostProbe : MonoBehaviour
{
    public float warmupSeconds = 1.0f;
    public float measureSeconds = 2.5f;

    private static GpuCostProbe instance;
    public static bool IsRunning { get; private set; }
    public static string LastReport { get; private set; }

    private const string TerrainShaderName = "Custom/TerrainCustomShader";
    private static readonly string[] TerrainProbeKeywords =
    {
        "TERRAIN_PROBE_NO_NOISE", "TERRAIN_PROBE_ONE_PLANE",
        "TERRAIN_PROBE_NO_TEX", "TERRAIN_PROBE_UNLIT"
    };

    private struct Step
    {
        public string name;
        public Action apply;
        public Action revert;
    }

    private struct Result
    {
        public string name;
        public double gpuMs, frameMs;
        public int gpuSamples, frames;
        public bool haveDraw;
        public double drawInst, drawVerts, drawShadow;
    }

    private Action pendingRevert;

    // Captured scene state
    private Camera cam;
    private UniversalAdditionalCameraData camData;
    private Light sun;
    private ScriptableRendererFeature ssao;
    private ImpostorRenderer impostors;
    private FieldInfo impEnableRendering;
    private readonly List<Renderer> hiddenTerrain = new List<Renderer>();
    private readonly List<KeyValuePair<Renderer, ShadowCastingMode>> terrainShadowModes = new List<KeyValuePair<Renderer, ShadowCastingMode>>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (instance != null) return;
        var go = new GameObject("GpuCostProbe");
        go.hideFlags = HideFlags.DontSave;
        DontDestroyOnLoad(go);
        instance = go.AddComponent<GpuCostProbe>();
    }

    private bool fullSuite;

    /// <summary>full = every step; otherwise the short Hi-Z run.</summary>
    public static void Run(bool full = false)
    {
        if (instance == null || IsRunning) return;
        instance.fullSuite = full;
        instance.StartCoroutine(instance.RunAll());
    }

    private void Update()
    {
        if (!IsRunning && KeyPressed(out bool shift)) Run(shift);
    }

    private static bool KeyPressed(out bool shift)
    {
        shift = false;
#if ENABLE_INPUT_SYSTEM
        var kb = UnityEngine.InputSystem.Keyboard.current;
        if (kb != null && kb.f9Key.wasPressedThisFrame)
        {
            shift = kb.shiftKey.isPressed;
            return true;
        }
#endif
#if ENABLE_LEGACY_INPUT_MANAGER
        if (Input.GetKeyDown(KeyCode.F9))
        {
            shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            return true;
        }
#endif
        return false;
    }

    private void OnDisable()
    {
        RevertPending();
        IsRunning = false;
    }

    private void RevertPending()
    {
        var r = pendingRevert;
        pendingRevert = null;
        r?.Invoke();
    }

    // ===== Scene lookups =====

    private void CaptureScene()
    {
        cam = Camera.main;
        camData = cam != null ? cam.GetComponent<UniversalAdditionalCameraData>() : null;

        sun = RenderSettings.sun;
        if (sun == null)
            foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None))
                if (l.type == LightType.Directional && l.enabled) { sun = l; break; }

        ssao = null;
        var asset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
        if (asset != null)
        {
            var f = typeof(UniversalRenderPipelineAsset).GetField("m_RendererDataList",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if (f?.GetValue(asset) is ScriptableRendererData[] list)
                foreach (var rd in list)
                {
                    if (rd == null) continue;
                    foreach (var feat in rd.rendererFeatures)
                        if (feat != null && feat.GetType().Name.Contains("ScreenSpaceAmbientOcclusion"))
                            ssao = feat;
                }
        }

        impostors = FindAnyObjectByType<ImpostorRenderer>();
        impEnableRendering = typeof(ImpostorRenderer).GetField("enableRendering",
            BindingFlags.NonPublic | BindingFlags.Instance);
    }

    private static List<MeshRenderer> FindTerrainRenderers()
    {
        var result = new List<MeshRenderer>();
        foreach (var r in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
        {
            var m = r.sharedMaterial;
            if (m != null && m.shader != null && m.shader.name == TerrainShaderName) result.Add(r);
        }
        return result;
    }

    private void HideTerrain()
    {
        hiddenTerrain.Clear();
        foreach (var r in FindTerrainRenderers())
            if (r.enabled && !r.forceRenderingOff) { r.forceRenderingOff = true; hiddenTerrain.Add(r); }
    }

    private void ShowTerrain()
    {
        foreach (var r in hiddenTerrain) if (r != null) r.forceRenderingOff = false;
        hiddenTerrain.Clear();
    }

    /// <summary>Terrain stops casting into the sun's shadow cascades (it still receives shadows).</summary>
    private void TerrainShadowsOff()
    {
        terrainShadowModes.Clear();
        foreach (var r in FindTerrainRenderers())
        {
            if (r.shadowCastingMode == ShadowCastingMode.Off) continue;
            terrainShadowModes.Add(new KeyValuePair<Renderer, ShadowCastingMode>(r, r.shadowCastingMode));
            r.shadowCastingMode = ShadowCastingMode.Off;
        }
    }

    private void TerrainShadowsRestore()
    {
        foreach (var kv in terrainShadowModes) if (kv.Key != null) kv.Key.shadowCastingMode = kv.Value;
        terrainShadowModes.Clear();
    }

    private void SetTrees(bool on)
    {
        if (impostors != null && impEnableRendering != null) impEnableRendering.SetValue(impostors, on);
    }

    private static void SetKeyword(string kw, bool on)
    {
        if (on) Shader.EnableKeyword(kw); else Shader.DisableKeyword(kw);
    }

    // ===== Steps =====

    private List<Step> BuildSteps()
    {
        var steps = new List<Step>();
        void Add(string n, Action a, Action r) => steps.Add(new Step { name = n, apply = a, revert = r });

        if (!fullSuite)
        {
            if (impostors == null) { Add("Baseline (no ImpostorRenderer found)", null, null); return steps; }
            var orig = impostors.HiZ;
            bool origChunk = impostors.HiZChunkTest;
            void Mode(string n, ImpostorRenderer.HiZMode m, bool chunk = true) =>
                Add(n, () => { impostors.HiZ = m; impostors.HiZChunkTest = chunk; },
                       () => { impostors.HiZ = orig; impostors.HiZChunkTest = origChunk; });
            // Every step solves every frame (as when moving): the static gate would hide solve cost.
            // Interleaved so drift shows up instead of being mistaken for a saving.
            Mode("Off (solving every frame)", ImpostorRenderer.HiZMode.Off);
            Mode("Cull: instances only", ImpostorRenderer.HiZMode.Cull, false);
            Mode("Cull: instances + chunks", ImpostorRenderer.HiZMode.Cull, true);
            Mode("Off", ImpostorRenderer.HiZMode.Off);
            Mode("Cull: instances only", ImpostorRenderer.HiZMode.Cull, false);
            Mode("Cull: instances + chunks", ImpostorRenderer.HiZMode.Cull, true);
            if (impEnableRendering != null && (bool)impEnableRendering.GetValue(impostors))
                Add("Trees hidden (reference)", () => { impostors.HiZ = ImpostorRenderer.HiZMode.Off; SetTrees(false); },
                    () => { SetTrees(true); impostors.HiZ = orig; });
            Mode("Off", ImpostorRenderer.HiZMode.Off);
            return steps;
        }

        Add("Baseline", null, null);

        if (ssao != null && ssao.isActive)
            Add("SSAO off", () => ssao.SetActive(false), () => ssao.SetActive(true));

        if (sun != null && sun.shadows == LightShadows.Soft)
            Add("Soft shadows -> hard", () => sun.shadows = LightShadows.Hard, () => sun.shadows = LightShadows.Soft);

        if (sun != null && sun.shadows != LightShadows.None)
        {
            var orig = sun.shadows;
            Add("Sun shadows off", () => sun.shadows = LightShadows.None, () => sun.shadows = orig);
        }

        if (camData != null)
        {
            var origColor = camData.requiresColorOption;
            Add("Opaque texture off", () => camData.requiresColorOption = CameraOverrideOption.Off,
                () => camData.requiresColorOption = origColor);

            var origPP = camData.renderPostProcessing;
            if (origPP)
                Add("Post-processing off", () => camData.renderPostProcessing = false,
                    () => camData.renderPostProcessing = true);
        }

        if (cam != null && cam.allowHDR)
            Add("HDR off", () => cam.allowHDR = false, () => cam.allowHDR = true);

        Add("Terrain: no albedo noise", () => SetKeyword("TERRAIN_PROBE_NO_NOISE", true), () => SetKeyword("TERRAIN_PROBE_NO_NOISE", false));
        Add("Terrain: 1 triplanar plane", () => SetKeyword("TERRAIN_PROBE_ONE_PLANE", true), () => SetKeyword("TERRAIN_PROBE_ONE_PLANE", false));
        Add("Terrain: no textures", () => SetKeyword("TERRAIN_PROBE_NO_TEX", true), () => SetKeyword("TERRAIN_PROBE_NO_TEX", false));
        Add("Terrain: unlit (no lighting)", () => SetKeyword("TERRAIN_PROBE_UNLIT", true), () => SetKeyword("TERRAIN_PROBE_UNLIT", false));
        Add("Terrain: casts no shadows", TerrainShadowsOff, TerrainShadowsRestore);
        Add("Terrain hidden", HideTerrain, ShowTerrain);

        if (impostors != null)
        {
            var origHiZ = impostors.HiZ;
            if (origHiZ != ImpostorRenderer.HiZMode.CountOnly)
                Add("Hi-Z: count only (overhead)", () => impostors.HiZ = ImpostorRenderer.HiZMode.CountOnly, () => impostors.HiZ = origHiZ);
            if (origHiZ != ImpostorRenderer.HiZMode.Cull)
                Add("Hi-Z: cull", () => impostors.HiZ = ImpostorRenderer.HiZMode.Cull, () => impostors.HiZ = origHiZ);
            if (origHiZ != ImpostorRenderer.HiZMode.Off)
                Add("Hi-Z: off", () => impostors.HiZ = ImpostorRenderer.HiZMode.Off, () => impostors.HiZ = origHiZ);
        }

        if (impostors != null && impEnableRendering != null && (bool)impEnableRendering.GetValue(impostors))
        {
            Add("Trees hidden", () => SetTrees(false), () => SetTrees(true));
            Add("Terrain + trees hidden", () => { HideTerrain(); SetTrees(false); }, () => { ShowTerrain(); SetTrees(true); });
        }

        Add("Baseline (repeat)", null, null);
        return steps;
    }

    // ===== Run =====

    private IEnumerator RunAll()
    {
        IsRunning = true;
        try
        {
            CaptureScene();
            foreach (var kw in TerrainProbeKeywords) Shader.DisableKeyword(kw);
            ImpostorRenderer.ProbeForceSolve = !fullSuite;

            var header = new StringBuilder();
            var terrain = FindTerrainRenderers();
            long visTris = 0; int visCount = 0;
            foreach (var r in terrain)
            {
                if (!r.isVisible || !r.enabled) continue;
                var mf = r.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null) continue;
                visCount++;
                var mesh = mf.sharedMesh;
                for (int s = 0; s < mesh.subMeshCount; s++) visTris += mesh.GetIndexCount(s) / 3;
            }
            Vector3 p = cam != null ? cam.transform.position : Vector3.zero;
            header.AppendLine($"[GpuCostProbe] {Screen.width}x{Screen.height}, cam altitude {p.magnitude:F0} m (|pos|), " +
                              $"terrain renderers {terrain.Count} (visible {visCount}, {visTris:N0} tris)");
            header.AppendLine($"  SSAO {(ssao != null ? ssao.isActive.ToString() : "n/a")}, sun shadows {(sun != null ? sun.shadows.ToString() : "n/a")}, " +
                              $"HDR {(cam != null && cam.allowHDR)}, trees {(impostors != null ? "found, Hi-Z " + impostors.HiZ : "n/a")}");
            Debug.Log(header.ToString() + "  running " + BuildSteps().Count + (fullSuite ? " steps (full sweep)" : " steps (Hi-Z run)") + ", stand still...");

            var steps = BuildSteps();
            var results = new List<Result>();
            foreach (var step in steps)
            {
                step.apply?.Invoke();
                pendingRevert = step.revert;

                var res = new Result { name = step.name };
                yield return Measure(r => res = r, step.name);
                results.Add(res);

                RevertPending();
            }

            LastReport = header + Format(results);
            Debug.Log(LastReport);
        }
        finally
        {
            RevertPending();
            foreach (var kw in TerrainProbeKeywords) Shader.DisableKeyword(kw);
            HiZOcclusion.ForceBuild = false;
            ImpostorRenderer.ProbeForceSolve = false;
            if (impostors != null) impostors.DrawStatsEnabled = false;
            IsRunning = false;
        }
    }

    private IEnumerator Measure(Action<Result> done, string name)
    {
        float t = 0f;
        while (t < warmupSeconds) { t += Time.unscaledDeltaTime; yield return null; }

        var gpu = new List<double>();
        var frame = new List<double>();
        if (impostors != null) { impostors.DrawStatsEnabled = true; impostors.ResetDrawStats(); }
        var timings = new FrameTiming[1];
        float t0 = Time.realtimeSinceStartup;
        while (Time.realtimeSinceStartup - t0 < measureSeconds)
        {
            yield return null;
            FrameTimingManager.CaptureFrameTimings();
            if (FrameTimingManager.GetLatestTimings(1, timings) > 0 && timings[0].gpuFrameTime > 0)
                gpu.Add(timings[0].gpuFrameTime);
            frame.Add(Time.unscaledDeltaTime * 1000.0);
        }

        var res = new Result
        {
            name = name,
            gpuMs = Median(gpu),
            frameMs = Median(frame),
            gpuSamples = gpu.Count,
            frames = frame.Count
        };
        if (impostors != null)
        {
            res.haveDraw = impostors.TryGetDrawStats(out res.drawInst, out res.drawVerts, out res.drawShadow);
            impostors.DrawStatsEnabled = false;
        }
        done(res);
    }

    private static double Median(List<double> v)
    {
        if (v.Count == 0) return 0;
        v.Sort();
        int m = v.Count / 2;
        return (v.Count & 1) == 1 ? v[m] : 0.5 * (v[m - 1] + v[m]);
    }

    private static string Format(List<Result> results)
    {
        var sb = new StringBuilder();
        bool haveGpu = results.Count > 0 && results[0].gpuSamples > 0;
        double baseGpu = results.Count > 0 ? results[0].gpuMs : 0;
        double baseFrame = results.Count > 0 ? results[0].frameMs : 0;
        sb.AppendLine(haveGpu ? "  step                              GPU ms   saved   frame ms  fps   drawn inst   drawn verts  shadow inst"
                              : "  (GPU timer unavailable; frame time only)\n  step                              frame ms   saved   fps   drawn inst   drawn verts  shadow inst");
        foreach (var r in results)
        {
            string draw = r.haveDraw ? $"  {r.drawInst,11:N0}  {r.drawVerts,12:N0}  {r.drawShadow,11:N0}" : "";
            if (haveGpu)
                sb.AppendLine($"  {r.name,-32} {r.gpuMs,7:F2} {baseGpu - r.gpuMs,7:F2}   {r.frameMs,7:F2} {1000.0 / Math.Max(r.frameMs, 0.001),5:F0}{draw}");
            else
                sb.AppendLine($"  {r.name,-32} {r.frameMs,7:F2} {baseFrame - r.frameMs,7:F2}  {1000.0 / Math.Max(r.frameMs, 0.001),5:F0}{draw}");
        }
        sb.AppendLine("  'saved' = baseline minus this step (positive = that feature/stage costs this much).");
        return sb.ToString();
    }
}
