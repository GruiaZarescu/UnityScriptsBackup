#if UNITY_EDITOR
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Moves every chunk-ring prototype (GPU-instanced, not ground cover, has a chunkRingsPerLOD table) to the
/// chunk path with PER-INSTANCE distance LOD (distanceLODInExpand, renderer LOD mode 2), measured equal or
/// faster than chunk rings with 24-33 % fewer vertices (LODModeABTest, Dec 15).
///
/// Bands come from each prototype's own ring table, "Inscribed" placement: the first ring t of a mesh LOD
/// becomes the distance (t - 0.5) * chunk size, i.e. the circle inscribed in the ring square around the
/// player's chunk. Every band edge gets a dithered transition of 15 % of its distance; the last band runs to
/// 100 km (the renderer's impostor cull distance and chunk visibility end it first). Auto thinning, keep
/// fractions and width multipliers are untouched and keep working per blotch.
///
/// The ring tables are NOT modified: "Revert" just switches distanceLODInExpand off again. Chunk-ring mode
/// stays as the fallback until it is deprecated.
/// </summary>
public static class PerInstanceLODConverter
{
    public const float TransitionFraction = 0.15f;
    public const float LastBandEnd = 100000f;

    private const string Menu = "Tools/STPTME/Per-Instance LOD/";

    [MenuItem(Menu + "Convert chunk-ring prototypes (Inscribed, 15% dither)")]
    public static void Convert() => Run(true);

    [MenuItem(Menu + "Revert to chunk rings (switch off distanceLODInExpand)")]
    public static void Revert() => Run(false);

    public static float ChunkSize()
    {
        var s = TerrainManagementSettings.Instance;
        return s != null && s.tilingFactor > 0 ? s.terrainSize / s.tilingFactor : 74.609375f;
    }

    /// <summary>Inscribed band distances for one prototype (same rule as LODModeABTest's Inscribed variant).</summary>
    public static float[] InscribedDistances(MapObjectPrototypeRegistry.MapObjectPrototypeEntry e, float c)
    {
        int n = Mathf.Min(e.chunkRingsPerLOD.Length, e.lodMeshes.Length);
        var d = new float[n];
        float prev = 0f;
        for (int i = 1; i < n; i++)
        {
            float x = Mathf.Max((Mathf.Max(1, e.chunkRingsPerLOD[i]) - 0.5f) * c, prev + 1f);
            d[i - 1] = x; prev = x;
        }
        d[n - 1] = Mathf.Max(LastBandEnd, prev + 1f);
        return d;
    }

    public static bool IsRingPrototype(MapObjectPrototypeRegistry.MapObjectPrototypeEntry e) =>
        e != null && e.shouldInstance && !e.instanceAlways && !e.useDistanceLOD
        && e.chunkRingsPerLOD != null && e.chunkRingsPerLOD.Length >= 2
        && e.lodMeshes != null && e.lodMeshes.Length > 0;

    private static void Run(bool convert)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode)
        {
            EditorUtility.DisplayDialog("Per-Instance LOD", "Exit play mode first (registry edits made in play mode are not re-uploaded).", "OK");
            return;
        }
        var guids = AssetDatabase.FindAssets("t:MapObjectPrototypeRegistry");
        if (guids.Length == 0) { Debug.LogError("[PerInstanceLOD] No MapObjectPrototypeRegistry asset found."); return; }
        float c = ChunkSize();
        var log = new StringBuilder();
        int changed = 0;
        foreach (var g in guids)
        {
            var reg = AssetDatabase.LoadAssetAtPath<MapObjectPrototypeRegistry>(AssetDatabase.GUIDToAssetPath(g));
            if (reg == null || reg.entries == null) continue;
            Undo.RecordObject(reg, convert ? "Convert to per-instance LOD" : "Revert per-instance LOD");
            foreach (var e in reg.entries)
            {
                if (!IsRingPrototype(e)) continue;
                if (!convert)
                {
                    if (!e.distanceLODInExpand) continue;
                    e.distanceLODInExpand = false;
                    changed++;
                    continue;
                }
                var d = InscribedDistances(e, c);
                var bands = new MapObjectPrototypeRegistry.LODBandSettings[d.Length];
                for (int i = 0; i < d.Length; i++)
                {
                    var old = e.lodBandSettings != null && i < e.lodBandSettings.Length ? e.lodBandSettings[i] : null;
                    bands[i] = new MapObjectPrototypeRegistry.LODBandSettings
                    {
                        mode = old != null ? old.mode : MapObjectPrototypeRegistry.LODBandMode.Auto,
                        densityBias = old != null ? old.densityBias : 1f,
                        falloffOffset = old != null ? old.falloffOffset : 0f,
                        transitionWidth = i < d.Length - 1 ? d[i] * TransitionFraction : 0f,
                    };
                }
                e.lodDistancesVariable = d;
                e.lodBandSettings = bands;
                e.distanceLODInExpand = true;
                changed++;
                if (changed <= 6) log.Append($"\n  {e.name}: rings [{string.Join(",", e.chunkRingsPerLOD)}] -> [{string.Join(", ", System.Array.ConvertAll(d, x => x.ToString("F0")))}] m");
            }
            EditorUtility.SetDirty(reg);
            AssetDatabase.SaveAssetIfDirty(reg);
        }
        Debug.Log(convert
            ? $"[PerInstanceLOD] {changed} prototype(s) now use per-instance distance LOD (chunk {c:F1} m, Inscribed, {TransitionFraction:P0} dither). Ring tables kept.{log}"
            : $"[PerInstanceLOD] {changed} prototype(s) back on chunk rings.");
    }
}
#endif
