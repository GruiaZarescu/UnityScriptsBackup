#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

/// <summary>
/// Finds the planet's "point Nemo": the sea pixel whose distance ON THE SPHERE to the nearest land
/// is largest, across all faces, seams and cube corners. Land = terrain surface above a height
/// threshold (optionally also anywhere a chosen terrain layer is painted, e.g. flat ice caps).
/// Optionally paints a circle of a terrain layer there and drops a marker GameObject.
///
/// Method: every terrain heightmap is read once. Coarse pass: every sea sample on a 128-pixel grid
/// against a coarse land set → best few candidates. Fine pass per candidate: land at FineStride
/// pixels within reach, then a shrinking pattern search on the sphere down to ~0.2 m, and the
/// result is snapped to the heightmap pixel it falls on.
/// </summary>
public class PointNemoWindow : EditorWindow
{
    [MenuItem("Tools/STPTME/Find Point Nemo")]
    private static void Open() => GetWindow<PointNemoWindow>("Point Nemo");

    [SerializeField] private float landAbove = 1000.1f;
    [SerializeField] private TerrainLayer extraLandLayer;
    [SerializeField] private int fineStride = 8;
    [SerializeField] private float seaLevel = 1000f;
    [SerializeField] private TerrainLayer markerLayer;
    [SerializeField] private float markerDiameter = 200f;
    [SerializeField] private bool createMarkerObject = true;

    private const int CoarseStride = 128;
    private const int Candidates = 6;

    // Serialized so a script reload doesn't forget the result.
    [SerializeField] private bool _hasResult;
    [SerializeField] private Vector3 _dir;
    [SerializeField] private int _face;
    [SerializeField] private Vector2 _flat;
    [SerializeField] private float _distM;
    [SerializeField] private string _info = "";

    private void OnGUI()
    {
        EditorGUILayout.LabelField("Land definition", EditorStyles.boldLabel);
        landAbove = EditorGUILayout.FloatField(new GUIContent("Land above (world Y, m)",
            "Terrain surface above this counts as land. Your sea is at 1000.046 / 999.97, so 1000.1 works."), landAbove);
        extraLandLayer = (TerrainLayer)EditorGUILayout.ObjectField(new GUIContent("Also land: painted layer",
            "Optional. Anywhere this layer is painted more than 50% also counts as land (e.g. flat ice caps at sea level)."),
            extraLandLayer, typeof(TerrainLayer), false);
        fineStride = EditorGUILayout.IntPopup(new GUIContent("Fine land stride (px)",
            "Coastline sampling for the final answer. 8 ≈ 9 m spacing (≈ ±5 m). 4 or 2 are finer and slower."),
            fineStride, new[] { new GUIContent("2"), new GUIContent("4"), new GUIContent("8"), new GUIContent("16") }, new[] { 2, 4, 8, 16 });

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Marker", EditorStyles.boldLabel);
        markerLayer = (TerrainLayer)EditorGUILayout.ObjectField("Circle layer", markerLayer, typeof(TerrainLayer), false);
        markerDiameter = EditorGUILayout.FloatField(new GUIContent("Circle diameter (m @ sea level)"), Mathf.Max(1f, markerDiameter));
        seaLevel = EditorGUILayout.FloatField(new GUIContent("Sea level (m above base)", "For the diameter and distance at sea level."), seaLevel);
        createMarkerObject = EditorGUILayout.Toggle(new GUIContent("Drop 'Point Nemo' object"), createMarkerObject);

        EditorGUILayout.Space();
        if (GUILayout.Button("Find Point Nemo", GUILayout.Height(28))) Find();

        using (new EditorGUI.DisabledScope(!_hasResult))
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Go there")) GoThere();
                using (new EditorGUI.DisabledScope(markerLayer == null))
                    if (GUILayout.Button("Paint circle")) Mark();
            }
        }
        if (!string.IsNullOrEmpty(_info)) EditorGUILayout.HelpBox(_info, MessageType.Info);
    }

    // ═══════════════════════════════ search ═══════════════════════════════

    private static float Chord2(in Vector3 a, in Vector3 b)
    {
        float dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
        return dx * dx + dy * dy + dz * dz;      // precise for tiny angles, unlike 1 - dot
    }

    private static float ChordToAngle(float chord2) => 2f * Mathf.Asin(Mathf.Min(1f, Mathf.Sqrt(chord2) * 0.5f));

    private static float NearestChord2(in Vector3 p, Vector3[] land, int count)
    {
        float best = float.MaxValue;
        for (int i = 0; i < count; i++)
        {
            float c = Chord2(p, land[i]);
            if (c < best) best = c;
        }
        return best;
    }

    private void Find()
    {
        _hasResult = false;
        var authoring = FindFirstObjectByType<CubeSphereAuthoring>();
        var atlas = authoring != null ? authoring.GetAtlas(true) : null;
        if (atlas == null) { _info = "No CubeSphereAuthoring with face containers in the open scene."; return; }

        var sw = Stopwatch.StartNew();
        var coarseLand = new List<Vector3>(1 << 16);
        var fineLand = new List<Vector3>(1 << 22);
        var sea = new List<Vector3>(1 << 16);

        int total = 0, done = 0;
        var samples = new int[6];
        var landH = new int[6];
        var landLayer = new int[6];
        var maxSeaY = new float[6];
        for (int i = 0; i < 6; i++) maxSeaY[i] = float.MinValue;
        float pixelM = 0f;
        for (int f = 0; f < 6; f++) if (atlas.faces[f].valid) total += atlas.faces[f].terrains.Length;

        try
        {
            for (int f = 0; f < 6; f++)
            {
                if (!atlas.faces[f].valid) continue;
                foreach (var t in atlas.faces[f].terrains)
                {
                    if (EditorUtility.DisplayCancelableProgressBar("Point Nemo", $"Reading {t.name} ({done + 1}/{total})", done / (float)total))
                    { _info = "Cancelled."; return; }
                    done++;

                    var td = t.terrainData;
                    int res = td.heightmapResolution;
                    Vector3 tp = t.GetPosition();
                    Vector3 size = td.size;
                    float[,] h = td.GetHeights(0, 0, res, res);

                    float[,,] alpha = null;
                    int li = -1, ares = 0;
                    if (extraLandLayer != null)
                    {
                        li = Array.IndexOf(td.terrainLayers, extraLandLayer);
                        if (li >= 0) { ares = td.alphamapResolution; alpha = td.GetAlphamaps(0, 0, ares, ares); }
                    }

                    int step = Mathf.Max(1, fineStride);
                    if (pixelM <= 0f) pixelM = size.x / (res - 1);
                    bool IsLandH(int x, int y) => tp.y + h[y, x] * size.y > landAbove;
                    bool IsLandL(int x, int y)
                    {
                        if (alpha == null) return false;
                        float u = x / (float)(res - 1), v = y / (float)(res - 1);
                        int ax = Mathf.Min(ares - 1, (int)(u * ares)), ay = Mathf.Min(ares - 1, (int)(v * ares));
                        return alpha[ay, ax, li] > 0.5f;
                    }
                    bool IsLand(int x, int y) => IsLandH(x, y) || IsLandL(x, y);
                    Vector3 Dir(int x, int y) => atlas.FlatToDir(f, tp.x + x / (float)(res - 1) * size.x, tp.z + y / (float)(res - 1) * size.z);

                    for (int y = 0; y < res; y += step)
                    {
                        for (int x = 0; x < res; x += step)
                        {
                            bool coarse = x % CoarseStride == 0 && y % CoarseStride == 0;
                            bool byH = IsLandH(x, y);
                            bool land = byH || IsLandL(x, y);
                            samples[f]++;
                            if (byH) landH[f]++;
                            else if (land) landLayer[f]++;
                            else maxSeaY[f] = Mathf.Max(maxSeaY[f], tp.y + h[y, x] * size.y);
                            if (land)
                            {
                                // Only coastline samples can be the nearest land to a sea point
                                // (tile borders are kept too: their neighbours live in another tile).
                                bool edge = x < step || y < step || x + step >= res || y + step >= res;
                                bool coast = edge || !IsLand(x - step, y) || !IsLand(x + step, y) || !IsLand(x, y - step) || !IsLand(x, y + step);
                                if (coast) fineLand.Add(Dir(x, y));
                                if (coarse) coarseLand.Add(Dir(x, y));
                            }
                            else if (coarse) sea.Add(Dir(x, y));
                        }
                    }
                }
            }
        }
        finally { EditorUtility.ClearProgressBar(); }

        if (fineLand.Count == 0) { _info = "No land found above the threshold."; return; }
        if (sea.Count == 0) { _info = "No sea samples found."; return; }
        if (coarseLand.Count == 0) coarseLand.AddRange(fineLand.GetRange(0, Mathf.Min(fineLand.Count, 50000)));

        // ── coarse: every coarse sea sample vs coarse land ──
        var cl = coarseLand.ToArray();
        var sa = sea.ToArray();
        var cd = new float[sa.Length];
        Parallel.For(0, sa.Length, i => cd[i] = NearestChord2(sa[i], cl, cl.Length));

        var order = new List<int>(sa.Length);
        for (int i = 0; i < sa.Length; i++) order.Add(i);
        order.Sort((a, b) => cd[b].CompareTo(cd[a]));

        float R = atlas.sphereRadius;
        float coarseSpacingAng = CoarseStride * pixelM / R;

        // pick distinct candidates (at least ~3 coarse cells apart)
        var picks = new List<Vector3>();
        float minSep2 = Mathf.Pow(2f * Mathf.Sin(coarseSpacingAng * 1.5f), 2f);
        foreach (int i in order)
        {
            bool far = true;
            foreach (var p in picks) if (Chord2(p, sa[i]) < minSep2) { far = false; break; }
            if (far) picks.Add(sa[i]);
            if (picks.Count >= Candidates) break;
        }

        // ── fine: pattern search per candidate against nearby fine land ──
        var fl = fineLand.ToArray();
        Vector3 bestDir = picks[0];
        float bestC2 = -1f;
        foreach (var start in picks)
        {
            float startAng = ChordToAngle(NearestChord2(start, cl, cl.Length));
            float moveAng = 3f * coarseSpacingAng;                 // the search may move this far from its start
            float reachAng = startAng + moveAng + 2f * coarseSpacingAng;
            float moveC2 = Mathf.Pow(2f * Mathf.Sin(moveAng * 0.5f), 2f);
            float reachC2 = Mathf.Pow(2f * Mathf.Sin(Mathf.Min(reachAng, Mathf.PI) * 0.5f), 2f);
            var near = new List<Vector3>();
            foreach (var p in fl) if (Chord2(start, p) <= reachC2) near.Add(p);
            if (near.Count == 0) continue;
            var na = near.ToArray();

            Vector3 c = start;
            float cBest = NearestChord2(c, na, na.Length);
            float hAng = coarseSpacingAng;
            const int G = 4;                            // 9×9 grid
            var grid = new Vector3[(2 * G + 1) * (2 * G + 1)];
            var vals = new float[grid.Length];
            while (hAng * R > 0.2f)
            {
                Vector3 t1 = Vector3.Cross(c, Mathf.Abs(c.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
                Vector3 t2 = Vector3.Cross(c, t1);
                for (int j = -G, k = 0; j <= G; j++)
                    for (int i = -G; i <= G; i++, k++)
                        grid[k] = (c + (t1 * i + t2 * j) * hAng).normalized;
                Vector3 s0 = start;
                // Points beyond the loaded radius would look falsely far from land: keep them out.
                Parallel.For(0, grid.Length, k => vals[k] = Chord2(grid[k], s0) > moveC2 ? -1f : NearestChord2(grid[k], na, na.Length));
                int bk = -1;
                for (int k = 0; k < grid.Length; k++) if (vals[k] > cBest) { cBest = vals[k]; bk = k; }
                if (bk >= 0) c = grid[bk];
                else hAng /= 3f;
            }
            // Judge every finalist against ALL coastline, not just its loaded part.
            float trueC2 = NearestChord2(c, fl, fl.Length);
            if (trueC2 > bestC2) { bestC2 = trueC2; bestDir = c; }
        }

        // ── snap to the heightmap pixel it falls on ──
        if (!atlas.DirToFlat(bestDir, out int face, out Vector2 flat)) { _info = "Result fell on a face with no container."; return; }
        Terrain tt = atlas.TerrainAt(face, flat.x, flat.y);
        string pixel = "";
        if (tt != null)
        {
            var td = tt.terrainData;
            int res = td.heightmapResolution;
            Vector3 tp = tt.GetPosition();
            int px = Mathf.Clamp(Mathf.RoundToInt((flat.x - tp.x) / td.size.x * (res - 1)), 0, res - 1);
            int pz = Mathf.Clamp(Mathf.RoundToInt((flat.y - tp.z) / td.size.z * (res - 1)), 0, res - 1);
            flat = new Vector2(tp.x + px / (float)(res - 1) * td.size.x, tp.z + pz / (float)(res - 1) * td.size.z);
            bestDir = atlas.FlatToDir(face, flat.x, flat.y);
            float wy = tp.y + td.GetHeight(px, pz);
            pixel = $"\nTerrain '{tt.name}', heightmap pixel ({px}, {pz}), surface Y {wy:F3}";
        }

        var perFace = new System.Text.StringBuilder("Counted as land per face:");
        for (int i = 0; i < 6; i++)
        {
            if (samples[i] == 0) continue;
            perFace.Append($"\n  {(FaceId)i}: {100f * landH[i] / samples[i]:F1}% by height");
            if (extraLandLayer != null) perFace.Append($" + {100f * landLayer[i] / samples[i]:F1}% by '{extraLandLayer.name}'");
            if (maxSeaY[i] > float.MinValue) perFace.Append($" · highest sea {maxSeaY[i]:F3}");
        }
        Debug.Log("[PointNemo] " + perFace);

        float exact = ChordToAngle(NearestChord2(bestDir, fl, fl.Length));   // re-check against ALL fine land
        _dir = bestDir; _face = face; _flat = flat;
        _distM = exact * (R + seaLevel);
        _hasResult = true;
        _info = $"Point Nemo: face {(FaceId)face}, flat X {flat.x:F1}  Z {flat.y:F1}{pixel}\n" +
                $"Nearest land: {_distM:F0} m away at sea level ({exact * Mathf.Rad2Deg:F2}° of arc)\n" +
                perFace + "\n" +
                $"{fineLand.Count:N0} coastline samples, {sea.Count:N0} coarse sea samples, {sw.Elapsed.TotalSeconds:F1} s";
        Debug.Log("[PointNemo] " + _info.Replace("\n", " · "));

        if (createMarkerObject)
        {
            var go = GameObject.Find("Point Nemo");
            if (go == null)
            {
                go = new GameObject("Point Nemo");
                Undo.RegisterCreatedObjectUndo(go, "Point Nemo marker");
            }
            else Undo.RecordObject(go.transform, "Move Point Nemo marker");
            go.transform.position = new Vector3(flat.x, atlas.SurfaceY(face, flat.x, flat.y), flat.y);
            EditorGUIUtility.PingObject(go);
        }
        GoThere();
    }

    private void GoThere()
    {
        var authoring = FindFirstObjectByType<CubeSphereAuthoring>();
        var atlas = authoring != null ? authoring.GetAtlas() : null;
        var sv = SceneView.lastActiveSceneView;
        if (!_hasResult || atlas == null || sv == null) return;
        sv.LookAt(new Vector3(_flat.x, atlas.SurfaceY(_face, _flat.x, _flat.y), _flat.y), sv.rotation, Mathf.Max(sv.size, markerDiameter * 2f));
        sv.Repaint();
    }

    private void Mark()
    {
        var authoring = FindFirstObjectByType<CubeSphereAuthoring>();
        var atlas = authoring != null ? authoring.GetAtlas() : null;
        if (!_hasResult || atlas == null || markerLayer == null) return;

        float R = atlas.sphereRadius;
        var s = new CubeSphereAuthoring.StampSettings
        {
            texture = null,
            mode = CubeSphereAuthoring.StampMode.Max,
            size = markerDiameter * R / (R + seaLevel),     // stamp units: metres on the base sphere
            strength = 1f,
            circular = true,
            edgeFalloff = 0f,
            paintLayer = markerLayer,
        };
        authoring.ApplyStampAtFlat(new Vector3(_flat.x, 0f, _flat.y), s);
        _info += $"\nPainted a {markerDiameter:F0} m circle of '{markerLayer.name}'.";
    }
}
#endif
