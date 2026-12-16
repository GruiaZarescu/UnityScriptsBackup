#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Tools/STPTME/Import Rivers &amp; Lakes (GeoJSON): turns an OpenStreetMap export (overpass-turbo.eu →
/// Export → GeoJSON) into River line zones and Lake area zones on a georeferenced piece
/// (RealWorldGeoref). Coordinates go through the piece's own mapping: for the warped islands that is
/// exactly the warp the heightmap was made with (1:1 lenses included).
///
/// Load → check the preview in the Scene view (cyan rivers, blue lakes) → Import (one undo step).
/// Everything is clipped to the piece's brush square and island outline, simplified, and tiny bits
/// are dropped. Same-named river pieces are joined into one line (OSM draws rivers source → mouth,
/// the same direction River zones use).
/// </summary>
public class WaterImportWindow : EditorWindow
{
    [MenuItem("Tools/STPTME/Import Rivers & Lakes (GeoJSON)")]
    private static void Open() => GetWindow<WaterImportWindow>("Water Import");

    private const string Marker = "[osm-import:";
    private const string PrefPath = "STPTME.WaterImport.path";

    [Serializable]
    private class KindSetting
    {
        public string kind;
        public bool area;
        public bool include;
        public float width;        // lines: planet metres
        public int found;
    }

    [SerializeField] private RealWorldGeoref georef;
    [SerializeField] private ZoneDatabase zones;
    [SerializeField] private int piece;
    [SerializeField] private string prefix = "";
    [SerializeField] private float widthMul = 1f;
    [SerializeField] private float simplify = 4f;
    [SerializeField] private float minLength = 150f;
    [SerializeField] private float minArea = 1500f;
    [SerializeField] private bool clipToIsland = true;
    [SerializeField] private bool joinSameName = true;
    [SerializeField] private List<KindSetting> kinds = new List<KindSetting>();
    [SerializeField] private Vector2 scroll;

    private class Feat
    {
        public string id, name, kind;
        public bool area;
        public List<List<double[]>> parts = new List<List<double[]>>();   // brush coordinates (e, n)
    }

    private class Result
    {
        public string name, kind, ids;
        public bool area;
        public List<double[]> pts;
        public List<Vector3> dirs;
        public float size;          // length (m) or area (m²)
    }

    private List<Feat> _feats;
    private List<Result> _results;
    private string _loadedPath, _loadMsg = "";
    private int _loadedPiece = -1;

    private static string FilePath { get => EditorPrefs.GetString(PrefPath, ""); set => EditorPrefs.SetString(PrefPath, value); }

    private void OnEnable()
    {
        SceneView.duringSceneGui += OnSceneGUI;
        if (georef == null) georef = AssetDatabase.LoadAssetAtPath<RealWorldGeoref>("Assets/Resources/RealWorldGeoref.asset");
        if (zones == null) zones = AssetDatabase.LoadAssetAtPath<ZoneDatabase>("Assets/Resources/ZoneDatabase.asset");
    }

    private void OnDisable()
    {
        SceneView.duringSceneGui -= OnSceneGUI;
        SceneView.RepaintAll();
    }

    // ═══════════════════════════════ GUI ═══════════════════════════════

    private void OnGUI()
    {
        scroll = EditorGUILayout.BeginScrollView(scroll);
        georef = (RealWorldGeoref)EditorGUILayout.ObjectField("Georef data", georef, typeof(RealWorldGeoref), false);
        zones = (ZoneDatabase)EditorGUILayout.ObjectField("Zone database", zones, typeof(ZoneDatabase), false);
        if (georef == null || zones == null || georef.pieces.Count == 0)
        {
            EditorGUILayout.HelpBox("Needs the georef data (with the island pieces imported and placed: Tools/STPTME/Georeference) and the zone database.", MessageType.Info);
            EditorGUILayout.EndScrollView();
            return;
        }

        var names = georef.pieces.ConvertAll(p => p.name + (p.solved ? "" : "  (not placed yet)")).ToArray();
        int np = EditorGUILayout.Popup("Piece", Mathf.Clamp(piece, 0, names.Length - 1), names);
        if (np != piece) { piece = np; prefix = ""; _results = null; }
        var P = georef.pieces[Mathf.Clamp(piece, 0, georef.pieces.Count - 1)];
        if (!P.solved)
            EditorGUILayout.HelpBox($"'{P.name}' isn't placed yet: add control points in Tools/STPTME/Georeference first.", MessageType.Warning);
        if (string.IsNullOrEmpty(prefix)) prefix = Pretty(P.name);
        prefix = EditorGUILayout.TextField(new GUIContent("Name prefix", "Zones are named '<prefix> <OSM name>' (or '<prefix> stream 3' when unnamed)."), prefix);

        using (new EditorGUILayout.HorizontalScope())
        {
            FilePath = EditorGUILayout.TextField(new GUIContent("GeoJSON", "overpass-turbo.eu → Export → GeoJSON."), FilePath);
            if (GUILayout.Button("…", GUILayout.Width(24)))
            {
                string pick = EditorUtility.OpenFilePanel("OSM GeoJSON", string.IsNullOrEmpty(FilePath) ? "" : Path.GetDirectoryName(FilePath), "geojson,json");
                if (!string.IsNullOrEmpty(pick)) FilePath = pick;
            }
            using (new EditorGUI.DisabledScope(!File.Exists(FilePath)))
                if (GUILayout.Button("Load", GUILayout.Width(50))) Load(P);
        }
        if (!string.IsNullOrEmpty(_loadMsg)) EditorGUILayout.LabelField(_loadMsg, EditorStyles.miniLabel);
        if (_feats != null && _loadedPiece != piece)
            EditorGUILayout.HelpBox("Loaded for another piece: press Load again.", MessageType.Warning);

        EditorGUI.BeginChangeCheck();
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Kinds found", EditorStyles.boldLabel);
        foreach (var k in kinds)
        {
            if (k.found == 0) continue;
            using (new EditorGUILayout.HorizontalScope())
            {
                k.include = EditorGUILayout.ToggleLeft($"{(k.area ? "area" : "line")}  {k.kind}  ({k.found})", k.include, GUILayout.Width(220));
                if (!k.area)
                    using (new EditorGUI.DisabledScope(!k.include))
                        k.width = Mathf.Max(0.5f, EditorGUILayout.FloatField(new GUIContent("width (m)", "Planet metres. Widen freely: small real streams are fine as wider game rivers."), k.width));
            }
        }
        widthMul = Mathf.Max(0.01f, EditorGUILayout.FloatField(new GUIContent("Width ×", "Multiplies every line width above."), widthMul));
        simplify = Mathf.Max(0f, EditorGUILayout.FloatField(new GUIContent("Simplify (m)", "Douglas-Peucker tolerance in planet metres. 0 = keep every OSM point."), simplify));
        minLength = Mathf.Max(0f, EditorGUILayout.FloatField(new GUIContent("Min line length (m)", "Shorter rivers/streams (after clipping) are dropped."), minLength));
        minArea = Mathf.Max(0f, EditorGUILayout.FloatField(new GUIContent("Min lake area (m²)", "Smaller ponds are dropped."), minArea));
        clipToIsland = EditorGUILayout.Toggle(new GUIContent("Clip to island outline", "Drop anything outside the island polygon the heightmap was made from (mainland, cropped-away land)."), clipToIsland);
        joinSameName = EditorGUILayout.Toggle(new GUIContent("Join same-named pieces", "OSM splits rivers into many ways; join pieces with the same name and kind end to end."), joinSameName);
        if (EditorGUI.EndChangeCheck()) _results = null;

        if (_feats != null && _loadedPiece == piece && _results == null) Process(P);

        if (_results != null)
        {
            int nl = _results.FindAll(r => !r.area).Count, na = _results.Count - nl;
            float km = 0f; foreach (var r in _results) if (!r.area) km += r.size / 1000f;
            EditorGUILayout.HelpBox($"Preview: {nl} line(s), {km:F1} km · {na} lake(s). Check them in the Scene view (cyan / blue).", MessageType.None);
            using (new EditorGUI.DisabledScope(!P.solved || _results.Count == 0))
                if (GUILayout.Button($"Import {_results.Count} zone(s)", GUILayout.Height(26))) Import(P);
        }

        EditorGUILayout.Space();
        int existing = CountImported();
        using (new EditorGUI.DisabledScope(existing == 0))
            if (GUILayout.Button($"Remove zones imported with prefix '{prefix}' ({existing})")
                && EditorUtility.DisplayDialog("Water Import", $"Remove the {existing} zone(s) imported with prefix '{prefix}'? (Undoable)", "Remove", "Cancel"))
            {
                Undo.RecordObject(zones, "Remove imported water");
                zones.zones.RemoveAll(z => z.notes != null && z.notes.Contains(Marker + prefix + "]"));
                EditorUtility.SetDirty(zones);
                ZoneOverlay.InvalidateCache();
                SceneView.RepaintAll();
            }
        EditorGUILayout.EndScrollView();
    }

    private static string Pretty(string s)
    {
        var parts = s.Replace('-', '_').Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++) parts[i] = char.ToUpperInvariant(parts[i][0]) + parts[i].Substring(1);
        return string.Join(" ", parts);
    }

    private int CountImported()
    {
        if (zones == null) return 0;
        string m = Marker + prefix + "]";
        int n = 0;
        foreach (var z in zones.zones) if (z.notes != null && z.notes.Contains(m)) n++;
        return n;
    }

    // ═══════════════════════════════ load ═══════════════════════════════

    private KindSetting Kind(string kind, bool area)
    {
        var k = kinds.Find(x => x.kind == kind && x.area == area);
        if (k != null) return k;
        k = new KindSetting { kind = kind, area = area };
        if (area) k.include = kind == "lake" || kind == "reservoir" || kind == "lagoon" || kind == "pond" || kind == "water";
        else
        {
            k.include = kind == "river" || kind == "stream" || kind == "canal" || kind == "brook";
            k.width = kind == "river" ? 30f : kind == "canal" ? 12f : kind == "stream" || kind == "brook" ? 10f : 5f;
        }
        kinds.Add(k);
        return k;
    }

    private void Load(RealWorldGeoref.Piece P)
    {
        _feats = new List<Feat>();
        _results = null;
        foreach (var k in kinds) k.found = 0;
        object root;
        try { root = WaterMiniJson.Parse(File.ReadAllText(FilePath)); }
        catch (Exception ex) { _loadMsg = "Couldn't read the file: " + ex.Message; _feats = null; return; }

        var feats = (root as Dictionary<string, object>)?.JGet("features") as List<object>;
        if (feats == null) { _loadMsg = "No 'features' in that file: is it a GeoJSON FeatureCollection?"; _feats = null; return; }

        int skipped = 0;
        foreach (var fo in feats)
        {
            var f = fo as Dictionary<string, object>;
            var props = f?.JGet("properties") as Dictionary<string, object>;
            var geom = f?.JGet("geometry") as Dictionary<string, object>;
            if (props == null || geom == null) { skipped++; continue; }
            string gtype = geom.JGet("type") as string;
            string waterway = props.JGet("waterway") as string;
            string natural = props.JGet("natural") as string;
            string water = props.JGet("water") as string;
            string id = (props.JGet("@id") as string) ?? (f.JGet("id") as string) ?? "";
            string name = (props.JGet("name:en") as string) ?? (props.JGet("name") as string) ?? "";

            bool isLineGeom = gtype == "LineString" || gtype == "MultiLineString";
            bool isAreaGeom = gtype == "Polygon" || gtype == "MultiPolygon";
            var feat = new Feat { id = id, name = name };
            if (waterway != null && isLineGeom) { feat.kind = waterway == "brook" ? "stream" : waterway; feat.area = false; }
            else if (isAreaGeom && (natural == "water" || waterway == "riverbank"))
            {
                feat.kind = waterway == "riverbank" ? "river" : string.IsNullOrEmpty(water) ? "water" : water;
                feat.area = true;
            }
            else { skipped++; continue; }

            var coords = geom.JGet("coordinates") as List<object>;
            if (coords == null) { skipped++; continue; }
            if (gtype == "LineString") feat.parts.Add(Ring(P, coords));
            else if (gtype == "MultiLineString") foreach (var l in coords) feat.parts.Add(Ring(P, l as List<object>));
            else if (gtype == "Polygon") { if (coords.Count > 0) feat.parts.Add(Ring(P, coords[0] as List<object>)); }   // outer ring only
            else foreach (var poly in coords) { var pl = poly as List<object>; if (pl != null && pl.Count > 0) feat.parts.Add(Ring(P, pl[0] as List<object>)); }
            feat.parts.RemoveAll(r => r.Count < 2);
            if (feat.parts.Count == 0) { skipped++; continue; }
            Kind(feat.kind, feat.area).found++;
            _feats.Add(feat);
        }
        kinds.Sort((a, b) => a.area != b.area ? (a.area ? 1 : -1) : b.found.CompareTo(a.found));
        _loadedPath = FilePath;
        _loadedPiece = piece;
        _loadMsg = $"{_feats.Count} water feature(s) loaded" + (skipped > 0 ? $", {skipped} other feature(s) ignored" : "") + ".";
        SceneView.RepaintAll();
    }

    private static List<double[]> Ring(RealWorldGeoref.Piece P, List<object> pts)
    {
        var o = new List<double[]>();
        if (pts == null) return o;
        foreach (var po in pts)
        {
            var c = po as List<object>;
            if (c == null || c.Count < 2) continue;
            double lon = Convert.ToDouble(c[0], CultureInfo.InvariantCulture), lat = Convert.ToDouble(c[1], CultureInfo.InvariantCulture);
            RealWorldGeoref.RealXY(P, lat, lon, out double e, out double n);
            o.Add(new[] { e, n });
        }
        return o;
    }

    // ═══════════════════════════════ process ═══════════════════════════════

    private bool Keep(RealWorldGeoref.Piece P, double[] p) =>
        RealWorldGeoref.BrushFraction(P, p[0], p[1]) <= 1.0 && (!clipToIsland || RealWorldGeoref.InsideClip(P, p[0], p[1]));

    private void Process(RealWorldGeoref.Piece P)
    {
        _results = new List<Result>();
        // Lines: clip into runs, then join same name + kind end to end.
        var runs = new List<Result>();
        foreach (var f in _feats)
        {
            var k = Kind(f.kind, f.area);
            if (!k.include) continue;
            if (f.area)
            {
                foreach (var ring in f.parts)
                {
                    var r = new List<double[]>(ring);
                    if (r.Count > 1 && Dist(r[0], r[r.Count - 1]) < 1e-6) r.RemoveAt(r.Count - 1);
                    if (r.Count < 3) continue;
                    int inside = 0; foreach (var p in r) if (Keep(P, p)) inside++;
                    if (inside < r.Count * 0.9) continue;           // mostly outside: not ours
                    r = ZoneCorridor.SimplifyPath(r, simplify, true);
                    if (r.Count < 3) continue;
                    float a = (float)Math.Abs(ShoelaceArea(r));
                    if (a < minArea) continue;
                    _results.Add(new Result { name = f.name, kind = f.kind, ids = f.id, area = true, pts = r, size = a });
                }
                continue;
            }
            foreach (var line in f.parts)
            {
                List<double[]> cur = null;
                foreach (var p in line)
                {
                    if (Keep(P, p)) { if (cur == null) { cur = new List<double[]>(); runs.Add(new Result { name = f.name, kind = f.kind, ids = f.id, pts = cur }); } cur.Add(p); }
                    else cur = null;
                }
            }
        }
        runs.RemoveAll(r => r.pts.Count < 2);
        if (joinSameName) JoinRuns(runs);
        foreach (var r in runs)
        {
            r.pts = ZoneCorridor.SimplifyPath(r.pts, simplify, false);
            r.size = (float)Length(r.pts);
            if (r.pts.Count >= 2 && r.size >= minLength) _results.Add(r);
        }
        foreach (var r in _results)
        {
            r.dirs = new List<Vector3>(r.pts.Count);
            foreach (var p in r.pts) r.dirs.Add(georef.RealToDir(P, p[0], p[1]));
        }
        SceneView.RepaintAll();
    }

    /// <summary>Joins runs with the same name and kind whose ends meet (within 2 m), keeping direction where possible.</summary>
    private static void JoinRuns(List<Result> runs)
    {
        const double tol = 2.0;
        bool merged = true;
        while (merged)
        {
            merged = false;
            for (int i = 0; i < runs.Count && !merged; i++)
            {
                var a = runs[i];
                if (string.IsNullOrEmpty(a.name)) continue;
                for (int j = 0; j < runs.Count; j++)
                {
                    if (i == j) continue;
                    var b = runs[j];
                    if (b.name != a.name || b.kind != a.kind) continue;
                    var aS = a.pts[0]; var aE = a.pts[a.pts.Count - 1];
                    var bS = b.pts[0]; var bE = b.pts[b.pts.Count - 1];
                    List<double[]> joined = null;
                    if (Dist(aE, bS) < tol) { joined = new List<double[]>(a.pts); joined.AddRange(b.pts.GetRange(1, b.pts.Count - 1)); }
                    else if (Dist(bE, aS) < tol) { joined = new List<double[]>(b.pts); joined.AddRange(a.pts.GetRange(1, a.pts.Count - 1)); }
                    else if (Dist(aE, bE) < tol) { var rb = new List<double[]>(b.pts); rb.Reverse(); joined = new List<double[]>(a.pts); joined.AddRange(rb.GetRange(1, rb.Count - 1)); }
                    else if (Dist(aS, bS) < tol) { var ra = new List<double[]>(a.pts); ra.Reverse(); joined = ra; joined.AddRange(b.pts.GetRange(1, b.pts.Count - 1)); }
                    if (joined == null) continue;
                    a.pts = joined;
                    a.ids = a.ids + "," + b.ids;
                    runs.RemoveAt(j);
                    merged = true;
                    break;
                }
            }
        }
    }

    private static double Dist(double[] a, double[] b) { double dx = a[0] - b[0], dy = a[1] - b[1]; return Math.Sqrt(dx * dx + dy * dy); }

    private static double Length(List<double[]> p) { double s = 0; for (int i = 1; i < p.Count; i++) s += Dist(p[i - 1], p[i]); return s; }

    private static double ShoelaceArea(List<double[]> p)
    {
        double s = 0;
        for (int i = 0, j = p.Count - 1; i < p.Count; j = i++) s += p[j][0] * p[i][1] - p[i][0] * p[j][1];
        return 0.5 * s;
    }

    // ═══════════════════════════════ import ═══════════════════════════════

    private static int TypeIndex(ZoneDatabase db, string name)
    {
        for (int i = 0; i < db.types.Count; i++) if (string.Equals(db.types[i].name, name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    private void Import(RealWorldGeoref.Piece P)
    {
        Undo.RecordObject(zones, "Import rivers & lakes");
        zones.EnsureStandardTypes();
        int riverT = TypeIndex(zones, "River"), lakeT = TypeIndex(zones, "Lake");
        if (lakeT < 0)
        {
            zones.types.Add(new ZoneDatabase.ZoneType { name = "Lake", color = new Color(0.2f, 0.45f, 0.9f), usage = ZoneDatabase.ZoneUsage.AuthoringOnly });
            lakeT = zones.types.Count - 1;
        }
        var counters = new Dictionary<string, int>();
        var used = new HashSet<string>();
        foreach (var z in zones.zones) used.Add(z.name);
        string file = Path.GetFileName(_loadedPath ?? FilePath);
        int added = 0;
        foreach (var r in _results)
        {
            string baseName;
            if (!string.IsNullOrEmpty(r.name)) baseName = $"{prefix} {r.name}";
            else
            {
                counters.TryGetValue(r.kind, out int c);
                counters[r.kind] = ++c;
                baseName = $"{prefix} {r.kind} {c}";
            }
            string nm = baseName; int dup = 2;
            while (used.Contains(nm)) nm = $"{baseName} ({dup++})";
            used.Add(nm);
            var k = Kind(r.kind, r.area);
            zones.zones.Add(new ZoneDatabase.Zone
            {
                name = nm,
                type = r.area ? lakeT : riverT,
                variant = r.kind,
                width = r.area ? 0f : k.width * widthMul,
                notes = $"OSM import from {file}: {r.ids} {Marker}{prefix}]",
                points = new List<Vector3>(r.dirs),
            });
            added++;
        }
        EditorUtility.SetDirty(zones);
        AssetDatabase.SaveAssetIfDirty(zones);
        ZoneOverlay.InvalidateCache();
        SceneView.RepaintAll();
        ShowNotification(new GUIContent($"{added} zone(s) imported"));
        Debug.Log($"[WaterImport] {added} zone(s) imported onto '{P.name}' from {file} (prefix '{prefix}').");
    }

    // ═══════════════════════════════ scene preview ═══════════════════════════════

    private void OnSceneGUI(SceneView view)
    {
        if (Event.current.type != EventType.Repaint || _results == null || ZoneOverlay.Atlas() == null) return;
        foreach (var r in _results)
        {
            Handles.color = r.area ? new Color(0.25f, 0.45f, 1f, 0.95f) : new Color(0.3f, 0.95f, 1f, 0.95f);
            int n = r.dirs.Count, edges = r.area ? n : n - 1;
            Vector3 prevW = default, prevD = default; bool have = false;
            for (int i = 0; i <= edges; i++)
            {
                Vector3 d = r.dirs[i % n];
                if (!ZoneOverlay.ToFlat(d, out Vector3 w)) { have = false; continue; }
                if (have && !ZoneOverlay.IsSeamJump(prevD, d, prevW, w)) Handles.DrawAAPolyLine(r.area ? 2f : 3f, prevW, w);
                prevW = w; prevD = d; have = true;
            }
        }
    }
}

/// <summary>Minimal JSON reader: objects → Dictionary, arrays → List, numbers → double.</summary>
public static class WaterMiniJson
{
    public static object JGet(this Dictionary<string, object> d, string key) => d != null && d.TryGetValue(key, out var v) ? v : null;

    public static object Parse(string s)
    {
        int i = 0;
        var v = Value(s, ref i);
        return v;
    }

    private static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

    private static object Value(string s, ref int i)
    {
        Ws(s, ref i);
        if (i >= s.Length) throw new FormatException("unexpected end");
        char c = s[i];
        if (c == '{')
        {
            var d = new Dictionary<string, object>();
            i++; Ws(s, ref i);
            if (s[i] == '}') { i++; return d; }
            while (true)
            {
                Ws(s, ref i);
                string k = Str(s, ref i);
                Ws(s, ref i);
                if (s[i] != ':') throw new FormatException("':' expected at " + i);
                i++;
                d[k] = Value(s, ref i);
                Ws(s, ref i);
                if (s[i] == ',') { i++; continue; }
                if (s[i] == '}') { i++; return d; }
                throw new FormatException("',' or '}' expected at " + i);
            }
        }
        if (c == '[')
        {
            var l = new List<object>();
            i++; Ws(s, ref i);
            if (s[i] == ']') { i++; return l; }
            while (true)
            {
                l.Add(Value(s, ref i));
                Ws(s, ref i);
                if (s[i] == ',') { i++; continue; }
                if (s[i] == ']') { i++; return l; }
                throw new FormatException("',' or ']' expected at " + i);
            }
        }
        if (c == '"') return Str(s, ref i);
        if (s.Length - i >= 4 && string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
        if (s.Length - i >= 5 && string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
        if (s.Length - i >= 4 && string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
        int st = i;
        while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
        if (i == st) throw new FormatException("unexpected '" + c + "' at " + i);
        return double.Parse(s.Substring(st, i - st), NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    private static string Str(string s, ref int i)
    {
        if (s[i] != '"') throw new FormatException("string expected at " + i);
        i++;
        var sb = new StringBuilder();
        while (i < s.Length)
        {
            char c = s[i++];
            if (c == '"') return sb.ToString();
            if (c != '\\') { sb.Append(c); continue; }
            char e = s[i++];
            switch (e)
            {
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'r': sb.Append('\r'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'u': sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16)); i += 4; break;
                default: sb.Append(e); break;
            }
        }
        throw new FormatException("unterminated string");
    }
}
#endif
