#if UNITY_EDITOR
using System.IO;
using UnityEditor;
using UnityEditor.TerrainTools;
using UnityEngine;

/// <summary>
/// "Cross-Edge Stamp" entry in Unity's own terrain tool list (Terrain inspector ▸ Paint Terrain ▸
/// tool dropdown). Uses Unity's brush picker, Brush Size and Opacity exactly like the built-in
/// Stamp tool, but the stroke is laid out on the PLANET surface and written by
/// CubeSphereAuthoring into every terrain it covers on every face — so a stamp over a face seam or
/// a cube corner lands correctly on all faces, with identical values on both sides of the seam.
///
/// Needs a CubeSphereAuthoring in the scene (it owns the face containers / sphere mapping).
/// Click = stamp once (dragging doesn't repeat, same as Unity's Stamp). , / . rotate 15°.
/// Every height stamp is logged to StampLog.txt (project folder). A Texture Override named
/// "<prefix>_<piece>_height" whose piece exists in RealWorldGeoref also records its exact
/// placement there (Tools/STPTME/Georeference), so real coordinates map onto it.
/// </summary>
public class CrossEdgeStampTool : TerrainPaintTool<CrossEdgeStampTool>
{
    private const string Prefs = "STPTME.CrossEdgeStamp.";

    private CubeSphereAuthoring.StampMode _mode;
    private float _height, _baseHeight, _rotation, _edgeFalloff, _floor;
    private bool _circular;
    private bool _loaded;

    private enum Target { Heights, Texture }
    private Target _target;
    private TerrainLayer _paintLayer;
    private float _customSize;      // metres on the planet at sea level; 0 = use Unity's Brush Size
    private float _seaLevel;        // sea level above the planet base (m), for the custom size
    private Texture2D _textureOverride;   // used instead of Unity's brush (full 16-bit, no brush falloff)

    public override string GetName() => "Cross-Edge Stamp (Sphere)";

    public override string GetDescription() =>
        "Stamps the selected brush on the planet surface, across face seams and cube corners. " +
        "Brush Size (or Custom Size) = width in metres, Opacity = strength. Target Texture paints a layer instead. " +
        "Click to stamp; , and . rotate.";

    private void Load()
    {
        if (_loaded) return;
        _mode = (CubeSphereAuthoring.StampMode)EditorPrefs.GetInt(Prefs + "mode", (int)CubeSphereAuthoring.StampMode.Add);
        _height = EditorPrefs.GetFloat(Prefs + "height", 100f);
        _baseHeight = EditorPrefs.GetFloat(Prefs + "base", 0f);
        _rotation = EditorPrefs.GetFloat(Prefs + "rotation", 0f);
        _edgeFalloff = EditorPrefs.GetFloat(Prefs + "falloff", 0f);
        _floor = EditorPrefs.GetFloat(Prefs + "floor", 0f);
        _circular = EditorPrefs.GetBool(Prefs + "circular", false);
        _target = (Target)EditorPrefs.GetInt(Prefs + "target", 0);
        _customSize = EditorPrefs.GetFloat(Prefs + "customSize", 0f);
        _seaLevel = EditorPrefs.GetFloat(Prefs + "seaLevel", 1000f);
        string tguid = EditorPrefs.GetString(Prefs + "texOverride", "");
        _textureOverride = string.IsNullOrEmpty(tguid) ? null
            : AssetDatabase.LoadAssetAtPath<Texture2D>(AssetDatabase.GUIDToAssetPath(tguid));
        string guid = EditorPrefs.GetString(Prefs + "layer", "");
        _paintLayer = string.IsNullOrEmpty(guid) ? null
            : AssetDatabase.LoadAssetAtPath<TerrainLayer>(AssetDatabase.GUIDToAssetPath(guid));
        _loaded = true;
    }

    private void Save()
    {
        EditorPrefs.SetInt(Prefs + "mode", (int)_mode);
        EditorPrefs.SetFloat(Prefs + "height", _height);
        EditorPrefs.SetFloat(Prefs + "base", _baseHeight);
        EditorPrefs.SetFloat(Prefs + "rotation", _rotation);
        EditorPrefs.SetFloat(Prefs + "falloff", _edgeFalloff);
        EditorPrefs.SetFloat(Prefs + "floor", _floor);
        EditorPrefs.SetBool(Prefs + "circular", _circular);
        EditorPrefs.SetInt(Prefs + "target", (int)_target);
        EditorPrefs.SetFloat(Prefs + "customSize", _customSize);
        EditorPrefs.SetFloat(Prefs + "seaLevel", _seaLevel);
        string tpath = _textureOverride != null ? AssetDatabase.GetAssetPath(_textureOverride) : "";
        EditorPrefs.SetString(Prefs + "texOverride", string.IsNullOrEmpty(tpath) ? "" : AssetDatabase.AssetPathToGUID(tpath));
        string path = _paintLayer != null ? AssetDatabase.GetAssetPath(_paintLayer) : "";
        EditorPrefs.SetString(Prefs + "layer", string.IsNullOrEmpty(path) ? "" : AssetDatabase.AssetPathToGUID(path));
    }

    /// <summary>Stamp width in the stamp's own units (metres on the planet base sphere). A custom
    /// size is given at sea level, which is where the warp script measures its brush.</summary>
    private float StampSize(CubeSphereAuthoring authoring, float brushSize)
    {
        if (_customSize <= 0f) return brushSize;
        var atlas = authoring != null ? authoring.GetAtlas() : null;
        float r = atlas != null ? atlas.sphereRadius : 7162f;
        return _customSize * r / (r + _seaLevel);
    }

    private static CubeSphereAuthoring FindAuthoring() => Object.FindFirstObjectByType<CubeSphereAuthoring>();

    private CubeSphereAuthoring.StampSettings BuildSettings(CubeSphereAuthoring authoring, Texture brushTexture, float brushSize, float brushStrength) =>
        new CubeSphereAuthoring.StampSettings
        {
            texture = _textureOverride != null ? _textureOverride : brushTexture,
            mode = _mode,
            size = StampSize(authoring, brushSize),
            paintLayer = _target == Target.Texture ? _paintLayer : null,
            height = _height,
            baseHeight = _baseHeight,
            floor = _mode == CubeSphereAuthoring.StampMode.Set ? _floor : 0f,
            rotation = _rotation,
            edgeFalloff = _edgeFalloff,
            strength = brushStrength,
            circular = _circular,
        };

    /// <summary>Logs the stamp, and if its texture is a georeferenced piece's brush, stores the exact
    /// placement (frame: X = east, Y = north, −Z = up) in RealWorldGeoref.</summary>
    private void RecordPlacement(CubeSphereAuthoring authoring, Vector3 flat, CubeSphereAuthoring.StampSettings s)
    {
        if (!authoring.TryStampFrameAtFlat(flat, s.rotation, out Vector3 n, out Vector3 t1, out Vector3 t2)) return;
        string tex = s.texture != null ? s.texture.name : "(none)";
        try
        {
            File.AppendAllText("StampLog.txt",
                $"{System.DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{tex}\tflat ({flat.x:F2}, {flat.y:F2}, {flat.z:F2})\t" +
                $"dir ({n.x:R}, {n.y:R}, {n.z:R})\trot {s.rotation:R}\tsize {s.size:R}\tcustom {_customSize:R}\tsea {_seaLevel:R}\t" +
                $"mode {s.mode}\theight {s.height:R}\tbase {s.baseHeight:R}\n");
        }
        catch (System.Exception ex) { Debug.LogWarning("[CrossEdgeStamp] Couldn't write StampLog.txt: " + ex.Message); }

        const string suffix = "_height";
        int us = tex.IndexOf('_');
        if (!tex.EndsWith(suffix) || us < 0 || _customSize <= 0f) return;
        string piece = tex.Substring(us + 1, tex.Length - us - 1 - suffix.Length);
        var db = AssetDatabase.LoadAssetAtPath<RealWorldGeoref>("Assets/Resources/RealWorldGeoref.asset");
        // Pieces are named either after the part past the prefix (stockholm_city → city) or the whole
        // brush name (pig_island_height → pig_island).
        string whole = tex.Substring(0, tex.Length - suffix.Length);
        var p = db != null ? (db.Find(whole) ?? db.Find(piece)) : null;
        if (p != null) piece = p.name;
        if (p == null)
        {
            Debug.LogWarning($"[CrossEdgeStamp] '{tex}' looks like a georeferenced brush, but piece '{piece}' isn't in " +
                             "RealWorldGeoref — open Tools/STPTME/Georeference, Import the JSON, then stamp again.");
            return;
        }
        Undo.RecordObject(db, "Record stamp placement");
        var atlas = authoring.GetAtlas();
        if (atlas != null) db.sphereRadius = atlas.sphereRadius;
        p.customSize = _customSize;
        p.seaLevel = _seaLevel;
        p.frame = Quaternion.LookRotation(-n, t2);      // Z → −n, Y → t2, X → Cross(t2, −n) = t1
        p.exact = true;
        p.solved = true;
        db.Solve(p);                                    // exact: only refreshes control-point residuals
        EditorUtility.SetDirty(db);
        AssetDatabase.SaveAssetIfDirty(db);
        Debug.Log($"[CrossEdgeStamp] Georeference: placement of '{piece}' recorded exactly (rotation {s.rotation:F1}°).");
    }

    public override void OnInspectorGUI(Terrain terrain, IOnInspectorGUI editContext)
    {
        Load();
        if (FindAuthoring() == null)
            EditorGUILayout.HelpBox("Add a CubeSphereAuthoring component to the scene (with the 6 face containers) — this tool uses it for the sphere mapping.", MessageType.Warning);

        EditorGUI.BeginChangeCheck();
        _target = (Target)EditorGUILayout.EnumPopup(new GUIContent("Target", "Heights: sculpt with the brush.\nTexture: paint a terrain layer, brush value = paint amount."), _target);
        if (_target == Target.Texture)
        {
            _paintLayer = (TerrainLayer)EditorGUILayout.ObjectField(new GUIContent("Paint Layer", "Added to any touched terrain that doesn't have it."), _paintLayer, typeof(TerrainLayer), false);
            if (_paintLayer == null)
                EditorGUILayout.HelpBox("Pick the terrain layer to paint.", MessageType.Info);
        }
        _textureOverride = (Texture2D)EditorGUILayout.ObjectField(new GUIContent("Texture Override",
            "Stamp this texture instead of the selected brush: full 16-bit precision, no brush falloff/remap. " +
            "Import heightmaps as Single Channel R16 with sRGB off."), _textureOverride, typeof(Texture2D), false);
        _customSize = EditorGUILayout.FloatField(new GUIContent("Custom Size (m @ sea level)",
            "0 = use Brush Size below. Otherwise the stamp's width in planet metres at sea level " +
            "(e.g. the warp report's 'Brush covers' value). Not limited by Unity's brush slider."), Mathf.Max(0f, _customSize));
        if (_customSize > 0f)
            _seaLevel = EditorGUILayout.FloatField(new GUIContent("Sea Level (m above base)", "Where the custom size is measured."), _seaLevel);
        using (new EditorGUI.DisabledScope(_target == Target.Texture))
        _mode = (CubeSphereAuthoring.StampMode)EditorGUILayout.EnumPopup(
            new GUIContent("Mode", "Add / Subtract: raise or lower by the brush.\nMax: raise to the brush shape, never lower.\nSet: blend to the brush shape (measured from Base Height)."), _mode);
        using (new EditorGUI.DisabledScope(_target == Target.Texture))
        _height = EditorGUILayout.FloatField(new GUIContent("Stamp Height (m)", "Metres for a full-white brush pixel."), _height);
        using (new EditorGUI.DisabledScope(_target == Target.Texture || _mode == CubeSphereAuthoring.StampMode.Add || _mode == CubeSphereAuthoring.StampMode.Subtract))
            _baseHeight = EditorGUILayout.FloatField(new GUIContent("Base Height (m)", "Max / Set: brush heights are measured from this terrain height."), _baseHeight);
        if (_target == Target.Heights && _mode == CubeSphereAuthoring.StampMode.Set)
            _floor = EditorGUILayout.FloatField(new GUIContent("Floor (m)",
                "Set mode never writes below this height. Use your sea level (1000) to re-stamp an island " +
                "exactly while the rest of the stamp square becomes flat sea at that level."), _floor);
        _rotation = EditorGUILayout.Slider(new GUIContent("Rotation", ", and . in the scene rotate by 15°."), _rotation, 0f, 360f);
        _edgeFalloff = EditorGUILayout.Slider(new GUIContent("Extra Edge Falloff", "Additional fade toward the stamp border, on top of the brush's own falloff."), _edgeFalloff, 0f, 1f);
        _circular = EditorGUILayout.Toggle(new GUIContent("Circular Mask", "Clip to a circle instead of the brush's square."), _circular);
        if (EditorGUI.EndChangeCheck()) Save();

        EditorGUILayout.Space();
        // Unity's own brush picker + Brush Size + Opacity.
        editContext.ShowBrushesGUI(5, BrushGUIEditFlags.All);
    }

    public override void OnSceneGUI(Terrain terrain, IOnSceneGUI editContext)
    {
        Load();
        Event e = Event.current;

        if (e.type == EventType.KeyDown && (e.keyCode == KeyCode.Comma || e.keyCode == KeyCode.Period))
        {
            _rotation = Mathf.Repeat(_rotation + (e.keyCode == KeyCode.Period ? 15f : -15f), 360f);
            Save();
            e.Use();
            SceneView.RepaintAll();
            return;
        }

        if (e.type == EventType.MouseMove) SceneView.RepaintAll();
        if (e.type != EventType.Repaint || !editContext.hitValidTerrain) return;

        var authoring = FindAuthoring();
        if (authoring == null) return;
        authoring.DrawStampPreviewAtFlat(editContext.raycastHit.point,
            BuildSettings(authoring, editContext.brushTexture, editContext.brushSize, editContext.brushStrength));
    }

    public override bool OnPaint(Terrain terrain, IOnPaint editContext)
    {
        Load();
        // One stamp per click, like Unity's Stamp tool: ignore the repeated drag strokes.
        if (Event.current != null && Event.current.type == EventType.MouseDrag) return true;

        var authoring = FindAuthoring();
        if (authoring == null)
        {
            Debug.LogWarning("[CrossEdgeStamp] No CubeSphereAuthoring in the scene.");
            return true;
        }

        // Hit point on this terrain from the brush UV.
        Vector3 tp = terrain.GetPosition();
        Vector3 size = terrain.terrainData.size;
        var flat = new Vector3(tp.x + editContext.uv.x * size.x, tp.y, tp.z + editContext.uv.y * size.z);

        if (_target == Target.Texture && _paintLayer == null)
        {
            Debug.LogWarning("[CrossEdgeStamp] Target is Texture but no Paint Layer is set.");
            return true;
        }
        var settings = BuildSettings(authoring, editContext.brushTexture, editContext.brushSize, editContext.brushStrength);
        if (authoring.ApplyStampAtFlat(flat, settings) && _target == Target.Heights)
            RecordPlacement(authoring, flat, settings);
        return true; // handled entirely here — no other terrain modification happens
    }
}
#endif
