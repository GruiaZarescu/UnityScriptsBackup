#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Georeference stamped 1:1 pieces (Stockholm): add control points (paste a Google Maps lat/lon,
/// then click the same spot on the terrain), the piece's placement is fitted from them, and any
/// real coordinate can then be shown / converted (RealWorldGeoref). 2 points work, 3–4 spread
/// far apart are better; residuals show how well they agree.
/// </summary>
public class GeorefWindow : EditorWindow
{
    [MenuItem("Tools/STPTME/Georeference (real coordinates)")]
    private static void Open() => GetWindow<GeorefWindow>("Georeference");

    private const string DefaultPath = "Assets/Resources/RealWorldGeoref.asset";
    private const string PrefJson = "STPTME.Georef.json";

    [SerializeField] private RealWorldGeoref db;
    [SerializeField] private int piece;
    [SerializeField] private string newLatLon = "";
    [SerializeField] private string newLabel = "";
    [SerializeField] private string probeLatLon = "";
    [SerializeField] private Vector2 scroll;

    private int _pickIndex = -1;          // control point waiting for a terrain click (-1 = none)
    private string _probeMsg = "";
    private bool _probeValid;
    private Vector3 _probeDir;

    private static string JsonPath { get => EditorPrefs.GetString(PrefJson, @"D:\Carry over\Elevation\rasters_EUDTM\Stockholm work\stockholm_georef.json"); set => EditorPrefs.SetString(PrefJson, value); }

    private void OnEnable()
    {
        SceneView.duringSceneGui += OnSceneGUI;
        if (db == null) db = AssetDatabase.LoadAssetAtPath<RealWorldGeoref>(DefaultPath);
    }

    private void OnDisable()
    {
        SceneView.duringSceneGui -= OnSceneGUI;
        SceneView.RepaintAll();
    }

    private static CubeSphereAtlas Atlas() => ZoneOverlay.Atlas();

    // ═══════════════════════════════ GUI ═══════════════════════════════

    private void OnGUI()
    {
        scroll = EditorGUILayout.BeginScrollView(scroll);
        using (new EditorGUILayout.HorizontalScope())
        {
            db = (RealWorldGeoref)EditorGUILayout.ObjectField("Georef data", db, typeof(RealWorldGeoref), false);
            if (db == null && GUILayout.Button("Create", GUILayout.Width(60)))
            {
                if (!AssetDatabase.IsValidFolder("Assets/Resources")) AssetDatabase.CreateFolder("Assets", "Resources");
                db = CreateInstance<RealWorldGeoref>();
                AssetDatabase.CreateAsset(db, DefaultPath);
                AssetDatabase.SaveAssets();
            }
        }
        if (db == null) { EditorGUILayout.EndScrollView(); return; }
        var atlas = Atlas();
        if (atlas != null && Mathf.Abs(db.sphereRadius - atlas.sphereRadius) > 0.01f)
        {
            Undo.RecordObject(db, "Georef radius");
            db.sphereRadius = atlas.sphereRadius;
            EditorUtility.SetDirty(db);
        }

        // Import the pieces' real-world frames (from the stamp script).
        using (new EditorGUILayout.HorizontalScope())
        {
            JsonPath = EditorGUILayout.TextField(new GUIContent("Pieces JSON", "stockholm_georef.json next to the brushes."), JsonPath);
            if (GUILayout.Button("Import", GUILayout.Width(60)))
            {
                if (!File.Exists(JsonPath)) EditorUtility.DisplayDialog("Georeference", "File not found:\n" + JsonPath, "OK");
                else
                {
                    Undo.RecordObject(db, "Import georef pieces");
                    int n = db.ImportJson(File.ReadAllText(JsonPath));
                    EditorUtility.SetDirty(db);
                    ShowNotification(new GUIContent($"{n} piece(s) imported"));
                }
            }
        }
        if (db.pieces.Count == 0)
        {
            EditorGUILayout.HelpBox("Import the pieces JSON first.", MessageType.Info);
            EditorGUILayout.EndScrollView();
            return;
        }

        var names = db.pieces.ConvertAll(p => p.name + (p.exact && p.solved ? "  (recorded from stamp)" : p.solved ? $"  (fitted, {p.rms:F1} m)" : "  (not placed yet)")).ToArray();
        int np = EditorGUILayout.Popup("Piece", Mathf.Clamp(piece, 0, names.Length - 1), names);
        if (np != piece) { piece = np; _pickIndex = -1; SceneView.RepaintAll(); }
        var P = db.pieces[Mathf.Clamp(piece, 0, db.pieces.Count - 1)];

        EditorGUILayout.LabelField($"Brush centre E {P.centreE:F1}  N {P.centreN:F1}  ·  {P.brushExtent:F1} m  ·  Custom Size {P.customSize}  ·  sea {P.seaLevel}", EditorStyles.miniLabel);

        // Control points
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Control points", EditorStyles.boldLabel);
        for (int i = 0; i < P.points.Count; i++)
        {
            var c = P.points[i];
            using (new EditorGUILayout.HorizontalScope())
            {
                c.label = EditorGUILayout.TextField(c.label, GUILayout.Width(110));
                EditorGUILayout.LabelField($"{c.lat:F6}, {c.lon:F6}", GUILayout.Width(170));
                bool picked = c.dir.sqrMagnitude > 0.5f;
                EditorGUILayout.LabelField(!picked ? "not picked" : P.solved ? $"{c.residual:F2} m" : "picked", GUILayout.Width(70));
                var col = GUI.backgroundColor;
                if (_pickIndex == i) GUI.backgroundColor = new Color(1f, 0.8f, 0.3f);
                if (GUILayout.Button(_pickIndex == i ? "click terrain…" : (picked ? "Re-pick" : "Pick"), GUILayout.Width(95)))
                { _pickIndex = _pickIndex == i ? -1 : i; SceneView.RepaintAll(); }
                GUI.backgroundColor = col;
                if (GUILayout.Button("X", GUILayout.Width(22)))
                {
                    Undo.RecordObject(db, "Remove control point");
                    P.points.RemoveAt(i);
                    _pickIndex = -1;
                    db.Solve(P);
                    EditorUtility.SetDirty(db);
                    GUIUtility.ExitGUI();
                }
            }
        }
        using (new EditorGUILayout.HorizontalScope())
        {
            newLabel = EditorGUILayout.TextField(newLabel, GUILayout.Width(110));
            newLatLon = EditorGUILayout.TextField(newLatLon);
            bool ok = RealWorldGeoref.TryParseLatLon(newLatLon, out double lat, out double lon);
            using (new EditorGUI.DisabledScope(!ok))
                if (GUILayout.Button("Add & pick", GUILayout.Width(95)))
                {
                    Undo.RecordObject(db, "Add control point");
                    P.points.Add(new RealWorldGeoref.ControlPoint { label = string.IsNullOrEmpty(newLabel) ? $"P{P.points.Count + 1}" : newLabel, lat = lat, lon = lon });
                    EditorUtility.SetDirty(db);
                    _pickIndex = P.points.Count - 1;
                    newLatLon = ""; newLabel = "";
                    SceneView.RepaintAll();
                }
        }
        EditorGUILayout.LabelField("Label · \"lat, lon\" (Google Maps: right-click a spot → click the numbers to copy)", EditorStyles.miniLabel);
        foreach (var c in P.points)
        {
            RealWorldGeoref.LatLonToSweref(c.lat, c.lon, out double ce, out double cn);
            if (RealWorldGeoref.BrushFraction(P, ce, cn) > 1.0)
            {
                EditorGUILayout.HelpBox($"'{c.label}' is outside {P.name}'s brush — it belongs to another piece (pick that piece above).", MessageType.Warning);
                break;
            }
        }

        if (P.exact && P.solved)
        {
            EditorGUILayout.HelpBox("Placement recorded by the stamp tool (exact). Control points are optional here: " +
                                    "they only verify it" + (P.points.Count > 0 ? $" · RMS {P.rms:F2} m." : "."), MessageType.None);
            if (GUILayout.Button("Forget recorded placement (fit from control points instead)"))
            {
                Undo.RecordObject(db, "Forget stamp placement");
                P.exact = false; P.solved = false;
                db.Solve(P);
                EditorUtility.SetDirty(db);
            }
        }
        else if (P.solved)
        {
            EditorGUILayout.HelpBox($"Fitted from {P.points.FindAll(c => c.dir.sqrMagnitude > 0.5f).Count} points · RMS {P.rms:F2} m. " +
                                    "Under ~2 m is as good as Google imagery allows; a single big residual = a mis-click or wrong spot.", MessageType.None);
        }
        else
            EditorGUILayout.HelpBox("Add at least 2 picked points (3–4, far apart, is better): sharp quay corners, pier tips, island points.", MessageType.Info);

        // Probe
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Show a real place", EditorStyles.boldLabel);
        using (new EditorGUILayout.HorizontalScope())
        {
            probeLatLon = EditorGUILayout.TextField(probeLatLon);
            bool parsed = RealWorldGeoref.TryParseLatLon(probeLatLon, out double plat, out double plon);
            using (new EditorGUI.DisabledScope(!parsed))
            {
                if (GUILayout.Button("Show & go", GUILayout.Width(80)))
                {
                    if (db.TryLatLonToDir(plat, plon, out _probeDir, out var used))
                    {
                        _probeValid = true;
                        _probeMsg = $"Shown on '{used.name}'.";
                        piece = db.pieces.IndexOf(used);           // switch to that piece (its outline + points)
                        if (ZoneOverlay.ToFlat(_probeDir, out Vector3 w) && SceneView.lastActiveSceneView != null) SceneView.lastActiveSceneView.LookAt(w);
                    }
                    else
                    {
                        _probeValid = false;
                        _probeMsg = "That place isn't inside any placed piece's brush.";
                    }
                    SceneView.RepaintAll();
                }
            }
        }
        if (!string.IsNullOrEmpty(_probeMsg)) EditorGUILayout.LabelField(_probeMsg, EditorStyles.miniLabel);
        EditorGUILayout.EndScrollView();
    }

    // ═══════════════════════════════ scene ═══════════════════════════════

    private void OnSceneGUI(SceneView view)
    {
        if (db == null || db.pieces.Count == 0 || Atlas() == null) return;
        var P = db.pieces[Mathf.Clamp(piece, 0, db.pieces.Count - 1)];
        Event e = Event.current;

        if (_pickIndex >= 0 && _pickIndex < P.points.Count)
        {
            int id = GUIUtility.GetControlID(FocusType.Passive);
            if (e.type == EventType.Layout) HandleUtility.AddDefaultControl(id);
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape) { _pickIndex = -1; e.Use(); Repaint(); }
            if (e.type == EventType.MouseDown && e.button == 0 && !e.alt)
            {
                Ray ray = HandleUtility.GUIPointToWorldRay(e.mousePosition);
                if (Physics.Raycast(ray, out RaycastHit hit, 1e6f) && Atlas().TryFlatToDir(hit.point, out _, out Vector3 d))
                {
                    Undo.RecordObject(db, "Pick control point");
                    P.points[_pickIndex].dir = d.normalized;
                    _pickIndex = -1;
                    db.Solve(P);
                    EditorUtility.SetDirty(db);
                    Repaint();
                }
                e.Use();
            }
        }

        if (e.type != EventType.Repaint) return;

        // Picked spots (yellow) and where the fit puts the real coordinates (cyan).
        foreach (var c in P.points)
        {
            if (c.dir.sqrMagnitude < 0.5f || !ZoneOverlay.ToFlat(c.dir, out Vector3 w)) continue;
            Handles.color = Color.yellow;
            Handles.DotHandleCap(0, w, Quaternion.identity, HandleUtility.GetHandleSize(w) * 0.06f, EventType.Repaint);
            Handles.Label(w, " " + c.label, EditorStyles.whiteBoldLabel);
            if (P.solved)
            {
                RealWorldGeoref.LatLonToSweref(c.lat, c.lon, out double ce, out double cn);
                if (ZoneOverlay.ToFlat(db.RealToDir(P, ce, cn), out Vector3 f))
                {
                    Handles.color = Color.cyan;
                    Handles.DrawAAPolyLine(2f, w, f);
                    Handles.DotHandleCap(0, f, Quaternion.identity, HandleUtility.GetHandleSize(f) * 0.04f, EventType.Repaint);
                }
            }
        }

        // Brush square of the fitted piece (should match the stamp's outline).
        if (P.solved)
        {
            Handles.color = new Color(0.3f, 1f, 0.6f, 0.9f);
            double h = P.brushExtent * 0.5;
            var corners = new[] { (-h, -h), (h, -h), (h, h), (-h, h), (-h, -h) };
            for (int k = 0; k < 4; k++)
            {
                Vector3 prevW = default, prevD = default; bool have = false;
                for (int s = 0; s <= 24; s++)
                {
                    double t = s / 24.0;
                    double x = corners[k].Item1 + (corners[k + 1].Item1 - corners[k].Item1) * t;
                    double y = corners[k].Item2 + (corners[k + 1].Item2 - corners[k].Item2) * t;
                    Vector3 d = db.RealToDir(P, P.centreE + x, P.centreN + y);
                    if (!ZoneOverlay.ToFlat(d, out Vector3 w)) { have = false; continue; }
                    if (have && !ZoneOverlay.IsSeamJump(prevD, d, prevW, w)) Handles.DrawAAPolyLine(2f, prevW, w);
                    prevW = w; prevD = d; have = true;
                }
            }
        }

        if (_probeValid && ZoneOverlay.ToFlat(_probeDir, out Vector3 pw))
        {
            Handles.color = Color.magenta;
            float sz = HandleUtility.GetHandleSize(pw);
            Handles.DotHandleCap(0, pw, Quaternion.identity, sz * 0.07f, EventType.Repaint);
            Handles.DrawAAPolyLine(3f, pw, pw + Vector3.up * sz * 0.8f);
        }
    }
}
#endif
