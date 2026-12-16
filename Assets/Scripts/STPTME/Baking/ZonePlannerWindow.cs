#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Zone Planner: draw and edit planet zones (ZoneDatabase) directly on the flat terrains.
/// Zones are stored on the sphere, so they cross seams and corners correctly; in the flat
/// layout an edge simply breaks where it jumps between faces that aren't neighbours there.
///
///   Draw mode    : pick the type first (Area types close, Line types like Road/River stay open)
///                  click = add point · Backspace = undo point · Enter = finish · Esc = cancel
///   Edit (zone selected, not drawing):
///                  drag a corner = move · Shift+click near an edge = insert corner
///                  Ctrl+click a corner = delete it · click on a line or inside an area = select it
///                  Stitching: corners of different zones at exactly the same spot are stitched and move
///                  together. Ctrl while dragging a corner (or while clicking a new point when drawing)
///                  snaps it onto another zone's corner (corners only, never onto an edge).
///                  Shift+drag a stitched corner = pull only this zone's corner away (unstitch).
///                  Lines: Extend end / Extend start continue drawing from that end · Reverse flips direction
///   "Edit zones" off = zones stay visible but every click goes to the editor (select terrains, paint...).
///   Zone visibility works without this window: Tools/STPTME/Show Zones (Shift+Alt+Z), see ZoneOverlay.
/// </summary>
public class ZonePlannerWindow : EditorWindow
{
    [MenuItem("Tools/STPTME/Zone Planner")]
    private static void Open() => GetWindow<ZonePlannerWindow>("Zone Planner");

    [SerializeField] private ZoneDatabase database;
    [SerializeField] private int selected = -1;
    [System.NonSerialized] private int _detailsShownFor = int.MinValue;   // zone the 'Selected zone' fields last showed
    [SerializeField] private float seaLevel = 1000f;
    private static bool EditZones { get => EditorPrefs.GetBool("STPTME.Zones.edit", true); set => EditorPrefs.SetBool("STPTME.Zones.edit", value); }
    [SerializeField] private Vector2 scroll;
    [SerializeField] private bool showTypes;
    [SerializeField] private int drawType;
    [SerializeField] private string search = "";
    [SerializeField] private int typeFilter = -1;        // bit per type index (-1 = all)
    [SerializeField] private int visFilter;              // 0 all, 1 shown only, 2 hidden only
    [SerializeField] private int shapeFilter;            // 0 all, 1 areas, 2 lines
    [SerializeField] private bool corridorFold;
    [SerializeField] private float corridorWidth = 200f;
    [SerializeField] private int corridorType;           // Forest
    [SerializeField] private string corridorVariant = "Swamp Jungle";
    [SerializeField] private bool corridorNetwork = true;
    [SerializeField] private bool corridorTaper;
    [SerializeField] private float corridorTaperWidth = 60f;
    [SerializeField] private float corridorTaperLength = 400f;
    [SerializeField] private string corridorClip = "";
    private static readonly string[] VisFilterNames = { "Shown + hidden", "Shown", "Hidden" };
    private static readonly string[] ShapeFilterNames = { "Areas + lines", "Areas", "Lines" };

    private int _extendZone = -1;          // drawing continues this line zone (draft = its points)
    private bool _extendAtStart;
    private ZoneDatabase _typesCheckedFor;

    private bool _drawing;
    private readonly List<Vector3> _draft = new List<Vector3>();
    private int _dragCorner = -1;
    private readonly List<(int zone, int point)> _dragGroup = new List<(int, int)>();   // stitched corners moving together
    private bool _hasSnap;
    private Vector3 _snapPoint;

    private const string DefaultPath = "Assets/Resources/ZoneDatabase.asset";

    // ═══════════════════════════════ lifecycle ═══════════════════════════════

    private void OnEnable()
    {
        SceneView.duringSceneGui += OnSceneGUI;
        if (database == null) database = AssetDatabase.LoadAssetAtPath<ZoneDatabase>(DefaultPath);
        ZoneOverlay.WindowOpen = true;
        SyncOverlay();
    }

    private void OnDisable()
    {
        SceneView.duringSceneGui -= OnSceneGUI;
        ZoneOverlay.WindowOpen = false;
        ZoneOverlay.Selected = -1;
        ZoneOverlay.DragCorner = -1;
        SceneView.RepaintAll();
    }

    private void SyncOverlay()
    {
        ZoneOverlay.Database = database;
        ZoneOverlay.Selected = selected;
        ZoneOverlay.DragCorner = _dragCorner;
    }

    private static CubeSphereAtlas Atlas() => ZoneOverlay.Atlas();

    // ═══════════════════════════════ window GUI ═══════════════════════════════

    private void OnGUI()
    {
        scroll = EditorGUILayout.BeginScrollView(scroll);

        using (new EditorGUILayout.HorizontalScope())
        {
            database = (ZoneDatabase)EditorGUILayout.ObjectField("Zone database", database, typeof(ZoneDatabase), false);
            if (database == null && GUILayout.Button("Create", GUILayout.Width(60))) CreateDatabase();
        }
        if (database == null)
        {
            EditorGUILayout.HelpBox($"Create a database (saved to {DefaultPath}, loadable at runtime via Resources).", MessageType.Info);
            EditorGUILayout.EndScrollView();
            return;
        }

        if (_typesCheckedFor != database)
        {
            _typesCheckedFor = database;
            Undo.RecordObject(database, "Add standard zone types");
            if (database.EnsureStandardTypes()) { EditorUtility.SetDirty(database); AssetDatabase.SaveAssetIfDirty(database); }
        }

        if (GUILayout.Button("Refresh terrain layout", EditorStyles.miniButton)) { ZoneOverlay.ResetAtlas(); Atlas(); SceneView.RepaintAll(); }
        SyncOverlay();

        // Types
        showTypes = EditorGUILayout.Foldout(showTypes, $"Zone types ({database.types.Count})", true);
        if (showTypes)
        {
            var so = new SerializedObject(database);
            EditorGUILayout.PropertyField(so.FindProperty("types"), GUIContent.none, true);
            if (so.ApplyModifiedProperties()) SceneView.RepaintAll();
        }

        // Visibility + edit switch
        using (new EditorGUILayout.HorizontalScope())
        {
            EditorGUI.BeginChangeCheck();
            ZoneOverlay.Visible = GUILayout.Toggle(ZoneOverlay.Visible, new GUIContent("Show zones",
                "Draw zones in the Scene view, also when this window is closed (Tools/STPTME/Show Zones, Shift+Alt+Z)."), "Button");
            using (new EditorGUI.DisabledScope(!ZoneOverlay.Visible))
            {
                ZoneOverlay.ShowAuthoring = GUILayout.Toggle(ZoneOverlay.ShowAuthoring, "Authoring", "Button");
                ZoneOverlay.ShowRuntime = GUILayout.Toggle(ZoneOverlay.ShowRuntime, "Runtime", "Button");
                ZoneOverlay.ShowLabels = GUILayout.Toggle(ZoneOverlay.ShowLabels, "Labels", "Button");
            }
            if (EditorGUI.EndChangeCheck()) SceneView.RepaintAll();
        }
        {
            var c = GUI.backgroundColor;
            GUI.backgroundColor = EditZones ? new Color(1f, 0.75f, 0.4f) : c;
            bool edit = GUILayout.Toggle(EditZones, EditZones
                ? new GUIContent("Edit zones: ON  (Scene clicks go to the planner)")
                : new GUIContent("Edit zones: OFF  (Scene clicks go to the editor, zones only shown)"), "Button", GUILayout.Height(22));
            GUI.backgroundColor = c;
            if (edit != EditZones)
            {
                EditZones = edit;
                if (!edit) { _drawing = false; _draft.Clear(); _extendZone = -1; _dragCorner = -1; }
                SceneView.RepaintAll();
            }
        }

        var typeNames = new string[database.types.Count];
        for (int i = 0; i < typeNames.Length; i++)
            typeNames[i] = $"{database.types[i].name}  ({(database.types[i].shape == ZoneDatabase.ZoneShape.Line ? "line" : "area")})";

        // Draw
        EditorGUILayout.Space();
        using (new EditorGUILayout.HorizontalScope())
        {
            if (!_drawing)
            {
                drawType = Mathf.Clamp(drawType, 0, Mathf.Max(0, database.types.Count - 1));
                drawType = EditorGUILayout.Popup(drawType, typeNames, GUILayout.Height(24), GUILayout.Width(170));
                if (GUILayout.Button(database.IsLineType(drawType) ? "Draw new line" : "Draw new zone", GUILayout.Height(24))) StartDraw(-1, false);
            }
            else
            {
                GUI.color = new Color(1f, 0.8f, 0.4f);
                string what = _extendZone >= 0 ? "Finish extending" : "Finish";
                if (GUILayout.Button($"{what} ({_draft.Count} points) — Enter", GUILayout.Height(24))) FinishDraft();
                GUI.color = Color.white;
                if (GUILayout.Button("Cancel — Esc", GUILayout.Height(24), GUILayout.Width(100))) CancelDraft();
            }
        }

        // Zone list
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Zones", EditorStyles.boldLabel);
        float R = (Atlas()?.sphereRadius ?? 7162f) + seaLevel;
        ZoneOverlay.SeaLevel = seaLevel;

        // Search + filters
        search = EditorGUILayout.TextField(search ?? "", EditorStyles.toolbarSearchField);
        using (new EditorGUILayout.HorizontalScope())
        {
            var typeOnly = new string[database.types.Count];
            for (int i = 0; i < typeOnly.Length; i++) typeOnly[i] = database.types[i].name;
            typeFilter = EditorGUILayout.MaskField(typeFilter, typeOnly);
            shapeFilter = EditorGUILayout.Popup(shapeFilter, ShapeFilterNames);
            visFilter = EditorGUILayout.Popup(visFilter, VisFilterNames);
            if (GUILayout.Button(new GUIContent("Clear", "Clear the search and all filters."), EditorStyles.miniButton, GUILayout.Width(42)))
            { search = ""; typeFilter = -1; shapeFilter = 0; visFilter = 0; GUI.FocusControl(null); }
        }
        var shown = new List<int>();
        for (int i = 0; i < database.zones.Count; i++) if (PassesFilter(database.zones[i])) shown.Add(i);
        using (new EditorGUILayout.HorizontalScope())
        {
            EditorGUILayout.LabelField($"{shown.Count} of {database.zones.Count} zones", EditorStyles.miniLabel);
            if (GUILayout.Button(new GUIContent("Show these", "Make every zone in this list visible in the Scene view."), EditorStyles.miniButton, GUILayout.Width(74)))
                SetHidden(shown, false);
            if (GUILayout.Button(new GUIContent("Hide these", "Hide every zone in this list in the Scene view."), EditorStyles.miniButton, GUILayout.Width(70)))
                SetHidden(shown, true);
            if (GUILayout.Button(new GUIContent("Only these", "Show this list, hide every other zone."), EditorStyles.miniButton, GUILayout.Width(70)))
            {
                var others = new List<int>();
                for (int i = 0; i < database.zones.Count; i++) if (!shown.Contains(i)) others.Add(i);
                Undo.RecordObject(database, "Zone visibility");
                SetHidden(others, true, false);
                SetHidden(shown, false, false);
            }
        }

        foreach (int i in shown)
        {
            var z = database.zones[i];
            var t = database.TypeOf(z);
            using (new EditorGUILayout.HorizontalScope(i == selected ? EditorStyles.helpBox : GUIStyle.none))
            {
                var c = GUI.color; GUI.color = t != null ? t.color : Color.gray;
                GUILayout.Label("■", GUILayout.Width(14));
                GUI.color = c;
                if (GUILayout.Button($"{z.name}  ·  {t?.name ?? "?"}{(string.IsNullOrEmpty(z.variant) ? "" : " / " + z.variant)}  ·  {Measure(z, R)}",
                        EditorStyles.label))
                { selected = i; SceneView.RepaintAll(); }
                bool vis = GUILayout.Toggle(!z.hidden, "", GUILayout.Width(16));
                if (vis == z.hidden) { Undo.RecordObject(database, "Zone visibility"); z.hidden = !vis; EditorUtility.SetDirty(database); SceneView.RepaintAll(); }
                if (GUILayout.Button("Go", EditorStyles.miniButton, GUILayout.Width(28))) Frame(z);
            }
        }

        // Selected zone details
        // IMGUI keeps a focused text field's edit buffer when the zone behind it changes: the fields would
        // keep showing (and could write!) the previous zone's text. Drop focus whenever the selection moves.
        if (selected != _detailsShownFor)
        {
            if (_detailsShownFor != int.MinValue)
            {
                GUIUtility.keyboardControl = 0;
                EditorGUIUtility.editingTextField = false;
                GUI.FocusControl(null);
            }
            _detailsShownFor = selected;
        }
        if (selected >= 0 && selected < database.zones.Count)
        {
            var z = database.zones[selected];
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Selected zone", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            string name = EditorGUILayout.TextField("Name", z.name);
            int type = EditorGUILayout.Popup("Type", z.type, typeNames);
            string variant = EditorGUILayout.TextField(new GUIContent("Mix / variant", "e.g. pine, broadleaf, wheat, old town, dirt road, paved…"), z.variant);
            float width = z.width;
            if (database.IsLine(z))
                width = EditorGUILayout.FloatField(new GUIContent("Width (m)", $"Real width of the road / river. 0 = type default ({database.TypeOf(z)?.defaultWidth ?? 0f} m)."), z.width);
            EditorGUILayout.LabelField("Notes");
            string notes = EditorGUILayout.TextArea(z.notes, GUILayout.MinHeight(50));
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(database, "Edit zone");
                z.name = name; z.type = type; z.variant = variant; z.notes = notes; z.width = Mathf.Max(0f, width);
                EditorUtility.SetDirty(database);
                SceneView.RepaintAll();
            }
            var tt = database.TypeOf(z);
            bool isLine = database.IsLine(z);
            EditorGUILayout.LabelField(isLine
                ? $"Usage: {tt?.usage}  ·  line  ·  {z.points.Count} points  ·  {ZoneDatabase.Length(z, R / 1000f):F3} km  ·  {database.WidthOf(z):0.#} m wide"
                : $"Usage: {tt?.usage}  ·  area  ·  {z.points.Count} corners  ·  {ZoneDatabase.Area(z, R / 1000f):F3} km² at sea level  ·  border {ZoneDatabase.Length(z, R / 1000f, true):F2} km",
                EditorStyles.miniLabel);
            if (!isLine && z.points.Count < 3)
                EditorGUILayout.HelpBox("An area needs at least 3 corners: add some (Shift+click near the edge) or switch back to a line type.", MessageType.Warning);
            if (isLine)
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button(new GUIContent("Extend start", "Keep drawing from the first point."))) StartDraw(selected, true);
                    if (GUILayout.Button(new GUIContent("Extend end", "Keep drawing from the last point."))) StartDraw(selected, false);
                    if (GUILayout.Button(new GUIContent("Reverse", "Flip the direction (rivers: first point = source, last = mouth).")))
                    {
                        Undo.RecordObject(database, "Reverse line");
                        z.points.Reverse();
                        EditorUtility.SetDirty(database);
                        SceneView.RepaintAll();
                    }
                }
            if (isLine) CorridorGUI(z, typeNames, R);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Deselect")) { selected = -1; SceneView.RepaintAll(); }
                if (GUILayout.Button("Delete zone") && EditorUtility.DisplayDialog("Delete zone", $"Delete '{z.name}'?", "Delete", "Cancel"))
                {
                    Undo.RecordObject(database, "Delete zone");
                    database.zones.RemoveAt(selected);
                    selected = -1;
                    EditorUtility.SetDirty(database);
                    SceneView.RepaintAll();
                }
            }
        }

        // Totals per type
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Totals at sea level", EditorStyles.boldLabel);
        for (int ti = 0; ti < database.types.Count; ti++)
        {
            bool line = database.IsLineType(ti);
            float sum = 0f; int count = 0;
            foreach (var z in database.zones) if (z.type == ti) { sum += line ? ZoneDatabase.Length(z, R / 1000f) : ZoneDatabase.Area(z, R / 1000f); count++; }
            if (count > 0) EditorGUILayout.LabelField($"{database.types[ti].name} ({database.types[ti].usage})", $"{count} {(line ? "line" : "zone")}(s) · {sum:F2} {(line ? "km" : "km²")}");
        }
        seaLevel = EditorGUILayout.FloatField(new GUIContent("Sea level (m above base)", "Radius used for areas."), seaLevel);

        EditorGUILayout.HelpBox("Draw: pick a type, click points on the terrain · Backspace undo · Enter finish · Esc cancel. Line types (Road, River) stay open.\n" +
                                "Edit selected: drag points · Shift+click near an edge inserts · Ctrl+click a point deletes · click a line or inside an area selects it.\n" +
                                "Stitch: hold Ctrl while dragging a point (or clicking while drawing) to snap onto another zone's point. Stitched points (ringed) move together; Shift+drag pulls one off.",
            MessageType.None);
        EditorGUILayout.EndScrollView();
    }

    /// <summary>Search: every space-separated term must appear (case-insensitive) in the zone's name,
    /// type, variant or notes. Plus the type / shape / visibility filters.</summary>
    private bool PassesFilter(ZoneDatabase.Zone z)
    {
        if (typeFilter != -1 && (z.type < 0 || z.type >= 32 || (typeFilter & (1 << z.type)) == 0)) return false;
        bool line = database.IsLine(z);
        if ((shapeFilter == 1 && line) || (shapeFilter == 2 && !line)) return false;
        if ((visFilter == 1 && z.hidden) || (visFilter == 2 && !z.hidden)) return false;
        if (string.IsNullOrWhiteSpace(search)) return true;
        string hay = $"{z.name} {database.TypeOf(z)?.name} {z.variant} {z.notes}";
        foreach (var term in search.Split(new[] { ' ' }, System.StringSplitOptions.RemoveEmptyEntries))
            if (hay.IndexOf(term, System.StringComparison.OrdinalIgnoreCase) < 0) return false;
        return true;
    }

    // ═══════════════════════════════ corridor from line ═══════════════════════════════

    private void CorridorGUI(ZoneDatabase.Zone z, string[] typeNames, float R)
    {
        corridorFold = EditorGUILayout.Foldout(corridorFold, new GUIContent("Corridor from line",
            "Make an area zone hugging this line (e.g. swamp jungle along a river). Exclude the river itself in Forest Fill " +
            "to keep the river bed clear."), true);
        if (!corridorFold) return;
        EditorGUI.indentLevel++;
        corridorWidth = Mathf.Max(1f, EditorGUILayout.FloatField(new GUIContent("Total width (m)", "Full width across the line: half on each side."), corridorWidth));
        corridorType = EditorGUILayout.Popup("Zone type", Mathf.Clamp(corridorType, 0, typeNames.Length - 1), typeNames);
        corridorVariant = EditorGUILayout.TextField(new GUIContent("Mix / variant", "Forest variant of the new zone, e.g. Swamp Jungle."), corridorVariant);
        corridorNetwork = EditorGUILayout.Toggle(new GUIContent("Whole connected network",
            "Also wrap every line of the same type that touches this one (tributaries, other river pieces), merged into one zone."), corridorNetwork);
        corridorTaper = EditorGUILayout.Toggle(new GUIContent("Taper toward the end",
            "Narrow toward each line's LAST point (river mouth: imported rivers run source → mouth). Lines that end on " +
            "another line of the network (tributaries) stay full width."), corridorTaper);
        if (corridorTaper)
        {
            EditorGUI.indentLevel++;
            corridorTaperWidth = Mathf.Max(1f, EditorGUILayout.FloatField(new GUIContent("Width at the end (m)", "Total width at the last point."), corridorTaperWidth));
            corridorTaperLength = Mathf.Max(1f, EditorGUILayout.FloatField(new GUIContent("Over the last (m)", "Distance along the line over which it narrows."), corridorTaperLength));
            EditorGUI.indentLevel--;
        }
        corridorClip = EditorGUILayout.TextField(new GUIContent("Only inside zones",
            "Cut the corridor to these area zones: exact zone names or 'Type/Variant' (e.g. 'Forest/Jungle, Forest/Beach Jungle'), " +
            "comma separated. Where the line leaves them counts as its end (for the taper). Empty = no cut."), corridorClip);
        if (!string.IsNullOrWhiteSpace(corridorClip))
        {
            int nClip = ClipZones().Count;
            EditorGUILayout.LabelField(nClip == 0 ? "No area zone matches." : $"{nClip} area zone(s) match.", EditorStyles.miniLabel);
        }
        bool lineType = database.IsLineType(corridorType);
        if (lineType) EditorGUILayout.HelpBox("Pick an area type for the corridor.", MessageType.Warning);
        using (new EditorGUI.DisabledScope(lineType || z.points.Count < 2))
            if (GUILayout.Button("Create corridor zone")) CreateCorridor(z, R);
        EditorGUI.indentLevel--;
    }

    private List<ZoneDatabase.Zone> ClipZones()
    {
        var res = new List<ZoneDatabase.Zone>();
        if (string.IsNullOrWhiteSpace(corridorClip)) return res;
        var parts = corridorClip.Split(',');
        foreach (var z in database.zones)
        {
            if (database.IsLine(z) || z.points.Count < 3) continue;
            var t = database.TypeOf(z);
            string key = ZoneEdgeRules.Key(t != null ? t.name : "", z.variant);
            foreach (var p in parts)
                if (!string.IsNullOrWhiteSpace(p) && ZoneEdgeRules.MatchesZone(p.Trim(), key, z.name)) { res.Add(z); break; }
        }
        return res;
    }

    private void CreateCorridor(ZoneDatabase.Zone z, float R)
    {
        var members = new List<ZoneDatabase.Zone> { z };
        if (corridorNetwork)
        {
            // Grow through lines of the same type whose points come within their widths of a member.
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (var o in database.zones)
                {
                    if (members.Contains(o) || o.type != z.type || !database.IsLine(o) || o.points.Count < 2) continue;
                    foreach (var m in members)
                    {
                        float reach = (database.WidthOf(m) + database.WidthOf(o)) * 0.5f + 5f;
                        bool touch = false;
                        foreach (var p in o.points) if (ZoneDatabase.AngleToLine(m, p) * R <= reach) { touch = true; break; }
                        if (!touch) foreach (var p in m.points) if (ZoneDatabase.AngleToLine(o, p) * R <= reach) { touch = true; break; }
                        if (touch) { members.Add(o); grew = true; break; }
                    }
                }
            }
        }
        var clipZones = ClipZones();
        if (!string.IsNullOrWhiteSpace(corridorClip) && clipZones.Count == 0)
        { EditorUtility.DisplayDialog("Corridor", "'Only inside zones' matches no area zone.", "OK"); return; }
        System.Func<Vector3, bool> inClip = d => { foreach (var cz in clipZones) if (ZoneDatabase.Contains(cz, d)) return true; return false; };

        // Lines (cut into the runs inside the clip zones). Taper a run's end where it leaves the zones, or where the
        // line itself ends at the sea; not where it ends on another member (a tributary joining its river).
        var lines = new List<List<Vector3>>();
        var taper = new List<bool>();
        int tapered = 0;
        foreach (var m in members)
        {
            bool endsOnOther = false;
            if (m.points.Count > 0)
            {
                Vector3 end = m.points[m.points.Count - 1];
                foreach (var o in members)
                    if (o != m && ZoneDatabase.AngleToLine(o, end) * R <= database.WidthOf(o) * 0.5f + database.WidthOf(m) * 0.5f + 5f) { endsOnOther = true; break; }
            }
            if (clipZones.Count == 0)
            {
                lines.Add(m.points);
                bool tp = corridorTaper && !endsOnOther;
                if (tp) tapered++;
                taper.Add(tp);
                continue;
            }
            List<Vector3> run = null;
            bool prevIn = false;
            for (int i = 0; i < m.points.Count; i++)
            {
                Vector3 p = m.points[i];
                bool pin = inClip(p);
                if (i > 0 && pin != prevIn)
                {
                    // Bisect the crossing on the great circle.
                    Vector3 a = m.points[i - 1], b = p;
                    float lo = 0f, hi = 1f;
                    for (int it = 0; it < 24; it++)
                    {
                        float mid = 0.5f * (lo + hi);
                        if (inClip(Vector3.Slerp(a, b, mid).normalized) == prevIn) lo = mid; else hi = mid;
                    }
                    Vector3 x = Vector3.Slerp(a, b, 0.5f * (lo + hi)).normalized;
                    if (prevIn && run != null)
                    {
                        run.Add(x);
                        if (run.Count >= 2) { lines.Add(run); taper.Add(corridorTaper); if (corridorTaper) tapered++; }
                        run = null;
                    }
                    else run = new List<Vector3> { x };
                }
                if (pin) { run ??= new List<Vector3>(); run.Add(p); }
                prevIn = pin;
            }
            if (run != null && run.Count >= 2)
            {
                bool tp = corridorTaper && !endsOnOther;
                if (tp) tapered++;
                lines.Add(run); taper.Add(tp);
            }
        }
        if (lines.Count == 0) { EditorUtility.DisplayDialog("Corridor", "The line doesn't run inside those zones.", "OK"); return; }
        List<List<Vector3>> polys;
        string info;
        try
        {
            EditorUtility.DisplayProgressBar("Corridor", "Building the corridor…", 0.5f);
            polys = ZoneCorridor.Build(lines, corridorWidth, R, out info, taper, corridorTaperWidth, corridorTaperLength,
                                       clipZones.Count > 0 ? clipZones.ConvertAll(cz => cz.points) : null);
            if (corridorTaper) info += $", {tapered} line end(s) tapered";
        }
        finally { EditorUtility.ClearProgressBar(); }
        if (polys.Count == 0) { EditorUtility.DisplayDialog("Corridor", "No corridor made: " + info, "OK"); return; }

        Undo.RecordObject(database, "Corridor from line");
        string baseName = $"{z.name} {corridorVariant}".Trim();
        int first = database.zones.Count;
        for (int i = 0; i < polys.Count; i++)
        {
            string nm = polys.Count > 1 ? $"{baseName} {i + 1}" : baseName;
            int dup = 2;
            while (database.zones.Exists(x => x.name == nm)) nm = $"{baseName} ({dup++})";
            database.zones.Add(new ZoneDatabase.Zone
            {
                name = nm,
                type = corridorType,
                variant = corridorVariant,
                notes = $"Corridor {corridorWidth:0.#} m" + (corridorTaper ? $", tapering to {corridorTaperWidth:0.#} m over the last {corridorTaperLength:0.#} m" : "") +
                        (clipZones.Count > 0 ? $", inside {corridorClip}" : "") +
                        $" around: {string.Join(", ", members.ConvertAll(m => m.name))}",
                points = polys[i],
            });
        }
        selected = first;
        EditorUtility.SetDirty(database);
        ZoneOverlay.InvalidateCache();
        SceneView.RepaintAll();
        Debug.Log($"[ZonePlanner] Corridor around {members.Count} line(s): {info}.");
    }

    private void SetHidden(List<int> indices, bool hidden, bool record = true)
    {
        if (record) Undo.RecordObject(database, "Zone visibility");
        foreach (int i in indices) database.zones[i].hidden = hidden;
        EditorUtility.SetDirty(database);
        SceneView.RepaintAll();
    }

    private void CreateDatabase()
    {
        if (!AssetDatabase.IsValidFolder("Assets/Resources")) AssetDatabase.CreateFolder("Assets", "Resources");
        database = CreateInstance<ZoneDatabase>();
        AssetDatabase.CreateAsset(database, DefaultPath);
        AssetDatabase.SaveAssets();
    }

    private string Measure(ZoneDatabase.Zone z, float R) =>
        database.IsLine(z) ? $"{ZoneDatabase.Length(z, R / 1000f):F2} km" : $"{ZoneDatabase.Area(z, R / 1000f):F2} km²";

    /// <summary>Start drawing: a new zone of drawType (extend &lt; 0), or continue the line zone 'extend'
    /// from its start or end (the draft holds its points, oriented so new points go at the end).</summary>
    private void StartDraw(int extend, bool atStart)
    {
        EditZones = true; ZoneOverlay.Visible = true;
        _drawing = true; _draft.Clear();
        _extendZone = extend; _extendAtStart = atStart;
        if (extend >= 0 && extend < database.zones.Count)
        {
            _draft.AddRange(database.zones[extend].points);
            if (atStart) _draft.Reverse();
        }
        SceneView.RepaintAll();
    }

    private void CancelDraft()
    {
        _drawing = false; _draft.Clear(); _extendZone = -1;
        Repaint(); SceneView.RepaintAll();
    }

    /// <summary>Is the current draft an open line (no closing edge)?</summary>
    private bool DraftIsLine() =>
        _extendZone >= 0 && _extendZone < database.zones.Count ? database.IsLine(database.zones[_extendZone]) : database.IsLineType(drawType);

    private void FinishDraft()
    {
        if (database != null)
        {
            bool line = DraftIsLine();
            if (_extendZone >= 0 && _extendZone < database.zones.Count)
            {
                if (_draft.Count >= 2)
                {
                    Undo.RecordObject(database, "Extend line");
                    var pts = new List<Vector3>(_draft);
                    if (_extendAtStart) pts.Reverse();
                    database.zones[_extendZone].points = pts;
                    selected = _extendZone;
                    EditorUtility.SetDirty(database);
                }
            }
            else if (_draft.Count >= (line ? 2 : 3))
            {
                Undo.RecordObject(database, line ? "Add line" : "Add zone");
                int type = Mathf.Clamp(drawType, 0, database.types.Count - 1);
                int sameType = 0;
                foreach (var z in database.zones) if (z.type == type) sameType++;
                database.zones.Add(new ZoneDatabase.Zone
                {
                    name = $"{database.types[type].name} {sameType + 1}",
                    type = type,
                    points = new List<Vector3>(_draft),
                });
                selected = database.zones.Count - 1;
                EditorUtility.SetDirty(database);
            }
        }
        _drawing = false;
        _draft.Clear();
        _extendZone = -1;
        Repaint();
        SceneView.RepaintAll();
    }

    private void Frame(ZoneDatabase.Zone z)
    {
        var atlas = Atlas();
        var sv = SceneView.lastActiveSceneView;
        if (atlas == null || sv == null || z.points.Count == 0) return;
        Vector3 focus = database.IsLine(z) ? ZoneDatabase.Midpoint(z.points) : ZoneDatabase.Centroid(z.points);
        if (!atlas.DirToFlat(focus, out int f, out Vector2 xz)) return;
        sv.LookAt(new Vector3(xz.x, atlas.SurfaceY(f, xz.x, xz.y), xz.y));
        selected = database.zones.IndexOf(z);
    }

    // ═══════════════════════════════ scene ═══════════════════════════════

    private static bool ToFlat(Vector3 dir, out Vector3 world) => ZoneOverlay.ToFlat(dir, out world);

    private bool MouseToDir(Event e, out Vector3 dir, out Vector3 hitPoint)
    {
        dir = default; hitPoint = default;
        var atlas = Atlas();
        if (atlas == null) return false;
        Ray ray = HandleUtility.GUIPointToWorldRay(e.mousePosition);
        if (!Physics.Raycast(ray, out RaycastHit hit, 1e6f))
        {
            // No collider hit: fall back to the sea-level plane.
            var plane = new Plane(Vector3.up, new Vector3(0f, seaLevel, 0f));
            if (!plane.Raycast(ray, out float t)) return false;
            hit.point = ray.GetPoint(t);
        }
        hitPoint = hit.point;
        return atlas.TryFlatToDir(hit.point, out _, out dir);
    }

    private static void DrawEdge(Vector3 a, Vector3 b, float width) => ZoneOverlay.DrawEdge(a, b, width);

    private void OnSceneGUI(SceneView view)
    {
        if (database == null || Atlas() == null) return;
        Event e = Event.current;

        SyncOverlay();   // zones themselves are drawn by ZoneOverlay (also when this window is closed)
        if (e.type == EventType.Repaint)
        {
            if (_drawing && _draft.Count > 0)
            {
                Handles.color = new Color(1f, 0.85f, 0.3f);
                for (int i = 0; i + 1 < _draft.Count; i++) DrawEdge(_draft[i], _draft[i + 1], 4f);
                foreach (var d in _draft)
                    if (ToFlat(d, out Vector3 p)) Handles.DotHandleCap(0, p, Quaternion.identity, HandleUtility.GetHandleSize(p) * 0.08f, EventType.Repaint);
                if (MouseToDir(e, out Vector3 md, out _))
                {
                    if (e.control) DrawSnapCandidates(_extendZone, null);
                    if (e.control && FindSnap(e.mousePosition, _extendZone, null, out Vector3 sp))
                    {
                        md = sp;
                        DrawSnapMarker(sp);
                    }
                    Handles.color = new Color(1f, 0.85f, 0.3f, 0.5f);
                    DrawEdge(_draft[_draft.Count - 1], md, 2f);
                    if (_draft.Count >= 2 && !DraftIsLine()) DrawEdge(md, _draft[0], 1.5f);
                }
            }
            else if (!_drawing && EditZones && selected >= 0 && selected < database.zones.Count)
            {
                // Ring every stitched corner of the selected zone; show the snap target while dragging.
                var sel = database.zones[selected];
                Handles.color = new Color(0.3f, 0.95f, 1f);
                for (int i = 0; i < sel.points.Count; i++)
                    if (IsStitched(selected, i) && ToFlat(sel.points[i], out Vector3 p))
                        Handles.CircleHandleCap(0, p, Quaternion.LookRotation(p - Camera.current.transform.position),
                                                HandleUtility.GetHandleSize(p) * 0.09f, EventType.Repaint);
                if (_dragCorner >= 0 && e.control) DrawSnapCandidates(selected, _dragGroup);
                if (_dragCorner >= 0 && _hasSnap) DrawSnapMarker(_snapPoint);
            }
        }

        if (!EditZones) return;                                 // view-only: every click goes to the editor

        // Pressing/releasing Ctrl shows/hides the snap candidates without having to move the mouse.
        if ((e.type == EventType.KeyDown || e.type == EventType.KeyUp) &&
            (e.keyCode == KeyCode.LeftControl || e.keyCode == KeyCode.RightControl) && (_drawing || _dragCorner >= 0))
            view.Repaint();

        int id = GUIUtility.GetControlID(FocusType.Passive);

        if (_drawing)
        {
            if (e.type == EventType.Layout) HandleUtility.AddDefaultControl(id);
            if (e.type == EventType.MouseMove) view.Repaint();
            if (e.type == EventType.KeyDown)
            {
                if (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter) { FinishDraft(); e.Use(); }
                else if (e.keyCode == KeyCode.Escape) { CancelDraft(); e.Use(); }
                else if (e.keyCode == KeyCode.Backspace && _draft.Count > 0) { _draft.RemoveAt(_draft.Count - 1); e.Use(); view.Repaint(); Repaint(); }
            }
            if (e.type == EventType.MouseDown && e.button == 0 && !e.alt && MouseToDir(e, out Vector3 d, out _))
            {
                if (e.control && FindSnap(e.mousePosition, _extendZone, null, out Vector3 sp)) d = sp;
                _draft.Add(d);
                e.Use();
                view.Repaint();
                Repaint();
            }
            return;
        }

        // ── edit / select ──
        if (e.alt) return;                                     // leave camera orbit alone
        var zone = selected >= 0 && selected < database.zones.Count ? database.zones[selected] : null;

        if (e.type == EventType.Layout && zone != null) HandleUtility.AddDefaultControl(id);

        if (e.type == EventType.MouseDown && e.button == 0)
        {
            int corner = zone != null ? NearestCorner(zone, e.mousePosition, 10f) : -1;
            if (zone != null && corner >= 0 && e.control)
            {
                if (zone.points.Count > (database.IsLine(zone) ? 2 : 3))
                {
                    Undo.RecordObject(database, "Delete zone corner");
                    zone.points.RemoveAt(corner);
                    EditorUtility.SetDirty(database);
                }
                e.Use(); view.Repaint(); return;
            }
            if (zone != null && corner >= 0)
            {
                _dragCorner = corner;
                _dragGroup.Clear();
                _dragGroup.Add((selected, corner));
                if (!e.shift)   // stitched corners come along; Shift = only this zone's corner (unstitch)
                {
                    Vector3 c0 = zone.points[corner];
                    for (int zi = 0; zi < database.zones.Count; zi++)
                    {
                        var pts = database.zones[zi].points;
                        for (int pi = 0; pi < pts.Count; pi++)
                            if ((zi != selected || pi != corner) && Same(pts[pi], c0)) _dragGroup.Add((zi, pi));
                    }
                }
                _hasSnap = false;
                GUIUtility.hotControl = id;
                Undo.RecordObject(database, "Move zone corner");
                e.Use(); return;
            }
            if (zone != null && e.shift)
            {
                int edge = NearestEdge(zone, e.mousePosition, 12f, !database.IsLine(zone));
                if (edge >= 0 && MouseToDir(e, out Vector3 nd, out _))
                {
                    Undo.RecordObject(database, "Insert zone corner");
                    zone.points.Insert(edge + 1, nd);
                    EditorUtility.SetDirty(database);
                    e.Use(); view.Repaint(); return;
                }
            }
            // Click on a line selects it (nearest within a few pixels); otherwise click inside an
            // area selects it (smallest one under the cursor).
            {
                int bestLine = -1; float bestPx = 8f;
                for (int i = 0; i < database.zones.Count; i++)
                {
                    var z = database.zones[i];
                    if (z.hidden || !database.IsLine(z)) continue;
                    float px = EdgeDistancePx(z, e.mousePosition, false, out _);
                    if (px < bestPx) { bestPx = px; bestLine = i; }
                }
                if (bestLine >= 0)
                {
                    if (bestLine != selected) { selected = bestLine; e.Use(); Repaint(); view.Repaint(); }
                    return;
                }
            }
            if (MouseToDir(e, out Vector3 cd, out _))
            {
                int best = -1; float bestA = float.MaxValue;
                for (int i = 0; i < database.zones.Count; i++)
                {
                    var z = database.zones[i];
                    if (z.hidden || database.IsLine(z) || !ZoneDatabase.Contains(z, cd)) continue;
                    float a = ZoneDatabase.Area(z, 1f);
                    if (a < bestA) { bestA = a; best = i; }
                }
                if (best >= 0 && best != selected)
                {
                    selected = best;
                    e.Use(); Repaint(); view.Repaint();
                }
            }
        }

        if (_dragCorner >= 0 && zone != null)
        {
            if (e.type == EventType.MouseDrag && GUIUtility.hotControl == id)
            {
                if (MouseToDir(e, out Vector3 md, out _) && _dragCorner < zone.points.Count)
                {
                    _hasSnap = e.control && FindSnap(e.mousePosition, selected, _dragGroup, out _snapPoint);
                    Vector3 target = _hasSnap ? _snapPoint : md;
                    foreach (var (zi, pi) in _dragGroup)
                        if (zi < database.zones.Count && pi < database.zones[zi].points.Count)
                            database.zones[zi].points[pi] = target;
                    EditorUtility.SetDirty(database);
                }
                e.Use(); view.Repaint();
            }
            if (e.type == EventType.MouseUp && GUIUtility.hotControl == id)
            {
                GUIUtility.hotControl = 0;
                _hasSnap = false;
                _dragGroup.Clear();
                _dragCorner = -1;
                e.Use(); view.Repaint(); Repaint();
            }
        }
    }

    // ─────────────────────────── stitching ───────────────────────────

    /// <summary>Stitched = bit-identical position (snapping assigns the very same vector to every point).</summary>
    private static bool Same(Vector3 a, Vector3 b) => a.x == b.x && a.y == b.y && a.z == b.z;

    private bool IsStitched(int zoneIndex, int pointIndex)
    {
        Vector3 c = database.zones[zoneIndex].points[pointIndex];
        for (int zi = 0; zi < database.zones.Count; zi++)
        {
            if (zi == zoneIndex) continue;
            foreach (var q in database.zones[zi].points) if (Same(q, c)) return true;
        }
        return false;
    }

    /// <summary>Dots on every corner you could snap onto (other visible zones, on screen).</summary>
    private void DrawSnapCandidates(int excludeZone, List<(int zone, int point)> moving)
    {
        Handles.color = new Color(1f, 0.55f, 0.15f, 0.9f);
        for (int zi = 0; zi < database.zones.Count; zi++)
        {
            if (zi == excludeZone || database.zones[zi].hidden) continue;
            bool isMoving = false;
            if (moving != null) foreach (var m in moving) if (m.zone == zi) { isMoving = true; break; }
            if (isMoving) continue;
            foreach (var c in database.zones[zi].points)
            {
                if (!ToFlat(c, out Vector3 p)) continue;
                Vector3 vp = Camera.current.WorldToViewportPoint(p);
                if (vp.z <= 0f || vp.x < 0f || vp.x > 1f || vp.y < 0f || vp.y > 1f) continue;
                Handles.DotHandleCap(0, p, Quaternion.identity, HandleUtility.GetHandleSize(p) * 0.07f, EventType.Repaint);
            }
        }
    }

    private static void DrawSnapMarker(Vector3 dir)
    {
        if (!ToFlat(dir, out Vector3 p)) return;
        Handles.color = new Color(1f, 1f, 0.2f);
        Handles.DotHandleCap(0, p, Quaternion.identity, HandleUtility.GetHandleSize(p) * 0.12f, EventType.Repaint);
    }

    /// <summary>Snap target: the nearest corner (within 12 px) of another visible zone. Corners only, so
    /// every stitch is a deliberate shared corner. Zones in 'moving' (the dragged stitch group) and
    /// excludeZone are skipped.</summary>
    private bool FindSnap(Vector2 mouse, int excludeZone, List<(int zone, int point)> moving, out Vector3 point)
    {
        point = default;
        bool found = false;
        float best = 12f;
        for (int zi = 0; zi < database.zones.Count; zi++)
        {
            if (zi == excludeZone || database.zones[zi].hidden) continue;
            bool isMoving = false;
            if (moving != null) foreach (var m in moving) if (m.zone == zi) { isMoving = true; break; }
            if (isMoving) continue;
            int c = NearestCorner(database.zones[zi], mouse, best);
            if (c < 0) continue;
            ToFlat(database.zones[zi].points[c], out Vector3 p);
            best = Vector2.Distance(HandleUtility.WorldToGUIPoint(p), mouse);
            point = database.zones[zi].points[c];
            found = true;
        }
        return found;
    }

    private int NearestCorner(ZoneDatabase.Zone z, Vector2 mouse, float maxPx)
    {
        int best = -1; float bestD = maxPx;
        for (int i = 0; i < z.points.Count; i++)
        {
            if (!ToFlat(z.points[i], out Vector3 p)) continue;
            float d = Vector2.Distance(HandleUtility.WorldToGUIPoint(p), mouse);
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    private int NearestEdge(ZoneDatabase.Zone z, Vector2 mouse, float maxPx, bool closed)
    {
        float d = EdgeDistancePx(z, mouse, closed, out int edge);
        return d < maxPx ? edge : -1;
    }

    /// <summary>Screen distance (px) from the mouse to the zone's edges; edge = index of the nearest
    /// edge's first point. closed = include the last→first edge.</summary>
    private static float EdgeDistancePx(ZoneDatabase.Zone z, Vector2 mouse, bool closed, out int edge)
    {
        edge = -1; float bestD = float.MaxValue;
        int n = z.points.Count;
        int edges = closed ? n : n - 1;
        for (int i = 0; i < edges; i++)
        {
            Vector3 a = z.points[i], b = z.points[(i + 1) % n];
            for (int k = 0; k < 16; k++)
            {
                Vector3 d0 = Vector3.Slerp(a, b, k / 16f), d1 = Vector3.Slerp(a, b, (k + 1) / 16f);
                if (!ToFlat(d0, out Vector3 p0) || !ToFlat(d1, out Vector3 p1) || ZoneOverlay.IsSeamJump(d0, d1, p0, p1)) continue;
                float d = HandleUtility.DistancePointLine(mouse, HandleUtility.WorldToGUIPoint(p0), HandleUtility.WorldToGUIPoint(p1));
                if (d < bestD) { bestD = d; edge = i; }
            }
        }
        return bestD;
    }
}

/// <summary>
/// Draws the planet zones in the Scene view, independent of the Zone Planner window.
/// Toggle: Tools/STPTME/Show Zones (Shift+Alt+Z) or the "Show zones" button in the planner.
/// Drawing only: it never takes clicks, so terrain editing works normally.
/// </summary>
[InitializeOnLoad]
public static class ZoneOverlay
{
    private const string P = "STPTME.Zones.";
    private const string MenuName = "Tools/STPTME/Show Zones";
    private const string DefaultPath = "Assets/Resources/ZoneDatabase.asset";

    public static bool Visible { get => EditorPrefs.GetBool(P + "visible", true); set { EditorPrefs.SetBool(P + "visible", value); Menu.SetChecked(MenuName, value); } }
    public static bool ShowAuthoring { get => EditorPrefs.GetBool(P + "authoring", true); set => EditorPrefs.SetBool(P + "authoring", value); }
    public static bool ShowRuntime { get => EditorPrefs.GetBool(P + "runtime", true); set => EditorPrefs.SetBool(P + "runtime", value); }
    public static bool ShowLabels { get => EditorPrefs.GetBool(P + "labels", true); set => EditorPrefs.SetBool(P + "labels", value); }

    // set by the planner window while it is open
    public static bool WindowOpen;
    public static int Selected = -1;
    public static int DragCorner = -1;
    public static float SeaLevel = 1000f;

    private static ZoneDatabase _db;
    public static ZoneDatabase Database
    {
        get { if (_db == null) _db = AssetDatabase.LoadAssetAtPath<ZoneDatabase>(DefaultPath); return _db; }
        set { if (value != null) _db = value; }
    }

    private static CubeSphereAtlas _atlas;
    public static CubeSphereAtlas Atlas()
    {
        if (_atlas == null)
        {
            var a = Object.FindFirstObjectByType<CubeSphereAuthoring>();
            _atlas = a != null ? a.GetAtlas(true) : null;
        }
        return _atlas;
    }
    public static void ResetAtlas() { _atlas = null; InvalidateCache(); }

    static ZoneOverlay()
    {
        SceneView.duringSceneGui += OnSceneGUI;
        EditorApplication.delayCall += () => Menu.SetChecked(MenuName, Visible);
        UnityEditor.SceneManagement.EditorSceneManager.sceneOpened += (s, m) => ResetAtlas();
        // Painting/stamping heights: re-sample only the zones over that terrain.
        TerrainCallbacks.heightmapChanged += (terrain, rect, synched) => InvalidateOver(terrain);
    }

    [MenuItem("Tools/STPTME/Zones: Refresh Line Heights", false, 201)]
    private static void RefreshHeightsMenu() { InvalidateCache(); SceneView.RepaintAll(); }

    [MenuItem(MenuName + " #&z", false, 200)]
    private static void ToggleMenu() { Visible = !Visible; SceneView.RepaintAll(); }

    [MenuItem(MenuName + " #&z", true)]
    private static bool ToggleMenuValidate() { Menu.SetChecked(MenuName, Visible); return true; }

    // ═══════════════════════ cached, LOD'd drawing ═══════════════════════
    // Before: every repaint re-sampled every edge every ~60 m (great-circle slerp, face projection,
    // Terrain.SampleHeight) and issued one DrawAAPolyLine per 60 m segment, for all zones, visible
    // or not. Now each zone's flat polyline is built once (rebuilt when its points change, or when
    // the terrain under it is edited), stored at several decimation levels, frustum-culled, drawn
    // at the level matching its on-screen size, with one draw call per unbroken run.

    private const float SampleStep = 60f;        // metres between samples at level 0
    private const float SeamJump = 384f;         // flat gap that means "jumped across a seam"
    private const int MaxLevel = 7;              // level k keeps every 2^k-th sample
    private const float TargetSegmentPx = 6f;    // aim for segments about this long on screen
    private const float MinZonePx = 4f;          // smaller than this on screen: not drawn
    private const float MinLabelPx = 70f;        // labels only on zones at least this big on screen
    private const double RebuildBudgetMs = 25.0; // per repaint; the rest continues next repaint

    private sealed class ZoneCache
    {
        public int hash = int.MinValue;
        public bool stale = true;
        public List<Vector3[]>[] levels;         // [level] → runs
        public Bounds bounds;
        public bool hasBounds;
        public bool hasLabelPos;
        public Vector3 labelPos;
        public string labelText, lName, lType, lVariant;
        public bool lRuntime;
    }

    private static readonly Dictionary<ZoneDatabase.Zone, ZoneCache> _cache = new Dictionary<ZoneDatabase.Zone, ZoneCache>();
    private static readonly Dictionary<Color, GUIStyle> _labelStyles = new Dictionary<Color, GUIStyle>();
    private static readonly Plane[] _planes = new Plane[6];
    private static readonly System.Diagnostics.Stopwatch _sw = new System.Diagnostics.Stopwatch();

    public static void InvalidateCache() => _cache.Clear();

    private static void InvalidateOver(Terrain terrain)
    {
        if (terrain == null || terrain.terrainData == null) return;
        Vector3 p = terrain.GetPosition(), s = terrain.terrainData.size;
        var tb = new Bounds(p + s * 0.5f, new Vector3(s.x, 1e6f, s.z));
        foreach (var c in _cache.Values)
            if (c.hasBounds && tb.Intersects(c.bounds)) c.stale = true;
    }

    private static int PointsHash(ZoneDatabase.Zone z, bool line)
    {
        unchecked
        {
            int h = z.points.Count * 31 + (line ? 7 : 3);
            for (int i = 0; i < z.points.Count; i++)
            {
                var v = z.points[i];
                h = h * 486187739 + v.x.GetHashCode();
                h = h * 486187739 + v.y.GetHashCode();
                h = h * 486187739 + v.z.GetHashCode();
            }
            return h;
        }
    }

    private static void Rebuild(ZoneDatabase db, ZoneDatabase.Zone z, ZoneCache c, bool line, int hash)
    {
        c.hash = hash;
        c.stale = false;
        var atlas = Atlas();
        int n = z.points.Count;
        var runs = new List<Vector3[]>();
        var cur = new List<Vector3>();
        bool havePrev = false;
        Vector3 prev = default;
        float stepAng = SampleStep / atlas.sphereRadius;
        int edges = line ? n - 1 : n;
        for (int e = 0; e < edges; e++)
        {
            Vector3 a = z.points[e], b = z.points[(e + 1) % n];
            float ang = Vector3.Angle(a, b) * Mathf.Deg2Rad;
            int steps = Mathf.Clamp(Mathf.CeilToInt(ang / stepAng), 1, 400);
            for (int i = (e == 0 ? 0 : 1); i <= steps; i++)       // shared corner sampled once
            {
                if (!ToFlat(Vector3.Slerp(a, b, i / (float)steps), out Vector3 p))
                {
                    if (cur.Count > 1) runs.Add(cur.ToArray());
                    cur.Clear(); havePrev = false;
                    continue;
                }
                if (havePrev && new Vector2(p.x - prev.x, p.z - prev.z).magnitude >= SeamJump)
                {
                    if (cur.Count > 1) runs.Add(cur.ToArray());
                    cur.Clear();
                }
                cur.Add(p); prev = p; havePrev = true;
            }
        }
        if (cur.Count > 1) runs.Add(cur.ToArray());

        c.levels = new List<Vector3[]>[MaxLevel + 1];
        c.levels[0] = runs;
        for (int l = 1; l <= MaxLevel; l++)
        {
            int stride = 1 << l;
            var lv = new List<Vector3[]>(runs.Count);
            foreach (var r in runs)
            {
                if (r.Length <= 2) { lv.Add(r); continue; }
                int m = (r.Length - 1 + stride - 1) / stride + 1;
                var d = new Vector3[m];
                for (int k = 0; k < m - 1; k++) d[k] = r[k * stride];
                d[m - 1] = r[r.Length - 1];                            // always keep the run's end
                lv.Add(d);
            }
            c.levels[l] = lv;
        }

        c.hasBounds = false;
        foreach (var r in runs)
            foreach (var p in r)
            {
                if (!c.hasBounds) { c.bounds = new Bounds(p, Vector3.zero); c.hasBounds = true; }
                else c.bounds.Encapsulate(p);
            }
        if (c.hasBounds) c.bounds.Expand(10f);

        Vector3 labelDir = line ? ZoneDatabase.Midpoint(z.points) : ZoneDatabase.Centroid(z.points);
        c.hasLabelPos = (line || n >= 3) && ToFlat(labelDir, out c.labelPos);
        if (c.hasLabelPos && !c.hasBounds) { c.bounds = new Bounds(c.labelPos, Vector3.one * 10f); c.hasBounds = true; }
    }

    private static void OnSceneGUI(SceneView view)
    {
        if (Event.current.type != EventType.Repaint || !Visible) return;
        var db = Database;
        if (db == null || Atlas() == null) return;
        var cam = view.camera;
        if (cam == null) return;
        GeometryUtility.CalculateFrustumPlanes(cam, _planes);
        float pixH = Mathf.Max(1f, cam.pixelHeight);
        float perDist = cam.orthographic ? 0f : 2f * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) / pixH;
        float orthoPerPx = cam.orthographic ? 2f * cam.orthographicSize / pixH : 0f;
        Vector3 camPos = cam.transform.position;

        _sw.Restart();
        bool moreToBuild = false;
        for (int i = 0; i < db.zones.Count; i++)
        {
            var z = db.zones[i];
            if (z.hidden || z.points.Count < 2) continue;
            var t = db.TypeOf(z);
            bool runtime = t != null && t.usage == ZoneDatabase.ZoneUsage.Runtime;
            if (runtime ? !ShowRuntime : !ShowAuthoring) continue;
            bool isSel = WindowOpen && i == Selected;
            bool line = db.IsLine(z);

            if (!_cache.TryGetValue(z, out var c)) { c = new ZoneCache(); _cache[z] = c; }
            int hash = PointsHash(z, line);
            if (c.stale || c.hash != hash)
            {
                // The selected zone (being edited) always rebuilds; others within the budget.
                if (isSel || c.levels == null || _sw.Elapsed.TotalMilliseconds < RebuildBudgetMs) Rebuild(db, z, c, line, hash);
                else moreToBuild = true;
            }
            if (c.levels == null || !c.hasBounds) continue;
            if (!isSel && !GeometryUtility.TestPlanesAABB(_planes, c.bounds)) continue;

            // World metres per pixel at the zone's nearest point.
            float dist = Mathf.Sqrt(c.bounds.SqrDistance(camPos));
            float mPerPx = cam.orthographic ? orthoPerPx : Mathf.Max(dist, 1f) * perDist;
            float sizePx = c.bounds.size.magnitude / Mathf.Max(mPerPx, 1e-4f);
            if (!isSel && sizePx < MinZonePx) continue;

            int level = 0;
            if (!isSel)
            {
                float want = TargetSegmentPx * mPerPx / SampleStep;      // samples per desired segment
                level = want <= 1f ? 0 : Mathf.Min(MaxLevel, Mathf.FloorToInt(Mathf.Log(want, 2f)));
            }
            DrawZone(db, z, c, t, t != null ? t.color : Color.gray, isSel, line, level, sizePx);
        }
        if (moreToBuild) SceneView.RepaintAll();   // finish the remaining rebuilds over the next repaints
    }

    public static bool ToFlat(Vector3 dir, out Vector3 world)
    {
        world = default;
        var atlas = Atlas();
        if (atlas == null || !atlas.DirToFlat(dir, out int f, out Vector2 xz)) return false;
        world = new Vector3(xz.x, atlas.SurfaceY(f, xz.x, xz.y) + 3f, xz.y);
        return true;
    }

    /// <summary>True when two nearby sphere points land far apart in the flat layout (the path crosses
    /// a seam between faces that aren't neighbours there).</summary>
    public static bool IsSeamJump(Vector3 da, Vector3 db, Vector3 pa, Vector3 pb)
    {
        var atlas = Atlas();
        if (atlas == null) return false;
        float arc = Vector3.Angle(da, db) * Mathf.Deg2Rad * atlas.sphereRadius;
        return new Vector2(pa.x - pb.x, pa.z - pb.z).magnitude > arc * 3f + 50f;
    }

    /// <summary>Great-circle path between two corners, as flat polyline segments (broken where the
    /// path jumps between faces that aren't neighbours in the flat layout).</summary>
    public static void DrawEdge(Vector3 a, Vector3 b, float width)
    {
        var atlas = Atlas();
        if (atlas == null) return;
        float ang = Vector3.Angle(a, b) * Mathf.Deg2Rad;
        float stepAng = 60f / atlas.sphereRadius;                     // ~60 m steps
        int n = Mathf.Clamp(Mathf.CeilToInt(ang / stepAng), 1, 400);
        Vector3 prev = default;
        bool havePrev = false;
        float jump = 4f * stepAng * atlas.sphereRadius * 1.6f;
        for (int i = 0; i <= n; i++)
        {
            Vector3 d = Vector3.Slerp(a, b, i / (float)n);
            if (!ToFlat(d, out Vector3 p)) { havePrev = false; continue; }
            if (havePrev && (new Vector2(p.x - prev.x, p.z - prev.z)).magnitude < jump)
                Handles.DrawAAPolyLine(width, prev, p);
            prev = p; havePrev = true;
        }
    }

    private static void DrawZone(ZoneDatabase db, ZoneDatabase.Zone z, ZoneCache c, ZoneDatabase.ZoneType type,
        Color col, bool isSelected, bool line, int level, float sizePx)
    {
        int n = z.points.Count;
        float w = (type != null ? type.DrawWidth : 3f) + (isSelected ? 2f : 0f);
        Handles.color = col;
        foreach (var run in c.levels[level])
            Handles.DrawAAPolyLine(w, run);          // one call per unbroken run

        if (line)
        {
            // end caps, and direction arrows (first point → last) when selected
            for (int e = 0; e < 2; e++)
                if (ToFlat(z.points[e == 0 ? 0 : n - 1], out Vector3 cap))
                {
                    Handles.color = e == 0 ? Color.Lerp(col, Color.white, 0.5f) : col;
                    Handles.DotHandleCap(0, cap, Quaternion.identity, HandleUtility.GetHandleSize(cap) * (e == 0 ? 0.06f : 0.09f), EventType.Repaint);
                }
            if (isSelected)
            {
                Handles.color = Color.Lerp(col, Color.white, 0.35f);
                for (int i = 0; i + 1 < n; i++)
                {
                    Vector3 d0 = Vector3.Slerp(z.points[i], z.points[i + 1], 0.45f), d1 = Vector3.Slerp(z.points[i], z.points[i + 1], 0.55f);
                    if (!ToFlat(d0, out Vector3 p0) || !ToFlat(d1, out Vector3 p1) || IsSeamJump(d0, d1, p0, p1)) continue;
                    Vector3 dirFlat = p1 - p0;
                    if (dirFlat.sqrMagnitude < 1e-6f) continue;
                    Vector3 mid = (p0 + p1) * 0.5f;
                    Handles.ConeHandleCap(0, mid, Quaternion.LookRotation(dirFlat), HandleUtility.GetHandleSize(mid) * 0.15f, EventType.Repaint);
                }
            }
        }

        if (isSelected)
        {
            for (int i = 0; i < n; i++)
                if (ToFlat(z.points[i], out Vector3 p))
                {
                    float s = HandleUtility.GetHandleSize(p) * 0.08f;
                    Handles.color = i == DragCorner ? Color.yellow : Color.white;
                    Handles.DotHandleCap(0, p, Quaternion.identity, s, EventType.Repaint);
                }
        }
        if (ShowLabels && c.hasLabelPos && (isSelected || sizePx >= MinLabelPx))
        {
            var t = type;
            string tName = t?.name;
            bool rt = t != null && t.usage == ZoneDatabase.ZoneUsage.Runtime;
            if (c.labelText == null || c.lName != z.name || c.lType != tName || c.lVariant != z.variant || c.lRuntime != rt)
            {
                c.lName = z.name; c.lType = tName; c.lVariant = z.variant; c.lRuntime = rt;
                c.labelText = $"{z.name}\n{tName}{(string.IsNullOrEmpty(z.variant) ? "" : " / " + z.variant)}" + (rt ? "  [runtime]" : "");
            }
            if (!_labelStyles.TryGetValue(col, out var style))
            {
                style = new GUIStyle(EditorStyles.whiteBoldLabel) { normal = { textColor = col } };
                _labelStyles[col] = style;
            }
            Handles.Label(c.labelPos, c.labelText, style);
        }
    }
}
#endif