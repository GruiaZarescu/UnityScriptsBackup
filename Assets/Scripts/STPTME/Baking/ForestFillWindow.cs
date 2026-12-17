#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Random = System.Random;

/// <summary>
/// Forest Fill: fills a Zone Planner area with cluster-blotch "stand" trees in one click.
///
///   1. Stand centres are scattered with a minimum spacing (random darts, then a gap-filling
///      pass so no hole bigger than the spacing is left) — the same rule the duplicate remover
///      enforces, without painting or removing anything.
///   2. Centres can avoid excluded zones, the sea, steep slopes, high ground, and existing trees.
///   3. Each centre becomes a Unity terrain tree of the chosen prototype; its blotch radius and
///      density are written as per-tree overrides (or as the prototype default), exactly like
///      Mass Override / live placement, so BlotchBaker bakes them unchanged.
///
/// Preview first (count, overlap, resulting trees/m², dots in the Scene view), then Fill.
/// </summary>
public class ForestFillWindow : EditorWindow
{
    [MenuItem("Tools/STPTME/Forest Fill")]
    private static void Open() => GetWindow<ForestFillWindow>("Forest Fill");

    // ─────────────────────────── settings (saved) ───────────────────────────

    [Serializable]
    private class Settings
    {
        public string zone = "";
        public List<string> exclude = new List<string>();
        public int unityProto = 0;
        public float spacing = 10f;          // min distance between stand centres
        public float radius = 12f;           // blotch radius
        public int densityMode = 1;          // 0 = per blotch, 1 = target forest density
        public float blotchDensity = 0.03f;
        public float forestDensity = 0.09f;  // final trees per m² (overlap included)
        public float heightScale = 1f, widthScale = 1f;
        public int writeMode = 0;            // 0 = per-tree overrides, 1 = prototype default
        public float borderInset = 0f;
        public float minY = 1000.5f;         // centre must be above (world Y)
        public float maxY = 0f;              // 0 = off (treeline)
        public float maxSlope = 0f;          // degrees, 0 = off
        public bool keepOnLand = true;       // 8 points at 0.8 × radius must also be above minY
        public bool avoidExisting = true;    // keep spacing from trees of this prototype already there
        public bool clearExisting = false;   // remove this prototype's trees inside the area first
        public bool clearAll = false;        // remove EVERY prototype's trees inside the zone first (warned)
        public bool edgeFade = true;         // adaptive: cross-fade stitched edges per ZoneEdgeRules
        public bool textureFade = true;      // adaptive: texture edge rules (fade into / margin from other textures)
        public bool edgeBandOnly = false;    // adaptive: fill only the edge bands (edge mixes, e.g. lemons on Oak|Birch)
        public string edgeBandNeighbour = "";// band-only: only edges towards this key ("Forest/Birch"; "nothing" = no zone; empty = all)
        public int seed = 12345;

        // Adaptive (multi-scale) mode
        public int mode = 0;                 // 0 = uniform stands, 1 = adaptive
        public float minRadius = 3f;         // smallest blotch before single trees
        public float tolerance = 1.5f;       // how far a blotch may overhang the allowed contour
        public float cellSize = 2f;          // mask resolution (m)
        public bool singles = true;          // fill what's left with single trees
        public List<string> textureGuids = new List<string>();   // allowed terrain layers (empty = any)
        public float textureThreshold = 0.5f;
        public float objectClearance = 0f;   // keep trees this far from placed map objects (0 = off)

        // Forest mixes
        public bool useMix = false;          // stands get a palette mix: species picked per tree at runtime
        public string mixName = "";
        public float lineClearance = 2f;     // extra metres kept clear on each side of excluded lines (roads, rivers)
        public float probeCell = 50f;        // probe: cell size for the spatial dispersion index
        public bool probeTreesOnly = true;   // probe: skip ground cover (instanceAlways prototypes)
    }

    private const string PrefKey = "STPTME.ForestFill.settings";
    /// <summary>Automation (MCP / scripts): skip the confirmation dialogs (Clear ALL, no-undo). Never set from the UI.</summary>
    public static bool AutoConfirm;

    /// <summary>Automation: the fill zone itself, for names shared by several zones (a City and the State of the
    /// same name). Null = look the zone up by name as the window does.</summary>
    public static ZoneDatabase.Zone AutoZone;

    private ZoneDatabase.Zone FillZone(ZoneDatabase db) =>
        AutoZone != null && AutoZone.name == S.zone ? AutoZone : db.zones.Find(z => z.name == S.zone && !db.IsLine(z));

    /// <summary>Automation (MCP / scripts): one fill with the given settings, exactly as Preview + Fill in the window.
    /// The common settings are the authoring guide's (adaptive, spacing 10, blotch 13, min 3, tolerance 1.5, singles,
    /// mask 2 m, target density, per-tree overrides, sea level 1000.5, keep on land, objects 1 m, edge + texture rules,
    /// threshold 0.6, seed 12345). wipeOnly = a fill with no stands (Clear ALL / Clear existing only).
    /// preview = report only. Your window settings (EditorPrefs) are left as they were.</summary>
    public static string AutoRun(string zone, int unityProto, string mixName, float density, string[] textureGuids, string[] exclude,
                                 bool clearAll, bool clearExisting, bool wipeOnly, bool preview, float cellSize = 2f,
                                 ZoneDatabase.Zone zoneOverride = null)
    {
        AutoZone = zoneOverride;
        string saved = EditorPrefs.GetString(PrefKey, "");
        var w = CreateInstance<ForestFillWindow>();
        try
        {
            var db = ZoneOverlay.Database;
            var atlas = Atlas();
            if (db == null || atlas == null) return "No zone database / atlas.";
            w.S = new Settings
            {
                zone = zone, exclude = new List<string>(exclude ?? new string[0]), unityProto = unityProto,
                spacing = 10f, radius = 13f, densityMode = 1, forestDensity = density, heightScale = 1f, widthScale = 1f,
                writeMode = 0, borderInset = 0f, minY = 1000.5f, maxY = 0f, maxSlope = 0f, keepOnLand = true, avoidExisting = true,
                clearExisting = clearExisting, clearAll = clearAll, edgeFade = true, textureFade = true, seed = 12345,
                mode = 1, minRadius = 3f, tolerance = 1.5f, cellSize = cellSize, singles = true,
                textureGuids = new List<string>(textureGuids ?? new string[0]), textureThreshold = 0.6f, objectClearance = 1f,
                useMix = !string.IsNullOrEmpty(mixName), mixName = mixName ?? "",
            };
            var sw = Stopwatch.StartNew();
            w.PreviewAdaptive(db, atlas);
            string rep = $"[{zone}] preview {sw.ElapsedMilliseconds} ms\n{w._report}";
            if (preview) return rep;
            if (!w._previewValid) return rep + "\n(no fill: preview not valid)";
            if (wipeOnly) { w._dirs = new List<Vector3>(); w._radii = new List<float>(); w._dens = new List<float>(); }
            AutoConfirm = true;
            try { w.Fill(db, atlas); } finally { AutoConfirm = false; }
            int k = w._report.LastIndexOf("Filled:");
            return rep + $"\n--- {(wipeOnly ? "WIPE" : "FILL")} ({sw.ElapsedMilliseconds} ms) --- " + (k >= 0 ? w._report.Substring(k) : w._report);
        }
        finally
        {
            AutoZone = null;
            DestroyImmediate(w);
            EditorPrefs.SetString(PrefKey, saved);
        }
    }
    private Settings S = new Settings();
    private Vector2 _scroll;
    private string _report = "";

    // preview result
    private List<Vector3> _dirs;               // stand centres (sphere directions)
    private List<float> _radii, _dens;         // per stand (adaptive mode varies them)
    private float _areaM2;
    private bool _previewValid;
    private Func<Vector2, bool> _regionTest;   // preview's fill region (zone + faded edge strips), for clearing
    private Rect _regionBounds;

    private void OnEnable()
    {
        try { var j = EditorPrefs.GetString(PrefKey, ""); if (!string.IsNullOrEmpty(j)) S = JsonUtility.FromJson<Settings>(j) ?? new Settings(); }
        catch { S = new Settings(); }
        SceneView.duringSceneGui += OnSceneGUI;
    }

    private void OnDisable()
    {
        EditorPrefs.SetString(PrefKey, JsonUtility.ToJson(S));
        SceneView.duringSceneGui -= OnSceneGUI;
        SceneView.RepaintAll();
    }

    private static CubeSphereAtlas Atlas()
    {
        var a = FindFirstObjectByType<CubeSphereAuthoring>();
        return a != null ? a.GetAtlas(true) : null;
    }

    // ═══════════════════════════════ GUI ═══════════════════════════════

    private void OnGUI()
    {
        var db = ZoneOverlay.Database;
        var atlas = Atlas();
        if (db == null || atlas == null)
        {
            EditorGUILayout.HelpBox(db == null ? "No zone database (open the Zone Planner once)." : "No CubeSphereAuthoring in the open scene.", MessageType.Warning);
            return;
        }

        _scroll = EditorGUILayout.BeginScrollView(_scroll);
        EditorGUI.BeginChangeCheck();

        // Area
        EditorGUILayout.LabelField("Area", EditorStyles.boldLabel);
        var areaNames = new List<string>();
        foreach (var z in db.zones) if (!db.IsLine(z) && z.points.Count >= 3) areaNames.Add(z.name);
        if (areaNames.Count == 0) { EditorGUILayout.HelpBox("Draw an area zone in the Zone Planner first.", MessageType.Info); EditorGUILayout.EndScrollView(); return; }
        int zi = Mathf.Max(0, areaNames.IndexOf(S.zone));
        S.zone = areaNames[EditorGUILayout.Popup("Fill zone", zi, areaNames.ToArray())];
        for (int i = 0; i < S.exclude.Count; i++)
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("  excluding", S.exclude[i]);
                if (GUILayout.Button("X", GUILayout.Width(22))) { S.exclude.RemoveAt(i); _previewValid = false; GUIUtility.ExitGUI(); }
            }
        var exNames = new List<string> { "Exclude a zone (holes: fields, lakes, towns, roads, rivers)…" };
        foreach (var n in areaNames) if (n != S.zone && !S.exclude.Contains(n)) exNames.Add(n);
        bool anyLineExcluded = false;
        foreach (var z in db.zones)
            if (db.IsLine(z) && z.points.Count >= 2)
            {
                if (S.exclude.Contains(z.name)) anyLineExcluded = true;
                else if (!exNames.Contains(z.name)) exNames.Add(z.name);
            }
        int ex = EditorGUILayout.Popup(" ", 0, exNames.ToArray());
        if (ex > 0) S.exclude.Add(exNames[ex]);
        if (anyLineExcluded)
            S.lineClearance = Mathf.Max(0f, EditorGUILayout.FloatField(new GUIContent("Line clearance (m)",
                "Excluded roads/rivers remove a strip of their width (Zone Planner) plus this much on each side. " +
                "Stands spill 'radius' past their centre, so clearance ≈ radius keeps trees off the road."), S.lineClearance));
        S.borderInset = Mathf.Max(0f, EditorGUILayout.FloatField(new GUIContent("Border inset (m)",
            "Stand centres stay this far inside the zone border. Stands still reach 'radius' past their centre, " +
            "so inset ≈ radius keeps trees inside the zone; 0 lets the forest edge spill a little past it."), S.borderInset));

        // Mode
        EditorGUILayout.Space();
        S.mode = EditorGUILayout.Popup(new GUIContent("Mode",
            "Uniform: one stand size everywhere.\n" +
            "Adaptive: biggest stands where there's room, halving towards the edges of the allowed area " +
            "(zone, holes, textures, objects, sea, slope), single trees in what's left. Density is evened out per stand."),
            S.mode, new[] { "Uniform stands", "Adaptive (multi-scale)" });

        // Prototype
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Trees", EditorStyles.boldLabel);
        var protoNames = UnityPrototypeNames(atlas);
        if (protoNames.Length == 0) { EditorGUILayout.HelpBox("The terrains have no tree prototypes.", MessageType.Warning); EditorGUILayout.EndScrollView(); return; }
        S.unityProto = Mathf.Clamp(S.unityProto, 0, protoNames.Length - 1);
        S.unityProto = EditorGUILayout.Popup(new GUIContent("Prototype", "Unity terrain tree prototype (use your 'stand' prototypes)."), S.unityProto, protoNames);
        MixGUI();

        // Blotches
        S.spacing = Mathf.Max(1f, EditorGUILayout.FloatField(new GUIContent("Stand spacing (m)",
            "Minimum distance between stand centres — the duplicate remover's rule (minDistance × 2). " +
            "Every point ends up within about this distance of a centre."), S.spacing));
        S.radius = Mathf.Clamp(EditorGUILayout.FloatField(new GUIContent("Blotch radius (m)", "Stand radius. ≥ 1.2 × spacing gives full coverage."), S.radius), 0f, 63.75f);
        if (_previewValid && _neededRadius > 0f && S.radius < _neededRadius)
            EditorGUILayout.HelpBox($"Measured: radius {S.radius:F1} m leaves {(1f - _coverage) * 100f:F1}% of the land uncovered. " +
                                    $"Use at least {Mathf.Ceil(_neededRadius * 4f) / 4f:F2} m (≈ {_neededRadius / S.spacing:F2} × spacing) for full coverage.", MessageType.Warning);
        else if (!_previewValid && S.radius < S.spacing * 1.3f)
            EditorGUILayout.HelpBox($"Radius below ~1.3 × spacing ({S.spacing * 1.3f:F1} m) may leave gaps. Preview measures the exact value.", MessageType.Warning);
        if (S.mode == 1)
        {
            S.minRadius = Mathf.Clamp(EditorGUILayout.FloatField(new GUIContent("Smallest stand radius (m)",
                "Stand sizes halve from the blotch radius down to this; below it, single trees."), S.minRadius), 0.5f, S.radius);
            S.tolerance = Mathf.Max(0f, EditorGUILayout.FloatField(new GUIContent("Contour tolerance (m)",
                "How far a stand may reach past the allowed area. Smaller = tighter edges, more small stands."), S.tolerance));
            S.singles = EditorGUILayout.Toggle(new GUIContent("Single trees in gaps", "Fill what even the smallest stand can't reach."), S.singles);
            S.cellSize = Mathf.Clamp(EditorGUILayout.FloatField(new GUIContent("Mask cell (m)", "Resolution of the allowed-area map. 2 m is plenty; 1 m for very fine edges (slower)."), S.cellSize), 0.5f, 10f);
            S.densityMode = 1;
        }
        S.densityMode = EditorGUILayout.Popup(new GUIContent("Density", "Per blotch: what each stand gets.\n" +
            "Target forest density: the final trees/m² (overlaps included); per-blotch density is worked out from the actual overlap."),
            S.densityMode, new[] { "Per blotch", "Target forest density" });
        if (S.densityMode == 0) S.blotchDensity = Mathf.Max(0f, EditorGUILayout.FloatField("  Blotch density (/m²)", S.blotchDensity));
        else S.forestDensity = Mathf.Max(0f, EditorGUILayout.FloatField(new GUIContent("  Forest density (/m²)", "0.09 ≈ 3.3 m between trees, 0.06 ≈ 4 m, 0.12 ≈ 2.9 m."), S.forestDensity));
        using (new EditorGUILayout.HorizontalScope())
        {
            S.heightScale = Mathf.Max(0.01f, EditorGUILayout.FloatField("Height / width scale", S.heightScale));
            S.widthScale = Mathf.Max(0.01f, EditorGUILayout.FloatField(S.widthScale, GUILayout.Width(60)));
        }
        if (S.mode == 1) S.writeMode = 0;                   // every stand has its own radius / density
        using (new EditorGUI.DisabledScope(S.mode == 1))
        S.writeMode = EditorGUILayout.Popup(new GUIContent("Store radius/density as",
            "Per-tree overrides: like Mass Override (works with any prototype).\n" +
            "Prototype default: one setting for every tree of this prototype, no override entries (best for dedicated stand prototypes)."),
            S.writeMode, new[] { "Per-tree overrides", "Prototype default" });

        // Filters
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Where", EditorStyles.boldLabel);
        S.minY = EditorGUILayout.FloatField(new GUIContent("Above (world Y)", "Centres below this are skipped (sea level 1000)."), S.minY);
        S.keepOnLand = EditorGUILayout.Toggle(new GUIContent("Keep stands on land", "Also skip centres whose stand would reach over the sea (8 points at 0.8 × radius)."), S.keepOnLand);
        S.maxY = EditorGUILayout.FloatField(new GUIContent("Treeline (world Y, 0 = off)"), S.maxY);
        S.maxSlope = Mathf.Clamp(EditorGUILayout.FloatField(new GUIContent("Max slope (°, 0 = off)"), S.maxSlope), 0f, 90f);
        TextureFilterGUI(atlas);
        S.objectClearance = Mathf.Max(0f, EditorGUILayout.FloatField(new GUIContent("Clear of map objects (m, 0 = off)",
            "No trees within this distance of placed map objects (houses, fences, props). Adaptive mode fits stands around them."), S.objectClearance));
        if (S.mode == 1)
            EditorGUILayout.HelpBox("Adaptive mode doesn't space around existing trees — tick 'Clear existing first' when refilling an area.", MessageType.None);
        using (new EditorGUI.DisabledScope(S.mode == 1))
        S.avoidExisting = EditorGUILayout.Toggle(new GUIContent("Keep spacing from existing", "Existing trees of this prototype count as centres (refill / extend without doubling)."), S.avoidExisting);
        using (new EditorGUILayout.HorizontalScope())
        {
            S.clearExisting = EditorGUILayout.Toggle(new GUIContent("Clear existing first", "Removes this prototype's trees inside the fill area " +
                "(zone + faded edge strips, not excluded zones) before filling."), S.clearExisting);
            S.clearAll = EditorGUILayout.ToggleLeft(new GUIContent("Clear ALL prototypes", "Removes EVERY prototype's trees inside the zone itself " +
                "(not the edge strips, not excluded zones): grass, crops, hand-placed trees, other stands. Asks before filling."), S.clearAll, GUILayout.Width(160));
        }
        if (S.clearAll) EditorGUILayout.HelpBox("Clear ALL removes every tree of every prototype inside this zone before filling (you'll be asked to confirm).", MessageType.Warning);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Edges (adaptive mode)", EditorStyles.boldLabel);
        var rulesAsset = FindRules();
        using (new EditorGUILayout.HorizontalScope())
        {
            S.edgeFade = EditorGUILayout.Toggle(new GUIContent("Edge fade", "Cross-fade stitched edges (and edges towards nothing that a rule asks for) " +
                "per the Zone Edge Rules asset: stands thin out across a band and reach past the border, so neighbouring forests interleave."), S.edgeFade);
            if (rulesAsset == null && GUILayout.Button("Create rules asset", GUILayout.Width(140)))
            {
                rulesAsset = ScriptableObject.CreateInstance<ZoneEdgeRules>();
                AssetDatabase.CreateAsset(rulesAsset, "Assets/Scripts/STPTME/ZoneEdgeRules.asset");
                AssetDatabase.SaveAssets();
            }
            if (rulesAsset != null && GUILayout.Button("Select rules", GUILayout.Width(100))) Selection.activeObject = rulesAsset;
        }
        if (S.edgeFade && rulesAsset == null) EditorGUILayout.HelpBox("No Zone Edge Rules asset: edges stay hard until you create one.", MessageType.Info);
        S.edgeBandOnly = EditorGUILayout.Toggle(new GUIContent("Edge band only", "Fill ONLY the faded edge bands of this zone (weight peaks on the border): " +
            "for edge mixes such as lemons on the Oak | Birch edge. Use a separate carrier prototype."), S.edgeBandOnly);
        if (S.edgeBandOnly)
            S.edgeBandNeighbour = EditorGUILayout.TextField(new GUIContent("  only towards", "Zone key across the edge (\"Forest/Birch\", \"Forest\"); " +
                "\"nothing\" = edges with no zone across; empty = every faded edge."), S.edgeBandNeighbour);
        S.seed = EditorGUILayout.IntField("Random seed", S.seed);

        if (EditorGUI.EndChangeCheck()) { _previewValid = false; EditorPrefs.SetString(PrefKey, JsonUtility.ToJson(S)); }

        EditorGUILayout.Space();
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("Preview", GUILayout.Height(28))) { if (S.mode == 1) PreviewAdaptive(db, atlas); else Preview(db, atlas); }
            using (new EditorGUI.DisabledScope(!_previewValid))
                if (GUILayout.Button("Fill", GUILayout.Height(28))) Fill(db, atlas);
            if (GUILayout.Button("Clear preview", GUILayout.Width(100), GUILayout.Height(28))) { _previewValid = false; _dirs = null; _radii = null; _dens = null; _report = ""; SceneView.RepaintAll(); }
        }
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button(new GUIContent("Verify overrides", "Counts this prototype's trees (whole planet) that the bake would find no override / default for."))) VerifyOverrides(atlas, false);
            if (GUILayout.Button(new GUIContent("Repair missing", "Writes overrides with the current stand settings for this prototype's trees that have none."))) VerifyOverrides(atlas, true);
        }
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button(new GUIContent("Count orphan overrides", "Overrides whose tree no longer exists (removed by brush, " +
                "duplicate-removal tools, refills...). Read-only."))) PruneOrphans(atlas, false);
            if (GUILayout.Button(new GUIContent("Prune orphan overrides", "Deletes those overrides and saves the database. " +
                "A backup of the data file goes to Library/ first. Tiles that aren't loaded are never touched."))) PruneOrphans(atlas, true);
        }
        ProbeGUI(db, atlas);
        if (!string.IsNullOrEmpty(_report)) EditorGUILayout.HelpBox(_report, MessageType.Info);
        EditorGUILayout.EndScrollView();
    }

    private static string[] UnityPrototypeNames(CubeSphereAtlas atlas)
    {
        for (int f = 0; f < 6; f++)
            if (atlas.faces[f].valid)
            {
                var protos = atlas.faces[f].terrains[0].terrainData.treePrototypes;
                var names = new string[protos.Length];
                for (int i = 0; i < protos.Length; i++) names[i] = $"{i}: {(protos[i].prefab != null ? protos[i].prefab.name : "(none)")}";
                return names;
            }
        return Array.Empty<string>();
    }

    // ═══════════════════════════════ geometry ═══════════════════════════════

    /// <summary>Plane around the fill zone: gnomonic projection at its centroid, in metres.</summary>
    private sealed class Plane
    {
        public readonly Vector3 c, t1, t2;
        public readonly float R;
        public Plane(Vector3 centre, float radius)
        {
            c = centre.normalized; R = radius;
            t1 = Vector3.Cross(c, Mathf.Abs(c.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
            t2 = Vector3.Cross(c, t1);
        }
        public bool Project(Vector3 d, out Vector2 p)
        {
            float k = Vector3.Dot(d, c);
            if (k <= 0.05f) { p = default; return false; }
            Vector3 q = d / k;
            p = new Vector2(Vector3.Dot(q, t1), Vector3.Dot(q, t2)) * R;
            return true;
        }
        public Vector3 Unproject(Vector2 p) => (c + (t1 * p.x + t2 * p.y) / R).normalized;
    }

    private sealed class Poly
    {
        public readonly Vector2[] v;
        public readonly Rect bounds;
        public Poly(Vector2[] pts)
        {
            v = pts;
            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
            foreach (var p in pts) { x0 = Mathf.Min(x0, p.x); y0 = Mathf.Min(y0, p.y); x1 = Mathf.Max(x1, p.x); y1 = Mathf.Max(y1, p.y); }
            bounds = Rect.MinMaxRect(x0, y0, x1, y1);
        }
        public bool Contains(Vector2 p)
        {
            if (!bounds.Contains(p)) return false;
            bool inside = false;
            Vector2 a = v[v.Length - 1];
            for (int i = 0; i < v.Length; i++)
            {
                Vector2 b = v[i];
                if ((b.y > p.y) != (a.y > p.y) && p.x < (a.x - b.x) * (p.y - b.y) / (a.y - b.y) + b.x) inside = !inside;
                a = b;
            }
            return inside;
        }
        public float EdgeDistance(Vector2 p)
        {
            float best = float.MaxValue;
            Vector2 a = v[v.Length - 1];
            for (int i = 0; i < v.Length; i++)
            {
                Vector2 b = v[i], ab = b - a;
                float t = ab.sqrMagnitude > 0f ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
                best = Mathf.Min(best, (a + ab * t - p).sqrMagnitude);
                a = b;
            }
            return Mathf.Sqrt(best);
        }
        public float Area()
        {
            double s = 0; Vector2 a = v[v.Length - 1];
            foreach (var b in v) { s += (double)a.x * b.y - (double)b.x * a.y; a = b; }
            return (float)Math.Abs(s * 0.5);
        }
    }

    private static bool HeightAt(CubeSphereAtlas atlas, Vector3 d, out float worldY, out float slopeDeg)
    {
        worldY = 0f; slopeDeg = 0f;
        if (!atlas.DirToFlat(d, out int f, out Vector2 xz)) return false;
        var t = atlas.TerrainAt(f, xz.x, xz.y);
        if (t == null) return false;
        var td = t.terrainData;
        Vector3 p = t.GetPosition(), s = td.size;
        float u = Mathf.Clamp01((xz.x - p.x) / s.x), v = Mathf.Clamp01((xz.y - p.z) / s.z);
        worldY = p.y + td.GetInterpolatedHeight(u, v);
        slopeDeg = td.GetSteepness(u, v);
        return true;
    }

    // ═══════════════════════════════ preview ═══════════════════════════════

    private void Preview(ZoneDatabase db, CubeSphereAtlas atlas)
    {
        var sw = Stopwatch.StartNew();
        _previewValid = false; _dirs = null; _regionTest = null;
        var zone = FillZone(db);
        if (zone == null) { _report = "Zone not found."; return; }

        float Rs = atlas.sphereRadius + 1000f;
        var plane = new Plane(ZoneDatabase.Centroid(zone.points), Rs);
        if (!TryPoly(plane, zone.points, out var area)) { _report = "Zone is too large to project (over ~80° across)."; return; }
        var holes = BuildHoles(db, plane);

        float r = S.spacing, r2 = r * r;
        float cell = r / 1.41421356f;
        Rect B = area.bounds;
        int gw = Mathf.CeilToInt(B.width / cell) + 1, gh = Mathf.CeilToInt(B.height / cell) + 1;
        if ((long)gw * gh > 60_000_000L) { _report = "Area too large for this spacing (grid over 60 M cells)."; return; }
        var grid = new int[gw * gh];                // 0 = empty, >0 = index+1 into pts
        var pts = new List<Vector2>();
        var isNew = new List<bool>();

        int GX(float x) => Mathf.Clamp((int)((x - B.xMin) / cell), 0, gw - 1);
        int GY(float y) => Mathf.Clamp((int)((y - B.yMin) / cell), 0, gh - 1);

        bool Free(Vector2 p)
        {
            int cx = GX(p.x), cy = GY(p.y);
            for (int y = Mathf.Max(0, cy - 2); y <= Mathf.Min(gh - 1, cy + 2); y++)
                for (int x = Mathf.Max(0, cx - 2); x <= Mathf.Min(gw - 1, cx + 2); x++)
                {
                    int k = grid[y * gw + x];
                    if (k > 0 && (pts[k - 1] - p).sqrMagnitude < r2) return false;
                }
            return true;
        }

        void Add(Vector2 p, bool fresh)
        {
            pts.Add(p); isNew.Add(fresh);
            int idx = GY(p.y) * gw + GX(p.x);
            if (grid[idx] == 0) grid[idx] = pts.Count;   // one per cell is enough at cell = r/√2
        }

        int rejSea = 0, rejSlope = 0, rejHigh = 0;
        bool Valid(Vector2 p)
        {
            if (!area.Contains(p)) return false;
            foreach (var h in holes) if (h.Contains(p)) return false;
            if (S.borderInset > 0f && area.EdgeDistance(p) < S.borderInset) return false;
            var d = plane.Unproject(p);
            if (!HeightAt(atlas, d, out float y, out float slope) || y <= S.minY) { rejSea++; return false; }
            if (S.maxY > 0f && y > S.maxY) { rejHigh++; return false; }
            if (S.maxSlope > 0f && slope > S.maxSlope) { rejSlope++; return false; }
            if (S.keepOnLand && S.radius > 0f)
                for (int k = 0; k < 8; k++)
                {
                    float a = k * Mathf.PI / 4f;
                    var q = p + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * (S.radius * 0.8f);
                    if (!HeightAt(atlas, plane.Unproject(q), out float yq, out _) || yq <= S.minY) { rejSea++; return false; }
                }
            return true;
        }

        // Existing trees of this prototype act as fixed centres.
        int existing = 0;
        if (S.avoidExisting && !S.clearExisting)
            foreach (var (t, f) in TerrainsNear(atlas, plane, B))
            {
                var td = t.terrainData; Vector3 tp = t.GetPosition(), sz = td.size;
                foreach (var tr in td.treeInstances)
                {
                    if (tr.prototypeIndex != S.unityProto) continue;
                    var d = atlas.FlatToDir(f, tp.x + tr.position.x * sz.x, tp.z + tr.position.z * sz.z);
                    if (!plane.Project(d, out var p) || !B.Contains(p)) continue;
                    Add(p, false); existing++;
                }
            }

        var rng = new Random(S.seed);
        float zoneArea = area.Area();
        long darts = (long)Mathf.Min(8_000_000f, zoneArea / r2 * 30f);
        try
        {
            for (long i = 0; i < darts; i++)
            {
                if ((i & 0x3FFF) == 0 && EditorUtility.DisplayCancelableProgressBar("Forest Fill", $"Scattering stand centres… {pts.Count:N0}", i / (float)darts))
                { _report = "Cancelled."; return; }
                var p = new Vector2(B.xMin + (float)rng.NextDouble() * B.width, B.yMin + (float)rng.NextDouble() * B.height);
                if (!Free(p) || !Valid(p)) continue;
                Add(p, true);
            }
            // Gap fill: try every point of a fine lattice, so no hole fits another centre.
            float step = r / 3f;
            for (float y = B.yMin + step * 0.5f; y < B.yMax; y += step)
            {
                EditorUtility.DisplayProgressBar("Forest Fill", "Filling gaps…", (y - B.yMin) / B.height);
                for (float x = B.xMin + step * 0.5f; x < B.xMax; x += step)
                {
                    var p = new Vector2(x + ((float)rng.NextDouble() - 0.5f) * step * 0.5f, y + ((float)rng.NextDouble() - 0.5f) * step * 0.5f);
                    if (Free(p) && Valid(p)) Add(p, true);
                }
            }
        }
        finally { EditorUtility.ClearProgressBar(); }

        _dirs = new List<Vector3>();
        for (int i = 0; i < pts.Count; i++) if (isNew[i]) _dirs.Add(plane.Unproject(pts[i]));

        // ── Measured coverage: random points on fillable land → distance to the nearest centre ──
        var gaps = new List<float>();
        int search = Mathf.CeilToInt(3f * r / cell);
        for (int tries = 0; tries < 200_000 && gaps.Count < 20_000; tries++)
        {
            var p = new Vector2(B.xMin + (float)rng.NextDouble() * B.width, B.yMin + (float)rng.NextDouble() * B.height);
            if (!area.Contains(p)) continue;
            bool inHole = false; foreach (var h in holes) if (h.Contains(p)) { inHole = true; break; }
            if (inHole) continue;
            if (!HeightAt(atlas, plane.Unproject(p), out float yy, out _) || yy <= S.minY) continue;   // sea isn't meant to be covered
            int cx = GX(p.x), cy = GY(p.y);
            float best = float.MaxValue;
            for (int y = Mathf.Max(0, cy - search); y <= Mathf.Min(gh - 1, cy + search); y++)
                for (int x = Mathf.Max(0, cx - search); x <= Mathf.Min(gw - 1, cx + search); x++)
                {
                    int k = grid[y * gw + x];
                    if (k > 0) best = Mathf.Min(best, (pts[k - 1] - p).sqrMagnitude);
                }
            gaps.Add(Mathf.Sqrt(best));
        }
        gaps.Sort();
        _coverage = 1f; _neededRadius = 0f;
        if (gaps.Count > 0)
        {
            int under = gaps.BinarySearch(S.radius); if (under < 0) under = ~under;
            _coverage = under / (float)gaps.Count;
            _neededRadius = gaps[Mathf.Min(gaps.Count - 1, (int)(gaps.Count * 0.999f))];     // 99.9% of land covered
            _maxGap = gaps[gaps.Count - 1];
        }
        _areaM2 = Mathf.Max(1f, FreeArea(area, holes));
        _previewValid = _dirs.Count > 0;

        // Overlap: how many stands cover an average point (all centres incl. existing, over the filled area).
        float covered = pts.Count * Mathf.PI * S.radius * S.radius;
        float overlap = covered / _areaM2;
        float perBlotch = S.radius < 0.01f ? 1f                                   // single trees: (radius 0, density 1)
                        : S.densityMode == 0 ? S.blotchDensity : (overlap > 0f ? S.forestDensity / overlap : 0f);
        float stored = BlotchStored(perBlotch);
        _perBlotchDensity = stored;
        _radii = new List<float>(_dirs.Count); _dens = new List<float>(_dirs.Count);
        for (int i = 0; i < _dirs.Count; i++) { _radii.Add(S.radius); _dens.Add(stored); }
        int treesPer = S.radius < 0.01f ? 1 : Mathf.CeilToInt(stored * Mathf.PI * S.radius * S.radius);
        _report =
            $"{_dirs.Count:N0} new stand centres in '{zone.name}' ({_areaM2 / 1e6f:F2} km² after holes)" +
            (existing > 0 ? $", spaced around {existing:N0} existing" : "") + ".\n" +
            $"Average overlap: {overlap:F2} stands per point → per-blotch density {stored:F4}/m² " +
            $"(≈{treesPer} trees per stand) → forest ≈ {overlap * stored:F3} trees/m² (≈{1f / Mathf.Sqrt(Mathf.Max(1e-6f, overlap * stored)):F1} m apart).\n" +
            $"≈ {_dirs.Count * (long)treesPer:N0} trees from {_dirs.Count:N0} blotches ({_dirs.Count * 20L / 1024f / 1024f:F1} MB of blotch VRAM).\n" +
            $"Measured coverage at radius {S.radius:F1} m: {_coverage * 100f:F2}% of the land " +
            $"(farthest point from any centre {_maxGap:F1} m; radius for 99.9%: {_neededRadius:F1} m" +
            (S.borderInset > 0f ? ", border inset strip included" : "") + ").\n" +
            $"Skipped: sea {rejSea:N0}, treeline {rejHigh:N0}, slope {rejSlope:N0} (candidate tests). {sw.Elapsed.TotalSeconds:F1} s.";
        SceneView.RepaintAll();
    }

    private float _perBlotchDensity;
    private float _coverage = 1f, _neededRadius, _maxGap;

    /// <summary>The density value BlotchData will actually store (fine quantisation).</summary>
    private static float BlotchStored(float d)
    {
        CustomTypes.BlotchData.EncodeDensity(d, out uint q, out uint sh);
        return q * 0.5f / (1 << (2 * (int)sh));   // mirrors BlotchData.DecodeDensity (0.5 / 4^shift)
    }

    /// <summary>Something excluded from the fill: an area zone (polygon) or a line zone (road, river) as a
    /// strip of half its width plus the line clearance on each side. Same projection as the fill zone
    /// (gnomonic keeps the great-circle segments straight, so the strip is exact).</summary>
    private sealed class Hole
    {
        private readonly Poly _poly;
        private readonly Vector2[] _line;
        private readonly float _half, _half2;
        public readonly Rect bounds;

        public Hole(Poly poly) { _poly = poly; bounds = poly.bounds; }
        public Hole(Vector2[] line, float halfWidth)
        {
            _line = line; _half = halfWidth; _half2 = halfWidth * halfWidth;
            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
            foreach (var p in line) { x0 = Mathf.Min(x0, p.x); y0 = Mathf.Min(y0, p.y); x1 = Mathf.Max(x1, p.x); y1 = Mathf.Max(y1, p.y); }
            bounds = Rect.MinMaxRect(x0 - halfWidth, y0 - halfWidth, x1 + halfWidth, y1 + halfWidth);
        }

        public bool Contains(Vector2 p)
        {
            if (_poly != null) return _poly.Contains(p);
            if (!bounds.Contains(p)) return false;
            for (int i = 0; i + 1 < _line.Length; i++)
            {
                Vector2 a = _line[i], ab = _line[i + 1] - a;
                float t = ab.sqrMagnitude > 0f ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
                if ((a + ab * t - p).sqrMagnitude <= _half2) return true;
            }
            return false;
        }
    }

    /// <summary>The zone an exclude-list name means. Names can be shared (a City and the State of the same
    /// name, e.g. Porktown): then the authoring zone wins, never a Runtime area such as a whole state.</summary>
    private static ZoneDatabase.Zone FindExcluded(ZoneDatabase db, string name)
    {
        ZoneDatabase.Zone first = null;
        foreach (var q in db.zones)
        {
            if (q.name != name) continue;
            if (!db.IsRuntime(q)) return q;
            first ??= q;
        }
        return first;
    }

    /// <summary>All excluded zones (areas and lines) projected onto the fill zone's plane.</summary>
    private List<Hole> BuildHoles(ZoneDatabase db, Plane plane)
    {
        var holes = new List<Hole>();
        foreach (var n in S.exclude)
        {
            var z = FindExcluded(db, n);
            if (z == null) continue;
            if (db.IsLine(z))
            {
                if (z.points.Count < 2) continue;
                var v = new Vector2[z.points.Count];
                bool ok = true;
                for (int i = 0; i < v.Length && ok; i++) ok = plane.Project(z.points[i], out v[i]);
                if (ok) holes.Add(new Hole(v, db.WidthOf(z) * 0.5f + S.lineClearance));
            }
            else if (z.points.Count >= 3 && TryPoly(plane, z.points, out var h)) holes.Add(new Hole(h));
        }
        return holes;
    }

    /// <summary>Area of the zone minus the holes (only the parts of holes that overlap it), by sampling
    /// a 512×512 grid over the zone's bounds.</summary>
    private static float FreeArea(Poly area, List<Hole> holes)
    {
        const int N = 512;
        Rect B = area.bounds;
        float dx = B.width / N, dy = B.height / N;
        long free = 0;
        var near = new List<Hole>();
        foreach (var h in holes) if (h.bounds.Overlaps(B)) near.Add(h);
        for (int y = 0; y < N; y++)
            for (int x = 0; x < N; x++)
            {
                var p = new Vector2(B.xMin + (x + 0.5f) * dx, B.yMin + (y + 0.5f) * dy);
                if (!area.Contains(p)) continue;
                bool hole = false;
                foreach (var h in near) if (h.Contains(p)) { hole = true; break; }
                if (!hole) free++;
            }
        return free * dx * dy;
    }

    private static bool TryPoly(Plane plane, List<Vector3> pts, out Poly poly)
    {
        var v = new Vector2[pts.Count];
        for (int i = 0; i < pts.Count; i++)
            if (!plane.Project(pts[i], out v[i])) { poly = null; return false; }
        poly = new Poly(v);
        return true;
    }

    private static IEnumerable<(Terrain t, int f)> TerrainsNear(CubeSphereAtlas atlas, Plane plane, Rect B)
    {
        Rect grown = Rect.MinMaxRect(B.xMin - 200f, B.yMin - 200f, B.xMax + 200f, B.yMax + 200f);
        for (int f = 0; f < 6; f++)
        {
            if (!atlas.faces[f].valid) continue;
            foreach (var t in atlas.faces[f].terrains)
            {
                Vector3 tp = t.GetPosition(), sz = t.terrainData.size;
                // Bounding box of the tile projected onto the plane (7×7 samples) against the grown region: a zone
                // can lie between a big tile's corner / mid samples, so a point test alone misses tiles.
                bool near = false, any = false;
                float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
                for (int k = 0; k < 49; k++)
                {
                    var d = atlas.FlatToDir(f, tp.x + (k % 7) / 6f * sz.x, tp.z + (k / 7) / 6f * sz.z);
                    if (!plane.Project(d, out var p)) continue;
                    any = true;
                    x0 = Mathf.Min(x0, p.x); y0 = Mathf.Min(y0, p.y); x1 = Mathf.Max(x1, p.x); y1 = Mathf.Max(y1, p.y);
                }
                if (any) near = Rect.MinMaxRect(x0, y0, x1, y1).Overlaps(grown);
                if (!near)
                {   // zone may sit entirely inside one big tile: test the zone centre
                    atlas.DirToFlat(plane.c, out int fc, out Vector2 cxz);
                    near = fc == f && cxz.x >= tp.x && cxz.x <= tp.x + sz.x && cxz.y >= tp.z && cxz.y <= tp.z + sz.z;
                }
                if (near) yield return (t, f);
            }
        }
    }

    // ═══════════════════════════════ texture filter ═══════════════════════════════

    private void TextureFilterGUI(CubeSphereAtlas atlas)
    {
        var layers = new List<TerrainLayer>();
        for (int f = 0; f < 6; f++)
            if (atlas.faces[f].valid)
                foreach (var t in atlas.faces[f].terrains)
                    foreach (var l in t.terrainData.terrainLayers)
                        if (l != null && !layers.Contains(l)) layers.Add(l);
        EditorGUILayout.LabelField(new GUIContent("Only on textures", "Trees only where these terrain layers together weigh at least the threshold " +
            "(e.g. grass + snow, never sand). None ticked = any texture."), EditorStyles.miniBoldLabel);
        using (new EditorGUILayout.HorizontalScope())
        {
            GUILayout.Space(12);
            using (new EditorGUILayout.VerticalScope())
            {
                foreach (var l in layers)
                {
                    string g = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(l));
                    bool on = S.textureGuids.Contains(g);
                    bool now = EditorGUILayout.ToggleLeft(l.name, on);
                    if (now && !on) S.textureGuids.Add(g);
                    if (!now && on) S.textureGuids.Remove(g);
                }
                if (S.textureGuids.Count > 0)
                {
                    S.textureThreshold = EditorGUILayout.Slider(new GUIContent("Threshold", "Combined weight of the ticked layers needed (0.5 = they dominate)."), S.textureThreshold, 0.05f, 1f);
                    S.textureFade = EditorGUILayout.Toggle(new GUIContent("Texture edge rules", "Adaptive mode: apply the Zone Edge Rules asset's texture rules " +
                        "(fade INTO e.g. snow over N m, keep a margin from e.g. sand, sharp elsewhere)."), S.textureFade);
                }
            }
        }
    }

    /// <summary>Per terrain: combined weight of the allowed layers on its alphamap (computed once).</summary>
    private sealed class TextureMask
    {
        private readonly HashSet<TerrainLayer> _allowed = new HashSet<TerrainLayer>();
        private readonly Dictionary<Terrain, (float[,] w, int res)> _cache = new Dictionary<Terrain, (float[,], int)>();
        public bool Active => _allowed.Count > 0;

        public TextureMask(List<string> guids)
        {
            foreach (var g in guids)
            {
                var l = AssetDatabase.LoadAssetAtPath<TerrainLayer>(AssetDatabase.GUIDToAssetPath(g));
                if (l != null) _allowed.Add(l);
            }
        }

        private readonly Dictionary<(Terrain, TerrainLayer), (float[,] w, int res)> _layerCache = new Dictionary<(Terrain, TerrainLayer), (float[,], int)>();

        /// <summary>Weight of one layer at (u, v) on terrain t (0 if the terrain doesn't use it).</summary>
        public float LayerWeight(Terrain t, float u, float v, TerrainLayer layer)
        {
            if (layer == null) return 0f;
            if (!_layerCache.TryGetValue((t, layer), out var c))
            {
                var td = t.terrainData;
                int res = td.alphamapResolution, li = -1;
                var layers = td.terrainLayers;
                for (int i = 0; i < layers.Length; i++) if (layers[i] == layer) { li = i; break; }
                float[,] w = null;
                if (li >= 0)
                {
                    var a = td.GetAlphamaps(0, 0, res, res);
                    w = new float[res, res];
                    for (int y = 0; y < res; y++) for (int x = 0; x < res; x++) w[y, x] = a[y, x, li];
                }
                c = (w, res);
                _layerCache[(t, layer)] = c;
            }
            if (c.w == null) return 0f;
            int px = Mathf.Clamp((int)(u * c.res), 0, c.res - 1), pz = Mathf.Clamp((int)(v * c.res), 0, c.res - 1);
            return c.w[pz, px];
        }

        public bool Allows(TerrainLayer l) => l != null && _allowed.Contains(l);

        public float Weight(Terrain t, float u, float v)
        {
            if (!Active) return 1f;
            if (!_cache.TryGetValue(t, out var c))
            {
                var td = t.terrainData;
                int res = td.alphamapResolution;
                var layers = td.terrainLayers;
                var idx = new List<int>();
                for (int i = 0; i < layers.Length; i++) if (layers[i] != null && _allowed.Contains(layers[i])) idx.Add(i);
                var w = new float[res, res];
                if (idx.Count > 0)
                {
                    var a = td.GetAlphamaps(0, 0, res, res);
                    for (int y = 0; y < res; y++)
                        for (int x = 0; x < res; x++)
                        {
                            float s = 0f;
                            foreach (int i in idx) s += a[y, x, i];
                            w[y, x] = s;
                        }
                }
                c = (w, res);
                _cache[t] = c;
            }
            int px = Mathf.Clamp((int)(u * c.res), 0, c.res - 1), pz = Mathf.Clamp((int)(v * c.res), 0, c.res - 1);
            return c.w[pz, px];
        }
    }

    // ═══════════════════════════════ adaptive preview ═══════════════════════════════

    /// <summary>
    /// Multi-scale fill. 1) Rasterise where trees are allowed (zone − holes, land, treeline, slope,
    /// textures, object clearance). 2) Distance from every cell to the nearest forbidden cell (exact
    /// Euclidean distance transform). 3) Largest stands first: a stand of radius r may only sit where
    /// that distance ≥ r − tolerance; each smaller size (halving) only starts in cells no bigger stand
    /// covers; single trees fill the rest. 4) Every stand's density = target ÷ its average overlap, so
    /// the forest stays even where sizes meet.
    /// </summary>
    private void PreviewAdaptive(ZoneDatabase db, CubeSphereAtlas atlas)
    {
        var sw = Stopwatch.StartNew();
        _previewValid = false; _dirs = null; _radii = null; _dens = null;
        var zone = FillZone(db);
        if (zone == null) { _report = "Zone not found."; return; }
        float Rs = atlas.sphereRadius + 1000f;
        var plane = new Plane(ZoneDatabase.Centroid(zone.points), Rs);
        if (!TryPoly(plane, zone.points, out var area)) { _report = "Zone is too large to project."; return; }
        var holes = BuildHoles(db, plane);

        // Edge fade: which zone is stitched across each stretch of the border, and its rule's half-width.
        EdgeField edge = null;
        var rules = S.edgeFade || S.edgeBandOnly ? FindRules() : null;
        if (rules != null)
        {
            string selfKey = ZoneKey(db, zone);
            float reach = 0f;
            foreach (var r in rules.rules) if (r != null && r.enabled) reach = Mathf.Max(reach, Mathf.Abs(r.halfWidth));
            reach = Mathf.Max(reach, rules.defaultSameTypeHalfWidth) + rules.stitchTolerance + 10f;
            Rect grownA = Rect.MinMaxRect(area.bounds.xMin - reach, area.bounds.yMin - reach, area.bounds.xMax + reach, area.bounds.yMax + reach);
            var others = new List<(Poly, string, string)>();
            foreach (var z in db.zones)
            {
                if (z == zone || db.IsLine(z) || z.points == null || z.points.Count < 3) continue;
                if (S.exclude.Contains(z.name)) continue;   // excluded zones are handled as soft holes below
                if (!TryPoly(plane, z.points, out var op) || !op.bounds.Overlaps(grownA)) continue;
                others.Add((op, ZoneKey(db, z), z.name));
            }
            edge = new EdgeField(area, selfKey, zone.name, others, rules);
        }
        if (S.edgeBandOnly && (edge == null || edge.maxW <= 0f)) { _report = "Edge band only: this zone has no faded edges (no rules match, or no Zone Edge Rules asset)."; return; }
        bool bandOnly = S.edgeBandOnly; string bandFilter = S.edgeBandNeighbour;
        Func<Vector2, float> zoneWeight = edge != null
            ? (p => edge.Weight(p, bandOnly, bandFilter))
            : (Func<Vector2, float>)(p => area.Contains(p) ? 1f : 0f);

        // Excluded zones: with a matching rule their border fades (w > 0: cross-fade into them, so the
        // excluded zone's own fill can fade out to meet this one) or keeps a margin (w < 0) instead of a
        // hard hole. Without a rule, and for lines (roads, rivers), they stay hard holes as before.
        var softHoles = new List<(Poly poly, float w, Rect reach)>();
        var hardHoles = new List<Hole>();
        {
            var holeRules = rules ?? FindRules();
            string selfKeyH = ZoneKey(db, zone);
            foreach (var nme in S.exclude)
            {
                var z = FindExcluded(db, nme);
                if (z == null) continue;
                if (db.IsLine(z))
                {
                    if (z.points.Count < 2) continue;
                    var lineV = new Vector2[z.points.Count]; bool lineOk = true;
                    for (int li = 0; li < lineV.Length && lineOk; li++) lineOk = plane.Project(z.points[li], out lineV[li]);
                    if (lineOk) hardHoles.Add(new Hole(lineV, db.WidthOf(z) * 0.5f + S.lineClearance));
                    continue;
                }
                if (z.points.Count < 3 || !TryPoly(plane, z.points, out var hp)) continue;
                float hw = holeRules != null && (S.edgeFade || bandOnly)
                    ? holeRules.HalfWidth(selfKeyH, zone.name, ZoneKey(db, z), z.name, false, out _) : 0f;
                if (hw == 0f) { hardHoles.Add(new Hole(hp)); continue; }
                float rr = Mathf.Abs(hw) * (hw < 0f ? 1.5f : 1f);
                var hb = hp.bounds;
                softHoles.Add((hp, hw, Rect.MinMaxRect(hb.xMin - rr, hb.yMin - rr, hb.xMax + rr, hb.yMax + rr)));
            }
        }
        Func<Vector2, float> weightAt = p =>
        {
            float w = zoneWeight(p);
            if (w < 0.02f) return 0f;
            foreach (var h in hardHoles) if (h.Contains(p)) return 0f;
            foreach (var sh in softHoles)
            {
                if (!sh.reach.Contains(p)) continue;
                float d = sh.poly.EdgeDistance(p);
                float sgn = sh.poly.Contains(p) ? d : -d;   // positive inside the excluded zone (= outside our side)
                w *= sh.w > 0f ? (sgn >= sh.w ? 0f : ZoneEdgeRules.Fade(sgn, sh.w)) : ZoneEdgeRules.Fade(sgn, sh.w);
                if (w < 0.02f) return 0f;
            }
            return w;
        };

        float g = S.cellSize;
        Rect B = area.bounds;
        if (edge != null && edge.maxW > 0f)
            B = Rect.MinMaxRect(B.xMin - edge.maxW, B.yMin - edge.maxW, B.xMax + edge.maxW, B.yMax + edge.maxW);

        // Texture edge rules: fade INTO another texture (distance > 0) or keep a margin from it (< 0).
        var texPre = new TextureMask(S.textureGuids);
        var texRules = new List<ZoneEdgeRules.TextureRule>();
        float texDominance = 0.5f;
        if (S.textureFade && texPre.Active)
        {
            var tr = FindRules();
            if (tr != null && tr.textureRules != null)
            {
                texDominance = tr.textureDominance;
                // Per from/to pair only the most specific matching rule counts (zone name > Type/Variant > Type > all),
                // so e.g. one named fir zone can override the general Forest/Fir distance.
                string zKey = ZoneKey(db, zone);
                var bestScore = new Dictionary<(TerrainLayer, TerrainLayer), int>();
                var candidates = new List<(ZoneEdgeRules.TextureRule r, int score)>();
                foreach (var r in tr.textureRules)
                {
                    if (r == null || !r.enabled || r.to == null || texPre.Allows(r.to) || (r.from != null && !texPre.Allows(r.from))) continue;
                    int sc = r.AppliesScore(zKey, zone.name);
                    if (sc < 0) continue;
                    var pair = (r.from, r.to);
                    if (!bestScore.TryGetValue(pair, out int bs) || sc > bs) bestScore[pair] = sc;
                    candidates.Add((r, sc));
                }
                foreach (var (r, sc) in candidates)
                    if (sc == bestScore[(r.from, r.to)] && Mathf.Abs(r.distance) > 0.01f) texRules.Add(r);
            }
        }
        float texMargin = 0f;
        foreach (var r in texRules) if (r.distance < 0f) texMargin = Mathf.Max(texMargin, -r.distance * 1.5f);
        if (texMargin > 0f)   // see the other texture a margin beyond the fill area too (beaches just outside the zone)
            B = Rect.MinMaxRect(B.xMin - texMargin, B.yMin - texMargin, B.xMax + texMargin, B.yMax + texMargin);
        int gw = Mathf.CeilToInt(B.width / g) + 1, gh = Mathf.CeilToInt(B.height / g) + 1;
        long N = (long)gw * gh;
        if (N > 30_000_000L) { _report = $"Mask would be {N / 1e6:F0} M cells — raise 'Mask cell'."; return; }
        Vector2 CellPos(int x, int y) => new Vector2(B.xMin + (x + 0.5f) * g, B.yMin + (y + 0.5f) * g);

        // 1. allowed mask (+ fade weight per cell)
        var allowed = new bool[N];
        var wgt = new float[N];
        var tex = texPre;
        int nAllowed = 0;
        bool useTexRules = texRules.Count > 0;
        bool anyFadeInto = false; foreach (var r in texRules) if (r.distance > 0f) anyFadeInto = true;
        bool[] texOkArr = useTexRules ? new bool[N] : null;
        bool[][] inTo = new bool[texRules.Count][];
        for (int r = 0; r < texRules.Count; r++) inTo[r] = new bool[N];
        try
        {
            for (int y = 0; y < gh; y++)
            {
                if ((y & 31) == 0 && EditorUtility.DisplayCancelableProgressBar("Forest Fill (adaptive)", "Mapping where trees may grow…", y / (float)gh))
                { _report = "Cancelled."; return; }
                for (int x = 0; x < gw; x++)
                {
                    var p = CellPos(x, y);
                    long ci = (long)y * gw + x;
                    float wt = weightAt(p);
                    if (wt < 0.02f && !useTexRules) continue;
                    var d = plane.Unproject(p);
                    if (!atlas.DirToFlat(d, out int f, out Vector2 xz)) continue;
                    var t = atlas.TerrainAt(f, xz.x, xz.y);
                    if (t == null) continue;
                    var td = t.terrainData; Vector3 tp = t.GetPosition(), sz = td.size;
                    float u = Mathf.Clamp01((xz.x - tp.x) / sz.x), v = Mathf.Clamp01((xz.y - tp.z) / sz.z);
                    bool texOk = !tex.Active || tex.Weight(t, u, v) >= S.textureThreshold;
                    if (useTexRules)
                    {   // textures are read everywhere in the grid (also outside the zone): margins see a beach just outside it
                        texOkArr[ci] = texOk;
                        for (int r = 0; r < texRules.Count; r++)
                            if (tex.LayerWeight(t, u, v, texRules[r].to) >= texDominance) inTo[r][ci] = true;
                    }
                    if (wt < 0.02f) continue;   // zone, edge fade and excluded zones (hard or faded) are all in weightAt
                    float wy = tp.y + td.GetInterpolatedHeight(u, v);
                    if (wy <= S.minY || (S.maxY > 0f && wy > S.maxY)) continue;
                    if (S.maxSlope > 0f && td.GetSteepness(u, v) > S.maxSlope) continue;
                    if (!texOk && !anyFadeInto) continue;   // without a fade-into rule a texture cut is sharp, as before
                    allowed[(long)y * gw + x] = true;
                    wgt[(long)y * gw + x] = wt;
                    nAllowed++;
                }
            }
        }
        finally { EditorUtility.ClearProgressBar(); }

        // Texture edge rules, applied as a weight on the mask:
        //  - fade INTO 'to' (d > 0): a cell on 'to' keeps 1 - smoothstep(dist to the fill's own texture / d);
        //  - margin from 'to' (d < 0): a cell on the fill's texture closer than |d| to 'to' is dropped, then
        //    ramps back to full over the next |d|/2;
        //  - a cell on a foreign texture that no fade-into rule covers is dropped (sharp, as without rules).
        string texReport = "";
        if (useTexRules)
        {
            var notOk = new bool[N];
            for (long i = 0; i < N; i++) notOk[i] = !texOkArr[i];
            float[] distToOk = anyFadeInto ? DistanceToForbidden(notOk, gw, gh, g, false) : null;   // on foreign cells: m to own texture
            var texW = new float[N];
            for (long i = 0; i < N; i++) texW[i] = texOkArr[i] ? 1f : 0f;
            var tb = new System.Text.StringBuilder();
            for (int r = 0; r < texRules.Count; r++)
            {
                var rule = texRules[r]; float dd = rule.distance;
                long hit = 0;
                if (dd > 0f)
                {
                    for (long i = 0; i < N; i++)
                    {
                        if (!allowed[i] || texOkArr[i] || !inTo[r][i]) continue;
                        float tt = Mathf.Clamp01(distToOk[i] / dd);
                        float w = 1f - tt * tt * (3f - 2f * tt);
                        if (w > texW[i]) { texW[i] = w; hit++; }
                    }
                    tb.Append($"{rule.to.name} fade into {dd:F0} m ({hit * g * g / 1e6f:F2} km²) · ");
                }
                else
                {
                    var notTo = new bool[N];
                    for (long i = 0; i < N; i++) notTo[i] = !inTo[r][i];
                    float[] distTo = DistanceToForbidden(notTo, gw, gh, g, false);   // m to the nearest 'to' cell
                    float m = -dd;
                    for (long i = 0; i < N; i++)
                    {
                        if (!allowed[i] || !texOkArr[i]) continue;
                        float dt = distTo[i];
                        float w = dt < m ? 0f : dt < 1.5f * m ? Smooth01((dt - m) / (0.5f * m)) : 1f;
                        if (w < 1f) { texW[i] = Mathf.Min(texW[i], w); hit++; }
                    }
                    tb.Append($"{rule.to.name} margin {m:F0} m ({hit * g * g / 1e6f:F2} km²) · ");
                }
            }
            nAllowed = 0;
            for (long i = 0; i < N; i++)
            {
                if (!allowed[i]) continue;
                float w = wgt[i] * texW[i];
                if (w < 0.02f) { allowed[i] = false; wgt[i] = 0f; continue; }
                wgt[i] = w; nAllowed++;
            }
            texReport = "\nTexture rules: " + tb.ToString().TrimEnd(' ', '·');
        }
        if (nAllowed == 0) { _report = "Nothing in the zone passes the filters."; return; }

        // placed map objects: forbid a disc around each
        int objects = 0;
        if (S.objectClearance > 0f)
            foreach (var g2 in AssetDatabase.FindAssets("t:MapObjectDatabase"))
            {
                var mdb = AssetDatabase.LoadAssetAtPath<MapObjectDatabase>(AssetDatabase.GUIDToAssetPath(g2));
                if (mdb == null) continue;
                foreach (var e in mdb.All)
                {
                    if (!atlas.TryFlatToDir(e.worldPosition, out _, out Vector3 od) || !plane.Project(od, out var op)) continue;
                    if (op.x < B.xMin - S.objectClearance || op.x > B.xMax + S.objectClearance ||
                        op.y < B.yMin - S.objectClearance || op.y > B.yMax + S.objectClearance) continue;
                    objects++;
                    int rc = Mathf.CeilToInt(S.objectClearance / g);
                    int cx = (int)((op.x - B.xMin) / g), cy = (int)((op.y - B.yMin) / g);
                    for (int y = Mathf.Max(0, cy - rc); y <= Mathf.Min(gh - 1, cy + rc); y++)
                        for (int x = Mathf.Max(0, cx - rc); x <= Mathf.Min(gw - 1, cx + rc); x++)
                            if ((CellPos(x, y) - op).sqrMagnitude <= S.objectClearance * S.objectClearance)
                            {
                                long i = (long)y * gw + x;
                                if (allowed[i]) { allowed[i] = false; nAllowed--; }
                            }
                }
            }

        // 2. distance (m) from every allowed cell to the nearest forbidden cell
        float[] dist = DistanceToForbidden(allowed, gw, gh, g);

        // 3. stands, largest first
        var rng = new Random(S.seed);
        var cover = new ushort[N];
        var cx_ = new List<Vector2>(); var cr = new List<float>();
        var levelCounts = new List<(float r, int n)>();
        float ratio = Mathf.Max(1.05f, S.radius / Mathf.Max(0.5f, S.spacing));
        var order = new List<long>();

        for (float r = S.radius; r >= S.minRadius - 1e-3f; r *= 0.5f)
        {
            float sp = r / ratio, sp2 = sp * sp;
            float need = Mathf.Max(0f, r - S.tolerance);
            // candidates: fits here, and (below the top size) where bigger stands cover thinly (< 2 deep),
            // so edges get the same overlap as the interior instead of a thin single layer
            order.Clear();
            for (long i = 0; i < N; i++)
                if (allowed[i] && dist[i] >= need && (levelCounts.Count == 0 || cover[i] < 2)) order.Add(i);
            Shuffle(order, rng);

            // same-size spacing grid
            float cell = sp / 1.41421356f;
            int sgw = Mathf.CeilToInt(B.width / cell) + 1, sgh = Mathf.CeilToInt(B.height / cell) + 1;
            // Sparse (dictionary) when a dense grid over the bounds would be big: big regions at small stand sizes.
            bool sparse = (long)sgw * sgh > 20_000_000L;
            var sgrid = sparse ? null : new int[(long)sgw * sgh];
            var sgridS = sparse ? new Dictionary<long, int>() : null;
            var placed = new List<Vector2>();
            foreach (long i in order)
            {
                int x = (int)(i % gw), y = (int)(i / gw);
                var p = CellPos(x, y) + new Vector2((float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f) * g;
                int scx = Mathf.Clamp((int)((p.x - B.xMin) / cell), 0, sgw - 1), scy = Mathf.Clamp((int)((p.y - B.yMin) / cell), 0, sgh - 1);
                bool free = true;
                for (int yy = Mathf.Max(0, scy - 2); yy <= Mathf.Min(sgh - 1, scy + 2) && free; yy++)
                    for (int xx = Mathf.Max(0, scx - 2); xx <= Mathf.Min(sgw - 1, scx + 2); xx++)
                    {
                        long key = (long)yy * sgw + xx; int k;
                        if (sparse) { if (!sgridS.TryGetValue(key, out k)) k = 0; } else k = sgrid[key];
                        if (k > 0 && (placed[k - 1] - p).sqrMagnitude < sp2) { free = false; break; }
                    }
                if (!free) continue;
                placed.Add(p);
                long si = (long)scy * sgw + scx;
                if (sparse) { if (!sgridS.ContainsKey(si)) sgridS[si] = placed.Count; }
                else if (sgrid[si] == 0) sgrid[si] = placed.Count;
            }
            // stamp coverage after the whole level (stands of one size overlap each other as designed)
            foreach (var p in placed) { StampDisc(cover, gw, gh, B, g, p, r); cx_.Add(p); cr.Add(r); }
            levelCounts.Add((r, placed.Count));
            if (r * 0.5f < S.minRadius - 1e-3f) break;
        }

        // single trees where nothing reaches
        int singles = 0;
        float target = Mathf.Max(1e-4f, S.forestDensity);
        if (S.singles)
        {
            // Carpets have targets of ~10–20 per m²: singles at that spacing would need a spacing grid of
            // billions of cells (tens of GB). Singles are tree-sized gap fillers: never closer than 1 m.
            float sp = Mathf.Max(1f, 1f / Mathf.Sqrt(target)), sp2 = sp * sp;
            order.Clear();
            for (long i = 0; i < N; i++) if (allowed[i] && cover[i] == 0) order.Add(i);
            Shuffle(order, rng);
            float cell = sp / 1.41421356f;
            int sgw = Mathf.CeilToInt(B.width / cell) + 1, sgh = Mathf.CeilToInt(B.height / cell) + 1;
            // Sparse spacing grid: memory follows the number of singles, not the (possibly huge) bounds.
            var sgrid = new Dictionary<long, int>();
            var placed = new List<Vector2>();
            foreach (long i in order)
            {
                int x = (int)(i % gw), y = (int)(i / gw);
                var p = CellPos(x, y) + new Vector2((float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f) * g * 0.8f;
                int scx = Mathf.Clamp((int)((p.x - B.xMin) / cell), 0, sgw - 1), scy = Mathf.Clamp((int)((p.y - B.yMin) / cell), 0, sgh - 1);
                bool free = true;
                for (int yy = Mathf.Max(0, scy - 2); yy <= Mathf.Min(sgh - 1, scy + 2) && free; yy++)
                    for (int xx = Mathf.Max(0, scx - 2); xx <= Mathf.Min(sgw - 1, scx + 2); xx++)
                    {
                        if (sgrid.TryGetValue((long)yy * sgw + xx, out int k) && (placed[k - 1] - p).sqrMagnitude < sp2) { free = false; break; }
                    }
                if (!free) continue;
                placed.Add(p);
                long si = (long)scy * sgw + scx;
                if (!sgrid.ContainsKey(si)) sgrid[si] = placed.Count;
            }
            foreach (var p in placed)
            {
                // edge fade: a single tree survives with the local weight
                int ix = Mathf.Clamp((int)((p.x - B.xMin) / g), 0, gw - 1), iy = Mathf.Clamp((int)((p.y - B.yMin) / g), 0, gh - 1);
                float wv = wgt[(long)iy * gw + ix];
                if (wv < 0.999f && rng.NextDouble() >= wv) continue;
                cx_.Add(p); cr.Add(0f); singles++;
            }
        }

        // 4. per-stand density = target ÷ average overlap over its disc, then one global scale so the
        //    real mean over the forested allowed land lands exactly on target
        //    Edge fade: each stand's target is scaled by the fade weight at its centre, and the global
        //    scale matches the weighted target (so the faded band holds exactly its share).
        var raw = new float[cx_.Count];
        for (int k = 0; k < cx_.Count; k++)
        {
            if (cr[k] < 0.01f) { raw[k] = 1f; continue; }
            int ix = Mathf.Clamp((int)((cx_[k].x - B.xMin) / g), 0, gw - 1), iy = Mathf.Clamp((int)((cx_[k].y - B.yMin) / g), 0, gh - 1);
            float wc = Mathf.Max(wgt[(long)iy * gw + ix], 0.02f);
            raw[k] = target * wc / Mathf.Max(1f, AverageCover(cover, gw, gh, B, g, cx_[k], cr[k]));
        }
        var field = new float[N];
        for (int k = 0; k < cx_.Count; k++) if (cr[k] >= 0.01f) AddDisc(field, gw, gh, B, g, cx_[k], cr[k], raw[k]);
        double fs = 0, ts = 0;
        for (long i = 0; i < N; i++) if (allowed[i] && cover[i] > 0) { fs += field[i]; ts += target * wgt[i]; }
        float scale = fs > 0 && ts > 0 ? (float)(ts / fs) : 1f;

        _dirs = new List<Vector3>(cx_.Count); _radii = new List<float>(cx_.Count); _dens = new List<float>(cx_.Count);
        double trees = 0; int uncovered = 0;
        for (long i = 0; i < N; i++) if (allowed[i] && cover[i] == 0) uncovered++;
        for (int k = 0; k < cx_.Count; k++)
        {
            float r = cr[k], dsty;
            if (r < 0.01f) { dsty = 1f; trees += 1; }
            else { dsty = BlotchStored(raw[k] * scale); trees += dsty * Mathf.PI * r * r; }
            _dirs.Add(plane.Unproject(cx_[k])); _radii.Add(r); _dens.Add(dsty);
        }
        _previewValid = _dirs.Count > 0;
        _regionTest = p => weightAt(p) >= 0.02f;
        _regionBounds = B;

        var lv = new System.Text.StringBuilder();
        foreach (var (r, n) in levelCounts) lv.Append($"r {r:F1} m: {n:N0} · ");
        float allowedKm2 = nAllowed * g * g / 1e6f;
        _report =
            $"Adaptive fill of '{zone.name}': {allowedKm2:F2} km² allowed" + (objects > 0 ? $" ({objects} map objects kept clear)" : "") + ".\n" +
            $"Stands: {lv}singles: {singles:N0}.\n" +
            $"≈ {trees:N0} trees from {_dirs.Count:N0} blotches ({_dirs.Count * 20L / 1024f / 1024f:F1} MB of blotch VRAM), target {target:F3} trees/m².\n" +
            $"Allowed land not reached by any stand: {uncovered * 100f / Mathf.Max(1, nAllowed):F2}%" + (S.singles ? " (filled with single trees)." : ".") + "\n" +
            $"Stands reach at most {S.tolerance:F1} m past the allowed area. {sw.Elapsed.TotalSeconds:F1} s." +
            EdgeReport(edge) + texReport +
            (softHoles.Count > 0 ? $"\nExcluded zones fading/keeping out per rules: {softHoles.Count}." : "");
        SceneView.RepaintAll();
    }

    private string EdgeReport(EdgeField edge)
    {
        if (edge == null) return S.edgeFade ? "\nEdges: hard (no Zone Edge Rules asset)." : "";
        if (edge.metres.Count == 0) return "\nEdges: hard everywhere (no stitched neighbours / no matching rules).";
        var sb = new System.Text.StringBuilder("\nFaded edges" + (S.edgeBandOnly ? " (band only)" : "") + ": ");
        foreach (var kv in edge.metres) sb.Append($"{kv.Key} {kv.Value:F0} m · ");
        return sb.ToString().TrimEnd(' ', '·');
    }

    private static ZoneEdgeRules _rulesCache;
    private static ZoneEdgeRules FindRules()
    {
        if (_rulesCache != null) return _rulesCache;   // OnGUI calls this every repaint
        foreach (var g in AssetDatabase.FindAssets("t:ZoneEdgeRules"))
        {
            var r = AssetDatabase.LoadAssetAtPath<ZoneEdgeRules>(AssetDatabase.GUIDToAssetPath(g));
            if (r != null) return _rulesCache = r;
        }
        return null;
    }

    private static string ZoneKey(ZoneDatabase db, ZoneDatabase.Zone z)
    {
        var t = db.TypeOf(z);
        return ZoneEdgeRules.Key(t != null ? t.name : "", z.variant);
    }

    /// <summary>Per border stretch of the fill zone: which zone is stitched across it (or none) and the
    /// fade half-width its rule gives. Query returns the signed distance to the border (negative inside)
    /// and the nearest stretch's half-width / neighbour key.</summary>
    private sealed class EdgeField
    {
        private const float Sub = 5f;           // border stretch length (m)
        private readonly Poly _area;
        private readonly Vector2[] _a, _b;      // edge i runs _a[i] -> _b[i]
        private readonly float[] _len;
        private readonly float[][] _w;
        private readonly string[][] _key;
        public readonly float maxW;
        public readonly Dictionary<string, float> metres = new Dictionary<string, float>();   // rule label -> border length

        public EdgeField(Poly area, string selfKey, string selfName, List<(Poly poly, string key, string name)> others, ZoneEdgeRules rules)
        {
            _area = area;
            var v = area.v; int n = v.Length;
            double sa = 0; for (int i = 0; i < n; i++) { var p0 = v[(i + n - 1) % n]; var p1 = v[i]; sa += (double)p0.x * p1.y - (double)p1.x * p0.y; }
            bool ccw = sa > 0;
            float tol = rules.stitchTolerance;
            _a = new Vector2[n]; _b = new Vector2[n]; _len = new float[n]; _w = new float[n][]; _key = new string[n][];
            for (int i = 0; i < n; i++)
            {
                Vector2 a = v[(i + n - 1) % n], b = v[i], ab = b - a;
                float len = ab.magnitude;
                _a[i] = a; _b[i] = b; _len[i] = len;
                int m = Mathf.Max(1, Mathf.CeilToInt(len / Sub));
                _w[i] = new float[m]; _key[i] = new string[m];
                Vector2 dir = len > 1e-4f ? ab / len : Vector2.right;
                Vector2 outward = ccw ? new Vector2(dir.y, -dir.x) : new Vector2(-dir.y, dir.x);
                for (int j = 0; j < m; j++)
                {
                    Vector2 q = a + dir * Mathf.Min(len, (j + 0.5f) * len / m);
                    string key = null, oname = null; float bestD = float.MaxValue;
                    foreach (var o in others)
                    {
                        var ob = o.poly.bounds;
                        if (q.x < ob.xMin - tol || q.x > ob.xMax + tol || q.y < ob.yMin - tol || q.y > ob.yMax + tol) continue;
                        float d = o.poly.EdgeDistance(q);
                        if (d > tol || d >= bestD) continue;
                        if (!o.poly.Contains(q + outward * (tol * 1.5f + 0.5f))) continue;   // must lie across the border
                        bestD = d; key = o.key; oname = o.name;
                    }
                    float w = rules.HalfWidth(selfKey, selfName, key, oname, true, out string label);
                    _w[i][j] = w; _key[i][j] = key;
                    if (w != 0f)
                    {
                        metres.TryGetValue(label, out float acc); metres[label] = acc + len / m;
                        if (w > maxW) maxW = w;
                    }
                }
            }
        }

        public void Query(Vector2 p, out float signedDist, out float w, out string key)
        {
            float best = float.MaxValue; int bi = 0; float bt = 0f;
            for (int i = 0; i < _a.Length; i++)
            {
                Vector2 a = _a[i], ab = _b[i] - a;
                float t = ab.sqrMagnitude > 0f ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
                float d2 = (a + ab * t - p).sqrMagnitude;
                if (d2 < best) { best = d2; bi = i; bt = t; }
            }
            int m = _w[bi].Length;
            int j = Mathf.Clamp((int)(bt * m), 0, m - 1);
            float d = Mathf.Sqrt(best);
            signedDist = _area.Contains(p) ? -d : d;
            w = _w[bi][j]; key = _key[bi][j];
        }

        /// <summary>Fill weight at p (0 = not part of the fill). Band mode: only the faded bands, peaking on the border.</summary>
        public float Weight(Vector2 p, bool bandOnly, string bandFilter)
        {
            Query(p, out float s, out float w, out string key);
            if (bandOnly)
            {
                if (w <= 0f || Mathf.Abs(s) >= w) return 0f;   // keep-out edges have no band
                if (!string.IsNullOrEmpty(bandFilter))
                {
                    bool nothing = string.Equals(bandFilter.Trim(), "nothing", StringComparison.OrdinalIgnoreCase);
                    if (nothing ? key != null : !ZoneEdgeRules.Matches(bandFilter, key)) return 0f;
                }
                return 1f - Mathf.Abs(s) / w;
            }
            if (s > 0f && (w <= 0f || s >= w)) return 0f;
            return w != 0f ? ZoneEdgeRules.Fade(s, w) : 1f;   // w < 0: keep-out margin inside the own zone
        }
    }

    private static void Shuffle(List<long> a, Random rng)
    {
        for (int i = a.Count - 1; i > 0; i--) { int j = rng.Next(i + 1); (a[i], a[j]) = (a[j], a[i]); }
    }

    private static void StampDisc(ushort[] cover, int gw, int gh, Rect B, float g, Vector2 p, float r)
    {
        int rc = Mathf.CeilToInt(r / g);
        int cx = (int)((p.x - B.xMin) / g), cy = (int)((p.y - B.yMin) / g);
        float r2 = r * r;
        for (int y = Mathf.Max(0, cy - rc); y <= Mathf.Min(gh - 1, cy + rc); y++)
            for (int x = Mathf.Max(0, cx - rc); x <= Mathf.Min(gw - 1, cx + rc); x++)
            {
                float dx = B.xMin + (x + 0.5f) * g - p.x, dy = B.yMin + (y + 0.5f) * g - p.y;
                if (dx * dx + dy * dy <= r2) { long i = (long)y * gw + x; if (cover[i] < ushort.MaxValue) cover[i]++; }
            }
    }

    private static void AddDisc(float[] field, int gw, int gh, Rect B, float g, Vector2 p, float r, float val)
    {
        int rc = Mathf.CeilToInt(r / g);
        int cx = (int)((p.x - B.xMin) / g), cy = (int)((p.y - B.yMin) / g);
        float r2 = r * r;
        for (int y = Mathf.Max(0, cy - rc); y <= Mathf.Min(gh - 1, cy + rc); y++)
            for (int x = Mathf.Max(0, cx - rc); x <= Mathf.Min(gw - 1, cx + rc); x++)
            {
                float dx = B.xMin + (x + 0.5f) * g - p.x, dy = B.yMin + (y + 0.5f) * g - p.y;
                if (dx * dx + dy * dy <= r2) field[(long)y * gw + x] += val;
            }
    }

    private static float AverageCover(ushort[] cover, int gw, int gh, Rect B, float g, Vector2 p, float r)
    {
        int rc = Mathf.CeilToInt(r / g);
        int cx = (int)((p.x - B.xMin) / g), cy = (int)((p.y - B.yMin) / g);
        float r2 = r * r; long sum = 0; int n = 0;
        for (int y = Mathf.Max(0, cy - rc); y <= Mathf.Min(gh - 1, cy + rc); y++)
            for (int x = Mathf.Max(0, cx - rc); x <= Mathf.Min(gw - 1, cx + rc); x++)
            {
                float dx = B.xMin + (x + 0.5f) * g - p.x, dy = B.yMin + (y + 0.5f) * g - p.y;
                if (dx * dx + dy * dy <= r2) { sum += cover[(long)y * gw + x]; n++; }
            }
        return n > 0 ? sum / (float)n : 1f;
    }

    /// <summary>Exact Euclidean distance (m) from each cell to the nearest forbidden cell
    /// (Felzenszwalb–Huttenlocher, two 1-D passes). Cells outside the grid count as forbidden.</summary>
    private static float Smooth01(float t) { t = Mathf.Clamp01(t); return t * t * (3f - 2f * t); }

    /// <param name="outsideForbidden">true (default): beyond the grid counts as forbidden. false: the grid
    /// edge is neutral (distances only to real forbidden cells; none at all = very large).</param>
    private static float[] DistanceToForbidden(bool[] allowed, int gw, int gh, float g, bool outsideForbidden = true)
    {
        const double INF = 1e12;                       // > any squared distance in cells, exact in double
        long N = (long)gw * gh;
        var f2 = new double[N];
        for (long i = 0; i < N; i++) f2[i] = allowed[i] ? INF : 0.0;
        int n = Mathf.Max(gw, gh) + 2;
        var line = new double[n]; var outl = new double[n]; var v = new int[n]; var z = new double[n + 1];

        // 1-D squared distance transform of 'line' (Felzenszwalb–Huttenlocher lower envelope).
        void Pass(int len)
        {
            int k = 0; v[0] = 0; z[0] = -INF; z[1] = INF;
            for (int q = 1; q < len; q++)
            {
                double s = ((line[q] + (double)q * q) - (line[v[k]] + (double)v[k] * v[k])) / (2.0 * q - 2.0 * v[k]);
                while (s <= z[k])
                {
                    k--;
                    s = ((line[q] + (double)q * q) - (line[v[k]] + (double)v[k] * v[k])) / (2.0 * q - 2.0 * v[k]);
                }
                k++; v[k] = q; z[k] = s; z[k + 1] = INF;
            }
            k = 0;
            for (int q = 0; q < len; q++)
            {
                while (z[k + 1] < q) k++;
                double d = q - v[k];
                outl[q] = d * d + line[v[k]];
            }
        }

        // columns, padded with a forbidden cell beyond each end (outside the grid = forbidden)
        for (int x = 0; x < gw; x++)
        {
            line[0] = outsideForbidden ? 0.0 : INF;
            for (int y = 0; y < gh; y++) line[y + 1] = f2[(long)y * gw + x];
            line[gh + 1] = outsideForbidden ? 0.0 : INF;
            Pass(gh + 2);
            for (int y = 0; y < gh; y++) f2[(long)y * gw + x] = outl[y + 1];
        }
        // rows
        for (int y = 0; y < gh; y++)
        {
            line[0] = outsideForbidden ? 0.0 : INF;
            for (int x = 0; x < gw; x++) line[x + 1] = f2[(long)y * gw + x];
            line[gw + 1] = outsideForbidden ? 0.0 : INF;
            Pass(gw + 2);
            for (int x = 0; x < gw; x++) f2[(long)y * gw + x] = outl[x + 1];
        }
        var dist = new float[N];
        for (long i = 0; i < N; i++) dist[i] = (float)(System.Math.Sqrt(f2[i]) * g);
        return dist;
    }

    // ═══════════════════════════════ fill ═══════════════════════════════

    private void Fill(ZoneDatabase db, CubeSphereAtlas atlas)
    {
        if (!_previewValid || _dirs == null) return;
        var overrides = FindOverrideDatabase();
        if (overrides == null) { _report = "No BlotchOverrideDatabase asset found."; return; }
        int mixIdx = CurrentMixIndex();
        if (S.useMix && mixIdx < 0) { _report = "Forest mix is ticked but no mix is selected (or the registry has no palette)."; return; }
        if (S.useMix && S.writeMode != 0) { _report = "Forest mixes are stored per tree: set 'Store radius/density as' to Per-tree overrides."; return; }
        var zone = FillZone(db);
        if (zone == null) return;
        if (S.clearAll && !AutoConfirm && !EditorUtility.DisplayDialog("Forest Fill: Clear ALL prototypes",
                $"Every tree of EVERY prototype inside '{zone.name}' (excluded zones kept) will be removed before filling: " +
                "grass carpets, crops, hand-placed trees and other stands included.\n\nContinue?", "Clear all and fill", "Cancel")) return;
        var plane = new Plane(ZoneDatabase.Centroid(zone.points), atlas.sphereRadius + 1000f);
        TryPoly(plane, zone.points, out var area);
        var holes = BuildHoles(db, plane);
        Func<Vector2, bool> inRegion = _regionTest ?? area.Contains;

        // Per-face grid origin, same as BlotchOverrideGizmoDrawer.RebuildCache.
        var gridMin = new Vector2[6]; var tileSize = new float[6];
        for (int f = 0; f < 6; f++)
        {
            if (!atlas.faces[f].valid) continue;
            float mx = float.MaxValue, mz = float.MaxValue;
            foreach (var t in atlas.faces[f].terrains) { var p = t.GetPosition(); mx = Mathf.Min(mx, p.x); mz = Mathf.Min(mz, p.z); }
            gridMin[f] = new Vector2(mx, mz);
            tileSize[f] = atlas.faces[f].terrains[0].terrainData.size.x;
        }

        // Group new trees per terrain.
        var perTerrain = new Dictionary<Terrain, (int face, List<TreeInstance> list, List<Vector2> rd)>();
        var rng = new Random(S.seed ^ 0x5F3759DF);
        for (int si = 0; si < _dirs.Count; si++)
        {
            var d = _dirs[si];
            if (!atlas.DirToFlat(d, out int f, out Vector2 xz)) continue;
            var t = atlas.TerrainAt(f, xz.x, xz.y);
            if (t == null) continue;
            var td = t.terrainData; Vector3 tp = t.GetPosition(), sz = td.size;
            float u = Mathf.Clamp01((xz.x - tp.x) / sz.x), v = Mathf.Clamp01((xz.y - tp.z) / sz.z);
            var ti = new TreeInstance
            {
                position = new Vector3(u, td.GetInterpolatedHeight(u, v) / sz.y, v),
                prototypeIndex = S.unityProto,
                widthScale = 1f, heightScale = 1f,
                rotation = (float)(rng.NextDouble() * Math.PI * 2.0),
                color = Color.white, lightmapColor = Color.white,
            };
            if (!perTerrain.TryGetValue(t, out var e)) { e = (f, new List<TreeInstance>(), new List<Vector2>()); perTerrain[t] = e; }
            e.list.Add(ti);
            e.rd.Add(new Vector2(_radii != null ? _radii[si] : S.radius, _dens != null ? _dens[si] : _perBlotchDensity));
        }

        var tds = new List<UnityEngine.Object>();
        foreach (var t in perTerrain.Keys) tds.Add(t.terrainData);
        // Scripted fills (AutoConfirm) never snapshot: each snapshot copies whole TerrainData and a long run of
        // them overflows the undo stack and grinds the editor to a halt.
        bool undo = tds.Count <= 8 && !AutoConfirm;
        if (!undo && !AutoConfirm && !EditorUtility.DisplayDialog("Forest Fill",
                $"This changes {tds.Count} terrains — too many to keep an Undo snapshot (each copies a whole TerrainData).\n" +
                "Save / back up first if you may want to revert. Continue?", "Fill", "Cancel")) return;
        if (undo) Undo.RegisterCompleteObjectUndo(tds.ToArray(), "Forest Fill");

        var entries = new List<BlotchOverrideDatabase.Entry>();
        int added = 0, cleared = 0;
        foreach (var kv in perTerrain)
        {
            var t = kv.Key; int f = kv.Value.face;
            var td = t.terrainData; Vector3 tp = t.GetPosition(), sz = td.size;
            var list = new List<TreeInstance>(td.treeInstances);
            if (S.clearExisting || S.clearAll)
            {
                int before = list.Count;
                list.RemoveAll(tr => ShouldClear(tr, atlas, f, tp, sz, plane, area, holes, inRegion));
                cleared += before - list.Count;
            }
            list.AddRange(kv.Value.list);
            td.SetTreeInstances(list.ToArray(), true);
            EditorUtility.SetDirty(td);
            added += kv.Value.list.Count;

            if (S.writeMode == 0)
            {
                sbyte gx = (sbyte)Mathf.RoundToInt((tp.x - gridMin[f].x) / tileSize[f]);
                sbyte gy = (sbyte)Mathf.RoundToInt((tp.z - gridMin[f].y) / tileSize[f]);
                for (int k = 0; k < kv.Value.list.Count; k++)
                {
                    var tr = kv.Value.list[k];
                    entries.Add(new BlotchOverrideDatabase.Entry
                    {
                        face = (FaceId)f, terrainGridX = gx, terrainGridY = gy,
                        seedHash = CustomTypes.BlotchHash.PositionSeed(tr.position, tr.prototypeIndex),
                        radius = kv.Value.rd[k].x, density = kv.Value.rd[k].y,
                        height = S.heightScale, width = S.widthScale,
                        mix = (short)(mixIdx + 1),
                    });
                }
            }
        }
        // Clearing can leave trees outside perTerrain's tiles in the zone: handle those too.
        if (S.clearExisting || S.clearAll) cleared += ClearElsewhere(atlas, plane, area, holes, inRegion, perTerrain);

        if (S.writeMode == 0)
        {
            // Only undoable together with the trees: undoing the overrides alone would leave
            // trees with no override, which bake as radius 0 / density 0.
            if (undo) Undo.RecordObject(overrides, "Forest Fill overrides");
            overrides.SetOverridesBatch(entries);
            // No automatic prototype default any more: it silently turned every other tree of this
            // prototype (hand-placed singles) into a stand. Lost overrides: use Verify / Repair.
        }
        else
        {
            int reg = RegistryIndexForUnityPrototype(S.unityProto);
            if (reg < 0) { Debug.LogWarning("[ForestFill] No registry entry for this Unity prototype — prototype default not written."); }
            else { if (undo) Undo.RecordObject(overrides, "Forest Fill prototype default"); overrides.SetPrototypeDefault(reg, S.radius, _perBlotchDensity); }
        }
        EditorUtility.SetDirty(overrides);

        // Stop the gizmo drawer from treating the new trees as "just painted" (it would stamp its
        // pending placement values over ours).
        var drawer = FindFirstObjectByType<BlotchOverrideGizmoDrawer>();
        if (drawer != null) drawer.RebuildCache();

        _report += $"\n\nFilled: {added:N0} stand trees on {perTerrain.Count} terrain(s)" + (cleared > 0 ? $", cleared {cleared:N0} old ones" : "") +
                   (S.writeMode == 0 ? $", {entries.Count:N0} overrides written." : ", prototype default set.") +
                   (undo ? " Ctrl+Z undoes the trees." : " Not undoable.") + " Save the project, then bake.";
        _previewValid = false; _dirs = null; _radii = null; _dens = null; _regionTest = null;
        SceneView.RepaintAll();
    }

    /// <summary>Clear rule: this prototype's trees anywhere in the fill region (zone + faded edge strips);
    /// with Clear ALL, every prototype's trees inside the zone itself as well.</summary>
    private bool ShouldClear(TreeInstance tr, CubeSphereAtlas atlas, int f, Vector3 tp, Vector3 sz, Plane plane, Poly area,
                             List<Hole> holes, Func<Vector2, bool> inRegion)
    {
        bool own = tr.prototypeIndex == S.unityProto;
        if (!own && !S.clearAll) return false;
        if (own && !S.clearExisting && !S.clearAll) return false;
        var d = atlas.FlatToDir(f, tp.x + tr.position.x * sz.x, tp.z + tr.position.z * sz.z);
        if (!plane.Project(d, out var p)) return false;
        if (own)
        {
            if (!inRegion(p)) return false;
            if (_regionTest != null) return true;   // the preview region already accounts for excluded zones
        }
        else if (!area.Contains(p)) return false;
        foreach (var h in holes) if (h.Contains(p)) return false;
        return true;
    }

    private int ClearElsewhere(CubeSphereAtlas atlas, Plane plane, Poly area, List<Hole> holes, Func<Vector2, bool> inRegion,
                               Dictionary<Terrain, (int, List<TreeInstance>, List<Vector2>)> done)
    {
        int n = 0;
        Rect rb = _regionTest != null ? _regionBounds : area.bounds;
        foreach (var (t, f) in TerrainsNear(atlas, plane, rb))
        {
            if (done.ContainsKey(t)) continue;
            var td = t.terrainData; Vector3 tp = t.GetPosition(), sz = td.size;
            var list = new List<TreeInstance>(td.treeInstances);
            int before = list.Count;
            list.RemoveAll(tr => ShouldClear(tr, atlas, f, tp, sz, plane, area, holes, inRegion));
            if (list.Count == before) continue;
            if (!AutoConfirm) Undo.RegisterCompleteObjectUndo(td, "Forest Fill clear");
            td.SetTreeInstances(list.ToArray(), true);
            EditorUtility.SetDirty(td);
            n += before - list.Count;
        }
        return n;
    }

    /// <summary>Checks every tree of the chosen prototype (whole planet) for an override or a prototype
    /// default — exactly the bake's lookup (face, container grid, position seed). Repair writes
    /// overrides with the current stand settings for the trees that have neither.</summary>
    private void VerifyOverrides(CubeSphereAtlas atlas, bool repair)
    {
        var overrides = FindOverrideDatabase();
        if (overrides == null) { _report = "No BlotchOverrideDatabase asset found."; return; }
        int reg = RegistryIndexForUnityPrototype(S.unityProto);
        bool hasDefault = reg >= 0 && overrides.TryGetPrototypeDefault(reg, out var def) && (def.radius > 0f || def.density > 0f);
        int total = 0, withOv = 0, zeroOv = 0;
        var missing = new List<BlotchOverrideDatabase.Entry>();
        var perFace = new int[6];
        for (int f = 0; f < 6; f++)
        {
            if (!atlas.faces[f].valid) continue;
            float mx = float.MaxValue, mz = float.MaxValue;
            foreach (var t in atlas.faces[f].terrains) { var p = t.GetPosition(); mx = Mathf.Min(mx, p.x); mz = Mathf.Min(mz, p.z); }
            float ts = atlas.faces[f].terrains[0].terrainData.size.x;
            foreach (var t in atlas.faces[f].terrains)
            {
                var tp = t.GetPosition();
                sbyte gx = (sbyte)Mathf.RoundToInt((tp.x - mx) / ts), gy = (sbyte)Mathf.RoundToInt((tp.z - mz) / ts);
                foreach (var tr in t.terrainData.treeInstances)
                {
                    if (tr.prototypeIndex != S.unityProto) continue;
                    total++;
                    uint seed = CustomTypes.BlotchHash.PositionSeed(tr.position, tr.prototypeIndex);
                    if (overrides.TryGetOverride((FaceId)f, gx, gy, seed, out var ov))
                    {
                        withOv++;
                        if (ov.radius <= 0f && ov.density <= 0f) zeroOv++;
                        continue;
                    }
                    perFace[f]++;
                    missing.Add(new BlotchOverrideDatabase.Entry
                    {
                        face = (FaceId)f, terrainGridX = gx, terrainGridY = gy, seedHash = seed,
                        radius = S.radius, density = _perBlotchDensity > 0f ? _perBlotchDensity : BlotchStored(S.forestDensity / 3f),
                        height = S.heightScale, width = S.widthScale,
                        mix = (short)(CurrentMixIndex() + 1),
                    });
                }
            }
        }
        var sb = new System.Text.StringBuilder();
        sb.Append($"Prototype {S.unityProto}: {total:N0} trees, {withOv:N0} with an override");
        if (zeroOv > 0) sb.Append($" ({zeroOv:N0} of them set to radius 0 / density 0)");
        sb.Append($", {missing.Count:N0} without");
        if (missing.Count > 0)
        {
            sb.Append(" (by face:");
            for (int f = 0; f < 6; f++) if (perFace[f] > 0) sb.Append($" {(FaceId)f} {perFace[f]:N0}");
            sb.Append(")");
        }
        sb.Append(".\n");
        sb.Append(reg < 0 ? "No registry entry for this Unity prototype — the bake skips these trees entirely.\n"
                 : hasDefault ? "The prototype has a default, so trees without an override bake with it.\n"
                 : "The prototype has NO default: trees without an override bake as single trees (radius 0).\n");
        if (repair && missing.Count > 0)
        {
            overrides.SetOverridesBatch(missing);
            EditorUtility.SetDirty(overrides);
            sb.Append($"Repaired: wrote {missing.Count:N0} overrides (radius {S.radius:F1} m, density {missing[0].density:F4}). Save the project, then bake.");
            var drawer = FindFirstObjectByType<BlotchOverrideGizmoDrawer>();
            if (drawer != null) drawer.RebuildCache();
        }
        _report = sb.ToString();
    }

    /// <summary>Finds overrides whose tree is gone: walks every tree on every loaded terrain (any prototype)
    /// with the bake's key (face, tile, position seed). Overrides on tiles that weren't scanned (face not
    /// loaded) are kept, so a partially loaded planet can't wipe them.</summary>
    private void PruneOrphans(CubeSphereAtlas atlas, bool apply)
    {
        var sw = Stopwatch.StartNew();
        var overrides = FindOverrideDatabase();
        if (overrides == null) { _report = "No BlotchOverrideDatabase asset found."; return; }
        if (atlas == null) { _report = "No CubeSphereAuthoring in the open scene (open the BakingScene)."; return; }

        var live = new HashSet<(FaceId, sbyte, sbyte, uint)>();
        var tiles = new HashSet<(FaceId, sbyte, sbyte)>();
        long trees = 0;
        for (int f = 0; f < 6; f++)
        {
            if (!atlas.faces[f].valid) continue;
            float mx = float.MaxValue, mz = float.MaxValue;
            foreach (var t in atlas.faces[f].terrains) { var p = t.GetPosition(); mx = Mathf.Min(mx, p.x); mz = Mathf.Min(mz, p.z); }
            float ts = atlas.faces[f].terrains[0].terrainData.size.x;
            foreach (var t in atlas.faces[f].terrains)
            {
                if (t == null || t.terrainData == null) continue;
                var tp = t.GetPosition();
                sbyte gx = (sbyte)Mathf.RoundToInt((tp.x - mx) / ts), gy = (sbyte)Mathf.RoundToInt((tp.z - mz) / ts);
                tiles.Add(((FaceId)f, gx, gy));
                foreach (var tr in t.terrainData.treeInstances)
                {
                    live.Add(((FaceId)f, gx, gy, CustomTypes.BlotchHash.PositionSeed(tr.position, tr.prototypeIndex)));
                    trees++;
                }
            }
        }

        var all = overrides.AllOverrides;
        int total = all.Count, orphans = 0, unscanned = 0, orphanMix = 0;
        foreach (var e in all)
        {
            if (!tiles.Contains((e.face, e.terrainGridX, e.terrainGridY))) { unscanned++; continue; }
            if (!live.Contains((e.face, e.terrainGridX, e.terrainGridY, e.seedHash))) { orphans++; if (e.mix > 0) orphanMix++; }
        }
        string path = overrides.DataFilePath;
        long fileBytes = !string.IsNullOrEmpty(path) && System.IO.File.Exists(path) ? new System.IO.FileInfo(path).Length : -1;

        var sb = new System.Text.StringBuilder();
        sb.Append($"Overrides: {total:N0} · trees on {tiles.Count} loaded tiles: {trees:N0} · {sw.ElapsedMilliseconds} ms\n");
        sb.Append($"Orphans (tree gone): {orphans:N0} ({(total > 0 ? 100.0 * orphans / total : 0):F1}%, {orphanMix:N0} of them mix stands) " +
                  $"≈ {orphans * 25L / 1048576.0:F2} MB of {(fileBytes >= 0 ? (fileBytes / 1048576.0).ToString("F2") + " MB" : "?")}\n");
        if (unscanned > 0) sb.Append($"Kept: {unscanned:N0} overrides on tiles that aren't loaded (not checked).\n");

        if (apply && orphans > 0)
        {
            if (!EditorUtility.DisplayDialog("Prune orphan overrides",
                    $"Delete {orphans:N0} of {total:N0} overrides whose tree no longer exists?\n\n" +
                    "A copy of the data file goes to Library/ first. This can't be undone with Ctrl+Z.", "Prune", "Cancel"))
            { _report = sb.Append("Cancelled.").ToString(); return; }
            string backup = null;
            if (fileBytes >= 0)
            {
                System.IO.Directory.CreateDirectory("Library/OverrideBackups");
                backup = $"Library/OverrideBackups/{System.IO.Path.GetFileNameWithoutExtension(path)}_{DateTime.Now:yyyyMMdd_HHmmss}{System.IO.Path.GetExtension(path)}";
                System.IO.File.Copy(path, backup, true);
            }
            int removed = overrides.RemoveWhere(e => tiles.Contains((e.face, e.terrainGridX, e.terrainGridY))
                                                      && !live.Contains((e.face, e.terrainGridX, e.terrainGridY, e.seedHash)));
            EditorUtility.SetDirty(overrides);
            AssetDatabase.SaveAssetIfDirty(overrides);
            long after = !string.IsNullOrEmpty(path) && System.IO.File.Exists(path) ? new System.IO.FileInfo(path).Length : -1;
            sb.Append($"Pruned {removed:N0}. Data file {(fileBytes / 1048576.0):F2} → {(after >= 0 ? (after / 1048576.0).ToString("F2") : "?")} MB. " +
                      (backup != null ? $"Backup: {backup}" : ""));
            var drawer = FindFirstObjectByType<BlotchOverrideGizmoDrawer>();
            if (drawer != null) drawer.RebuildCache();
        }
        else if (!apply) sb.Append(orphans > 0 ? "Press 'Prune orphan overrides' to delete them." : "Nothing to prune.");
        _report = sb.ToString();
    }

    private static BlotchOverrideDatabase FindOverrideDatabase()
    {
        var ms = FindFirstObjectByType<MeshSaver>();
        if (ms != null)
        {
            var so = new SerializedObject(ms);
            var p = so.FindProperty("blotchOverrideDatabase");
            if (p != null && p.objectReferenceValue is BlotchOverrideDatabase bakeDb) return bakeDb;
        }
        foreach (var g in AssetDatabase.FindAssets("t:BlotchOverrideDatabase"))
        {
            var a = AssetDatabase.LoadAssetAtPath<BlotchOverrideDatabase>(AssetDatabase.GUIDToAssetPath(g));
            if (a != null) return a;
        }
        return null;
    }

    /// <summary>The registry the bake uses (MeshSaver.prototypeRegistryForBake), else the first one found.</summary>
    private static MapObjectPrototypeRegistry BakeRegistry()
    {
        var ms = FindFirstObjectByType<MeshSaver>();
        if (ms != null)
        {
            var p = new SerializedObject(ms).FindProperty("prototypeRegistryForBake");
            if (p != null && p.objectReferenceValue is MapObjectPrototypeRegistry bakeReg) return bakeReg;
        }
        foreach (var g in AssetDatabase.FindAssets("t:MapObjectPrototypeRegistry"))
        {
            var reg = AssetDatabase.LoadAssetAtPath<MapObjectPrototypeRegistry>(AssetDatabase.GUIDToAssetPath(g));
            if (reg != null) return reg;
        }
        return null;
    }

    private static int RegistryIndexForUnityPrototype(int unityIdx)
    {
        var ms = FindFirstObjectByType<MeshSaver>();
        if (ms != null)
        {
            var p = new SerializedObject(ms).FindProperty("prototypeRegistryForBake");
            if (p != null && p.objectReferenceValue is MapObjectPrototypeRegistry bakeReg && bakeReg.entries != null)
            {
                for (int i = 0; i < bakeReg.entries.Length; i++)
                    if (bakeReg.entries[i] != null && bakeReg.entries[i].unityTerrainPrototypeIndex == unityIdx) return i;
                return -1;
            }
        }
        foreach (var g in AssetDatabase.FindAssets("t:MapObjectPrototypeRegistry"))
        {
            var reg = AssetDatabase.LoadAssetAtPath<MapObjectPrototypeRegistry>(AssetDatabase.GUIDToAssetPath(g));
            if (reg == null || reg.entries == null) continue;
            for (int i = 0; i < reg.entries.Length; i++)
                if (reg.entries[i] != null && reg.entries[i].unityTerrainPrototypeIndex == unityIdx) return i;
        }
        return -1;
    }

    // ═══════════════════════════════ forest mixes ═══════════════════════════════

    private void MixGUI()
    {
        S.useMix = EditorGUILayout.Toggle(new GUIContent("Forest mix",
            "Each stand picks its species per tree from a palette mix at runtime (90% fir / 10% dark fir, ...). " +
            "Costs no more than a single-species forest."), S.useMix);
        if (!S.useMix) return;
        var reg = BakeRegistry();
        if (reg == null) { EditorGUILayout.HelpBox("No MapObjectPrototypeRegistry found.", MessageType.Warning); return; }
        var pal = reg.forestMixPalette;
        if (pal == null)
        {
            EditorGUILayout.HelpBox($"The registry '{reg.name}' has no Forest Mix Palette.", MessageType.Warning);
            if (GUILayout.Button("Create palette and assign it to the registry")) CreatePalette(reg);
            return;
        }
        if (pal.MixCount == 0)
        {
            EditorGUILayout.HelpBox("The palette has no mixes yet: add some in its inspector, or Probe a zone and 'Create mix from result'.", MessageType.Info);
            if (GUILayout.Button("Select palette")) Selection.activeObject = pal;
            return;
        }
        var labels = new string[pal.MixCount];
        for (int i = 0; i < labels.Length; i++) labels[i] = $"{i}: {pal.MixName(i)}";
        int cur = Mathf.Max(0, pal.FindMix(S.mixName));
        using (new EditorGUILayout.HorizontalScope())
        {
            cur = EditorGUILayout.Popup("  Mix", cur, labels);
            if (GUILayout.Button("Select", GUILayout.Width(52))) Selection.activeObject = pal;
        }
        S.mixName = pal.MixName(cur);

        var sb = new System.Text.StringBuilder();
        var shares = new List<KeyValuePair<int, float>>(pal.Shares(cur));
        shares.Sort((a, b) => b.Value.CompareTo(a.Value));
        foreach (var kv in shares)
        {
            var e = reg.GetEntry(kv.Key);
            sb.Append($"{(e != null ? e.name : "#" + kv.Key)} {kv.Value * 100f:F0}%   ");
        }
        sb.Append($"\npatchiness {pal.mixes[cur].patchiness:F2}. The prototype above only carries the stands in the terrain; " +
                  "pick one of the mix's species so the editor view looks right.");
        EditorGUILayout.HelpBox(sb.ToString(), MessageType.None);
        string problem = pal.Validate(cur, reg);
        if (problem != null) EditorGUILayout.HelpBox(problem, MessageType.Warning);
        if (S.writeMode != 0) EditorGUILayout.HelpBox("Mixes are stored per tree: set 'Store radius/density as' to Per-tree overrides.", MessageType.Warning);
    }

    /// <summary>Selected mix index, or -1 (mix off, no palette, or name not found).</summary>
    private int CurrentMixIndex()
    {
        if (!S.useMix) return -1;
        var pal = BakeRegistry()?.forestMixPalette;
        return pal != null ? pal.FindMix(S.mixName) : -1;
    }

    private static CustomTypes.ForestMixPalette CreatePalette(MapObjectPrototypeRegistry reg)
    {
        string dir = System.IO.Path.GetDirectoryName(AssetDatabase.GetAssetPath(reg));
        if (string.IsNullOrEmpty(dir)) dir = "Assets";
        string path = AssetDatabase.GenerateUniqueAssetPath(dir.Replace('\\', '/') + "/ForestMixPalette.asset");
        var pal = CreateInstance<CustomTypes.ForestMixPalette>();
        AssetDatabase.CreateAsset(pal, path);
        Undo.RecordObject(reg, "Assign forest mix palette");
        reg.forestMixPalette = pal;
        EditorUtility.SetDirty(reg);
        AssetDatabase.SaveAssets();
        Debug.Log($"[ForestFill] Created {path} and assigned it to registry '{reg.name}'.");
        return pal;
    }

    // ═══════════════════════════════ probe ═══════════════════════════════

    // last probe: expanded instances per registry prototype, suggested patchiness
    private Dictionary<int, double> _probeCounts;
    private float _probePatch;
    private string _probeZone;

    private void ProbeGUI(ZoneDatabase db, CubeSphereAtlas atlas)
    {
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Probe (measures the existing trees in the fill zone)", EditorStyles.boldLabel);
        S.probeCell = Mathf.Clamp(EditorGUILayout.FloatField(new GUIContent("Probe cell (m)",
            "Cell size for the dispersion index: species shares are compared cell by cell. " +
            "A few stands per cell works best (50 m for 12 m stands)."), S.probeCell), 5f, 1000f);
        S.probeTreesOnly = EditorGUILayout.Toggle(new GUIContent("Skip ground cover", "Ignore instanceAlways prototypes (grass, flowers, pebbles)."), S.probeTreesOnly);
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button(new GUIContent("Probe zone", "Species shares (weighted by expanded tree count), Shannon evenness " +
                "and the spatial dispersion index of the trees already in the fill zone (minus excluded zones)."))) Probe(db, atlas);
            using (new EditorGUI.DisabledScope(_probeCounts == null || _probeCounts.Count == 0))
                if (GUILayout.Button(new GUIContent("Create mix from result", "Adds a palette mix with the measured shares and suggested patchiness, and selects it."))) CreateMixFromProbe();
        }
    }

    private void Probe(ZoneDatabase db, CubeSphereAtlas atlas)
    {
        var sw = Stopwatch.StartNew();
        _probeCounts = null;
        var zone = FillZone(db);
        if (zone == null) { _report = "Zone not found."; return; }
        var plane = new Plane(ZoneDatabase.Centroid(zone.points), atlas.sphereRadius + 1000f);
        if (!TryPoly(plane, zone.points, out var area)) { _report = "Zone is too large to project (over ~80° across)."; return; }
        var holes = BuildHoles(db, plane);
        var reg = BakeRegistry();
        if (reg == null || reg.entries == null) { _report = "No MapObjectPrototypeRegistry found."; return; }
        var overrides = FindOverrideDatabase();
        var pal = reg.forestMixPalette;
        var unityToReg = new Dictionary<int, int>();
        for (int i = 0; i < reg.entries.Length; i++)
            if (reg.entries[i] != null && reg.entries[i].unityTerrainPrototypeIndex >= 0) unityToReg[reg.entries[i].unityTerrainPrototypeIndex] = i;

        var gridMin = new Vector2[6]; var tileSize = new float[6];
        for (int f = 0; f < 6; f++)
        {
            if (!atlas.faces[f].valid) continue;
            float mx = float.MaxValue, mz = float.MaxValue;
            foreach (var t in atlas.faces[f].terrains) { var p = t.GetPosition(); mx = Mathf.Min(mx, p.x); mz = Mathf.Min(mz, p.z); }
            gridMin[f] = new Vector2(mx, mz);
            tileSize[f] = atlas.faces[f].terrains[0].terrainData.size.x;
        }

        // Each tree's blotch expanded like the runtime does (count = ceil(density·πr²), radius 0 = 1 tree,
        // density multiplier 1); mix stands split per tree with the real pick, so patch blotches count as
        // one species. Instances are binned by their stand's centre cell.
        float cell = S.probeCell;
        var total = new Dictionary<int, double>();
        var cells = new Dictionary<long, Dictionary<int, double>>();
        int stands = 0, mixStands = 0;
        double instances = 0;
        foreach (var (t, f) in TerrainsNear(atlas, plane, area.bounds))
        {
            var td = t.terrainData; Vector3 tp = t.GetPosition(), sz = td.size;
            sbyte gx = (sbyte)Mathf.RoundToInt((tp.x - gridMin[f].x) / tileSize[f]);
            sbyte gy = (sbyte)Mathf.RoundToInt((tp.z - gridMin[f].y) / tileSize[f]);
            foreach (var tr in td.treeInstances)
            {
                if (!unityToReg.TryGetValue(tr.prototypeIndex, out int ri)) continue;
                var e = reg.entries[ri];
                if (S.probeTreesOnly && e.instanceAlways) continue;
                var d = atlas.FlatToDir(f, tp.x + tr.position.x * sz.x, tp.z + tr.position.z * sz.z);
                if (!plane.Project(d, out var p) || !area.Contains(p)) continue;
                bool inHole = false;
                foreach (var h in holes) if (h.Contains(p)) { inHole = true; break; }
                if (inHole) continue;

                uint seed = CustomTypes.BlotchHash.PositionSeed(tr.position, tr.prototypeIndex);
                float r = 0f, dens = 0f; int mix = -1;
                if (overrides != null && overrides.TryGetOverride((FaceId)f, gx, gy, seed, out var ov)) { r = ov.radius; dens = ov.density; mix = ov.MixIndex; }
                else if (overrides != null && overrides.TryGetPrototypeDefault(ri, out var pd)) { r = pd.radius; dens = pd.density; }
                int n = r < 0.001f ? 1 : Mathf.Clamp(Mathf.CeilToInt(dens * Mathf.PI * r * r), 0, 4096);
                if (n == 0) continue;

                long key = ((long)Mathf.FloorToInt(p.x / cell) << 32) ^ (uint)Mathf.FloorToInt(p.y / cell);
                if (!cells.TryGetValue(key, out var cd)) cells[key] = cd = new Dictionary<int, double>();
                void Add(int proto, double c)
                {
                    total.TryGetValue(proto, out double a); total[proto] = a + c;
                    cd.TryGetValue(proto, out double b); cd[proto] = b + c;
                }
                if (mix >= 0 && pal != null && pal.Representative(mix) >= 0)
                {
                    // The bake's packedPos isn't known here; hash on the seed alone (same statistics).
                    uint hb = CustomTypes.ForestMixPalette.MixBlotchHash(seed, 0u);
                    for (uint i = 0; i < (uint)n; i++) { int sp = pal.Pick(mix, hb, i); if (sp >= 0) Add(sp, 1); }
                    mixStands++;
                }
                else Add(ri, n);
                stands++; instances += n;
            }
        }
        if (instances <= 0) { _report = $"Probe '{S.zone}': no trees found in the zone."; return; }

        // Shares, Shannon evenness.
        var shares = new List<KeyValuePair<int, double>>();
        foreach (var kv in total) shares.Add(new KeyValuePair<int, double>(kv.Key, kv.Value / instances));
        shares.Sort((a, b) => b.Value.CompareTo(a.Value));
        double H = 0; foreach (var s in shares) if (s.Value > 0) H -= s.Value * Math.Log(s.Value);
        int species = shares.Count;
        double J = species > 1 ? H / Math.Log(species) : 1.0;

        // Dispersion index: observed variance of per-cell species shares over what random per-tree
        // mixing gives (p(1-p)/n per cell). ~1 random, > 1 patchy, < 1 more even than random.
        double num = 0, den = 0; int usedCells = 0;
        foreach (var cd in cells.Values)
        {
            double nc = 0; foreach (var v in cd.Values) nc += v;
            if (nc < 2) continue;
            usedCells++;
            foreach (var s in shares)
            {
                cd.TryGetValue(s.Key, out double c);
                double x = c / nc, pS = s.Value;
                num += (x - pS) * (x - pS);
                den += pS * (1 - pS) / nc;
            }
        }
        double D = den > 0 ? num / den : double.NaN;
        // A mix blotch with patchiness q of m trees gives D ≈ q·m (golden-ratio blotches add ~0), so
        // q ≈ D / m reproduces the measured clumping.
        double m = instances / Math.Max(1, stands);
        _probePatch = double.IsNaN(D) ? 0f : Mathf.Clamp01((float)(D / Math.Max(1.0, m)));
        _probeCounts = total; _probeZone = S.zone;

        var sb = new System.Text.StringBuilder();
        sb.Append($"Probe '{S.zone}': {stands:N0} stands ({mixStands:N0} mixed), {instances:N0} trees, {species} species, {sw.ElapsedMilliseconds} ms\n");
        // Density: trees over the zone minus excluded zones (at sea level, before any sea / slope /
        // texture filtering, so it reads a little low where the zone has water or bare rock).
        double zoneM2 = FreeArea(area, holes);
        if (zoneM2 > 1) sb.Append($"Forest density ≈ {instances / zoneM2:F3} trees/m² over {zoneM2 / 1e6:F2} km² " +
                                  $"(use it as 'Forest density' to replicate; mixes store only species and patchiness).\n");
        foreach (var s in shares)
        {
            var e = reg.GetEntry(s.Key);
            sb.Append($"  {(e != null ? e.name : "#" + s.Key),-28} {s.Value * 100.0,6:F1}%   ({total[s.Key]:N0})\n");
        }
        sb.Append($"Shannon H = {H:F3}, evenness J = {(species > 1 ? J.ToString("F3") : "—")} (1 = all species equally common)\n");
        sb.Append(double.IsNaN(D) ? "Dispersion: not enough trees per cell.\n"
            : $"Dispersion index D = {D:F2} over {usedCells:N0} cells of {cell:F0} m " +
              $"({(D < 0.8 ? "more even than random" : D <= 1.25 ? "about random" : "patchy")}).\n");
        sb.Append($"Suggested patchiness ≈ {_probePatch:F2} (D / {m:F1} trees per stand).");
        _report = sb.ToString();
    }

    private void CreateMixFromProbe()
    {
        if (_probeCounts == null || _probeCounts.Count == 0) return;
        var reg = BakeRegistry();
        if (reg == null) { _report = "No MapObjectPrototypeRegistry found."; return; }
        var pal = reg.forestMixPalette != null ? reg.forestMixPalette : CreatePalette(reg);
        double sum = 0; foreach (var v in _probeCounts.Values) sum += v;
        var list = new List<KeyValuePair<int, double>>(_probeCounts);
        list.Sort((a, b) => b.Value.CompareTo(a.Value));

        string baseName = $"Probe {_probeZone}", name = baseName;
        for (int k = 2; pal.FindMix(name) >= 0; k++) name = $"{baseName} ({k})";
        var mix = new CustomTypes.ForestMixPalette.Mix { name = name, patchiness = _probePatch };
        foreach (var kv in list)
        {
            float w = (float)(kv.Value / sum);
            if (w < 0.005f) continue;   // drop strays under 0.5%
            if (mix.members.Count >= CustomTypes.ForestMixPalette.MaxMembers) break;
            mix.members.Add(new CustomTypes.ForestMixPalette.Member { prototypeIndex = kv.Key, weight = Mathf.Round(w * 1000f) / 1000f });
        }
        Undo.RecordObject(pal, "Create forest mix");
        pal.mixes.Add(mix);
        pal.MarkDirty();
        EditorUtility.SetDirty(pal);
        AssetDatabase.SaveAssetIfDirty(pal);
        S.useMix = true; S.mixName = name;
        EditorPrefs.SetString(PrefKey, JsonUtility.ToJson(S));
        string problem = pal.Validate(pal.MixCount - 1, reg);
        _report += $"\n\nCreated mix '{name}' ({mix.members.Count} members, patchiness {mix.patchiness:F2}) and selected it." +
                   (problem != null ? "\nWarning: " + problem : "");
    }

    // ═══════════════════════════════ scene preview ═══════════════════════════════

    private void OnSceneGUI(SceneView view)
    {
        if (_dirs == null || Event.current.type != EventType.Repaint) return;
        var cam = view.camera.transform.position;
        Handles.color = new Color(0.3f, 1f, 0.4f, 0.9f);
        float Rs = (ZoneOverlay.Atlas()?.sphereRadius ?? 7162f) + 1000f;
        const int N = 20;
        var ring = new Vector3[N + 1];
        for (int si = 0; si < _dirs.Count; si++)
        {
            var d = _dirs[si];
            float rad = _radii != null ? _radii[si] : S.radius;
            if (!ZoneOverlay.ToFlat(d, out Vector3 w)) continue;
            if (rad < 0.01f)
            {
                if ((w - cam).sqrMagnitude > 600f * 600f) continue;
                Handles.color = new Color(1f, 0.85f, 0.3f, 0.95f);              // single trees: yellow dots
                Handles.DotHandleCap(0, w, Quaternion.identity, HandleUtility.GetHandleSize(w) * 0.012f, EventType.Repaint);
                continue;
            }
            Handles.color = Color.Lerp(new Color(1f, 0.6f, 0.2f, 0.9f), new Color(0.3f, 1f, 0.4f, 0.9f), Mathf.Clamp01(rad / Mathf.Max(0.01f, S.radius)));
            float ang = rad / Rs;                                         // true stand radius on the planet
            float cosA = Mathf.Cos(ang), sinA = Mathf.Sin(ang);
            if ((w - cam).sqrMagnitude > 1200f * 1200f) continue;          // only nearby stands, keeps the view fast
            Vector3 t1 = Vector3.Cross(d, Mathf.Abs(d.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
            Vector3 t2 = Vector3.Cross(d, t1);
            bool ok = true;
            for (int i = 0; i <= N && ok; i++)
            {
                float a = i / (float)N * Mathf.PI * 2f;
                ok = ZoneOverlay.ToFlat((d * cosA + (t1 * Mathf.Cos(a) + t2 * Mathf.Sin(a)) * sinA).normalized, out ring[i]);
            }
            if (ok) Handles.DrawPolyLine(ring);
        }
    }
}
#endif
