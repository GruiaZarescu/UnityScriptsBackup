#if UNITY_EDITOR
using UnityEngine;
using UnityEditor;
using System.Collections.Generic;

/// <summary>
/// Thins Unity terrain trees so no two trees of the listed prototypes are closer than
/// (minDistance[a] + minDistance[b]). Works on the whole scene, or only inside the polygon
/// currently drawn in BlotchOverrideGizmoDrawer's Mass Override mode — start from a dense
/// coat and carve out areas of different density.
///
/// Inside-polygon mode: only trees INSIDE the polygon are ever removed, but trees just outside
/// still count as neighbours, so the edge doesn't end up with pairs closer than the rule.
///
/// Run: right-click the component → "Remove Duplicated Trees" (uses Scope), or press T while
/// drawing a polygon in Mass Override mode (always polygon scope).
/// </summary>
public class DuplicatedTreeRemoverForEach : MonoBehaviour
{
    public enum Scope { WholeScene, MassOverridePolygon }

    [System.Serializable]
    public struct PrototypeRule
    {
        public int   prototypeIndex;
        public float minDistance;
    }

    [Tooltip("Minimum distance between trees for each Unity tree prototype index. "
           + "Unlisted prototypes are ignored entirely (never removed, never block others).")]
    [SerializeField] private List<PrototypeRule> rules = new List<PrototypeRule>();

    [Tooltip("WholeScene: every terrain. MassOverridePolygon: only inside the polygon currently drawn in the gizmo drawer's Mass Override mode.")]
    [SerializeField] private Scope scope = Scope.WholeScene;

    [Tooltip("Polygon source for MassOverridePolygon scope. Auto-found if empty.")]
    [SerializeField] private BlotchOverrideGizmoDrawer polygonSource;

    [Tooltip("Record Undo when at most this many terrains change (each Undo snapshot copies a whole TerrainData, "
           + "so a whole-scene run with Undo would use gigabytes).")]
    [SerializeField] private int maxTerrainsForUndo = 8;

    private struct Candidate
    {
        public int terrain, tree;
        public Vector2 xz;
        public float minDist;
        public bool removable;
    }

    [ContextMenu("Remove Duplicated Trees")]
    private void RemoveDuplicatedTrees()
    {
        if (scope == Scope.WholeScene)
        {
            Run(null);
            return;
        }

        if (polygonSource == null) polygonSource = FindFirstObjectByType<BlotchOverrideGizmoDrawer>();
        var poly = polygonSource != null ? polygonSource.MassOverridePolygon : null;
        if (poly == null || poly.Count < 3)
        {
            Debug.LogWarning("[TreeRemover] Scope is MassOverridePolygon but no polygon (3+ points) is drawn. " +
                             "Turn on Mass Override mode in BlotchOverrideGizmoDrawer and click the perimeter first.");
            return;
        }
        Run(poly);
    }

    /// <summary>Thins only inside <paramref name="polygon"/> (XZ, implicitly closed). Returns trees removed.</summary>
    public int RemoveInPolygon(IReadOnlyList<Vector3> polygon)
    {
        if (polygon == null || polygon.Count < 3) return 0;
        return Run(polygon);
    }

    private int Run(IReadOnlyList<Vector3> polygon)
    {
        if (rules == null || rules.Count == 0)
        {
            Debug.LogWarning("[TreeRemover] No rules defined. Add at least one entry.");
            return 0;
        }

        var minDistByProto = new Dictionary<int, float>();
        float maxMin = 0f;
        foreach (var r in rules)
        {
            if (r.minDistance <= 0f) continue;
            minDistByProto[r.prototypeIndex] = r.minDistance;
            maxMin = Mathf.Max(maxMin, r.minDistance);
        }
        if (maxMin <= 0f)
        {
            Debug.LogWarning("[TreeRemover] All minDistances are zero or negative. Nothing to do.");
            return 0;
        }

        // Pair threshold is d1 + d2 (up to 2 × max), so the cell must be at least that big for the
        // 3×3 neighbourhood to see every conflicting pair. (Was 1 × max, which could miss pairs
        // of two large-distance prototypes.)
        float cellSize = 2f * maxMin;

        // Polygon bounds (expanded by one cell so outside neighbours of edge trees are included).
        bool usePoly = polygon != null;
        float pMinX = float.MinValue, pMaxX = float.MaxValue, pMinZ = float.MinValue, pMaxZ = float.MaxValue;
        if (usePoly)
        {
            pMinX = pMinZ = float.MaxValue; pMaxX = pMaxZ = float.MinValue;
            foreach (var p in polygon)
            {
                pMinX = Mathf.Min(pMinX, p.x); pMaxX = Mathf.Max(pMaxX, p.x);
                pMinZ = Mathf.Min(pMinZ, p.z); pMaxZ = Mathf.Max(pMaxZ, p.z);
            }
            pMinX -= cellSize; pMaxX += cellSize; pMinZ -= cellSize; pMaxZ += cellSize;
        }

        Terrain[] terrains = FindObjectsByType<Terrain>(FindObjectsSortMode.None);
        var treesPerTerrain = new TreeInstance[terrains.Length][];

        // ── Gather candidates from every relevant terrain into ONE grid, so pairs that straddle
        //    a terrain border are caught too (the old per-terrain pass never compared across tiles).
        var cands = new List<Candidate>();
        for (int t = 0; t < terrains.Length; t++)
        {
            var td = terrains[t].terrainData;
            if (td == null) continue;
            Vector3 tPos = terrains[t].GetPosition();
            Vector3 size = td.size;
            if (usePoly && (tPos.x > pMaxX || tPos.x + size.x < pMinX || tPos.z > pMaxZ || tPos.z + size.z < pMinZ))
                continue;

            var trees = td.treeInstances;
            treesPerTerrain[t] = trees;
            for (int i = 0; i < trees.Length; i++)
            {
                if (!minDistByProto.TryGetValue(trees[i].prototypeIndex, out float d)) continue;
                var xz = new Vector2(tPos.x + trees[i].position.x * size.x, tPos.z + trees[i].position.z * size.z);
                if (usePoly && (xz.x < pMinX || xz.x > pMaxX || xz.y < pMinZ || xz.y > pMaxZ)) continue;

                cands.Add(new Candidate
                {
                    terrain = t, tree = i, xz = xz, minDist = d,
                    removable = !usePoly || PointInPolygonXZ(xz, polygon)
                });
            }
        }

        var grid = new Dictionary<Vector2Int, List<int>>();
        for (int c = 0; c < cands.Count; c++)
        {
            var cell = new Vector2Int(Mathf.FloorToInt(cands[c].xz.x / cellSize), Mathf.FloorToInt(cands[c].xz.y / cellSize));
            if (!grid.TryGetValue(cell, out var bucket)) grid[cell] = bucket = new List<int>();
            bucket.Add(c);
        }

        // ── One greedy pass: every surviving pair ends up >= threshold apart. For a conflicting
        //    pair the later one goes (same as before); if only one of them is removable (inside
        //    the polygon), that one goes instead.
        var removed = new bool[cands.Count];
        for (int a = 0; a < cands.Count; a++)
        {
            if (removed[a]) continue;
            var ca = cands[a];
            var origin = new Vector2Int(Mathf.FloorToInt(ca.xz.x / cellSize), Mathf.FloorToInt(ca.xz.y / cellSize));
            bool aGone = false;

            for (int dx = -1; dx <= 1 && !aGone; dx++)
            for (int dz = -1; dz <= 1 && !aGone; dz++)
            {
                if (!grid.TryGetValue(new Vector2Int(origin.x + dx, origin.y + dz), out var bucket)) continue;
                foreach (int b in bucket)
                {
                    if (b <= a || removed[b]) continue;
                    var cb = cands[b];
                    if (!ca.removable && !cb.removable) continue;

                    float thr = ca.minDist + cb.minDist;
                    if ((ca.xz - cb.xz).sqrMagnitude >= thr * thr) continue;

                    if (cb.removable) removed[b] = true;
                    else { removed[a] = true; aGone = true; break; }
                }
            }
        }

        // ── Apply per terrain ──
        var removedPerTerrain = new Dictionary<int, HashSet<int>>();
        int total = 0;
        for (int c = 0; c < cands.Count; c++)
        {
            if (!removed[c]) continue;
            if (!removedPerTerrain.TryGetValue(cands[c].terrain, out var set))
                removedPerTerrain[cands[c].terrain] = set = new HashSet<int>();
            set.Add(cands[c].tree);
            total++;
        }

        bool recordUndo = removedPerTerrain.Count > 0 && removedPerTerrain.Count <= maxTerrainsForUndo;
        if (recordUndo)
        {
            var tds = new List<Object>();
            foreach (var t in removedPerTerrain.Keys) tds.Add(terrains[t].terrainData);
            Undo.RegisterCompleteObjectUndo(tds.ToArray(), "Remove Duplicated Trees");
        }

        foreach (var kv in removedPerTerrain)
        {
            var src = treesPerTerrain[kv.Key];
            var kept = new List<TreeInstance>(src.Length - kv.Value.Count);
            for (int i = 0; i < src.Length; i++)
                if (!kv.Value.Contains(i)) kept.Add(src[i]);

            var td = terrains[kv.Key].terrainData;
            td.SetTreeInstances(kept.ToArray(), false);
            EditorUtility.SetDirty(td); // so the edit is actually saved with the project
        }

        Debug.Log($"[TreeRemover] {(usePoly ? "Inside polygon" : "Whole scene")}: removed {total} tree(s) " +
                  $"across {removedPerTerrain.Count} terrain(s) (checked {cands.Count}, cell {cellSize:F1} m)." +
                  (removedPerTerrain.Count > maxTerrainsForUndo ? " Undo NOT recorded (too many terrains) — save a backup first if unsure." : ""));
        return total;
    }

    private static bool PointInPolygonXZ(Vector2 p, IReadOnlyList<Vector3> poly)
    {
        bool inside = false;
        int n = poly.Count;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            float xi = poly[i].x, zi = poly[i].z, xj = poly[j].x, zj = poly[j].z;
            if (((zi > p.y) != (zj > p.y)) && (p.x < (xj - xi) * (p.y - zi) / (zj - zi) + xi))
                inside = !inside;
        }
        return inside;
    }
}
#endif
