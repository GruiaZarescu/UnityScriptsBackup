using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>
/// DEV UTILITY — chunk-ring LOD vs per-instance distance LOD, measured A/B in one play session.
/// Expand* variants: chunk path with per-instance distance LOD (distanceLODInExpand). Dist*: two-phase distance path.
///
/// Every GPU-instanced, non-ground-cover prototype that uses a chunkRingsPerLOD table (trees, dead wood,
/// bushes, rocks...) is switched live between its normal chunk-ring LOD and distance LOD, with band
/// distances generated from its own ring table. No re-play: the registry entries are edited in memory and
/// ImpostorRenderer.RebuildPrototypeLODTables() re-uploads the LOD tables; blotches, buckets and meshes are
/// untouched, so warm-up and editor overhead are identical for every variant.
///
/// Ring → distance (c = chunk edge, t = first ring of a mesh LOD):
///   WorstCase  (t-1)·c         same detail guarantee as the rings when standing at a chunk edge (cheapest)
///   Inscribed  (t-0.5)·c       circle inscribed in the ring square, player at the chunk centre
///   EqualArea  (t-0.5)·c·2/√π  circle with the ring square's area: same instance count on average, so the
///                              difference to ChunkRing is the distance path's own overhead
/// The last band ends at the impostor cull distance (+1 chunk). Band settings stay Auto, so auto thinning
/// is the same function of distance on both paths.
///
/// Viewpoints: fly somewhere, Shift+F10 stores the player position + camera direction (JSON in
/// Assets/Scripts/Claude outputs/LODModeViewpoints.json). F10 runs: for each viewpoint the player is
/// teleported there and held (fly mode, external look, same as the survey autopilot), chunks settle, then
/// ChunkRing, EqualArea, Inscribed, WorstCase, ChunkRing (repeat, shows drift) are each warmed up and
/// measured (median GPU ms via FrameTimingManager, drawn instances / vertices, bucket overflow, distance
/// batch peak). The solve is forced every frame (ImpostorRenderer.ProbeForceSolve) so the compute cost of
/// both paths is included, as when moving. Results go to the console and to LODModeABTest_results.txt.
///
/// Safety: the original registry values are written to Library/LODModeABTest_snapshot.json before any
/// change and restored at the end, on disable, and (editor) when play mode exits — so the asset can never
/// be left switched.
/// </summary>
public class LODModeABTest : MonoBehaviour
{
    public enum Variant { ChunkRing, DistEqualArea, DistInscribed, DistWorstCase, ExpandEqualArea, ExpandInscribed, ExpandWorstCase }

    [Header("Timing (per variant)")]
    public float warmupSeconds = 4f;
    public float measureSeconds = 5f;
    [Tooltip("Per viewpoint, before the first variant: wait until bucket demand stops changing (chunks streamed in).")]
    public float settleMinSeconds = 4f;
    public float settleMaxSeconds = 45f;

    [Header("Distance path")]
    [Tooltip("Distance batch list size during the test (16 B each). 1M = 16 MB = 67M candidate instances.")]
    public int distanceBatchCap = 1 << 20;
    [Tooltip("Dithered transition zone on every generated band edge, as a fraction of that edge's distance " +
             "(0.15 at 200 m = a 30 m gradient). 0 = hard switch.")]
    [Range(0f, 0.4f)] public float transitionFraction = 0.15f;

    [Header("Order (interleaved; the trailing ChunkRing exposes drift)")]
    public Variant[] order = { Variant.ChunkRing, Variant.ExpandEqualArea, Variant.ExpandInscribed, Variant.ExpandWorstCase, Variant.DistWorstCase, Variant.ChunkRing };

    [Serializable] public class Viewpoint { public string name; public Vector3 position; public Vector3 planarLook; public float pitch; }
    [Serializable] private class ViewpointFile { public List<Viewpoint> viewpoints = new List<Viewpoint>(); }
    [Serializable] private class SnapEntry { public int index; public bool useDistanceLOD; public bool distanceLODInExpand; public float[] distances; public MapObjectPrototypeRegistry.LODBandSettings[] bands; }
    [Serializable] private class SnapFile { public string registryPath; public List<SnapEntry> entries = new List<SnapEntry>(); }

    private struct Row
    {
        public Variant v; public double gpu, frame; public int gpuN;
        public bool haveDraw; public double inst, verts, shadow;
        public int overflowed; public string worst; public uint batches;
    }

    public static string ViewpointsPath => Path.Combine(Application.dataPath, "Scripts/Claude outputs/LODModeViewpoints.json");
    public static string ResultsPath => Path.Combine(Application.dataPath, "Scripts/Claude outputs/LODModeABTest_results.txt");
    public static string SnapshotPath => Path.Combine(Application.dataPath, "../Library/LODModeABTest_snapshot.json");
    private const int DefaultBatchCap = 65535;

    private static LODModeABTest instance;
    public static bool IsRunning { get; private set; }

    private PlayerController player;
    private PlayerCamera playerCam;
    private Viewpoint holding;
    private SnapFile snap;                      // non-null while the registry is switched
    private List<int> candidates = new List<int>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (instance != null) return;
        var go = new GameObject("LODModeABTest");
        go.hideFlags = HideFlags.DontSave;
        DontDestroyOnLoad(go);
        instance = go.AddComponent<LODModeABTest>();
    }

    private void Update()
    {
        if (!Key(out bool shift)) return;
        if (shift) CaptureViewpoint();
        else if (!IsRunning) StartCoroutine(Run());
    }

    private static bool Key(out bool shift)
    {
        shift = false;
#if ENABLE_INPUT_SYSTEM
        var kb = UnityEngine.InputSystem.Keyboard.current;
        if (kb != null && kb.f10Key.wasPressedThisFrame) { shift = kb.shiftKey.isPressed; return true; }
#endif
#if ENABLE_LEGACY_INPUT_MANAGER
        if (Input.GetKeyDown(KeyCode.F10)) { shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift); return true; }
#endif
        return false;
    }

    private void OnDisable() { RestoreRegistry(); ReleaseControl(); IsRunning = false; }
    private void OnApplicationQuit() { RestoreRegistry(); }

    // ===== Viewpoints =====

    private Vector3 SphereCenter()
    {
        var s = TerrainManagementSettings.Instance;
        return s != null ? s.sphereCenter : (player != null ? player.sphereCenter : Vector3.zero);
    }

    private bool FindPlayer()
    {
        if (!player) player = FindFirstObjectByType<PlayerController>();
        if (!playerCam) playerCam = FindFirstObjectByType<PlayerCamera>();
        return player && playerCam;
    }

    public void CaptureViewpoint()
    {
        var cam = Camera.main;
        if (!FindPlayer() || cam == null) { Debug.LogWarning("[LODModeABTest] Player / camera not found."); return; }
        Vector3 up = (player.transform.position - SphereCenter()).normalized;
        Vector3 fwd = cam.transform.forward;
        Vector3 planar = Vector3.ProjectOnPlane(fwd, up);
        if (planar.sqrMagnitude < 1e-6f) planar = Vector3.ProjectOnPlane(cam.transform.up, up);
        var file = LoadViewpoints();
        var vp = new Viewpoint
        {
            name = $"VP{file.viewpoints.Count + 1}",
            position = player.transform.position,
            planarLook = planar.normalized,
            pitch = Mathf.Asin(Mathf.Clamp(-Vector3.Dot(fwd, up), -1f, 1f)) * Mathf.Rad2Deg,
        };
        file.viewpoints.Add(vp);
        File.WriteAllText(ViewpointsPath, JsonUtility.ToJson(file, true));
        Debug.Log($"[LODModeABTest] Stored {vp.name} (#{file.viewpoints.Count}) at {vp.position}, pitch {vp.pitch:F1}°. " +
                  "F10 runs the test over all stored viewpoints.");
    }

    private static ViewpointFile LoadViewpoints()
    {
        try { if (File.Exists(ViewpointsPath)) return JsonUtility.FromJson<ViewpointFile>(File.ReadAllText(ViewpointsPath)) ?? new ViewpointFile(); }
        catch (Exception ex) { Debug.LogWarning($"[LODModeABTest] Could not read viewpoints: {ex.Message}"); }
        return new ViewpointFile();
    }

    [ContextMenu("Clear stored viewpoints")]
    private void ClearViewpoints()
    {
        if (File.Exists(ViewpointsPath)) File.Delete(ViewpointsPath);
        Debug.Log("[LODModeABTest] Viewpoints cleared.");
    }

    private bool _prevFlying;
    private bool _haveControl;

    private void TakeControl()
    {
        _prevFlying = player.IsFlying;
        player.SetFlyMode(true);
        player.AutopilotActive = true;
        playerCam.SetExternalLookActive(true);
        _haveControl = true;
    }

    private void ReleaseControl()
    {
        holding = null;
        if (!_haveControl) return;
        _haveControl = false;
        if (playerCam) playerCam.SetExternalLookActive(false);
        if (player) { player.AutopilotActive = false; player.SetFlyMode(_prevFlying); }
    }

    /// <summary>Re-applied every frame while measuring, so nothing drifts.</summary>
    private void Hold()
    {
        if (holding == null || !player || !playerCam) return;
        player.TeleportTo(holding.position);
        playerCam.SetExternalLook(holding.planarLook, holding.pitch);
    }

    private IEnumerator Wait(float seconds)
    {
        float t = 0f;
        while (t < seconds) { Hold(); yield return null; t += Time.unscaledDeltaTime; }
    }

    /// <summary>Streaming must be finished before measuring: waits until BOTH the bucket demand and the
    /// drawn instance count stay within 1% for 3 s (first viewpoint of a run: at least 10 s).</summary>
    private IEnumerator Settle(ImpostorRenderer ir, bool first)
    {
        float minT = first ? Mathf.Max(settleMinSeconds, 10f) : settleMinSeconds;
        float t = 0f, stableFor = 0f, sinceDraw = 0f;
        ulong lastDemand = ir.LastTotalDemand; int lastCount = ir.DemandReadbackCount;
        double lastInst = -1;
        bool demandOk = false;
        ir.DrawStatsEnabled = true; ir.ResetDrawStats();
        while (t < settleMaxSeconds)
        {
            Hold(); yield return null;
            float dt = Time.unscaledDeltaTime; t += dt; sinceDraw += dt;
            if (ir.DemandReadbackCount != lastCount)
            {
                lastCount = ir.DemandReadbackCount;
                ulong now = ir.LastTotalDemand;
                ulong diff = now > lastDemand ? now - lastDemand : lastDemand - now;
                demandOk = diff <= (ulong)Mathf.Max(1f, lastDemand * 0.01f);
                lastDemand = now;
            }
            if (sinceDraw >= 0.5f)
            {
                sinceDraw = 0f;
                double inst = 0;
                bool have = ir.TryGetDrawStats(out inst, out _, out _);
                ir.ResetDrawStats();
                bool drawOk = have && lastInst >= 0 && Math.Abs(inst - lastInst) <= Math.Max(1.0, lastInst * 0.01);
                if (have) lastInst = inst;
                stableFor = (drawOk && demandOk) ? stableFor + 0.5f : 0f;
            }
            if (t >= minT && stableFor >= 3f) break;
        }
        ir.DrawStatsEnabled = false;
        if (t >= settleMaxSeconds) Debug.LogWarning($"[LODModeABTest] {holding?.name}: did not settle within {settleMaxSeconds:F0} s, measuring anyway (results may drift).");
    }

    // ===== Variants =====

    private void CollectCandidates(MapObjectPrototypeRegistry reg)
    {
        candidates.Clear();
        for (int i = 0; i < reg.entries.Length; i++)
        {
            var e = reg.entries[i];
            if (e == null || !e.shouldInstance || e.instanceAlways || e.useDistanceLOD) continue;
            if (e.chunkRingsPerLOD == null || e.chunkRingsPerLOD.Length < 2) continue;
            if (e.lodMeshes == null || e.lodMeshes.Length == 0) continue;
            candidates.Add(i);
        }
    }

    private static float[] Distances(MapObjectPrototypeRegistry.MapObjectPrototypeEntry e, Variant v, float c, float far)
    {
        int n = Mathf.Min(e.chunkRingsPerLOD.Length, e.lodMeshes.Length);
        var d = new float[n];
        float prev = 0f;
        for (int i = 1; i < n; i++)
        {
            float t = Mathf.Max(1, e.chunkRingsPerLOD[i]);
            float x = (v == Variant.DistWorstCase || v == Variant.ExpandWorstCase) ? (t - 1f) * c
                    : (v == Variant.DistInscribed || v == Variant.ExpandInscribed) ? (t - 0.5f) * c
                    : (t - 0.5f) * c * 2f / Mathf.Sqrt(Mathf.PI);
            x = Mathf.Max(x, prev + 1f);            // strictly increasing
            d[i - 1] = x; prev = x;
        }
        d[n - 1] = Mathf.Max(far, prev + 1f);       // last band runs to the cull distance
        return d;
    }

    /// <summary>Auto bands with a dither zone on each edge (the last edge, the cull distance, stays hard).</summary>
    private static MapObjectPrototypeRegistry.LODBandSettings[] Bands(float[] d, float frac)
    {
        var b = new MapObjectPrototypeRegistry.LODBandSettings[d.Length];
        for (int i = 0; i < d.Length; i++)
            b[i] = new MapObjectPrototypeRegistry.LODBandSettings { transitionWidth = i < d.Length - 1 ? d[i] * frac : 0f };
        return b;
    }

    private void Apply(Variant v, MapObjectPrototypeRegistry reg, ImpostorRenderer ir)
    {
        float c = ir.ChunkLinearSize, far = ir.ImpostorCullDistance + c;
        foreach (var se in snap.entries)
        {
            var e = reg.entries[se.index];
            // ChunkRing = real chunk rings even after PerInstanceLODConverter (flag forced off; tables restored).
            if (v == Variant.ChunkRing) { e.useDistanceLOD = se.useDistanceLOD; e.distanceLODInExpand = false; e.lodDistancesVariable = se.distances; e.lodBandSettings = se.bands; }
            else
            {
                bool expand = v >= Variant.ExpandEqualArea;
                e.useDistanceLOD = !expand;
                e.distanceLODInExpand = expand;
                e.lodDistancesVariable = Distances(e, v, c, far);
                e.lodBandSettings = Bands(e.lodDistancesVariable, transitionFraction);
            }
        }
        ir.RebuildPrototypeLODTables();
    }

    private void TakeSnapshot(MapObjectPrototypeRegistry reg)
    {
        snap = new SnapFile();
#if UNITY_EDITOR
        snap.registryPath = AssetDatabase.GetAssetPath(reg);
#endif
        foreach (int i in candidates)
        {
            var e = reg.entries[i];
            snap.entries.Add(new SnapEntry { index = i, useDistanceLOD = e.useDistanceLOD, distanceLODInExpand = e.distanceLODInExpand,
                distances = e.lodDistancesVariable != null ? (float[])e.lodDistancesVariable.Clone() : null,
                bands = e.lodBandSettings });
        }
        File.WriteAllText(SnapshotPath, JsonUtility.ToJson(snap));
    }

    private void RestoreRegistry()
    {
        if (snap == null) return;
        var ir = ImpostorRenderer.Instance;
        var reg = ir != null ? ir.PrototypeRegistry : null;
        if (reg != null)
        {
            ApplySnapshot(reg, snap);
            if (ir != null && ir.IsInitialized) ir.RebuildPrototypeLODTables(DefaultBatchCap);
        }
        snap = null;
        if (File.Exists(SnapshotPath)) File.Delete(SnapshotPath);
    }

    private static void ApplySnapshot(MapObjectPrototypeRegistry reg, SnapFile s)
    {
        foreach (var se in s.entries)
        {
            if (se.index < 0 || se.index >= reg.entries.Length || reg.entries[se.index] == null) continue;
            reg.entries[se.index].useDistanceLOD = se.useDistanceLOD;
            reg.entries[se.index].distanceLODInExpand = se.distanceLODInExpand;
            reg.entries[se.index].lodDistancesVariable = se.distances;
            reg.entries[se.index].lodBandSettings = se.bands ?? new MapObjectPrototypeRegistry.LODBandSettings[0];
        }
    }

    // ===== Run =====

    private IEnumerator Run()
    {
        var ir = ImpostorRenderer.Instance;
        var reg = ir != null ? ir.PrototypeRegistry : null;
        if (ir == null || reg == null || !ir.IsInitialized) { Debug.LogWarning("[LODModeABTest] ImpostorRenderer not ready."); yield break; }
        if (!FindPlayer()) { Debug.LogWarning("[LODModeABTest] Player / camera not found."); yield break; }
        if (File.Exists(SnapshotPath)) { Debug.LogError("[LODModeABTest] A snapshot from an unfinished run exists (Library/LODModeABTest_snapshot.json). Exit play mode once so it is restored, then retry."); yield break; }

        var vps = LoadViewpoints().viewpoints;
        if (vps.Count == 0) { CaptureViewpoint(); vps = LoadViewpoints().viewpoints; Debug.Log("[LODModeABTest] No viewpoints stored: using the current pose."); }

        CollectCandidates(reg);
        if (candidates.Count == 0) { Debug.LogWarning("[LODModeABTest] No chunk-ring prototypes to switch."); yield break; }

        IsRunning = true;
        bool prevLog = ir.LogBucketOverflow, prevQuiet = ir.QuietOverflowLogging; float prevInterval = ir.OverflowCheckInterval;
        bool prevForce = ImpostorRenderer.ProbeForceSolve;
        var all = new List<(Viewpoint vp, List<Row> rows)>();
        var header = new StringBuilder();
        try
        {
            TakeSnapshot(reg);
            TakeControl();
            ir.LogBucketOverflow = true; ir.QuietOverflowLogging = true; ir.OverflowCheckInterval = 0.25f;
            ImpostorRenderer.ProbeForceSolve = true;
            ir.RebuildPrototypeLODTables(distanceBatchCap);   // same (bigger) batch list for every variant

            var names = new StringBuilder();
            foreach (int i in candidates) names.Append(reg.entries[i].name).Append(", ");
            header.AppendLine($"[LODModeABTest] {DateTime.Now:yyyy-MM-dd HH:mm}  {Screen.width}x{Screen.height}, chunk {ir.ChunkLinearSize:F1} m, " +
                              $"cull {ir.ImpostorCullDistance:F0} m, {candidates.Count} prototypes switched, {vps.Count} viewpoint(s), " +
                              $"warm-up {warmupSeconds:F0} s + measure {measureSeconds:F0} s per variant, solve forced every frame.");
            var ex = reg.entries[candidates[0]];
            float c0 = ir.ChunkLinearSize, f0 = ir.ImpostorCullDistance + c0;
            header.AppendLine($"  example {ex.name}: rings [{string.Join(",", ex.chunkRingsPerLOD)}] -> " +
                              $"EqualArea [{Fmt(Distances(ex, Variant.DistEqualArea, c0, f0))}]  Inscribed [{Fmt(Distances(ex, Variant.DistInscribed, c0, f0))}]  " +
                              $"WorstCase [{Fmt(Distances(ex, Variant.DistWorstCase, c0, f0))}] m");
            header.AppendLine($"  switched: {names.ToString().TrimEnd(',', ' ')}");
            Debug.Log(header.ToString() + "  running, hands off...");

            for (int k = 0; k < vps.Count; k++)
            {
                holding = vps[k];
                Apply(Variant.ChunkRing, reg, ir);
                yield return Settle(ir, k == 0);
                var rows = new List<Row>();
                foreach (var v in order)
                {
                    Apply(v, reg, ir);
                    yield return Wait(warmupSeconds);
                    Row row = default; row.v = v;
                    yield return Measure(ir, r => row = r, v);
                    rows.Add(row);
                }
                all.Add((vps[k], rows));
                Debug.Log($"[LODModeABTest] {vps[k].name} done ({k + 1}/{vps.Count}).\n" + FormatRows(rows));
            }
        }
        finally
        {
            RestoreRegistry();
            ReleaseControl();
            ImpostorRenderer.ProbeForceSolve = prevForce;
            ir.LogBucketOverflow = prevLog; ir.QuietOverflowLogging = prevQuiet; ir.OverflowCheckInterval = prevInterval;
            ir.DrawStatsEnabled = false;
            IsRunning = false;
        }

        string report = header + Report(all);
        Debug.Log(report);
        try { File.AppendAllText(ResultsPath, report + "\n"); } catch (Exception e) { Debug.LogWarning($"[LODModeABTest] Could not write results: {e.Message}"); }
    }

    private IEnumerator Measure(ImpostorRenderer ir, Action<Row> done, Variant v)
    {
        ir.ResetBucketPeakDemand(); ir.ResetDistanceBatchPeak();
        ir.DrawStatsEnabled = true; ir.ResetDrawStats();
        var gpu = new List<double>(); var frame = new List<double>();
        var timings = new FrameTiming[1];
        float t0 = Time.realtimeSinceStartup;
        while (Time.realtimeSinceStartup - t0 < measureSeconds)
        {
            Hold(); yield return null;
            FrameTimingManager.CaptureFrameTimings();
            if (FrameTimingManager.GetLatestTimings(1, timings) > 0 && timings[0].gpuFrameTime > 0) gpu.Add(timings[0].gpuFrameTime);
            frame.Add(Time.unscaledDeltaTime * 1000.0);
        }
        yield return Wait(0.6f);   // let the last demand / batch readbacks land
        var r = new Row { v = v, gpu = gpu.Count >= frame.Count * 0.5f ? Median(gpu) : double.NaN, frame = Median(frame), gpuN = gpu.Count };
        r.haveDraw = ir.TryGetDrawStats(out r.inst, out r.verts, out r.shadow);
        ir.DrawStatsEnabled = false;
        r.overflowed = ir.CountOverflowedBuckets(out r.worst);
        r.batches = ir.PeakWantedDistanceBatches;
        done(r);
    }

    // ===== Report =====

    private static string Fmt(float[] d) { var sb = new StringBuilder(); foreach (var x in d) sb.Append(x.ToString("F0")).Append(','); return sb.ToString().TrimEnd(','); }

    private static double Median(List<double> v)
    {
        if (v.Count == 0) return 0;
        v.Sort(); int m = v.Count / 2;
        return (v.Count & 1) == 1 ? v[m] : 0.5 * (v[m - 1] + v[m]);
    }

    private static string Label(Variant v) => v switch
    {
        Variant.ChunkRing => "ChunkRing",
        Variant.DistEqualArea => "Dist EqualArea",
        Variant.DistInscribed => "Dist Inscribed",
        Variant.DistWorstCase => "Dist WorstCase",
        Variant.ExpandEqualArea => "Expand EqualArea",
        Variant.ExpandInscribed => "Expand Inscribed",
        _ => "Expand WorstCase",
    };

    private static string Ms(double x) => double.IsNaN(x) ? "    n/a" : x.ToString("F2").PadLeft(7);
    private static string Dms(double x) => double.IsNaN(x) ? "     n/a" : x.ToString("+0.00;-0.00;0.00").PadLeft(8);

    private static string FormatRows(List<Row> rows)
    {
        var sb = new StringBuilder();
        double baseGpu = 0, baseFrame = 0, baseVerts = 0; int nb = 0, ng = 0;
        foreach (var r in rows) if (r.v == Variant.ChunkRing)
        {
            baseFrame += r.frame; baseVerts += r.verts; nb++;
            if (!double.IsNaN(r.gpu)) { baseGpu += r.gpu; ng++; }
        }
        if (nb > 0) { baseFrame /= nb; baseVerts /= nb; }
        baseGpu = ng > 0 ? baseGpu / ng : double.NaN;
        sb.AppendLine("  variant            frame ms   vs chunk    GPU ms   vs chunk   drawn inst    drawn verts   verts vs chunk   batches   overflow");
        foreach (var r in rows)
        {
            string dv = baseVerts > 0 ? ((r.verts / baseVerts - 1.0) * 100.0).ToString("+0.0;-0.0;0.0").PadLeft(7) + "%" : "      -";
            string of = r.overflowed > 0 ? $"{r.overflowed} bucket(s), worst {r.worst}" : "none";
            sb.AppendLine($"  {Label(r.v),-17} {r.frame,8:F2}  {Dms(r.frame - baseFrame)}   {Ms(r.gpu)}  {Dms(r.gpu - baseGpu)}  {r.inst,11:N0}  {r.verts,13:N0}   {dv,14}   {r.batches,7}   {of}");
        }
        return sb.ToString();
    }

    private string Report(List<(Viewpoint vp, List<Row> rows)> all)
    {
        var sb = new StringBuilder();
        foreach (var (vp, rows) in all) { sb.AppendLine($" {vp.name}  ({vp.position.x:F0}, {vp.position.y:F0}, {vp.position.z:F0}), pitch {vp.pitch:F0}°"); sb.Append(FormatRows(rows)); }

        // Summary: mean per variant of (variant - that viewpoint's ChunkRing mean), frame time first.
        sb.AppendLine(" SUMMARY (mean over viewpoints, each relative to its own ChunkRing average; frame time is the main measure)");
        foreach (Variant v in Enum.GetValues(typeof(Variant)))
        {
            if (v == Variant.ChunkRing) continue;
            double df = 0, dg = 0, dv = 0; int n = 0, ngv = 0, of = 0;
            foreach (var (_, rows) in all)
            {
                double bf = 0, bg = 0, bv = 0; int nb = 0, nbg = 0;
                foreach (var r in rows) if (r.v == Variant.ChunkRing) { bf += r.frame; bv += r.verts; nb++; if (!double.IsNaN(r.gpu)) { bg += r.gpu; nbg++; } }
                if (nb == 0) continue; bf /= nb; bv /= nb; bg = nbg > 0 ? bg / nbg : double.NaN;
                foreach (var r in rows) if (r.v == v)
                {
                    df += r.frame - bf; if (bv > 0) dv += r.verts / bv - 1.0; n++;
                    if (!double.IsNaN(r.gpu) && !double.IsNaN(bg)) { dg += r.gpu - bg; ngv++; }
                    if (r.overflowed > 0) of++;
                }
            }
            if (n == 0) continue;
            sb.AppendLine($"  {Label(v),-17} frame {Dms(df / n)} ms, GPU {(ngv > 0 ? Dms(dg / ngv) : "     n/a")} ms, drawn verts {(dv / n * 100.0).ToString("+0.0;-0.0;0.0").PadLeft(6)}%" +
                          (of > 0 ? $"   ({of} viewpoint(s) had bucket overflow: dropped instances, read as optimistic)" : ""));
        }
        double drift = 0; int nd = 0;
        foreach (var (_, rows) in all)
        {
            int first = -1, last = -1;
            for (int i = 0; i < rows.Count; i++) if (rows[i].v == Variant.ChunkRing) { if (first < 0) first = i; last = i; }
            if (first >= 0 && last > first) { drift += Math.Abs(rows[last].frame - rows[first].frame); nd++; }
        }
        if (nd > 0) sb.AppendLine($"  ChunkRing first vs repeat: {drift / nd:F2} ms mean frame-time drift (differences smaller than this are noise).");
        sb.AppendLine("  Expand* = chunk path + per-instance distance LOD (distanceLODInExpand); Dist* = old two-phase distance path.");
        return sb.ToString();
    }

#if UNITY_EDITOR
    /// <summary>Restores the registry if play mode ended mid-run (snapshot still on disk).</summary>
    [InitializeOnLoad]
    private static class EditorRestore
    {
        static EditorRestore()
        {
            EditorApplication.playModeStateChanged += s => { if (s == PlayModeStateChange.EnteredEditMode) TryRestore(); };
            EditorApplication.delayCall += () => { if (!EditorApplication.isPlayingOrWillChangePlaymode) TryRestore(); };
        }

        private static void TryRestore()
        {
            if (!File.Exists(SnapshotPath)) return;
            try
            {
                var s = JsonUtility.FromJson<SnapFile>(File.ReadAllText(SnapshotPath));
                var reg = s != null && !string.IsNullOrEmpty(s.registryPath)
                    ? AssetDatabase.LoadAssetAtPath<MapObjectPrototypeRegistry>(s.registryPath) : null;
                if (reg == null) { Debug.LogError($"[LODModeABTest] Snapshot found but registry '{s?.registryPath}' not loaded; restore by hand from {SnapshotPath}."); return; }
                ApplySnapshot(reg, s);
                EditorUtility.SetDirty(reg);
                AssetDatabase.SaveAssetIfDirty(reg);
                File.Delete(SnapshotPath);
                Debug.Log($"[LODModeABTest] Restored {s.entries.Count} prototype LOD settings from an interrupted run.");
            }
            catch (Exception ex) { Debug.LogError($"[LODModeABTest] Restore failed: {ex.Message}. Snapshot kept at {SnapshotPath}."); }
        }
    }
#endif
}
