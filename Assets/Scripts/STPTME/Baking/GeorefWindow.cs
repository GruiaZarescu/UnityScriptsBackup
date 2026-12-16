#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Georeference stamped pieces (Stockholm 1:1, and the warped islands): add control points (paste a Google Maps lat/lon,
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
            JsonPath = EditorGUILayout.TextField(new GUIContent("Pieces JSON",
                "stockholm_georef.json next to the Stockholm brushes, or islands_georef.json (rasters_EUDTM) for Pig Island / Pigus Islandus."), JsonPath);
            if (GUILayout.Button("…", GUILayout.Width(24)))
            {
                string pick = EditorUtility.OpenFilePanel("Pieces JSON", Path.GetDirectoryName(JsonPath), "json");
                if (!string.IsNullOrEmpty(pick)) JsonPath = pick;
            }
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

        if (P.projection == 1)
        {
            EditorGUILayout.LabelField($"UTM zone {P.utmZone}{(P.utmSouth ? "S" : "N")} + warp · base scale {P.warpScale:F4}" +
                                       (P.lenses.Count > 0 ? $" · 1:1 areas: {string.Join(", ", P.lenses.ConvertAll(l => l.name))}" : "") +
                                       $" · brush {P.brushExtent:F0} m", EditorStyles.miniLabel);
            EditorGUI.BeginChangeCheck();
            float cs = EditorGUILayout.FloatField(new GUIContent("Custom Size used (m)",
                "The Custom Size typed into the Cross-Edge Stamp when this island was stamped (the report's value). Fitted when 'Fit size' is on."), P.customSize);
            bool fs = EditorGUILayout.Toggle(new GUIContent("Fit size from points",
                "Not sure of the size the island was stamped at? With 3+ points the size is fitted too, and shown above."), P.fitSize);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(db, "Georef size");
                P.customSize = Mathf.Max(1f, cs); P.fitSize = fs;
                db.Solve(P);
                EditorUtility.SetDirty(db);
            }
        }
        else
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
            RealWorldGeoref.RealXY(P, c.lat, c.lon, out double ce, out double cn);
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
            EditorGUILayout.HelpBox($"Fitted from {P.points.FindAll(c => c.dir.sqrMagnitude > 0.5f).Count} points · RMS {P.rms:F2} m" +
                                    (P.projection == 1 && P.fitSize ? $" · size {P.customSize:F0} m" : "") + ". " +
                                    (P.projection == 1
                                        ? "Scaled islands: a few metres is good (a planet metre is several real ones); a single big residual = a mis-click or wrong spot."
                                        : "Under ~2 m is as good as Google imagery allows; a single big residual = a mis-click or wrong spot."), MessageType.None);
        }
        else
            EditorGUILayout.HelpBox("Add at least 2 picked points (3–4, far apart, is better): sharp quay corners, pier tips, island points.", MessageType.Info);

        if (P.projection == 1) RefineGUI(P);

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

    // ═══════════════════════════════ refine against terrain ═══════════════════════════════

    private void RefineGUI(RealWorldGeoref.Piece P)
    {
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Refine against terrain", EditorStyles.boldLabel);
        EditorGUI.BeginChangeCheck();
        float sh = EditorGUILayout.FloatField(new GUIContent("Stamp Height (m)",
            "The Height typed into the Cross-Edge Stamp (warp report: sea depth + highest point)."), P.stampHeight);
        if (EditorGUI.EndChangeCheck()) { Undo.RecordObject(db, "Georef stamp height"); P.stampHeight = Mathf.Max(0f, sh); EditorUtility.SetDirty(db); }
        var tex = HeightTexture(P);
        if (tex == null) { EditorGUILayout.HelpBox($"No texture named '{P.name}_height' in the project.", MessageType.Warning); return; }
        if (P.terrainFitted)
            EditorGUILayout.LabelField($"Refined against the terrain · coast mismatch {P.terrainMismatch:P1}" +
                                       (P.points.Count > 0 ? $" · picked points now {P.rms:F1} m RMS off it" : ""), EditorStyles.miniLabel);
        EditorGUILayout.LabelField("Place it roughly first (2 picked points are enough), then slide/rotate the brush until its coast " +
                                   "matches the terrain's. Picking a point again refits from points: refine again after.", EditorStyles.wordWrappedMiniLabel);
        using (new EditorGUI.DisabledScope(!P.solved || P.stampHeight <= 0f || Atlas() == null))
            if (GUILayout.Button("Refine against terrain", GUILayout.Height(24))) RefineAgainstTerrain(P, tex);
    }

    private static Texture2D HeightTexture(RealWorldGeoref.Piece P)
    {
        foreach (var g in AssetDatabase.FindAssets(P.name + "_height t:Texture2D"))
        {
            var t = AssetDatabase.LoadAssetAtPath<Texture2D>(AssetDatabase.GUIDToAssetPath(g));
            if (t != null && t.name == P.name + "_height") return t;
        }
        return null;
    }

    private static float[] ReadTexture(Texture2D tex)
    {
        int W = tex.width, H = tex.height;
        var rt = RenderTexture.GetTemporary(W, H, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear);
        var prev = RenderTexture.active;
        Graphics.Blit(tex, rt);
        RenderTexture.active = rt;
        var t2 = new Texture2D(W, H, TextureFormat.RFloat, false, true);
        t2.ReadPixels(new Rect(0, 0, W, H), 0, 0);
        t2.Apply(false);
        RenderTexture.active = prev;
        RenderTexture.ReleaseTemporary(rt);
        var data = t2.GetRawTextureData<float>().ToArray();     // row 0 = bottom (south)
        DestroyImmediate(t2);
        return data;
    }

    private void RefineAgainstTerrain(RealWorldGeoref.Piece P, Texture2D tex)
    {
        var atlas = Atlas();
        float sea = P.seaLevel;
        float[] hm;
        try { EditorUtility.DisplayProgressBar("Refine", "Reading the heightmap…", 0f); hm = ReadTexture(tex); }
        finally { EditorUtility.ClearProgressBar(); }
        int W = tex.width, H = tex.height;
        double ext = P.brushExtent, pix = ext / W, x0 = P.centreE - ext * 0.5, y0 = P.centreN - ext * 0.5;

        // Samples near the brush's coast (inland / offshore within 150 m of sea level): that's where a shift shows.
        var rng = new System.Random(12345);
        var se = new List<double>(); var sn = new List<double>(); var sh = new List<float>();
        for (int tries = 0; tries < 2_000_000 && se.Count < 5000; tries++)
        {
            int px = rng.Next(W), py = rng.Next(H);
            float h = hm[py * W + px] * P.stampHeight;
            if (Mathf.Abs(h - sea) > 150f) continue;
            double e = x0 + (px + 0.5) * pix, n = y0 + (py + 0.5) * pix;
            if (P.clip != null && P.clip.Count >= 3 && !RealWorldGeoref.InsideClip(P, e, n) && h > sea) continue;
            se.Add(e); sn.Add(n); sh.Add(h);
        }
        if (se.Count < 200) { EditorUtility.DisplayDialog("Refine", "Couldn't find the coast in the heightmap: check the Stamp Height.", "OK"); return; }

        Quaternion q0 = P.frame;
        float size0 = P.customSize;
        int dims = P.fitSize ? 4 : 3;
        float band = 100f;

        Quaternion Rot(double[] x)
        {
            var w = new Vector3((float)x[0], (float)x[1], (float)x[2]);
            float a = w.magnitude;
            return a < 1e-12f ? Quaternion.identity : Quaternion.AngleAxis(a * Mathf.Rad2Deg, w / a);
        }

        double Cost(double[] x)
        {
            P.customSize = dims == 4 ? (float)(size0 * System.Math.Exp(x[3])) : size0;
            Quaternion q = Rot(x) * q0;
            double sum = 0; int k = 0;
            for (int i = 0; i < se.Count; i++)
            {
                Vector3 d = q * db.CanonicalDir(P, se[i], sn[i]);
                if (!atlas.DirToFlat(d, out int f, out Vector2 xz)) continue;
                float th = atlas.SurfaceY(f, xz.x, xz.y) - atlas.faces[f].baseY;
                // Land shape only (the stamp used Max over sea): heights below sea level count as sea.
                float a = Mathf.Clamp01((th - sea) / band), b = Mathf.Clamp01((sh[i] - sea) / band);
                sum += Mathf.Abs(a - b); k++;
            }
            return k > 0 ? sum / k : 1.0;
        }

        double R = db.sphereRadius;
        var stages = new (float band, double stepM)[] { (120f, 150), (40f, 50), (12f, 15), (4f, 4) };
        var xBest = new double[dims];
        double before = 0, cost = 0;
        try
        {
            for (int s = 0; s < stages.Length; s++)
            {
                band = stages[s].band;
                if (s == 0) before = Cost(xBest);
                if (EditorUtility.DisplayCancelableProgressBar("Refine against terrain", $"Matching the coast (stage {s + 1}/{stages.Length}, {se.Count} samples)…", (s + 0.5f) / stages.Length)) break;
                var step = new double[dims];
                for (int i = 0; i < 3; i++) step[i] = stages[s].stepM / R;
                if (dims == 4) step[3] = stages[s].stepM / P.brushExtent;
                xBest = NelderMead(Cost, xBest, step, 160, out cost);
            }
        }
        finally { EditorUtility.ClearProgressBar(); }

        // Mismatch as a plain fraction: samples whose land/sea disagrees.
        band = 0.5f;
        double frac = Cost(xBest);
        Undo.RecordObject(db, "Refine against terrain");
        P.customSize = dims == 4 ? (float)(size0 * System.Math.Exp(xBest[3])) : size0;
        P.frame = Rot(xBest) * q0;
        P.terrainFitted = true;
        P.terrainMismatch = (float)frac;
        db.UpdateResiduals(P);
        EditorUtility.SetDirty(db);
        SceneView.RepaintAll();
        Debug.Log($"[Georef] '{P.name}' refined against the terrain: cost {before:F3} → {cost:F3}, coast mismatch {frac:P1}" +
                  (dims == 4 ? $", size {size0:F0} → {P.customSize:F0} m" : "") + $", control points now {P.rms:F1} m RMS off.");
    }

    /// <summary>Plain Nelder-Mead minimiser.</summary>
    private static double[] NelderMead(System.Func<double[], double> f, double[] x0, double[] step, int maxEval, out double fBest)
    {
        int n = x0.Length;
        var pts = new double[n + 1][];
        var val = new double[n + 1];
        for (int i = 0; i <= n; i++)
        {
            pts[i] = (double[])x0.Clone();
            if (i > 0) pts[i][i - 1] += step[i - 1];
            val[i] = f(pts[i]);
        }
        int evals = n + 1;
        while (evals < maxEval)
        {
            System.Array.Sort(val, pts);
            var c = new double[n];
            for (int i = 0; i < n; i++) for (int j = 0; j < n; j++) c[j] += pts[i][j] / n;
            double[] Along(double t) { var r = new double[n]; for (int j = 0; j < n; j++) r[j] = c[j] + t * (pts[n][j] - c[j]); return r; }
            var xr = Along(-1); double fr = f(xr); evals++;
            if (fr < val[0])
            {
                var xe = Along(-2); double fe = f(xe); evals++;
                if (fe < fr) { pts[n] = xe; val[n] = fe; } else { pts[n] = xr; val[n] = fr; }
            }
            else if (fr < val[n - 1]) { pts[n] = xr; val[n] = fr; }
            else
            {
                var xc = Along(fr < val[n] ? -0.5 : 0.5); double fc = f(xc); evals++;
                if (fc < System.Math.Min(fr, val[n])) { pts[n] = xc; val[n] = fc; }
                else
                {
                    for (int i = 1; i <= n; i++)
                    {
                        for (int j = 0; j < n; j++) pts[i][j] = pts[0][j] + 0.5 * (pts[i][j] - pts[0][j]);
                        val[i] = f(pts[i]); evals++;
                    }
                }
            }
        }
        System.Array.Sort(val, pts);
        fBest = val[0];
        return pts[0];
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
                RealWorldGeoref.RealXY(P, c.lat, c.lon, out double ce, out double cn);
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

        // Island outline (warped pieces): imports keep only what's inside it.
        if (P.solved && P.clip != null && P.clip.Count >= 3)
        {
            Handles.color = new Color(1f, 0.85f, 0.2f, 0.8f);
            Vector3 prevW = default, prevD = default; bool have = false;
            for (int k = 0; k <= P.clip.Count; k++)
            {
                var c = P.clip[k % P.clip.Count];
                Vector3 d = db.RealToDir(P, c.x, c.y);
                if (!ZoneOverlay.ToFlat(d, out Vector3 w)) { have = false; continue; }
                if (have && !ZoneOverlay.IsSeamJump(prevD, d, prevW, w)) Handles.DrawAAPolyLine(2f, prevW, w);
                prevW = w; prevD = d; have = true;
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
