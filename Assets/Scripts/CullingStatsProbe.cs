using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Measures what per-instance frustum culling would gain over today's per-chunk culling.
///
/// While running, the GPU expand kernels count per bucket: instances emitted (they passed chunk
/// culling, LOD and thinning) and, of those, instances whose own bounding sphere is outside the
/// camera frustum. Summed over every frame of the run, combined with each bucket's vertex count,
/// it estimates: vertices that would no longer be drawn vs the cost of testing every instance.
///
/// Note what it can't see: instances in chunks the per-chunk test already culls are never
/// generated, so "culled by chunk" isn't counted. It doesn't matter for the decision: the question
/// is only what per-instance culling removes ON TOP of it.
///
/// Use: start/stop with the toggle key while flying, or assign it to CapacitySurveyAutopilot,
/// which starts it with the tour and writes the report when the tour ends or is stopped. The
/// report goes to the console and to ProfilerCaptures/CullStats_*.txt.
/// The cost figures are an operation-count model (constants below), good for comparing orders of
/// magnitude. The real decision comes from A/B frame times with the culling on/off (iteration 5).
/// Frame times measured here include the counters' own overhead, so don't use them for that.
/// </summary>
public class CullingStatsProbe : MonoBehaviour
{
    [SerializeField] private Key toggleKey = Key.F9;

    [Header("Cost model (GPU operations, rough)")]
    [Tooltip("Testing one instance: up vector, sphere centre, 6 plane tests.")]
    [SerializeField] private float testOpsPerInstance = 40f;
    [Tooltip("Vertex shader work per vertex (instance fetch/unpack, transform, wind, lighting inputs).")]
    [SerializeField] private float opsPerVertex = 60f;
    [Tooltip("Per drawn instance besides vertices: atomic slot, 32-byte write, rest of the expand work after the test.")]
    [SerializeField] private float opsPerInstanceWrite = 60f;
    [SerializeField] private int topRows = 20;

    private bool _running;
    private string _label;
    private float _startTime;
    private int _frames;
    private double _cpuMsSum, _gpuMsSum, _dtMsSum;
    private int _timingCount;
    private readonly FrameTiming[] _timing = new FrameTiming[1];

    public bool Running => _running;

    private void Update()
    {
        var kb = Keyboard.current;
        if (kb != null && kb[toggleKey].wasPressedThisFrame)
        {
            if (_running) EndRun(true);
            else BeginRun("manual");
        }
        if (!_running) return;

        _frames++;
        _dtMsSum += Time.unscaledDeltaTime * 1000.0;
        FrameTimingManager.CaptureFrameTimings();
        if (FrameTimingManager.GetLatestTimings(1, _timing) > 0 && _timing[0].gpuFrameTime > 0)
        {
            _cpuMsSum += _timing[0].cpuMainThreadFrameTime;
            _gpuMsSum += _timing[0].gpuFrameTime;
            _timingCount++;
        }
    }

    /// <summary>Starts (or, with reset false, continues) a measurement run.</summary>
    public void BeginRun(string label, bool reset = true)
    {
        var ir = ImpostorRenderer.Instance;
        if (ir == null) { Debug.LogWarning("[CullStats] No ImpostorRenderer."); return; }
        if (reset || !_running)
        {
            ir.ResetCullStats();
            _frames = 0; _cpuMsSum = _gpuMsSum = _dtMsSum = 0; _timingCount = 0;
            _startTime = Time.unscaledTime;
        }
        _label = label;
        ir.CullStatsEnabled = true;
        _running = true;
        Debug.Log($"[CullStats] Measuring ({label}). Press {toggleKey} to stop and write the report.");
    }

    public void EndRun(bool completed)
    {
        if (!_running) return;
        _running = false;
        var ir = ImpostorRenderer.Instance;
        if (ir == null) return;
        string report = BuildReport(ir, completed);
        ir.CullStatsEnabled = false;
        Debug.Log(report);
        try
        {
            string dir = Application.isEditor ? Path.Combine(Application.dataPath, "..", "ProfilerCaptures")
                                              : Application.persistentDataPath;
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"CullStats_{System.DateTime.Now:yyyyMMdd_HHmmss}.txt");
            File.WriteAllText(path, report);
            Debug.Log($"[CullStats] Report written to {Path.GetFullPath(path)}");
        }
        catch (System.Exception ex) { Debug.LogWarning($"[CullStats] Couldn't write the report file: {ex.Message}"); }
    }

    private struct Row
    {
        public string label; public bool dist; public int lod; public int verts; public bool shadows;
        public double emitted, outside;     // per sampled frame
    }

    private string BuildReport(ImpostorRenderer ir, bool completed)
    {
        ir.GetCullStats(out ulong[] emitted, out ulong[] outside, out int samples);
        var sb = new StringBuilder();
        float secs = Time.unscaledTime - _startTime;
        sb.AppendLine($"[CullStats] Per-instance frustum culling estimate — run '{_label}'{(completed ? "" : " (stopped early)")}");
        sb.AppendLine($"  {secs / 60f:F1} min, {_frames} frames, {samples} GPU samples. Avg frame {(_frames > 0 ? _dtMsSum / _frames : 0):F2} ms" +
                      (_timingCount > 0 ? $" (CPU main {_cpuMsSum / _timingCount:F2} ms, GPU {_gpuMsSum / _timingCount:F2} ms)" : " (enable Frame Timing Stats in Player settings for CPU/GPU split)") +
                      " — includes the counters' own overhead.");
        if (samples == 0) { sb.AppendLine("  No GPU samples: nothing measured."); return sb.ToString(); }

        var rows = new List<Row>();
        int n = Mathf.Min(ir.BucketCount, emitted.Length);
        for (int b = 0; b < n; b++)
        {
            if (emitted[b] == 0) continue;
            if (!ir.TryGetBucketInfo(b, out _, out int lod, out int verts, out bool dist, out bool sh, out string label)) continue;
            rows.Add(new Row
            {
                label = label, dist = dist, lod = lod, verts = verts, shadows = sh,
                emitted = emitted[b] / (double)samples, outside = outside[b] / (double)samples
            });
        }

        void Group(string title, System.Func<Row, bool> sel)
        {
            double em = 0, ou = 0, vEm = 0, vOu = 0;
            foreach (var r in rows) if (sel(r)) { em += r.emitted; ou += r.outside; vEm += r.emitted * r.verts; vOu += r.outside * r.verts; }
            if (em <= 0) { sb.AppendLine($"  {title,-34} (none)"); return; }
            double cost = em * testOpsPerInstance;
            double gain = vOu * opsPerVertex + ou * opsPerInstanceWrite;
            sb.AppendLine($"  {title,-34} {em,12:N0} inst/frame, {ou / em * 100.0,5:F1}% outside frustum | " +
                          $"verts {vEm,14:N0} → saves {vOu,13:N0} ({(vEm > 0 ? vOu / vEm * 100.0 : 0):F1}%) | " +
                          $"gain/cost {(cost > 0 ? gain / cost : 0),7:F1}x  (net {(gain - cost) / 1e6,8:F2} Mops/frame)");
        }

        sb.AppendLine();
        sb.AppendLine($"  Cost model: test {testOpsPerInstance} ops/instance; saving {opsPerVertex} ops/vertex + {opsPerInstanceWrite} ops/instance. gain/cost > 1 = worth it.");
        Group("ALL", r => true);
        Group("Chunk-mode prototypes", r => !r.dist);
        Group("  chunk-mode, mesh LOD0", r => !r.dist && r.lod == 0);
        Group("  chunk-mode, mesh LOD1+", r => !r.dist && r.lod > 0);
        Group("Distance-mode prototypes", r => r.dist);
        Group("  distance-mode, mesh LOD0", r => r.dist && r.lod == 0);
        Group("  distance-mode, mesh LOD1+", r => r.dist && r.lod > 0);
        Group("Shadow-casting buckets", r => r.shadows);

        sb.AppendLine();
        sb.AppendLine($"  Top {topRows} buckets by vertices saved per frame:");
        rows.Sort((a, b) => (b.outside * b.verts).CompareTo(a.outside * a.verts));
        sb.AppendLine($"    {"bucket",-38} {"mode",-8} {"verts",6} {"inst/frame",12} {"outside",8} {"verts saved",13} {"gain/cost",9}");
        for (int i = 0; i < Mathf.Min(topRows, rows.Count); i++)
        {
            var r = rows[i];
            double cost = r.emitted * testOpsPerInstance;
            double gain = r.outside * r.verts * opsPerVertex + r.outside * opsPerInstanceWrite;
            sb.AppendLine($"    {r.label,-38} {(r.dist ? "distance" : "chunk"),-8} {r.verts,6} {r.emitted,12:N0} " +
                          $"{(r.emitted > 0 ? r.outside / r.emitted * 100.0 : 0),7:F1}% {r.outside * r.verts,13:N0} {(cost > 0 ? gain / cost : 0),8:F1}x" +
                          (r.shadows ? "  [shadows]" : ""));
        }
        sb.AppendLine();
        sb.AppendLine("  Shadow-casting buckets also run their vertices once per shadow cascade; culling them per");
        sb.AppendLine("  instance against the CAMERA frustum would remove shadows cast into view from just outside it.");
        return sb.ToString();
    }

    private void OnDisable()
    {
        if (_running && ImpostorRenderer.Instance != null) ImpostorRenderer.Instance.CullStatsEnabled = false;
        _running = false;
    }
}
