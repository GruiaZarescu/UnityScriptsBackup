#if UNITY_EDITOR
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

/// <summary>
/// Biggest circle inside an area zone (e.g. a State) that contains no terrain at or below sea
/// level: the land point whose distance ON THE SPHERE to the nearest sea pixel or to the zone's
/// border is largest (a "pole of inaccessibility"). Works across face seams and cube corners.
///
/// Same method as Point Nemo: heightmaps under the zone are read once; coarse pass over land
/// samples inside the zone against a coarse obstacle set (coastal sea pixels + zone border);
/// fine pattern search per candidate on the sphere down to ~0.2 m against the fine obstacles.
/// </summary>
public class LandCircleWindow : EditorWindow
{
    [MenuItem("Tools/STPTME/Find Biggest Land Circle")]
    private static void Open() => GetWindow<LandCircleWindow>("Land Circle");

    [SerializeField] private string zoneName = "Sunland";
    [SerializeField] private float landAbove = 1000.1f;
    [SerializeField] private int fineStride = 4;
    [SerializeField] private float seaLevel = 1000f;
    [SerializeField] private int saveType = -1;

    private const int CoarseStride = 32;
    private const int Candidates = 8;

    [SerializeField] private bool _hasResult;
    [SerializeField] private Vector3 _dir;
    [SerializeField] private float _radiusAng;
    [SerializeField] private string _info = "";

    private void OnEnable() => SceneView.duringSceneGui += OnSceneGUI;
    private void OnDisable() { SceneView.duringSceneGui -= OnSceneGUI; SceneView.RepaintAll(); }

    private static CubeSphereAtlas Atlas() => ZoneOverlay.Atlas();

    private void OnGUI()
    {
        var db = ZoneOverlay.Database;
        if (db == null) { EditorGUILayout.HelpBox("No zone database (open the Zone Planner once).", MessageType.Warning); return; }

        var names = new List<string>();
        foreach (var z in db.zones) if (!db.IsLine(z) && z.points.Count >= 3) names.Add(z.name);
        int cur = Mathf.Max(0, names.IndexOf(zoneName));
        if (names.Count == 0) { EditorGUILayout.HelpBox("No area zones.", MessageType.Info); return; }
        cur = EditorGUILayout.Popup(new GUIContent("Zone", "The circle must fit inside this area zone."), cur, names.ToArray());
        zoneName = names[cur];

        landAbove = EditorGUILayout.FloatField(new GUIContent("Land above (world Y, m)",
            "Terrain surface above this counts as land; at or below = sea (also inland dips below sea level)."), landAbove);
        fineStride = EditorGUILayout.IntPopup(new GUIContent("Fine stride (px)", "Coast sampling for the final answer. 4 ≈ ±2 m, 2 is finer and slower."),
            fineStride, new[] { new GUIContent("2"), new GUIContent("4"), new GUIContent("8") }, new[] { 2, 4, 8 });
        seaLevel = EditorGUILayout.FloatField(new GUIContent("Sea level (m above base)", "Radius is reported at sea level."), seaLevel);

        if (GUILayout.Button("Find biggest circle", GUILayout.Height(28))) Find(db);

        using (new EditorGUI.DisabledScope(!_hasResult))
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Go there")) GoThere();
                var typeNames = new List<string>(); var typeIdx = new List<int>();
                for (int i = 0; i < db.types.Count; i++) if (!db.IsLineType(i)) { typeNames.Add(db.types[i].name); typeIdx.Add(i); }
                int ti = Mathf.Max(0, typeIdx.IndexOf(saveType));
                ti = EditorGUILayout.Popup(ti, typeNames.ToArray(), GUILayout.Width(110));
                saveType = typeIdx.Count > 0 ? typeIdx[ti] : 0;
                if (GUILayout.Button(new GUIContent("Save as zone", "Adds the circle to the Zone Planner (64 corners), e.g. to plan the mountain.")))
                    SaveAsZone(db);
            }
        }
        if (!string.IsNullOrEmpty(_info)) EditorGUILayout.HelpBox(_info, MessageType.Info);
    }

    // ═══════════════════════════════ search ═══════════════════════════════

    private static float Chord2(in Vector3 a, in Vector3 b)
    {
        float dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
        return dx * dx + dy * dy + dz * dz;
    }

    private static float ChordToAngle(float c2) => 2f * Mathf.Asin(Mathf.Min(1f, Mathf.Sqrt(c2) * 0.5f));
    private static float AngleToChord2(float a) => Mathf.Pow(2f * Mathf.Sin(Mathf.Min(a, Mathf.PI) * 0.5f), 2f);

    private static float NearestChord2(in Vector3 p, Vector3[] pts)
    {
        float best = float.MaxValue;
        for (int i = 0; i < pts.Length; i++) { float c = Chord2(p, pts[i]); if (c < best) best = c; }
        return best;
    }

    private bool IsLandAt(CubeSphereAtlas atlas, Vector3 d)
    {
        if (!atlas.DirToFlat(d, out int f, out Vector2 xz)) return false;
        var t = atlas.TerrainAt(f, xz.x, xz.y);
        if (t == null) return false;
        Vector3 p = t.GetPosition(), s = t.terrainData.size;
        float h = t.terrainData.GetInterpolatedHeight(Mathf.Clamp01((xz.x - p.x) / s.x), Mathf.Clamp01((xz.y - p.z) / s.z));
        return p.y + h > landAbove;
    }

    private void Find(ZoneDatabase db)
    {
        _hasResult = false;
        var zone = db.zones.Find(z => z.name == zoneName && !db.IsLine(z));
        var authoring = FindFirstObjectByType<CubeSphereAuthoring>();
        var atlas = authoring != null ? authoring.GetAtlas(true) : null;
        if (atlas == null || zone == null) { _info = atlas == null ? "No CubeSphereAuthoring in the open scene." : "Zone not found."; return; }
        ZoneOverlay.ResetAtlas();

        var sw = Stopwatch.StartNew();
        float R = atlas.sphereRadius;
        Vector3 c = ZoneDatabase.Centroid(zone.points);
        float zoneAng = 0f;
        foreach (var p in zone.points) zoneAng = Mathf.Max(zoneAng, Vector3.Angle(c, p) * Mathf.Deg2Rad);

        var fineObs = new List<Vector3>(1 << 20);
        var coarseObs = new List<Vector3>(1 << 16);
        var cands = new List<Vector3>(1 << 16);
        float pixelM = 0f;
        int terrainsRead = 0, landInside = 0;

        // terrains that can overlap the zone's cap
        var jobs = new List<(Terrain t, int f)>();
        for (int f = 0; f < 6; f++)
        {
            if (!atlas.faces[f].valid) continue;
            foreach (var t in atlas.faces[f].terrains)
            {
                Vector3 tp = t.GetPosition(), size = t.terrainData.size;
                float diagAng = size.magnitude / R;
                float cosLim = Mathf.Cos(Mathf.Min(zoneAng + diagAng, Mathf.PI));
                bool near = false;
                for (int k = 0; k < 9 && !near; k++)
                {
                    Vector3 d = atlas.FlatToDir(f, tp.x + (k % 3) * 0.5f * size.x, tp.z + (k / 3) * 0.5f * size.z);
                    near = Vector3.Dot(d, c) >= cosLim;
                }
                if (near) jobs.Add((t, f));
            }
        }

        try
        {
            for (int ji = 0; ji < jobs.Count; ji++)
            {
                var (t, f) = jobs[ji];
                if (EditorUtility.DisplayCancelableProgressBar("Land circle", $"Reading {t.name} ({ji + 1}/{jobs.Count})", ji / (float)jobs.Count))
                { _info = "Cancelled."; return; }
                terrainsRead++;
                var td = t.terrainData;
                int res = td.heightmapResolution;
                Vector3 tp = t.GetPosition(), size = td.size;
                if (pixelM <= 0f) pixelM = size.x / (res - 1);
                float[,] h = td.GetHeights(0, 0, res, res);
                int st = fineStride;
                float capCos = Mathf.Cos(Mathf.Min(zoneAng + 4f * st * pixelM / R, Mathf.PI));
                bool Land(int x, int y) => tp.y + h[y, x] * size.y > landAbove;
                Vector3 Dir(int x, int y) => atlas.FlatToDir(f, tp.x + x / (float)(res - 1) * size.x, tp.z + y / (float)(res - 1) * size.z);

                for (int y = 0; y < res; y += st)
                    for (int x = 0; x < res; x += st)
                    {
                        Vector3 d = Dir(x, y);
                        if (Vector3.Dot(d, c) < capCos) continue;
                        bool land = Land(x, y);
                        if (!land)
                        {
                            // Sea pixel: only those next to land (or on a tile border) can be the nearest sea.
                            bool edge = x < st || y < st || x + st >= res || y + st >= res;
                            if (edge || Land(Mathf.Max(0, x - st), y) || Land(Mathf.Min(res - 1, x + st), y) ||
                                Land(x, Mathf.Max(0, y - st)) || Land(x, Mathf.Min(res - 1, y + st)))
                            {
                                fineObs.Add(d);
                                if (x % (st * 4) == 0 && y % (st * 4) == 0) coarseObs.Add(d);
                            }
                        }
                        else if (x % CoarseStride == 0 && y % CoarseStride == 0 && ZoneDatabase.Contains(zone, d))
                        {
                            cands.Add(d);
                            landInside++;
                        }
                    }
            }
        }
        finally { EditorUtility.ClearProgressBar(); }

        if (cands.Count == 0) { _info = $"No land above {landAbove} inside '{zone.name}'."; return; }

        // The zone border is an obstacle too: the circle must stay inside the zone.
        float step = Mathf.Max(1f, fineStride * pixelM);
        int n = zone.points.Count;
        for (int i = 0; i < n; i++)
        {
            Vector3 a = zone.points[i], b = zone.points[(i + 1) % n];
            int k = Mathf.Max(1, Mathf.CeilToInt(Vector3.Angle(a, b) * Mathf.Deg2Rad * R / step));
            for (int s = 0; s < k; s++)
            {
                Vector3 d = Vector3.Slerp(a, b, s / (float)k).normalized;
                fineObs.Add(d);
                if (s % 4 == 0) coarseObs.Add(d);
            }
        }

        var co = coarseObs.ToArray();
        var fo = fineObs.ToArray();
        var ca = cands.ToArray();

        // ── coarse ──
        var cd = new float[ca.Length];
        Parallel.For(0, ca.Length, i => cd[i] = NearestChord2(ca[i], co));
        var order = new List<int>(ca.Length);
        for (int i = 0; i < ca.Length; i++) order.Add(i);
        order.Sort((x, y) => cd[y].CompareTo(cd[x]));

        float coarseAng = CoarseStride * pixelM / R;
        var picks = new List<Vector3>();
        float minSep2 = AngleToChord2(coarseAng * 2f);
        foreach (int i in order)
        {
            bool far = true;
            foreach (var p in picks) if (Chord2(p, ca[i]) < minSep2) { far = false; break; }
            if (far) picks.Add(ca[i]);
            if (picks.Count >= Candidates) break;
        }

        // ── fine pattern search on the sphere ──
        Vector3 best = picks[0];
        float bestC2 = -1f;
        foreach (var start in picks)
        {
            float startAng = ChordToAngle(NearestChord2(start, co));
            float moveAng = 3f * coarseAng;
            float reachC2 = AngleToChord2(startAng + moveAng + 2f * coarseAng);
            float moveC2 = AngleToChord2(moveAng);
            var near = new List<Vector3>();
            foreach (var p in fo) if (Chord2(start, p) <= reachC2) near.Add(p);
            if (near.Count == 0) continue;
            var na = near.ToArray();

            Vector3 cur = start;
            float curC2 = NearestChord2(cur, na);
            float hAng = coarseAng;
            const int G = 4;
            var grid = new Vector3[(2 * G + 1) * (2 * G + 1)];
            var vals = new float[grid.Length];
            var valid = new bool[grid.Length];
            while (hAng * R > 0.2f)
            {
                Vector3 t1 = Vector3.Cross(cur, Mathf.Abs(cur.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
                Vector3 t2 = Vector3.Cross(cur, t1);
                for (int j = -G, k = 0; j <= G; j++)
                    for (int i = -G; i <= G; i++, k++)
                        grid[k] = (cur + (t1 * i + t2 * j) * hAng).normalized;
                // Main-thread checks (Unity API): must be inside the zone, on land, and within the searched area.
                for (int k = 0; k < grid.Length; k++)
                    valid[k] = Chord2(grid[k], start) <= moveC2 && ZoneDatabase.Contains(zone, grid[k]) && IsLandAt(atlas, grid[k]);
                Parallel.For(0, grid.Length, k => vals[k] = valid[k] ? NearestChord2(grid[k], na) : -1f);
                int bk = -1;
                for (int k = 0; k < grid.Length; k++) if (vals[k] > curC2) { curC2 = vals[k]; bk = k; }
                if (bk >= 0) cur = grid[bk]; else hAng /= 3f;
            }
            float trueC2 = NearestChord2(cur, fo);          // judge against ALL obstacles
            if (trueC2 > bestC2) { bestC2 = trueC2; best = cur; }
        }

        _dir = best;
        _radiusAng = ChordToAngle(bestC2);
        _hasResult = true;
        float rM = _radiusAng * (R + seaLevel);
        string where = atlas.DirToFlat(best, out int face, out Vector2 flat)
            ? $"face {(FaceId)face}, flat X {flat.x:F1}  Z {flat.y:F1}, ground Y {atlas.SurfaceY(face, flat.x, flat.y):F1}" : "(no container)";
        bool borderLimited = BorderIsNearest(best, zone, R, step, fo);
        _info = $"Biggest circle in '{zone.name}': radius {rM:F0} m, diameter {2f * rM:F0} m (at sea level)\n" +
                $"Centre: {where}\n" +
                $"Limited by: {(borderLimited ? "the zone border" : "the coast / sea")}\n" +
                $"{terrainsRead} terrains read, {landInside:N0} coarse land samples, {fo.Length:N0} obstacle samples, {sw.Elapsed.TotalSeconds:F1} s";
        Debug.Log("[LandCircle] " + _info.Replace("\n", " · "));
        GoThere();
        SceneView.RepaintAll();
    }

    /// <summary>True when the nearest obstacle to p is on the zone border rather than the sea.</summary>
    private static bool BorderIsNearest(Vector3 p, ZoneDatabase.Zone zone, float R, float step, Vector3[] all)
    {
        float bestBorder = float.MaxValue;
        int n = zone.points.Count;
        for (int i = 0; i < n; i++)
        {
            Vector3 a = zone.points[i], b = zone.points[(i + 1) % n];
            int k = Mathf.Max(1, Mathf.CeilToInt(Vector3.Angle(a, b) * Mathf.Deg2Rad * R / step));
            for (int s = 0; s < k; s++) bestBorder = Mathf.Min(bestBorder, Chord2(p, Vector3.Slerp(a, b, s / (float)k).normalized));
        }
        return bestBorder <= NearestChord2(p, all) * 1.0001f;
    }

    // ═══════════════════════════════ output ═══════════════════════════════

    private List<Vector3> CirclePoints(int count)
    {
        var pts = new List<Vector3>(count);
        Vector3 t1 = Vector3.Cross(_dir, Mathf.Abs(_dir.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
        Vector3 t2 = Vector3.Cross(_dir, t1);
        for (int i = 0; i < count; i++)
        {
            float a = i / (float)count * Mathf.PI * 2f;
            Vector3 tang = t1 * Mathf.Cos(a) + t2 * Mathf.Sin(a);
            pts.Add((_dir * Mathf.Cos(_radiusAng) + tang * Mathf.Sin(_radiusAng)).normalized);
        }
        return pts;
    }

    private void OnSceneGUI(SceneView view)
    {
        if (!_hasResult || Event.current.type != EventType.Repaint || Atlas() == null) return;
        Handles.color = new Color(1f, 0.35f, 0.9f, 1f);
        var pts = CirclePoints(128);
        for (int i = 0; i < pts.Count; i++)
        {
            Vector3 a = pts[i], b = pts[(i + 1) % pts.Count];
            if (ZoneOverlay.ToFlat(a, out Vector3 pa) && ZoneOverlay.ToFlat(b, out Vector3 pb) && !ZoneOverlay.IsSeamJump(a, b, pa, pb))
                Handles.DrawAAPolyLine(4f, pa, pb);
        }
        if (ZoneOverlay.ToFlat(_dir, out Vector3 cc))
        {
            Handles.DotHandleCap(0, cc, Quaternion.identity, HandleUtility.GetHandleSize(cc) * 0.08f, EventType.Repaint);
            Handles.Label(cc, "  circle centre", EditorStyles.whiteBoldLabel);
        }
    }

    private void GoThere()
    {
        var sv = SceneView.lastActiveSceneView;
        if (!_hasResult || sv == null || !ZoneOverlay.ToFlat(_dir, out Vector3 w)) return;
        float r = _radiusAng * (Atlas()?.sphereRadius ?? 7162f);
        sv.LookAt(w, sv.rotation, Mathf.Max(200f, r * 2.5f));
        sv.Repaint();
    }

    private void SaveAsZone(ZoneDatabase db)
    {
        Undo.RecordObject(db, "Save circle as zone");
        db.zones.Add(new ZoneDatabase.Zone
        {
            name = zoneName + " biggest circle",
            type = saveType,
            notes = $"Biggest circle with no sea inside '{zoneName}'. Radius {_radiusAng * ((Atlas()?.sphereRadius ?? 7162f) + seaLevel):F0} m at sea level.",
            points = CirclePoints(64),
        });
        EditorUtility.SetDirty(db);
        _info += "\nSaved as a zone (see the Zone Planner).";
        SceneView.RepaintAll();
    }
}
#endif
