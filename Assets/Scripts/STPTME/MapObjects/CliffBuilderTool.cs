#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Cliff Builder (Map Object Authoring tab). Covers steep ground with rock faces built from kit prototypes:
///   1. Find cliffs: heights on a 2 m grid around a centre; cells at or above the slope threshold, grouped into
///      connected bands; bands shorter than the minimum height are dropped. Cities, lakes, and a margin around
///      roads, ski slopes and rivers are cut out.
///   2. Face direction: the downhill direction, smoothed over ~10 m so a face reads as one plane.
///   3. Roles by height within each band: Base pieces (full pillar clusters) along the foot, Face pieces (single
///      pillars, plain faces) through the middle, Top pieces (the small pillars) along the upper edge.
///   4. Style: a large-scale noise picks Straight = walls (contour courses ~12 m tall, one row of big pillars per
///      course standing on the contour with a full vertical face, ledges between) or Stepped = rock skin (pieces
///      lying back with the slope, half sticking out). A second noise picks light or dark rock in large patches.
///   5. A cell counts as covered when its ground point is inside a placed piece's box. Skin and fill pieces cover
///      what the walls leave bare (ledges excepted). Small pillars and rubble break up the top edge.
///   6. Write: World-fixed Map Object Database entries (exact rotation, height and scale), recorded as a run in
///      CliffBuilderRuns.json so the whole run can be removed again.
/// Needs Play mode (terrain heights come from ChunkManager), like the placement tool.
/// </summary>
public class CliffBuilderTool : IMapObjectAuthoringTool
{
    public string DisplayName => "Cliff Builder";

    public enum Tier { Base, Face, Top, Fill, Rubble }
    public enum Style { Both, Straight, Stepped }
    public enum Shade { Any, Light, Dark }
    public enum StyleMode { Mixed, Straight, Stepped }

    [Serializable]
    public class KitPiece
    {
        public string name;         // registry entry name; resolved to 'prototype' when it matches
        public int prototype = -1;
        public float weight = 1f;
        public Tier tier;
        public Style style;
        public Shade shade;
        public float yawOffset;     // degrees, so the prefab's best face points downhill (+Z by default)
    }

    [Serializable]
    private class Settings
    {
        public Vector3 center = new Vector3(6593.02f, -1542.45f, -4642.59f);
        public float radius = 300f;
        public float slopeMin = 45f;
        public float minRelief = 15f;
        public float lineMargin = 4f;

        public StyleMode styleMode = StyleMode.Mixed;
        public float styleScale = 150f;      // metres per noise feature
        public float styleBias = 0f;         // -1 all stepped .. +1 all straight
        public float styleBlend = 0.15f;
        public float shadeScale = 120f;
        public float shadeBias = 0f;         // -1 all light .. +1 all dark
        public float shadeBlend = 0.2f;

        public float footShare = 0.25f;      // lowest share of a band's height: Base pieces
        public float topShare = 0.15f;       // highest share: Top pieces

        // Walls (B, 'Straight'): contour courses this tall; pieces 1.05-1.35x the course, standing proud
        public float wallStep = 12f;
        public float wallHMin = 1.05f, wallHMax = 1.35f;            // x course height
        public float straightAMin = 0.8f, straightAMax = 1.2f;      // wall piece width/height
        public float wallOverlap = 0.15f;
        public float wallLeanMax = 3f;
        public float baseAMin = 0.9f, baseAMax = 1.3f;              // foot-course clusters width/height
        // Skin (A, 'Stepped'): pieces lying back with the slope, partly sticking out
        public float steppedHMin = 5f, steppedHMax = 9f, steppedAMin = 1.0f, steppedAMax = 1.5f;
        public float skinLean = 0.85f;       // 1 = face parallel to the slope
        public float skinLeanMax = 45f;
        public float protrude = 0.55f;       // share of a skin piece's depth out of the slope
        public float topHMin = 2f, topHMax = 4.5f, topAMin = 0.9f, topAMax = 1.4f;
        public float fillHMin = 2.5f, fillHMax = 5f, fillAMin = 0.8f, fillAMax = 1.3f;
        public float rubbleHMin = 0.6f, rubbleHMax = 1.8f;

        public float hideBox = 0.9f;         // share of a piece's box that hides the ground under it
        public float anchorBandShare = 0.5f; // a big piece needs this share of what it hides to be cliff, else fill
        public int fillPasses = 2;
        public float yawJitter = 10f;
        public float tiltJitter = 4f;
        public float sink = 0.4f;            // metres the front-bottom edge goes below the ground
        public float faceSmooth = 10f;       // metres
        public float crestSpacing = 5f;
        public float ledgeRubbleChance = 0.25f;
        public int seed = 1;
        public int budget = 30000;

        public List<KitPiece> kit = DefaultKit();
    }

    private static KitPiece K(string name, Tier t, Shade sh, float w = 1f, Style st = Style.Both) =>
        new KitPiece { name = name, tier = t, shade = sh, weight = w, style = st };

    private static List<KitPiece> DefaultKit() => new List<KitPiece>
    {
        // foot: full pillar clusters
        K("Rocks_Gray_01c", Tier.Base, Shade.Light, 1.5f), K("Rocks_Gray_02c", Tier.Base, Shade.Dark, 1.5f),
        K("Rocks_Gray_01a", Tier.Base, Shade.Light),       K("Rocks_Gray_02a.001", Tier.Base, Shade.Dark),
        // face: single pillars and the pillar trio
        K("Rocks_Gray_01c_Main", Tier.Face, Shade.Light, 1.5f), K("Rocks_Gray_02c_Main", Tier.Face, Shade.Dark, 1.5f),
        K("Rocks_Gray_01b_Main", Tier.Face, Shade.Light),       K("Rocks_Gray_02b.001_Main", Tier.Face, Shade.Dark),
        K("Rocks_Gray_01a_Main", Tier.Face, Shade.Light),       K("Rocks_Gray_02a.001_Main", Tier.Face, Shade.Dark),
        K("Rocks_Gray_01d", Tier.Face, Shade.Light, 0.3f, Style.Stepped), K("Rocks_Gray_02d", Tier.Face, Shade.Dark, 0.3f, Style.Stepped),
        // top edge: the small pillars
        K("Rocks_Gray_01c_Small", Tier.Top, Shade.Light), K("Rocks_Gray_02c_Small", Tier.Top, Shade.Dark),
        K("Rocks_Gray_01a_Small", Tier.Top, Shade.Light), K("Rocks_Gray_02a.001_Small", Tier.Top, Shade.Dark),
        // fill
        K("Rocks_Gray_01b", Tier.Fill, Shade.Light), K("Rocks_Gray_02b.001", Tier.Fill, Shade.Dark),
        K("Rocks_Gray_01b_Main", Tier.Fill, Shade.Light), K("Rocks_Gray_02b.001_Main", Tier.Fill, Shade.Dark),
        K("Rocks_Gray_02a", Tier.Fill, Shade.Any, 0.6f),
        // rubble
        K("Rock_Medium_01", Tier.Rubble, Shade.Any), K("Rock_Medium_03", Tier.Rubble, Shade.Any),
        K("Rock_Small_01", Tier.Rubble, Shade.Any),  K("Rock_Small_03", Tier.Rubble, Shade.Any),
        K("Rocks_Gray_02a", Tier.Rubble, Shade.Any, 0.6f),
    };

    private const string PrefKey = "STPTME.CliffBuilder.Settings.v6";
    private Settings _s;

    private Settings S
    {
        get
        {
            if (_s != null) return _s;
            string json = EditorPrefs.GetString(PrefKey, "");
            try { _s = string.IsNullOrEmpty(json) ? new Settings() : JsonUtility.FromJson<Settings>(json); }
            catch { _s = new Settings(); }
            if (_s.kit == null || _s.kit.Count == 0) _s.kit = DefaultKit();
            return _s;
        }
    }

    private void SaveSettings() => EditorPrefs.SetString(PrefKey, JsonUtility.ToJson(S));

    /// <summary>Kit entries carry a registry name; refresh their index from it (the registry can be reordered).</summary>
    private static int ResolveKit(List<KitPiece> kit, MapObjectPrototypeRegistry reg)
    {
        int missing = 0;
        foreach (var k in kit)
        {
            if (k == null || string.IsNullOrEmpty(k.name)) continue;
            int idx = -1;
            for (int i = 0; i < reg.entries.Length; i++)
                if (reg.entries[i] != null && reg.entries[i].name == k.name) { idx = i; break; }
            if (idx >= 0) k.prototype = idx; else missing++;
        }
        return missing;
    }

    private struct Piece
    {
        public int proto;
        public Vector3 position;
        public Quaternion rotation;
        public Vector3 scale;   // (width, height, width) multipliers of the prefab
    }

    private readonly List<Piece> _pieces = new List<Piece>();
    private string _stats = "";
    private GameObject _previewRoot;
    private bool _pickingCentre;
    private Vector2 _scroll;
    private string[] _protoNames = new string[0];
    private bool _foldSizes, _foldPose;

    // ── Runs (removable batches) ─────────────────────────────────────────────
    [Serializable] private class Run { public string id; public string time; public Vector3 center; public float radius; public int seed; public List<long> ids = new List<long>(); }
    [Serializable] private class RunFile { public List<Run> runs = new List<Run>(); }
    private static string RunsPath => Path.Combine(Application.dataPath, "Scripts/STPTME/CliffBuilderRuns.json");
    private RunFile _runs;

    private RunFile Runs
    {
        get
        {
            if (_runs != null) return _runs;
            try { _runs = File.Exists(RunsPath) ? JsonUtility.FromJson<RunFile>(File.ReadAllText(RunsPath)) : new RunFile(); }
            catch { _runs = new RunFile(); }
            if (_runs.runs == null) _runs.runs = new List<Run>();
            return _runs;
        }
    }

    private void SaveRuns() => File.WriteAllText(RunsPath, JsonUtility.ToJson(Runs, true));

    // ═════════════════════════════════════ GUI ═════════════════════════════════════

    private static void Range(string label, ref float a, ref float b, float min, float max)
    {
        using (new EditorGUILayout.HorizontalScope())
        {
            EditorGUILayout.PrefixLabel(label);
            a = EditorGUILayout.FloatField(a, GUILayout.Width(48));
            EditorGUILayout.MinMaxSlider(ref a, ref b, min, max);
            b = EditorGUILayout.FloatField(b, GUILayout.Width(48));
        }
    }

    public void OnDashboardGUI(MapObjectDatabase database, MapObjectPrototypeRegistry registry)
    {
        if (registry == null || registry.entries == null) { EditorGUILayout.HelpBox("Assign a Prototype Registry.", MessageType.Warning); return; }
        if (_protoNames.Length != registry.entries.Length)
        {
            _protoNames = new string[registry.entries.Length];
            for (int i = 0; i < registry.entries.Length; i++) _protoNames[i] = $"[{i}] {(registry.entries[i]?.name ?? "null")}";
        }

        var s = S;
        int missing = ResolveKit(s.kit, registry);
        _scroll = EditorGUILayout.BeginScrollView(_scroll);
        if (missing > 0) EditorGUILayout.HelpBox($"{missing} kit piece(s) name a prototype the registry doesn't have (yet). They're skipped.", MessageType.Warning);
        EditorGUI.BeginChangeCheck();

        EditorGUILayout.LabelField("Region", EditorStyles.boldLabel);
        s.center = EditorGUILayout.Vector3Field("Centre", s.center);
        using (new EditorGUILayout.HorizontalScope())
        {
            GUI.backgroundColor = _pickingCentre ? new Color(0.4f, 1f, 0.5f) : Color.white;
            if (GUILayout.Button(_pickingCentre ? "Click the terrain…" : "Pick centre in Scene")) _pickingCentre = !_pickingCentre;
            GUI.backgroundColor = Color.white;
            if (GUILayout.Button("Frame region")) FrameRegion();
        }
        s.radius = EditorGUILayout.Slider("Radius (m)", s.radius, 20f, 1500f);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Finding cliffs", EditorStyles.boldLabel);
        s.slopeMin = EditorGUILayout.Slider("Slope threshold (°)", s.slopeMin, 25f, 75f);
        s.minRelief = EditorGUILayout.Slider("Minimum height (m)", s.minRelief, 2f, 60f);
        s.lineMargin = EditorGUILayout.Slider("Road / river margin (m)", s.lineMargin, 0f, 30f);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Style", EditorStyles.boldLabel);
        s.styleMode = (StyleMode)EditorGUILayout.EnumPopup(new GUIContent("Style", "Straight = wall courses, Stepped = rock skin, Mixed = patches of both"), s.styleMode);
        using (new EditorGUI.DisabledScope(s.styleMode != StyleMode.Mixed))
        {
            s.styleBias = EditorGUILayout.Slider("Skin ← → Walls", s.styleBias, -1f, 1f);
            s.styleScale = EditorGUILayout.Slider("Style patch size (m)", s.styleScale, 30f, 800f);
            s.styleBlend = EditorGUILayout.Slider("Blend zone", s.styleBlend, 0f, 0.5f);
        }
        s.shadeBias = EditorGUILayout.Slider("Light ← → Dark rock", s.shadeBias, -1f, 1f);
        s.shadeScale = EditorGUILayout.Slider("Light/dark patch size (m)", s.shadeScale, 20f, 800f);
        s.shadeBlend = EditorGUILayout.Slider("Light/dark blend", s.shadeBlend, 0f, 0.5f);
        s.footShare = EditorGUILayout.Slider("Foot share (full clusters)", s.footShare, 0f, 0.6f);
        s.topShare = EditorGUILayout.Slider("Top share (small pillars)", s.topShare, 0f, 0.5f);
        s.hideBox = EditorGUILayout.Slider("Piece hides (x its box)", s.hideBox, 0.5f, 1.2f);
        s.fillPasses = EditorGUILayout.IntSlider("Fill passes", s.fillPasses, 0, 4);
        s.ledgeRubbleChance = EditorGUILayout.Slider("Rubble on wall ledges", s.ledgeRubbleChance, 0f, 1f);
        s.crestSpacing = EditorGUILayout.Slider("Top-edge rubble spacing (m)", s.crestSpacing, 1f, 20f);

        _foldSizes = EditorGUILayout.Foldout(_foldSizes, "Sizes (height in m, width/height)", true);
        if (_foldSizes)
        {
            s.wallStep = EditorGUILayout.Slider("Wall course height (m)", s.wallStep, 3f, 40f);
            Range("Wall piece (x course)", ref s.wallHMin, ref s.wallHMax, 0.6f, 2.5f);
            Range("Wall piece width", ref s.straightAMin, ref s.straightAMax, 0.3f, 3f);
            s.wallOverlap = EditorGUILayout.Slider("Wall overlap", s.wallOverlap, 0f, 0.6f);
            Range("Foot cluster width", ref s.baseAMin, ref s.baseAMax, 0.3f, 3f);
            Range("Skin piece height", ref s.steppedHMin, ref s.steppedHMax, 1f, 40f);
            Range("Skin piece width", ref s.steppedAMin, ref s.steppedAMax, 0.3f, 3f);
            Range("Top height", ref s.topHMin, ref s.topHMax, 0.5f, 20f);
            Range("Top width", ref s.topAMin, ref s.topAMax, 0.3f, 3f);
            Range("Fill height", ref s.fillHMin, ref s.fillHMax, 0.5f, 20f);
            Range("Fill width", ref s.fillAMin, ref s.fillAMax, 0.3f, 3f);
            Range("Rubble height", ref s.rubbleHMin, ref s.rubbleHMax, 0.2f, 5f);
        }

        _foldPose = EditorGUILayout.Foldout(_foldPose, "Pose", true);
        if (_foldPose)
        {
            s.wallLeanMax = EditorGUILayout.Slider("Wall lean back max (°)", s.wallLeanMax, 0f, 30f);
            s.skinLean = EditorGUILayout.Slider("Skin lies with slope", s.skinLean, 0f, 1f);
            s.skinLeanMax = EditorGUILayout.Slider("Skin lean max (°)", s.skinLeanMax, 0f, 70f);
            s.protrude = EditorGUILayout.Slider("Skin sticks out (x depth)", s.protrude, 0.1f, 1f);
            s.yawJitter = EditorGUILayout.Slider("Turn jitter (±°)", s.yawJitter, 0f, 45f);
            s.tiltJitter = EditorGUILayout.Slider("Tilt jitter (±°)", s.tiltJitter, 0f, 20f);
            s.sink = EditorGUILayout.Slider("Sink (m)", s.sink, 0f, 4f);
            s.faceSmooth = EditorGUILayout.Slider("Face smoothing (m)", s.faceSmooth, 0f, 40f);
            s.anchorBandShare = EditorGUILayout.Slider("Anchor must sit on cliff (share)", s.anchorBandShare, 0f, 1f);
        }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Kit", EditorStyles.boldLabel);
        int remove = -1;
        for (int i = 0; i < s.kit.Count; i++)
        {
            var k = s.kit[i];
            using (new EditorGUILayout.HorizontalScope())
            {
                if (k.prototype < 0 || k.prototype >= _protoNames.Length)
                {
                    // named piece not in the registry yet: show the name, pick one to replace it
                    int pick = EditorGUILayout.Popup(-1, _protoNames, GUILayout.Width(18));
                    EditorGUILayout.LabelField($"(missing) {k.name}", GUILayout.MinWidth(100));
                    if (pick >= 0) { k.prototype = pick; k.name = registry.entries[pick]?.name; }
                }
                else
                {
                    int cur = k.prototype;
                    k.prototype = EditorGUILayout.Popup(k.prototype, _protoNames, GUILayout.MinWidth(120));
                    if (k.prototype != cur || string.IsNullOrEmpty(k.name)) k.name = registry.entries[k.prototype]?.name;
                }
                k.tier = (Tier)EditorGUILayout.EnumPopup(k.tier, GUILayout.Width(56));
                using (new EditorGUI.DisabledScope(k.tier == Tier.Rubble || k.tier == Tier.Fill))
                    k.style = (Style)EditorGUILayout.EnumPopup(k.style, GUILayout.Width(62));
                k.shade = (Shade)EditorGUILayout.EnumPopup(k.shade, GUILayout.Width(48));
                k.weight = EditorGUILayout.FloatField(k.weight, GUILayout.Width(34));
                k.yawOffset = EditorGUILayout.FloatField(k.yawOffset, GUILayout.Width(34));
                if (GUILayout.Button("×", GUILayout.Width(20))) remove = i;
            }
        }
        if (remove >= 0) s.kit.RemoveAt(remove);
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("+ Add piece")) s.kit.Add(new KitPiece { prototype = s.kit.Count > 0 ? s.kit[s.kit.Count - 1].prototype : 153 });
            if (GUILayout.Button("Default kit")) s.kit = DefaultKit();
        }
        EditorGUILayout.LabelField("Columns: prototype · role · style · light/dark · weight · turn. Base = foot, Face = middle, Top = upper edge. Pieces face downhill with +Z; 'turn' corrects a prefab whose best face points elsewhere.", EditorStyles.wordWrappedMiniLabel);

        EditorGUILayout.Space();
        s.seed = EditorGUILayout.IntField("Seed", s.seed);
        s.budget = EditorGUILayout.IntField("Piece budget", s.budget);
        if (EditorGUI.EndChangeCheck()) SaveSettings();
        if (GUILayout.Button("Reset settings to defaults")) { var ctr = s.center; _s = new Settings { center = ctr }; SaveSettings(); }

        EditorGUILayout.Space();
        using (new EditorGUI.DisabledScope(!Application.isPlaying))
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Preview", GUILayout.Height(28))) { Generate(registry); BuildPreview(registry); }
                if (GUILayout.Button("Clear preview", GUILayout.Height(28))) ClearPreview();
            }
            using (new EditorGUI.DisabledScope(_pieces.Count == 0))
            {
                GUI.backgroundColor = new Color(1f, 0.75f, 0.4f);
                if (GUILayout.Button($"Write {_pieces.Count} pieces to the database", GUILayout.Height(28))) Write(database);
                GUI.backgroundColor = Color.white;
            }
        }
        if (!Application.isPlaying) EditorGUILayout.HelpBox("Enter Play mode: terrain heights come from the running ChunkManager.", MessageType.Info);
        if (!string.IsNullOrEmpty(_stats)) EditorGUILayout.HelpBox(_stats, MessageType.None);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Runs", EditorStyles.boldLabel);
        if (Runs.runs.Count == 0) EditorGUILayout.LabelField("None yet.", EditorStyles.miniLabel);
        for (int i = Runs.runs.Count - 1; i >= 0; i--)
        {
            var r = Runs.runs[i];
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField($"{r.time}  ·  {r.ids.Count} pieces  ·  r {r.radius:F0} m  ·  seed {r.seed}", EditorStyles.miniLabel);
                if (GUILayout.Button("Go", GUILayout.Width(34))) { S.center = r.center; S.radius = r.radius; FrameRegion(); }
                if (GUILayout.Button("Remove", GUILayout.Width(64))
                    && EditorUtility.DisplayDialog("Remove cliff run", $"Remove the {r.ids.Count} pieces written by this run from the Map Object Database?", "Remove", "Cancel"))
                    RemoveRun(database, i);
            }
        }
        EditorGUILayout.EndScrollView();
    }

    public void OnToolDeactivated()
    {
        _pickingCentre = false;
    }

    public void OnSceneGUI(SceneView view, MapObjectDatabase database, MapObjectPrototypeRegistry registry)
    {
        var settings = TerrainManagementSettings.Instance;
        if (settings == null) return;
        Vector3 c = settings.sphereCenter;
        Vector3 up = (S.center - c).normalized;
        Handles.color = new Color(1f, 0.7f, 0.1f, 0.9f);
        Handles.DrawWireDisc(S.center, up, S.radius, 3f);
        Handles.DrawWireDisc(S.center, up, 2f, 3f);

        if (!_pickingCentre) return;
        Event e = Event.current;
        int id = GUIUtility.GetControlID(FocusType.Passive);
        if (e.type == EventType.Layout) HandleUtility.AddDefaultControl(id);
        if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape) { _pickingCentre = false; e.Use(); return; }
        if (e.type == EventType.MouseDown && e.button == 0 && HandleUtility.nearestControl == id)
        {
            Ray ray = HandleUtility.GUIPointToWorldRay(e.mousePosition);
            if (STPTME.MapObjects.AuthoringRaycast.TryRaycastTerrain(ray, 5000f, out RaycastHit hit))
            {
                S.center = hit.point;
                SaveSettings();
                _pickingCentre = false;
                GUIUtility.hotControl = 0;
                e.Use();
                view.Repaint();
            }
        }
    }

    private void FrameRegion()
    {
        var sv = SceneView.lastActiveSceneView;
        if (sv == null) return;
        sv.Frame(new Bounds(S.center, Vector3.one * S.radius * 1.6f), false);
    }

    // ═════════════════════════════════════ Generation ═════════════════════════════════════

    private const float Step = 2f;

    private static void BoxBlur(float[] a, int n, int r)
    {
        if (r <= 0) return;
        var tmp = new float[a.Length];
        for (int j = 0; j < n; j++)
        {
            float sum = 0f; int cnt = 0;
            for (int i = -r; i <= r; i++) if (i >= 0 && i < n) { sum += a[j * n + i]; cnt++; }
            for (int i = 0; i < n; i++)
            {
                tmp[j * n + i] = sum / cnt;
                int add = i + r + 1, rem = i - r;
                if (add < n) { sum += a[j * n + add]; cnt++; }
                if (rem >= 0) { sum -= a[j * n + rem]; cnt--; }
            }
        }
        for (int i = 0; i < n; i++)
        {
            float sum = 0f; int cnt = 0;
            for (int j = -r; j <= r; j++) if (j >= 0 && j < n) { sum += tmp[j * n + i]; cnt++; }
            for (int j = 0; j < n; j++)
            {
                a[j * n + i] = sum / cnt;
                int add = j + r + 1, rem = j - r;
                if (add < n) { sum += tmp[add * n + i]; cnt++; }
                if (rem >= 0) { sum -= tmp[rem * n + i]; cnt--; }
            }
        }
    }

    private static KitPiece Pick(List<KitPiece> kit, System.Random rng)
    {
        float total = 0f;
        foreach (var k in kit) total += k.weight;
        float r = (float)rng.NextDouble() * total;
        foreach (var k in kit) { r -= k.weight; if (r <= 0f) return k; }
        return kit[kit.Count - 1];
    }

    private static float Rand(System.Random rng, float a, float b) => a + (float)rng.NextDouble() * (b - a);

    private void Generate(MapObjectPrototypeRegistry registry)
    {
        _pieces.Clear();
        var s = S;
        var settings = TerrainManagementSettings.Instance;
        var cm = ChunkManager.Instance;
        if (settings == null || cm == null) { _stats = "No ChunkManager: enter Play mode first."; return; }
        var t0 = DateTime.Now;

        // ── Kit ──
        ResolveKit(s.kit, registry);
        var meshSize = new Dictionary<int, Vector3>();
        var meshCenter = new Dictionary<int, Vector3>();
        var byTier = new Dictionary<Tier, List<KitPiece>>();
        foreach (Tier t in Enum.GetValues(typeof(Tier))) byTier[t] = new List<KitPiece>();
        foreach (var k in s.kit)
        {
            if (k == null || k.weight <= 0f || k.prototype < 0 || k.prototype >= registry.entries.Length) continue;
            var en = registry.entries[k.prototype];
            if (en?.sourcePrefab == null) continue;
            if (!meshSize.ContainsKey(k.prototype)) { meshSize[k.prototype] = PrefabSize(en.sourcePrefab, out var mc); meshCenter[k.prototype] = mc; }
            byTier[k.tier].Add(k);
        }
        if (byTier[Tier.Base].Count + byTier[Tier.Face].Count + byTier[Tier.Fill].Count == 0) { _stats = "The kit has no Base, Face or Fill pieces in the registry."; return; }
        Tier[] Chain(Tier t) => t == Tier.Base ? new[] { Tier.Base, Tier.Face, Tier.Fill }
                              : t == Tier.Face ? new[] { Tier.Face, Tier.Base, Tier.Fill }
                              : t == Tier.Top ? new[] { Tier.Top, Tier.Face, Tier.Base }
                              : t == Tier.Fill ? new[] { Tier.Fill, Tier.Face, Tier.Base }
                              : new[] { Tier.Rubble };
        var pickBuf = new List<KitPiece>();
        // Weighted pick for a role, honouring style and light/dark when the kit allows, relaxing them when not.
        KitPiece PickFor(Tier t, bool straight, bool dark, System.Random r)
        {
            foreach (var tier in Chain(t))
                for (int relax = 0; relax < 3; relax++)
                {
                    pickBuf.Clear();
                    foreach (var k in byTier[tier])
                    {
                        bool styleOk = relax >= 2 || k.style == Style.Both || (k.style == Style.Straight) == straight;
                        bool shadeOk = relax >= 1 || k.shade == Shade.Any || (k.shade == Shade.Dark) == dark;
                        if (styleOk && shadeOk) pickBuf.Add(k);
                    }
                    if (pickBuf.Count > 0) return Pick(pickBuf, r);
                }
            return null;
        }

        // ── Heights on a 2 m grid ──
        Vector3 c = settings.sphereCenter;
        float R = settings.sphereRadius;
        float chunk = settings.halfChunkLinearSize * 2f;
        Vector3 up0 = (s.center - c).normalized;
        Vector3 east = Vector3.Cross(Mathf.Abs(up0.y) < 0.99f ? Vector3.up : Vector3.right, up0).normalized;
        Vector3 north = Vector3.Cross(up0, east);
        int half = Mathf.CeilToInt((s.radius + 30f) / Step);
        int n = half * 2 + 1;
        var H = new float[n * n];
        Vector3 DirOf(float u, float v) => (s.center + east * u + north * v - c).normalized;
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                Vector3 d = DirOf((i - half) * Step, (j - half) * Step);
                if (MapObjectChunkMath.TryResolve(c + d * (R + 1000f), c, chunk, settings.faceWorldSize,
                        settings.numberOfChunks, settings.minX, settings.maxX, out var a))
                    H[j * n + i] = cm.SampleTerrainHeight(a.packed, a.face, a.localXMeters, a.localZMeters);
                else H[j * n + i] = float.NaN;
            }
        float Hat(int i, int j) => H[Mathf.Clamp(j, 0, n - 1) * n + Mathf.Clamp(i, 0, n - 1)];
        float Sample(float u, float v)
        {
            float x = u / Step + half, y = v / Step + half;
            int i0 = Mathf.FloorToInt(x), j0 = Mathf.FloorToInt(y);
            float fx = x - i0, fy = y - j0;
            return Mathf.Lerp(Mathf.Lerp(Hat(i0, j0), Hat(i0 + 1, j0), fx), Mathf.Lerp(Hat(i0, j0 + 1), Hat(i0 + 1, j0 + 1), fx), fy);
        }
        int CellOf(float u, float v)
        {
            int i = Mathf.RoundToInt(u / Step) + half, j = Mathf.RoundToInt(v / Step) + half;
            return (i < 0 || j < 0 || i >= n || j >= n) ? -1 : j * n + i;
        }

        // ── Slope, mask ──
        var gx = new float[n * n]; var gy = new float[n * n];
        var mask = new bool[n * n];
        float tanMin = Mathf.Tan(s.slopeMin * Mathf.Deg2Rad);
        float r2 = s.radius * s.radius;
        for (int j = 1; j < n - 1; j++)
            for (int i = 1; i < n - 1; i++)
            {
                int k = j * n + i;
                float dx = (H[k + 1] - H[k - 1]) / (2f * Step), dy = (H[k + n] - H[k - n]) / (2f * Step);
                if (float.IsNaN(dx) || float.IsNaN(dy)) continue;
                gx[k] = dx; gy[k] = dy;
                float u = (i - half) * Step, v = (j - half) * Step;
                if (u * u + v * v > r2 || H[k] <= 1001.5f) continue;
                mask[k] = dx * dx + dy * dy >= tanMin * tanMin;
            }
        int excluded = ApplyExclusions(mask, n, half, DirOf, R, s);

        // ── Bands ──
        var label = new int[n * n];
        var bandMin = new List<float> { 0 }; var bandMax = new List<float> { 0 };
        var stack = new Stack<int>();
        for (int k0 = 0; k0 < n * n; k0++)
        {
            if (!mask[k0] || label[k0] != 0) continue;
            int id = bandMin.Count;
            float mn = float.MaxValue, mx = float.MinValue;
            stack.Push(k0); label[k0] = id;
            while (stack.Count > 0)
            {
                int k = stack.Pop();
                mn = Mathf.Min(mn, H[k]); mx = Mathf.Max(mx, H[k]);
                int ci = k % n, cj = k / n;
                for (int dj = -1; dj <= 1; dj++)
                    for (int di = -1; di <= 1; di++)
                    {
                        int ni = ci + di, nj = cj + dj;
                        if (ni < 0 || nj < 0 || ni >= n || nj >= n) continue;
                        int nk = nj * n + ni;
                        if (mask[nk] && label[nk] == 0) { label[nk] = id; stack.Push(nk); }
                    }
            }
            bandMin.Add(mn); bandMax.Add(mx);
        }
        var keep = new bool[bandMin.Count];
        var terraceOff = new float[bandMin.Count];
        var rngB = new System.Random(s.seed * 7919 + 17);
        int bandsKept = 0;
        for (int b = 1; b < bandMin.Count; b++)
        {
            keep[b] = bandMax[b] - bandMin[b] >= s.minRelief;
            terraceOff[b] = (float)rngB.NextDouble() * s.wallStep;
            if (keep[b]) bandsKept++;
        }
        bool OnFace(int k) => k >= 0 && label[k] > 0 && keep[label[k]];

        // ── Smoothed face direction ──
        var sgx = (float[])gx.Clone(); var sgy = (float[])gy.Clone();
        int br = Mathf.RoundToInt(s.faceSmooth / Step * 0.5f);
        BoxBlur(sgx, n, br); BoxBlur(sgx, n, br);
        BoxBlur(sgy, n, br); BoxBlur(sgy, n, br);
        Vector2 DownAt(int k)
        {
            var d = -new Vector2(sgx[k], sgy[k]);
            if (d.sqrMagnitude < 1e-6f) d = -new Vector2(gx[k], gy[k]);
            return d.sqrMagnitude < 1e-10f ? Vector2.zero : d.normalized;
        }

        // ── Style (0 = stepped, 1 = straight) and shade (0 = light, 1 = dark) fields ──
        float Noise01(float u, float v, float scale, float ox, float oy)
        {
            Vector3 w = (s.center + east * u + north * v) / Mathf.Max(1f, scale);
            float nz = (Mathf.PerlinNoise(w.x + ox, w.y + oy) + Mathf.PerlinNoise(w.y + oy, w.z + ox) + Mathf.PerlinNoise(w.z + ox, w.x + oy)) / 3f;
            return (nz - 0.5f) * 3f + 0.5f;   // the 3-plane average is flat; stretch it back toward 0..1
        }
        float Ramp(float t, float blend) { float bb = Mathf.Max(0.001f, blend); return Mathf.Clamp01((t - (0.5f - bb)) / (2f * bb)); }
        float sx = (s.seed * 0.6180339f) % 1000f, sy = (s.seed * 0.4142135f) % 1000f;
        float StraightChance(float u, float v)
        {
            if (s.styleMode == StyleMode.Straight) return 1f;
            if (s.styleMode == StyleMode.Stepped) return 0f;
            return Ramp(Noise01(u, v, s.styleScale, sx, sy) + s.styleBias * 0.5f, s.styleBlend);
        }
        float DarkChance(float u, float v) => Ramp(Noise01(u, v, s.shadeScale, sy + 311.7f, sx + 77.3f) + s.shadeBias * 0.5f, s.shadeBlend);

        // ── Face cells ──
        var faceCells = new List<int>();
        for (int k = 0; k < n * n; k++) if (OnFace(k)) faceCells.Add(k);
        var covered = new bool[n * n];
        int coveredCount = 0;
        var rng = new System.Random(s.seed * 486187739 + 12345);
        void Shuffle<T>(List<T> l) { for (int x = l.Count - 1; x > 0; x--) { int y = rng.Next(x + 1); var t = l[x]; l[x] = l[y]; l[y] = t; } }
        Vector3 GroundPoint(int q) { float u = (q % n - half) * Step, v = (q / n - half) * Step; Vector3 d = DirOf(u, v); return c + d * (R + H[q] + 0.3f); }
        int CellNear(float u, float v)
        {
            int i = Mathf.Clamp(Mathf.RoundToInt(u / Step) + half, 1, n - 2), j = Mathf.Clamp(Mathf.RoundToInt(v / Step) + half, 1, n - 2);
            return j * n + i;
        }

        var counts = new Dictionary<Tier, int>();
        foreach (Tier t in Enum.GetValues(typeof(Tier))) counts[t] = 0;
        int nWall = 0, nSkin = 0, nLedge = 0, nRefused = 0, nDark = 0;
        bool budgetHit = false;
        var hidden = new List<int>();

        // Places one piece. wall: upright, front-bottom edge at (u,v) 'sink' below groundAlt. skin: leaned back with
        // the slope, centred on the ground point at (u,v), sticking out by 'protrude' of its depth. Every face cell
        // whose ground point ends up inside the piece's (shrunk) box counts as covered. Refused (nothing placed) when
        // less than minShare of the ground it hides is cliff.
        bool PlaceAt(float u, float v, float groundAlt, Vector2 d, KitPiece kp, float hT, float aspect, float lean, bool skin,
                     float minShare, out float topAlt, out float pieceD)
        {
            topAlt = 0f; pieceD = 0f;
            Vector3 ms = meshSize[kp.prototype], mc = meshCenter[kp.prototype];
            float sH = Mathf.Min(hT / Mathf.Max(0.05f, ms.y), hT * 1.6f / Mathf.Max(0.05f, Mathf.Max(ms.x, ms.z)));
            float sW = sH * aspect;
            hT = ms.y * sH;
            float D = ms.z * sW;
            Vector3 radial = DirOf(u, v);
            Vector3 downW = Vector3.ProjectOnPlane(east * d.x + north * d.y, radial).normalized;
            Vector3 fwdH = Quaternion.AngleAxis(Rand(rng, -s.yawJitter, s.yawJitter), radial) * downW;
            float roll = Rand(rng, -s.tiltJitter, s.tiltJitter);
            Quaternion pose = Quaternion.LookRotation(fwdH, radial) * Quaternion.Euler(-lean, 0f, roll);
            Quaternion rot = pose * Quaternion.Euler(0f, kp.yawOffset, 0f);
            Vector3 scl = new Vector3(sW, sH, sW);
            Vector3 posW;
            if (skin)
            {
                Vector3 surf = c + radial * (R + groundAlt);
                Vector3 centreW = surf + (pose * Vector3.forward) * (D * (s.protrude - 0.5f)) - (pose * Vector3.up) * s.sink;
                posW = centreW - rot * Vector3.Scale(mc, scl);
            }
            else
            {
                Vector3 F = c + radial * (R + groundAlt - s.sink);
                Vector3 frontBottom = new Vector3(mc.x, mc.y - 0.5f * ms.y, mc.z + 0.5f * ms.z);
                posW = F - rot * Vector3.Scale(frontBottom, scl);
            }

            Vector3 centre = posW + rot * Vector3.Scale(mc, scl);
            Vector3 he = Vector3.Scale(ms, scl) * (0.5f * s.hideBox);
            Quaternion inv = Quaternion.Inverse(rot);
            int k0 = CellNear(u, v), ci = k0 % n, cj = k0 / n;
            int box = Mathf.CeilToInt(Mathf.Max(he.x, Mathf.Max(he.y, he.z)) * 1.8f / Step) + 1;
            hidden.Clear();
            int faceHidden = 0, totalHidden = 0;
            for (int dj = -box; dj <= box; dj++)
                for (int di = -box; di <= box; di++)
                {
                    int qi = ci + di, qj = cj + dj;
                    if (qi < 0 || qj < 0 || qi >= n || qj >= n) continue;
                    int q = qj * n + qi;
                    if (float.IsNaN(H[q])) continue;
                    Vector3 l = inv * (GroundPoint(q) - centre);
                    if (Mathf.Abs(l.x) > he.x || Mathf.Abs(l.y) > he.y || Mathf.Abs(l.z) > he.z) continue;
                    totalHidden++;
                    if (OnFace(q)) { faceHidden++; hidden.Add(q); }
                }
            if (totalHidden > 0 && faceHidden < minShare * totalHidden) return false;
            foreach (int q in hidden) if (!covered[q]) { covered[q] = true; coveredCount++; }
            if (OnFace(k0) && !covered[k0]) { covered[k0] = true; coveredCount++; }

            _pieces.Add(new Piece { proto = kp.prototype, position = posW, rotation = rot, scale = scl });
            if (kp.shade == Shade.Dark) nDark++;
            topAlt = groundAlt - s.sink + hT * Mathf.Cos(lean * Mathf.Deg2Rad);
            pieceD = D;
            return true;
        }

        // Rubble resting on the ground (or on a ledge at 'alt'), random turn, slight tilt, partly sunk.
        void PlaceRubble(float u, float v, float? alt)
        {
            var kp = PickFor(Tier.Rubble, false, false, rng);
            if (kp == null) return;
            Vector3 ms = meshSize[kp.prototype], mc = meshCenter[kp.prototype];
            float h = Rand(rng, s.rubbleHMin, s.rubbleHMax);
            float sH = h / Mathf.Max(0.05f, ms.y), sW = sH * Rand(rng, 0.8f, 1.3f);
            Vector3 radial = DirOf(u, v);
            float groundAlt = alt ?? Sample(u, v);
            Vector3 tangent = Vector3.ProjectOnPlane(east, radial).normalized;
            Quaternion rot = Quaternion.AngleAxis(Rand(rng, 0f, 360f), radial) * Quaternion.LookRotation(tangent, radial)
                           * Quaternion.Euler(Rand(rng, -15f, 15f), 0f, Rand(rng, -15f, 15f));
            Vector3 scl = new Vector3(sW, sH, sW);
            Vector3 F = c + radial * (R + groundAlt - 0.3f * h);
            Vector3 bottom = new Vector3(mc.x, mc.y - 0.5f * ms.y, mc.z);
            _pieces.Add(new Piece { proto = kp.prototype, position = F - rot * Vector3.Scale(bottom, scl), rotation = rot, scale = scl });
            counts[Tier.Rubble]++;
        }

        // ── Pass 1: walls (B). Contour courses every wallStep, one row of big pieces standing on each. ──
        var courses = new Dictionary<long, List<Vector4>>();   // (band, course) -> (u, v, level, -)
        for (int j = 1; j < n - 2; j++)
            for (int i = 1; i < n - 2; i++)
            {
                int k = j * n + i;
                if (!OnFace(k)) continue;
                int b = label[k];
                float o = terraceOff[b], ch = s.wallStep;
                for (int dir = 0; dir < 2; dir++)
                {
                    int k2 = dir == 0 ? k + 1 : k + n;
                    if (label[k2] != b) continue;
                    float h1 = H[k], h2 = H[k2];
                    int c1 = Mathf.FloorToInt((h1 - o) / ch), c2 = Mathf.FloorToInt((h2 - o) / ch);
                    if (c1 == c2) continue;
                    int course = Mathf.Max(c1, c2);
                    float level = o + course * ch;
                    float t = Mathf.Clamp01((level - h1) / (h2 - h1));
                    float u = (i - half) * Step + (dir == 0 ? t * Step : 0f);
                    float v = (j - half) * Step + (dir == 1 ? t * Step : 0f);
                    long key = ((long)b << 20) | (long)(course & 0xFFFFF);
                    if (!courses.TryGetValue(key, out var list)) courses[key] = list = new List<Vector4>();
                    list.Add(new Vector4(u, v, level, 0f));
                }
            }
        var keys = new List<long>(courses.Keys);
        keys.Sort();
        foreach (long key in keys)
        {
            if (budgetHit) break;
            int b = (int)(key >> 20);
            var list = courses[key];
            Shuffle(list);
            var placed = new List<Vector3>();   // (u, v, width) on this course
            foreach (var cand in list)
            {
                if (_pieces.Count >= s.budget) { budgetHit = true; break; }
                if (rng.NextDouble() >= StraightChance(cand.x, cand.y)) continue;   // skin area
                float rel = (cand.z - bandMin[b]) / Mathf.Max(0.01f, bandMax[b] - bandMin[b]);
                Tier role = rel < s.footShare ? Tier.Base : Tier.Face;
                bool dark = rng.NextDouble() < DarkChance(cand.x, cand.y);
                var kp = PickFor(role, true, dark, rng);
                if (kp == null) continue;
                Vector3 ms = meshSize[kp.prototype];
                float hT = s.wallStep * Rand(rng, s.wallHMin, s.wallHMax);
                float asp = role == Tier.Base ? Rand(rng, s.baseAMin, s.baseAMax) : Rand(rng, s.straightAMin, s.straightAMax);
                float W = ms.x * Mathf.Min(hT / Mathf.Max(0.05f, ms.y), hT * 1.6f / Mathf.Max(0.05f, Mathf.Max(ms.x, ms.z))) * asp;
                float spacing = W * (1f - s.wallOverlap);
                bool ok = true;
                foreach (var p in placed)
                {
                    float du = p.x - cand.x, dv = p.y - cand.y, need = 0.5f * (spacing + p.z * (1f - s.wallOverlap));
                    if (du * du + dv * dv < need * need) { ok = false; break; }
                }
                if (!ok) continue;
                Vector2 d = DownAt(CellNear(cand.x, cand.y));
                if (d == Vector2.zero) continue;
                if (!PlaceAt(cand.x, cand.y, cand.z, d, kp, hT, asp, Rand(rng, 0f, s.wallLeanMax), false, s.anchorBandShare,
                             out float top, out float D)) { nRefused++; continue; }
                placed.Add(new Vector3(cand.x, cand.y, W));
                counts[role]++; nWall++;
                if (rng.NextDouble() < s.ledgeRubbleChance)
                {
                    Vector2 al = new Vector2(-d.y, d.x);
                    Vector2 p = new Vector2(cand.x, cand.y) - d * (D * Rand(rng, 0.2f, 0.6f)) + al * Rand(rng, -0.3f, 0.3f) * W;
                    PlaceRubble(p.x, p.y, top);
                    nLedge++;
                }
            }
        }

        // ── Pass 2: rock skin (A) on bare face outside the wall areas ──
        var order = new List<int>(faceCells);
        Shuffle(order);
        float SkinLean(int k) { float sl = Mathf.Atan(Mathf.Sqrt(gx[k] * gx[k] + gy[k] * gy[k])) * Mathf.Rad2Deg; return Mathf.Clamp((90f - sl) * s.skinLean + Rand(rng, -s.tiltJitter, s.tiltJitter), 0f, s.skinLeanMax); }
        foreach (int k in order)
        {
            if (budgetHit) break;
            if (_pieces.Count >= s.budget) { budgetHit = true; break; }
            if (covered[k]) continue;
            float u = (k % n - half) * Step, v = (k / n - half) * Step;
            if (rng.NextDouble() < StraightChance(u, v)) continue;   // wall area: left to the walls / fill
            int b = label[k];
            float rel = (H[k] - bandMin[b]) / Mathf.Max(0.01f, bandMax[b] - bandMin[b]);
            Tier role = rel < s.footShare ? Tier.Base : Tier.Face;
            var kp = PickFor(role, false, rng.NextDouble() < DarkChance(u, v), rng);
            if (kp == null) continue;
            Vector2 d = DownAt(k);
            if (d == Vector2.zero) continue;
            if (!PlaceAt(u, v, H[k], d, kp, Rand(rng, s.steppedHMin, s.steppedHMax), Rand(rng, s.steppedAMin, s.steppedAMax),
                         SkinLean(k), true, s.anchorBandShare, out _, out _)) { nRefused++; continue; }
            counts[role]++; nSkin++;
        }

        // ── Fill passes: smaller skin pieces on whatever is still bare (each pass ~30% smaller) ──
        for (int pass = 0; pass < s.fillPasses && !budgetHit; pass++)
        {
            float shrink = Mathf.Pow(0.7f, pass);
            Shuffle(order);
            foreach (int k in order)
            {
                if (_pieces.Count >= s.budget) { budgetHit = true; break; }
                if (covered[k]) continue;
                float u = (k % n - half) * Step, v = (k / n - half) * Step;
                Vector2 d = DownAt(k);
                if (d == Vector2.zero) continue;
                bool wallArea = StraightChance(u, v) >= 0.5f;
                if (wallArea)
                {
                    // Walls keep their ledges open: one pass, upright pieces, only where the gap is clearly steeper
                    // than a ledge.
                    if (pass > 0) continue;
                    float sl = Mathf.Atan(Mathf.Sqrt(gx[k] * gx[k] + gy[k] * gy[k])) * Mathf.Rad2Deg;
                    if (sl < s.slopeMin + 8f) continue;
                }
                var kp = PickFor(Tier.Fill, wallArea, rng.NextDouble() < DarkChance(u, v), rng);
                if (kp == null) break;
                if (PlaceAt(u, v, H[k], d, kp, Rand(rng, s.fillHMin, s.fillHMax) * shrink, Rand(rng, s.fillAMin, s.fillAMax),
                            wallArea ? Rand(rng, 0f, s.wallLeanMax) : SkinLean(k), !wallArea, 0f, out _, out _)) counts[Tier.Fill]++;
            }
        }

        // ── Top edge: small pillars, and rubble between them ──
        if (!budgetHit)
        {
            var taken = new HashSet<long>();
            float cs = Mathf.Max(1f, s.crestSpacing);
            Shuffle(order);
            foreach (int k in order)
            {
                if (_pieces.Count >= s.budget) { budgetHit = true; break; }
                Vector2 d = DownAt(k);
                if (d == Vector2.zero) continue;
                float u = (k % n - half) * Step, v = (k / n - half) * Step;
                int upCell = CellOf(u - d.x * 3f, v - d.y * 3f);
                if (upCell < 0 || mask[upCell]) continue;   // still steep above: not the top edge
                long key = ((long)Mathf.FloorToInt(u / cs) << 32) ^ (uint)Mathf.FloorToInt(v / cs);
                if (!taken.Add(key)) continue;
                Vector2 p = new Vector2(u, v) - d * Rand(rng, 0.5f, 2.5f);
                var kp = rng.NextDouble() < 0.6 ? PickFor(Tier.Top, true, rng.NextDouble() < DarkChance(u, v), rng) : null;
                if (kp != null && kp.tier == Tier.Top)
                {
                    if (PlaceAt(p.x, p.y, Sample(p.x, p.y), d, kp, Rand(rng, s.topHMin, s.topHMax), Rand(rng, s.topAMin, s.topAMax),
                                Rand(rng, 0f, 8f), false, 0f, out _, out _)) counts[Tier.Top]++;
                }
                else PlaceRubble(p.x, p.y, null);
            }
        }

        float coverage = faceCells.Count > 0 ? 100f * coveredCount / faceCells.Count : 0f;
        int big = counts[Tier.Base] + counts[Tier.Face] + counts[Tier.Top] + counts[Tier.Fill];
        _stats = $"{_pieces.Count} pieces: {nWall} wall + {nSkin} skin ({counts[Tier.Base]} foot clusters), {counts[Tier.Fill]} fill, {counts[Tier.Top]} top-edge pillars, {counts[Tier.Rubble]} rubble ({nLedge} on ledges)" +
                 $"\n{bandsKept} cliff bands, {faceCells.Count * 4 / 10000f:F2} ha of face, {coverage:F1}% hidden under rock (ledges stay open)  ·  dark rock {(big > 0 ? 100f * nDark / big : 0f):F0}%" +
                 $"  ·  pieces refused (off the cliff) {nRefused}, excluded cells {excluded}" +
                 (budgetHit ? "  ·  BUDGET HIT" : "") + $"  ·  {(DateTime.Now - t0).TotalSeconds:F1} s";
        Debug.Log("[CliffBuilder] " + _stats.Replace("\n", " | "));
    }

    /// <summary>Mesh size of a prefab in its own space (width x, height y, depth z), including child scales.</summary>
    private static Vector3 PrefabSize(GameObject prefab, out Vector3 center)
    {
        bool has = false;
        Bounds b = default;
        Matrix4x4 rel = prefab.transform.worldToLocalMatrix;
        foreach (var mf in prefab.GetComponentsInChildren<MeshFilter>())
        {
            if (mf.sharedMesh == null) continue;
            var mb = mf.sharedMesh.bounds;
            Matrix4x4 m = rel * mf.transform.localToWorldMatrix;
            for (int x = 0; x < 8; x++)
            {
                Vector3 corner = mb.center + Vector3.Scale(mb.extents, new Vector3((x & 1) == 0 ? -1 : 1, (x & 2) == 0 ? -1 : 1, (x & 4) == 0 ? -1 : 1));
                Vector3 p = m.MultiplyPoint3x4(corner);
                if (!has) { b = new Bounds(p, Vector3.zero); has = true; } else b.Encapsulate(p);
            }
            break;   // LOD0 mesh only
        }
        center = has ? Vector3.Scale(b.center, prefab.transform.localScale) : new Vector3(0f, 0.5f, 0f);
        return has ? Vector3.Scale(b.size, prefab.transform.localScale) : Vector3.one;
    }

    private static int ApplyExclusions(bool[] mask, int n, int half, Func<float, float, Vector3> dirOf, float R, Settings s)
    {
        var zdb = Resources.Load<ZoneDatabase>("ZoneDatabase");
        if (zdb == null) return 0;
        Vector3 cdir = dirOf(0f, 0f);
        float regionAng = (s.radius + 50f) / R;
        var areas = new List<ZoneDatabase.Zone>();
        var lines = new List<ZoneDatabase.Zone>();
        foreach (var z in zdb.zones)
        {
            var t = zdb.TypeOf(z);
            if (t == null || z.points == null || z.points.Count == 0) continue;
            bool isLine = zdb.IsLine(z);
            bool wanted = isLine ? (t.name == "Road" || t.name == "River") : (t.name == "City" || t.name == "Lake");
            if (!wanted) continue;
            // cheap reject: every point far from the region and the region far from the zone's centroid cap
            float nearest = float.MaxValue;
            foreach (var p in z.points) nearest = Mathf.Min(nearest, Vector3.Angle(p, cdir) * Mathf.Deg2Rad);
            if (isLine)
            {
                float reach = (s.lineMargin + zdb.WidthOf(z) * 0.5f) / R;
                if (ZoneDatabase.AngleToLine(z, cdir) > regionAng + reach) continue;
                lines.Add(z);
            }
            else
            {
                if (nearest > regionAng + 0.2f && !ZoneDatabase.Contains(z, cdir)) continue;
                areas.Add(z);
            }
        }
        if (areas.Count == 0 && lines.Count == 0) return 0;

        int coarse = 4;   // 8 m blocks
        int excluded = 0;
        for (int bj = 0; bj < n; bj += coarse)
            for (int bi = 0; bi < n; bi += coarse)
            {
                bool any = false;
                for (int j = bj; j < Mathf.Min(n, bj + coarse) && !any; j++)
                    for (int i = bi; i < Mathf.Min(n, bi + coarse); i++) if (mask[j * n + i]) { any = true; break; }
                if (!any) continue;
                float u = (bi + coarse * 0.5f - half) * Step, v = (bj + coarse * 0.5f - half) * Step;
                Vector3 d = dirOf(u, v);
                bool cut = false;
                foreach (var z in areas) if (ZoneDatabase.Contains(z, d)) { cut = true; break; }
                if (!cut)
                    foreach (var z in lines)
                    {
                        float reach = (s.lineMargin + zdb.WidthOf(z) * 0.5f + coarse * Step * 0.7f) / R;
                        if (ZoneDatabase.AngleToLine(z, d) <= reach) { cut = true; break; }
                    }
                if (!cut) continue;
                for (int j = bj; j < Mathf.Min(n, bj + coarse); j++)
                    for (int i = bi; i < Mathf.Min(n, bi + coarse); i++)
                        if (mask[j * n + i]) { mask[j * n + i] = false; excluded++; }
            }
        return excluded;
    }

    // ═════════════════════════════════════ Preview / write ═════════════════════════════════════

    private void BuildPreview(MapObjectPrototypeRegistry registry)
    {
        ClearPreview();
        if (_pieces.Count == 0) return;
        _previewRoot = new GameObject("__CliffBuilderPreview") { hideFlags = HideFlags.DontSave };
        foreach (var p in _pieces)
        {
            var prefab = registry.entries[p.proto].sourcePrefab;
            var go = UnityEngine.Object.Instantiate(prefab, p.position, p.rotation, _previewRoot.transform);
            go.hideFlags = HideFlags.DontSave;
            Vector3 b = prefab.transform.localScale;
            go.transform.localScale = new Vector3(b.x * p.scale.x, b.y * p.scale.y, b.z * p.scale.z);
            foreach (var col in go.GetComponentsInChildren<Collider>()) col.enabled = false;
            foreach (var meta in go.GetComponentsInChildren<STPTME.MapObjects.MapObjectMetadata>()) UnityEngine.Object.DestroyImmediate(meta);
        }
        SceneView.RepaintAll();
    }

    private void ClearPreview()
    {
        if (_previewRoot != null) UnityEngine.Object.DestroyImmediate(_previewRoot);
        var stray = GameObject.Find("__CliffBuilderPreview");
        if (stray != null) UnityEngine.Object.DestroyImmediate(stray);
        _previewRoot = null;
    }

    private void Write(MapObjectDatabase database)
    {
        if (database == null || _pieces.Count == 0) return;
        if (!EditorUtility.DisplayDialog("Write cliff pieces",
                $"Add {_pieces.Count} World-fixed pieces to the Map Object Database? They're recorded as one run and can be removed together.",
                "Write", "Cancel")) return;

        var run = new Run { id = Guid.NewGuid().ToString("N"), time = DateTime.Now.ToString("yyyy-MM-dd HH:mm"), center = S.center, radius = S.radius, seed = S.seed };
        foreach (var p in _pieces)
        {
            ulong id = database.Add(p.proto, p.position, p.rotation, p.scale, MapObjectDatabase.AnchorMode.WorldFixed);
            run.ids.Add((long)id);
        }
        Runs.runs.Add(run);
        SaveRuns();
        EditorUtility.SetDirty(database);
        ClearPreview();
        Reprocess(_pieces.ConvertAll(p => p.position));
        Debug.Log($"[CliffBuilder] Wrote {run.ids.Count} pieces (run {run.id}).");
        _pieces.Clear();
        _stats = $"Wrote {run.ids.Count} pieces. Save the database, then bake cell objects for the distant (LOD1+) view.";
    }

    private void RemoveRun(MapObjectDatabase database, int index)
    {
        var r = Runs.runs[index];
        var positions = new List<Vector3>();
        int removed = 0;
        foreach (long id in r.ids)
        {
            if (database.TryGet((ulong)id, out var e)) positions.Add(e.worldPosition);
            if (database.Remove((ulong)id)) removed++;
        }
        Runs.runs.RemoveAt(index);
        SaveRuns();
        EditorUtility.SetDirty(database);
        Reprocess(positions);
        Debug.Log($"[CliffBuilder] Removed run {r.id}: {removed} of {r.ids.Count} pieces were still in the database.");
        _stats = $"Removed {removed} pieces.";
    }

    private static void Reprocess(List<Vector3> positions)
    {
        if (!Application.isPlaying) return;
        var loader = UnityEngine.Object.FindAnyObjectByType<ChunkObjectLoader>();
        var settings = TerrainManagementSettings.Instance;
        if (loader == null || settings == null) return;
        float chunk = settings.terrainSize / settings.tilingFactor;
        var done = new HashSet<(int, FaceId)>();
        foreach (var p in positions)
        {
            if (!MapObjectChunkMath.TryResolve(p, settings.sphereCenter, chunk, settings.faceWorldSize,
                    settings.numberOfChunks, settings.minX, settings.maxX, out var a)) continue;
            if (done.Add((a.packed, a.face))) loader.ForceReprocessChunkObjects(a.packed, a.face, 0);
        }
    }
}
#endif
