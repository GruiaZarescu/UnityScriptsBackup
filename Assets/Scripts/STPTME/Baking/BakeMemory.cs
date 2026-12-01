#if UNITY_EDITOR
using System;
using UnityEngine;
using UnityEngine.Profiling;

/// <summary>
/// Editor-only memory helpers for the terrain bake.
///
/// Why the bake's memory never seemed to "come back": the Unity Editor's managed (Mono/Boehm)
/// heap grows to its PEAK and is not returned to Windows afterwards — GC.Collect() only makes
/// the space reusable inside Unity. So the only lever that actually helps is keeping the peak
/// low: collect garbage BETWEEN terrains, before the next multi-hundred-MB GetHeights /
/// GetAlphamaps array is allocated, instead of only once per face (by which point 36 terrains'
/// worth of garbage has already forced the heap to grow).
/// </summary>
public static class BakeMemory
{
    /// <summary>Collect when managed usage grew by at least this much since the last collect.</summary>
    public static long CollectThresholdBytes = 768L * 1024 * 1024;

    private static long _usedAtLastCollect;

    /// <summary>Cheap check (one profiler read); runs a full blocking collect only once enough
    /// garbage has piled up, so per-terrain calls cost almost nothing on small terrains.</summary>
    public static void CollectIfGrown()
    {
        long used = Profiler.GetMonoUsedSizeLong();
        if (used - _usedAtLastCollect < CollectThresholdBytes) return;
        Collect();
    }

    public static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        _usedAtLastCollect = Profiler.GetMonoUsedSizeLong();
    }

    /// <summary>One line per bake stage. "heap" is the managed high-water mark (never shrinks);
    /// "process" is what Task Manager shows. If one stage makes these jump, that's the culprit.</summary>
    public static void Log(string stage)
    {
        const double MB = 1024.0 * 1024.0;
        long process = 0;
        try
        {
            using (var p = System.Diagnostics.Process.GetCurrentProcess())
            {
                p.Refresh();
                process = p.WorkingSet64;
            }
        }
        catch { /* not available on every platform — just omit */ }

        Debug.Log($"[BakeMemory] {stage}: managed used {Profiler.GetMonoUsedSizeLong() / MB:F0} MB / heap {Profiler.GetMonoHeapSizeLong() / MB:F0} MB, " +
                  $"native alloc {Profiler.GetTotalAllocatedMemoryLong() / MB:F0} MB / reserved {Profiler.GetTotalReservedMemoryLong() / MB:F0} MB, " +
                  $"process {process / MB:F0} MB");
    }
}
#endif
