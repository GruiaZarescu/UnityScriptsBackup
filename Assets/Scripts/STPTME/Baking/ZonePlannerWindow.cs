#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Zone Planner: draw and edit planet zones (ZoneDatabase) directly on the flat terrains.
/// Zones are stored on the sphere, so they cross seams and corners correctly; in the flat
/// layout an edge simply breaks where it jumps between faces that aren't neighbours there.
///
///   Draw mode    : click = add corner · Backspace = undo corner · Enter = finish · Esc = cancel
///   Edit (zone selected, not drawing):
///                  drag a corner = move · Shift+click near an edge = insert corner
///                  Ctrl+click a corner = delete it · click inside a zone = select it
/// </summary>
public class ZonePlannerWindow : EditorWindow
{
    [MenuItem("Tools/STPTME/Zone Planner")]
    private static void Open() => GetWindow<ZonePlannerWindow>("Zone Planner");

    [SerializeField] private ZoneDatabase database;
    [SerializeField] private int selected = -1;
    [SerializeField] private bool showAuthoring = true, showRuntime = true, showLabels = true;
    [SerializeField] private float seaLevel = 1000f;
    [SerializeField] private Vector2 scroll;
    [SerializeField] private bool showTypes;

    private bool _drawing;
    private readonly List<Vector3> _draft = new List<Vector3>();
    private int _dragCorner = -1;
    private CubeSphereAtlas _atlas;

    private const string DefaultPath = "Assets/Resources/ZoneDatabase.asset";

    // ═══════════════════════════════ lifecycle ═══════════════════════════════

    private void OnEnable()
    {
        SceneView.duringSceneGui += OnSceneGUI;
        if (database == null) database = AssetDatabase.LoadAssetAtPath<ZoneDatabase>(DefaultPath);
    }

    private void OnDisable() => SceneView.duringSceneGui -= OnSceneGUI;

    private CubeSphereAtlas Atlas()
    {
        if (_atlas == null)
        {
            var a = FindFirstObjectByType<CubeSphereAuthoring>();
            _atlas = a != null ? a.GetAtlas(true) : null;
        }
        return _atlas;
    }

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

        if (GUILayout.Button("Refresh terrain layout", EditorStyles.miniButton)) { _atlas = null; Atlas(); SceneView.RepaintAll(); }

        // Types
        showTypes = EditorGUILayout.Foldout(showTypes, $"Zone types ({database.types.Count})", true);
        if (showTypes)
        {
            var so = new SerializedObject(database);
            EditorGUILayout.PropertyField(so.FindProperty("types"), GUIContent.none, true);
            if (so.ApplyModifiedProperties()) SceneView.RepaintAll();
        }

        // Visibility
        using (new EditorGUILayout.HorizontalScope())
        {
            EditorGUI.BeginChangeCheck();
            showAuthoring = GUILayout.Toggle(showAuthoring, "Authoring zones", "Button");
            showRuntime = GUILayout.Toggle(showRuntime, "Runtime zones", "Button");
            showLabels = GUILayout.Toggle(showLabels, "Labels", "Button");
            if (EditorGUI.EndChangeCheck()) SceneView.RepaintAll();
        }

        // Draw
        EditorGUILayout.Space();
        using (new EditorGUILayout.HorizontalScope())
        {
            if (!_drawing)
            {
                if (GUILayout.Button("Draw new zone", GUILayout.Height(24))) { _drawing = true; _draft.Clear(); SceneView.RepaintAll(); }
            }
            else
            {
                GUI.color = new Color(1f, 0.8f, 0.4f);
                if (GUILayout.Button($"Finish ({_draft.Count} corners) — Enter", GUILayout.Height(24))) FinishDraft();
                GUI.color = Color.white;
                if (GUILayout.Button("Cancel — Esc", GUILayout.Height(24), GUILayout.Width(100))) { _drawing = false; _draft.Clear(); SceneView.RepaintAll(); }
            }
        }

        // Zone list
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Zones", EditorStyles.boldLabel);
        float R = (Atlas()?.sphereRadius ?? 7162f) + seaLevel;
        var typeNames = new string[database.types.Count];
        for (int i = 0; i < typeNames.Length; i++) typeNames[i] = database.types[i].name;

        for (int i = 0; i < database.zones.Count; i++)
        {
            var z = database.zones[i];
            var t = database.TypeOf(z);
            using (new EditorGUILayout.HorizontalScope(i == selected ? EditorStyles.helpBox : GUIStyle.none))
            {
                var c = GUI.color; GUI.color = t != null ? t.color : Color.gray;
                GUILayout.Label("■", GUILayout.Width(14));
                GUI.color = c;
                if (GUILayout.Button($"{z.name}  ·  {t?.name ?? "?"}{(string.IsNullOrEmpty(z.variant) ? "" : " / " + z.variant)}  ·  {ZoneDatabase.Area(z, R / 1000f):F2} km²",
                        EditorStyles.label))
                { selected = i; SceneView.RepaintAll(); }
                bool vis = GUILayout.Toggle(!z.hidden, "", GUILayout.Width(16));
                if (vis == z.hidden) { Undo.RecordObject(database, "Zone visibility"); z.hidden = !vis; EditorUtility.SetDirty(database); SceneView.RepaintAll(); }
                if (GUILayout.Button("Go", EditorStyles.miniButton, GUILayout.Width(28))) Frame(z);
            }
        }

        // Selected zone details
        if (selected >= 0 && selected < database.zones.Count)
        {
            var z = database.zones[selected];
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Selected zone", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            string name = EditorGUILayout.TextField("Name", z.name);
            int type = EditorGUILayout.Popup("Type", z.type, typeNames);
            string variant = EditorGUILayout.TextField(new GUIContent("Mix / variant", "e.g. pine, broadleaf, wheat, old town…"), z.variant);
            EditorGUILayout.LabelField("Notes");
            string notes = EditorGUILayout.TextArea(z.notes, GUILayout.MinHeight(50));
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(database, "Edit zone");
                z.name = name; z.type = type; z.variant = variant; z.notes = notes;
                EditorUtility.SetDirty(database);
                SceneView.RepaintAll();
            }
            var tt = database.TypeOf(z);
            EditorGUILayout.LabelField($"Usage: {tt?.usage}  ·  {z.points.Count} corners  ·  {ZoneDatabase.Area(z, R / 1000f):F3} km² at sea level", EditorStyles.miniLabel);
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
            float sum = 0f; int count = 0;
            foreach (var z in database.zones) if (z.type == ti) { sum += ZoneDatabase.Area(z, R / 1000f); count++; }
            if (count > 0) EditorGUILayout.LabelField($"{database.types[ti].name} ({database.types[ti].usage})", $"{count} zone(s) · {sum:F2} km²");
        }
        seaLevel = EditorGUILayout.FloatField(new GUIContent("Sea level (m above base)", "Radius used for areas."), seaLevel);

        EditorGUILayout.HelpBox("Draw: click corners on the terrain · Backspace undo · Enter finish · Esc cancel.\n" +
                                "Edit selected: drag corners · Shift+click near an edge inserts · Ctrl+click a corner deletes · click inside a zone selects it.",
            MessageType.None);
        EditorGUILayout.EndScrollView();
    }

    private void CreateDatabase()
    {
        if (!AssetDatabase.IsValidFolder("Assets/Resources")) AssetDatabase.CreateFolder("Assets", "Resources");
        database = CreateInstance<ZoneDatabase>();
        AssetDatabase.CreateAsset(database, DefaultPath);
        AssetDatabase.SaveAssets();
    }

    private void FinishDraft()
    {
        if (_draft.Count >= 3 && database != null)
        {
            Undo.RecordObject(database, "Add zone");
            database.zones.Add(new ZoneDatabase.Zone
            {
                name = $"Zone {database.zones.Count + 1}",
                type = 0,
                points = new List<Vector3>(_draft),
            });
            selected = database.zones.Count - 1;
            EditorUtility.SetDirty(database);
        }
        _drawing = false;
        _draft.Clear();
        Repaint();
        SceneView.RepaintAll();
    }

    private void Frame(ZoneDatabase.Zone z)
    {
        var atlas = Atlas();
        var sv = SceneView.lastActiveSceneView;
        if (atlas == null || sv == null || z.points.Count == 0) return;
        if (!atlas.DirToFlat(ZoneDatabase.Centroid(z.points), out int f, out Vector2 xz)) return;
        sv.LookAt(new Vector3(xz.x, atlas.SurfaceY(f, xz.x, xz.y), xz.y));
        selected = database.zones.IndexOf(z);
    }

    // ═══════════════════════════════ scene ═══════════════════════════════

    private bool ToFlat(Vector3 dir, out Vector3 world)
    {
        world = default;
        var atlas = Atlas();
        if (atlas == null || !atlas.DirToFlat(dir, out int f, out Vector2 xz)) return false;
        world = new Vector3(xz.x, atlas.SurfaceY(f, xz.x, xz.y) + 3f, xz.y);
        return true;
    }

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

    /// <summary>Great-circle path between two corners, as flat polyline segments (broken where the
    /// path jumps between faces that aren't neighbours in the flat layout).</summary>
    private void DrawEdge(Vector3 a, Vector3 b, float width)
    {
        var atlas = Atlas();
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

    private void DrawZone(ZoneDatabase.Zone z, Color col, bool isSelected)
    {
        int n = z.points.Count;
        if (n < 2) return;
        Handles.color = col;
        for (int i = 0; i < n; i++)
            DrawEdge(z.points[i], z.points[(i + 1) % n], isSelected ? 5f : 3f);

        if (isSelected)
        {
            for (int i = 0; i < n; i++)
                if (ToFlat(z.points[i], out Vector3 p))
                {
                    float s = HandleUtility.GetHandleSize(p) * 0.08f;
                    Handles.color = i == _dragCorner ? Color.yellow : Color.white;
                    Handles.DotHandleCap(0, p, Quaternion.identity, s, EventType.Repaint);
                }
        }
        if (showLabels && n >= 3 && ToFlat(ZoneDatabase.Centroid(z.points), out Vector3 c))
        {
            var t = database.TypeOf(z);
            var style = new GUIStyle(EditorStyles.whiteBoldLabel) { normal = { textColor = col } };
            Handles.Label(c, $"{z.name}\n{t?.name}{(string.IsNullOrEmpty(z.variant) ? "" : " / " + z.variant)}" +
                             (t != null && t.usage == ZoneDatabase.ZoneUsage.Runtime ? "  [runtime]" : ""), style);
        }
    }

    private void OnSceneGUI(SceneView view)
    {
        if (database == null || Atlas() == null) return;
        Event e = Event.current;

        if (e.type == EventType.Repaint)
        {
            for (int i = 0; i < database.zones.Count; i++)
            {
                var z = database.zones[i];
                if (z.hidden) continue;
                var t = database.TypeOf(z);
                bool runtime = t != null && t.usage == ZoneDatabase.ZoneUsage.Runtime;
                if (runtime ? !showRuntime : !showAuthoring) continue;
                DrawZone(z, t != null ? t.color : Color.gray, i == selected);
            }
            if (_drawing && _draft.Count > 0)
            {
                Handles.color = new Color(1f, 0.85f, 0.3f);
                for (int i = 0; i + 1 < _draft.Count; i++) DrawEdge(_draft[i], _draft[i + 1], 4f);
                foreach (var d in _draft)
                    if (ToFlat(d, out Vector3 p)) Handles.DotHandleCap(0, p, Quaternion.identity, HandleUtility.GetHandleSize(p) * 0.08f, EventType.Repaint);
                if (MouseToDir(e, out Vector3 md, out _))
                {
                    Handles.color = new Color(1f, 0.85f, 0.3f, 0.5f);
                    DrawEdge(_draft[_draft.Count - 1], md, 2f);
                    if (_draft.Count >= 2) DrawEdge(md, _draft[0], 1.5f);
                }
            }
        }

        int id = GUIUtility.GetControlID(FocusType.Passive);

        if (_drawing)
        {
            if (e.type == EventType.Layout) HandleUtility.AddDefaultControl(id);
            if (e.type == EventType.MouseMove) view.Repaint();
            if (e.type == EventType.KeyDown)
            {
                if (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter) { FinishDraft(); e.Use(); }
                else if (e.keyCode == KeyCode.Escape) { _drawing = false; _draft.Clear(); e.Use(); view.Repaint(); Repaint(); }
                else if (e.keyCode == KeyCode.Backspace && _draft.Count > 0) { _draft.RemoveAt(_draft.Count - 1); e.Use(); view.Repaint(); Repaint(); }
            }
            if (e.type == EventType.MouseDown && e.button == 0 && !e.alt && MouseToDir(e, out Vector3 d, out _))
            {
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
                if (zone.points.Count > 3)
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
                GUIUtility.hotControl = id;
                Undo.RecordObject(database, "Move zone corner");
                e.Use(); return;
            }
            if (zone != null && e.shift)
            {
                int edge = NearestEdge(zone, e.mousePosition, 12f);
                if (edge >= 0 && MouseToDir(e, out Vector3 nd, out _))
                {
                    Undo.RecordObject(database, "Insert zone corner");
                    zone.points.Insert(edge + 1, nd);
                    EditorUtility.SetDirty(database);
                    e.Use(); view.Repaint(); return;
                }
            }
            // Click inside a zone selects it (smallest one under the cursor).
            if (MouseToDir(e, out Vector3 cd, out _))
            {
                int best = -1; float bestA = float.MaxValue;
                for (int i = 0; i < database.zones.Count; i++)
                {
                    var z = database.zones[i];
                    if (z.hidden || !ZoneDatabase.Contains(z, cd)) continue;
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
                    zone.points[_dragCorner] = md;
                    EditorUtility.SetDirty(database);
                }
                e.Use(); view.Repaint();
            }
            if (e.type == EventType.MouseUp && GUIUtility.hotControl == id)
            {
                GUIUtility.hotControl = 0;
                _dragCorner = -1;
                e.Use(); view.Repaint(); Repaint();
            }
        }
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

    private int NearestEdge(ZoneDatabase.Zone z, Vector2 mouse, float maxPx)
    {
        int best = -1; float bestD = maxPx;
        int n = z.points.Count;
        for (int i = 0; i < n; i++)
        {
            Vector3 a = z.points[i], b = z.points[(i + 1) % n];
            for (int k = 0; k < 16; k++)
            {
                if (!ToFlat(Vector3.Slerp(a, b, k / 16f), out Vector3 p0) || !ToFlat(Vector3.Slerp(a, b, (k + 1) / 16f), out Vector3 p1)) continue;
                float d = HandleUtility.DistancePointLine(mouse, HandleUtility.WorldToGUIPoint(p0), HandleUtility.WorldToGUIPoint(p1));
                if (d < bestD) { bestD = d; best = i; }
            }
        }
        return best;
    }
}
#endif
