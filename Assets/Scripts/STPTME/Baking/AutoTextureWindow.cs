#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

/// <summary>
/// Rule-based texturing of the whole planet (or one tile for tuning):
///   grass everywhere → rock above a slope → snow above a latitude-dependent snowline
///   (irregular edge from seamless 3D noise, shed on very steep slopes) → sand below sea level
///   plus an optional beach band on gentle slopes. Soft blends everywhere.
/// Latitude is measured on the sphere from a north pole you set from the Scene view.
/// Every layer on a processed terrain is overwritten; protect faces / tiles you painted by hand.
/// "Inside zone" repaints only inside one Zone Planner area (soft edge), keeping everything
/// outside it untouched — for tuning coastlines etc. with different settings per spot.
/// All settings are saved automatically (EditorPrefs, per machine) and restored when the window
/// opens: layers by asset GUID, excluded terrains by GlobalObjectId (they come back once their
/// scene is open).
/// </summary>
public class AutoTextureWindow : EditorWindow
{
    [MenuItem("Tools/STPTME/Auto Texture")]
    private static void Open() => GetWindow<AutoTextureWindow>("Auto Texture");

    [SerializeField] private TerrainLayer sandLayer, grassLayer, rockLayer, snowLayer;

    [SerializeField] private float seaLevel = 1000f;
    [SerializeField] private float beachHeight = 1.5f;
    [SerializeField] private float beachBlend = 1.5f;
    [SerializeField] private float beachMaxSlope = 15f;

    [SerializeField] private float rockSlope = 35f;
    [SerializeField] private float rockBlend = 6f;

    [SerializeField] private AnimationCurve snowline = new AnimationCurve(
        new Keyframe(0f, 600f), new Keyframe(45f, 350f), new Keyframe(75f, 60f), new Keyframe(90f, 0f));
    [SerializeField] private float snowBlend = 30f;
    [SerializeField] private float snowNoise = 40f;
    [SerializeField] private float snowNoiseScale = 300f;
    [SerializeField] private float snowMaxSlope = 50f;

    [SerializeField] private Vector3 northPole = Vector3.up;
    [SerializeField] private bool northPoleSet;
    [SerializeField] private bool[] faceEnabled = { true, true, true, true, true, true };
    [SerializeField] private List<Terrain> excluded = new List<Terrain>();
    [SerializeField] private Vector2 scroll;

    private enum Scope { SceneViewTile, SelectedTerrains, Everything, InsideZone }
    [SerializeField] private Scope scope = Scope.SceneViewTile;
    [SerializeField] private int zoneChoice = -1;          // -1 = the zone selected in the Zone Planner
    [SerializeField] private float zoneFeather = 8f;
    [SerializeField] private List<string> protectZones = new List<string>();   // area zones never repainted
    [SerializeField] private float protectFeather = 0f;

    private string _status = "";

    // ═══════════════════════════════ saved settings ═══════════════════════════════

    private const string PrefKey = "STPTME.AutoTexture.settings";

    [Serializable]
    private class Saved
    {
        public string sand, grass, rock, snow;                 // TerrainLayer asset GUIDs
        public float seaLevel, beachHeight, beachBlend, beachMaxSlope, rockSlope, rockBlend;
        public AnimationCurve snowline;
        public float snowBlend, snowNoise, snowNoiseScale, snowMaxSlope;
        public Vector3 northPole;
        public bool northPoleSet;
        public bool[] faceEnabled;
        public int scope, zoneChoice;
        public float zoneFeather;
        public List<string> protectZones = new List<string>();
        public float protectFeather;
        public List<string> excluded = new List<string>();     // GlobalObjectId strings
    }

    private readonly List<string> _unresolvedExcluded = new List<string>();   // terrains in scenes not open now
    private bool _loading;

    private static string AssetGuid(UnityEngine.Object o) =>
        o != null ? AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(o)) : "";

    private static T FromGuid<T>(string guid) where T : UnityEngine.Object =>
        string.IsNullOrEmpty(guid) ? null : AssetDatabase.LoadAssetAtPath<T>(AssetDatabase.GUIDToAssetPath(guid));

    private void SaveSettings()
    {
        if (_loading) return;
        var d = new Saved
        {
            sand = AssetGuid(sandLayer), grass = AssetGuid(grassLayer), rock = AssetGuid(rockLayer), snow = AssetGuid(snowLayer),
            seaLevel = seaLevel, beachHeight = beachHeight, beachBlend = beachBlend, beachMaxSlope = beachMaxSlope,
            rockSlope = rockSlope, rockBlend = rockBlend, snowline = snowline, snowBlend = snowBlend,
            snowNoise = snowNoise, snowNoiseScale = snowNoiseScale, snowMaxSlope = snowMaxSlope,
            northPole = northPole, northPoleSet = northPoleSet, faceEnabled = faceEnabled,
            scope = (int)scope, zoneChoice = zoneChoice, zoneFeather = zoneFeather,
            protectZones = new List<string>(protectZones), protectFeather = protectFeather,
        };
        foreach (var t in excluded)
            if (t != null) d.excluded.Add(GlobalObjectId.GetGlobalObjectIdSlow(t).ToString());
        foreach (var id in _unresolvedExcluded)
            if (!d.excluded.Contains(id)) d.excluded.Add(id);
        EditorPrefs.SetString(PrefKey, JsonUtility.ToJson(d));
    }

    private void LoadSettings()
    {
        string json = EditorPrefs.GetString(PrefKey, "");
        if (string.IsNullOrEmpty(json)) return;
        Saved d;
        try { d = JsonUtility.FromJson<Saved>(json); } catch { return; }
        if (d == null) return;
        _loading = true;
        sandLayer = FromGuid<TerrainLayer>(d.sand) ?? sandLayer;
        grassLayer = FromGuid<TerrainLayer>(d.grass) ?? grassLayer;
        rockLayer = FromGuid<TerrainLayer>(d.rock) ?? rockLayer;
        snowLayer = FromGuid<TerrainLayer>(d.snow) ?? snowLayer;
        seaLevel = d.seaLevel; beachHeight = d.beachHeight; beachBlend = d.beachBlend; beachMaxSlope = d.beachMaxSlope;
        rockSlope = d.rockSlope; rockBlend = d.rockBlend;
        if (d.snowline != null && d.snowline.length > 0) snowline = d.snowline;
        snowBlend = d.snowBlend; snowNoise = d.snowNoise; snowNoiseScale = d.snowNoiseScale; snowMaxSlope = d.snowMaxSlope;
        northPole = d.northPole; northPoleSet = d.northPoleSet;
        if (d.faceEnabled != null && d.faceEnabled.Length == 6) faceEnabled = d.faceEnabled;
        scope = (Scope)Mathf.Clamp(d.scope, 0, Enum.GetValues(typeof(Scope)).Length - 1);
        zoneChoice = d.zoneChoice; zoneFeather = d.zoneFeather;
        protectZones = d.protectZones ?? new List<string>(); protectFeather = d.protectFeather;
        excluded = new List<Terrain>();
        _unresolvedExcluded.Clear();
        if (d.excluded != null) _unresolvedExcluded.AddRange(d.excluded);
        ResolveExcluded();
        _loading = false;
    }

    /// <summary>Turns saved terrain ids back into terrains for every scene that's open.</summary>
    private void ResolveExcluded()
    {
        for (int i = _unresolvedExcluded.Count - 1; i >= 0; i--)
        {
            if (!GlobalObjectId.TryParse(_unresolvedExcluded[i], out var gid)) { _unresolvedExcluded.RemoveAt(i); continue; }
            var o = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid);
            Terrain t = o as Terrain ?? (o is GameObject go ? go.GetComponent<Terrain>() : null);
            if (t == null) continue;                    // scene not open (or terrain gone): keep the id
            if (!excluded.Contains(t)) excluded.Add(t);
            _unresolvedExcluded.RemoveAt(i);
        }
    }

    private void OnEnable()
    {
        if (EditorPrefs.HasKey(PrefKey)) LoadSettings();
        else SaveSettings();                            // first run: keep what the window has now
        UnityEditor.SceneManagement.EditorSceneManager.sceneOpened += OnSceneOpened;
    }

    private void OnDisable()
    {
        SaveSettings();
        UnityEditor.SceneManagement.EditorSceneManager.sceneOpened -= OnSceneOpened;
    }

    private void OnSceneOpened(UnityEngine.SceneManagement.Scene s, UnityEditor.SceneManagement.OpenSceneMode m)
    {
        ResolveExcluded();
        Repaint();
    }

    private void ResetToDefaults()
    {
        // Same values as the field initialisers above.
        seaLevel = 1000f; beachHeight = 1.5f; beachBlend = 1.5f; beachMaxSlope = 15f;
        rockSlope = 35f; rockBlend = 6f;
        snowline = new AnimationCurve(new Keyframe(0f, 600f), new Keyframe(45f, 350f), new Keyframe(75f, 60f), new Keyframe(90f, 0f));
        snowBlend = 30f; snowNoise = 40f; snowNoiseScale = 300f; snowMaxSlope = 50f;
        zoneFeather = 8f;
        SaveSettings();
    }

    // ═══════════════════════════════ GUI ═══════════════════════════════

    private void OnGUI()
    {
        scroll = EditorGUILayout.BeginScrollView(scroll);
        EditorGUI.BeginChangeCheck();
        var so = new SerializedObject(this);

        EditorGUILayout.LabelField("Layers", EditorStyles.boldLabel);
        sandLayer = Layer("Sand (below sea / beach)", sandLayer);
        grassLayer = Layer("Grass (base)", grassLayer);
        rockLayer = Layer("Rock (steep)", rockLayer);
        snowLayer = Layer("Snow (high)", snowLayer);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Sand", EditorStyles.boldLabel);
        seaLevel = EditorGUILayout.FloatField(new GUIContent("Sea level (world Y)"), seaLevel);
        beachHeight = EditorGUILayout.FloatField(new GUIContent("Beach up to (m above sea)", "0 = sand only below sea level."), beachHeight);
        beachBlend = EditorGUILayout.FloatField(new GUIContent("Beach blend (m)"), beachBlend);
        beachMaxSlope = EditorGUILayout.Slider(new GUIContent("Beach max slope (°)", "Steeper shores above sea stay grass/rock."), beachMaxSlope, 0f, 60f);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Rock", EditorStyles.boldLabel);
        rockSlope = EditorGUILayout.Slider(new GUIContent("Rock from slope (°)"), rockSlope, 5f, 80f);
        rockBlend = EditorGUILayout.Slider(new GUIContent("Rock blend (°)"), rockBlend, 0f, 30f);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Snow", EditorStyles.boldLabel);
        snowline = EditorGUILayout.CurveField(new GUIContent("Snowline (m above sea) vs |latitude| (°)",
            "X: 0 = equator … 90 = pole. Y: snowline height above sea level."), snowline);
        snowBlend = EditorGUILayout.FloatField(new GUIContent("Snow blend (m)"), snowBlend);
        snowNoise = EditorGUILayout.FloatField(new GUIContent("Snowline noise (± m)"), snowNoise);
        snowNoiseScale = EditorGUILayout.FloatField(new GUIContent("Noise feature size (m)"), Mathf.Max(10f, snowNoiseScale));
        snowMaxSlope = EditorGUILayout.Slider(new GUIContent("Snow max slope (°)", "Steeper than this sheds snow (stays rock)."), snowMaxSlope, 10f, 90f);

        using (new EditorGUILayout.HorizontalScope())
        {
            EditorGUILayout.LabelField(northPoleSet ? $"North pole set ({northPole.x:F2}, {northPole.y:F2}, {northPole.z:F2})" : "North pole NOT set",
                northPoleSet ? EditorStyles.label : EditorStyles.boldLabel);
            if (GUILayout.Button("Set from Scene view", GUILayout.Width(140))) { SetPole(); SaveSettings(); }
        }
        ShowPivotLatitude();

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Protection", EditorStyles.boldLabel);
        using (new EditorGUILayout.HorizontalScope())
        {
            for (int f = 0; f < 6; f++)
                faceEnabled[f] = GUILayout.Toggle(faceEnabled[f], ((FaceId)f).ToString(), "Button");
        }
        so.Update();
        EditorGUILayout.PropertyField(so.FindProperty("excluded"), new GUIContent("Excluded terrains (hand-painted)"), true);
        so.ApplyModifiedProperties();
        if (GUILayout.Button("Add selected terrains to Excluded"))
        {
            foreach (var go in Selection.gameObjects)
                foreach (var t in go.GetComponentsInChildren<Terrain>())
                    if (!excluded.Contains(t)) excluded.Add(t);
            SaveSettings();
        }

        EditorGUILayout.Space();
        scope = (Scope)EditorGUILayout.EnumPopup(new GUIContent("Apply to"), scope);
        bool zoneOk = true;
        if (scope == Scope.InsideZone) zoneOk = ZoneGUI();
        ProtectGUI();
        bool ready = sandLayer && grassLayer && rockLayer && snowLayer && northPoleSet && zoneOk;
        using (new EditorGUI.DisabledScope(!ready))
            if (GUILayout.Button("Apply", GUILayout.Height(28))) Apply();
        if (!ready) EditorGUILayout.HelpBox("Set all four layers and the north pole first.", MessageType.Info);
        if (!string.IsNullOrEmpty(_status)) EditorGUILayout.HelpBox(_status, MessageType.None);

        EditorGUILayout.Space();
        using (new EditorGUILayout.HorizontalScope())
        {
            GUILayout.Label("Settings save automatically.", EditorStyles.miniLabel);
            if (GUILayout.Button(new GUIContent("Reset rules to defaults", "Sand / rock / snow numbers and the snowline curve. Layers, pole and protection stay."),
                    EditorStyles.miniButton, GUILayout.Width(150))
                && EditorUtility.DisplayDialog("Auto Texture", "Reset the sand, rock and snow settings to their defaults?", "Reset", "Cancel"))
                ResetToDefaults();
        }
        if (_unresolvedExcluded.Count > 0)
            EditorGUILayout.LabelField($"{_unresolvedExcluded.Count} excluded terrain(s) are in scenes that aren't open — kept.", EditorStyles.miniLabel);

        if (EditorGUI.EndChangeCheck()) SaveSettings();
        EditorGUILayout.EndScrollView();
    }

    /// <summary>Protected zones: area zones that are never repainted, in any "Apply to" mode
    /// (e.g. holes inside the zone being repainted).</summary>
    private void ProtectGUI()
    {
        var db = ZoneOverlay.Database;
        EditorGUILayout.Space(2);
        EditorGUILayout.LabelField(new GUIContent("Protected zones", "Never repainted, in every Apply to mode. " +
            "Use them to cut holes in the zone you repaint, or to keep hand-painted spots."), EditorStyles.boldLabel);
        if (db == null) { EditorGUILayout.LabelField("(no zone database)", EditorStyles.miniLabel); return; }
        for (int i = 0; i < protectZones.Count; i++)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                bool exists = db.zones.Exists(z => z.name == protectZones[i] && !db.IsLine(z) && z.points.Count >= 3);
                EditorGUILayout.LabelField(protectZones[i] + (exists ? "" : "   (missing — ignored)"));
                if (GUILayout.Button("X", GUILayout.Width(22))) { protectZones.RemoveAt(i); SaveSettings(); GUIUtility.ExitGUI(); }
            }
        }
        var names = new List<string> { "Add protected zone…" };
        foreach (var z in db.zones)
            if (!db.IsLine(z) && z.points.Count >= 3 && !protectZones.Contains(z.name)) names.Add(z.name);
        int pick = EditorGUILayout.Popup(0, names.ToArray());
        if (pick > 0) { protectZones.Add(names[pick]); GUI.changed = true; }
        if (protectZones.Count > 0)
            protectFeather = Mathf.Max(0f, EditorGUILayout.FloatField(new GUIContent("Protect blend (m)",
                "0 = new paint stops exactly at the protected border. Above 0, it fades out over this distance before reaching it."), protectFeather));
    }

    private List<ZoneMask> ProtectMasks(float radius)
    {
        var list = new List<ZoneMask>();
        var db = ZoneOverlay.Database;
        if (db == null) return list;
        foreach (var name in protectZones)
        {
            var z = db.zones.Find(q => q.name == name && !db.IsLine(q) && q.points.Count >= 3);
            if (z != null) list.Add(new ZoneMask(z.points, radius, protectFeather, outward: true));
        }
        return list;
    }

    /// <summary>Zone picker for the InsideZone scope. Returns true when a usable area zone is chosen.</summary>
    private bool ZoneGUI()
    {
        var db = ZoneOverlay.Database;
        if (db == null) { EditorGUILayout.HelpBox("No zone database (open the Zone Planner once).", MessageType.Warning); return false; }
        var idx = new List<int> { -1 };
        var names = new List<string> { "Zone selected in the Zone Planner" };
        for (int i = 0; i < db.zones.Count; i++)
        {
            var z = db.zones[i];
            if (db.IsLine(z) || z.points.Count < 3) continue;
            idx.Add(i);
            names.Add($"{z.name}  ({db.TypeOf(z)?.name})");
        }
        int cur = Mathf.Max(0, idx.IndexOf(zoneChoice));
        cur = EditorGUILayout.Popup(new GUIContent("Zone", "Only texels inside this area are repainted."), cur, names.ToArray());
        zoneChoice = idx[cur];
        zoneFeather = Mathf.Max(0f, EditorGUILayout.FloatField(new GUIContent("Edge blend (m)",
            "Inside the zone, the new paint fades in over this distance from the border, so it blends into what's there."), zoneFeather));
        var zone = PickedZone();
        if (zone == null)
        {
            EditorGUILayout.HelpBox(zoneChoice < 0 ? "Select an area zone in the Zone Planner (click inside it), or pick one above."
                                                   : "That zone no longer exists.", MessageType.Info);
            return false;
        }
        EditorGUILayout.HelpBox($"Repaints only inside '{zone.name}'. Face toggles and the Excluded list are ignored here, " +
                                "so it works on hand-painted tiles too. Undoable.", MessageType.None);
        return true;
    }

    private ZoneDatabase.Zone PickedZone()
    {
        var db = ZoneOverlay.Database;
        if (db == null) return null;
        int i = zoneChoice >= 0 ? zoneChoice : (ZoneOverlay.WindowOpen ? ZoneOverlay.Selected : -1);
        if (i < 0 || i >= db.zones.Count) return null;
        var z = db.zones[i];
        return db.IsLine(z) || z.points.Count < 3 ? null : z;
    }

    private static TerrainLayer Layer(string label, TerrainLayer l) =>
        (TerrainLayer)EditorGUILayout.ObjectField(label, l, typeof(TerrainLayer), false);

    private static CubeSphereAtlas Atlas(bool rebuild = false)
    {
        var a = FindFirstObjectByType<CubeSphereAuthoring>();
        return a != null ? a.GetAtlas(rebuild) : null;
    }

    private void SetPole()
    {
        var atlas = Atlas(true);
        var sv = SceneView.lastActiveSceneView;
        if (atlas == null || sv == null || !atlas.TryFlatToDir(sv.pivot, out _, out Vector3 d)) { _status = "Couldn't read the Scene view position on the planet."; return; }
        northPole = d.normalized;
        northPoleSet = true;
        _status = "North pole set to the Scene view's current spot.";
    }

    private void ShowPivotLatitude()
    {
        if (!northPoleSet) return;
        var atlas = Atlas();
        var sv = SceneView.lastActiveSceneView;
        if (atlas == null || sv == null || !atlas.TryFlatToDir(sv.pivot, out _, out Vector3 d)) return;
        float lat = 90f - Vector3.Angle(d, northPole);
        EditorGUILayout.LabelField($"Scene view: latitude {lat:F1}°, snowline there {snowline.Evaluate(Mathf.Abs(lat)):F0} m above sea", EditorStyles.miniLabel);
    }

    private void OnInspectorUpdate() => Repaint();

    // ═══════════════════════════════ apply ═══════════════════════════════

    private void Apply()
    {
        var atlas = Atlas(true);
        if (atlas == null) { _status = "No CubeSphereAuthoring with face containers in the open scene."; return; }

        var jobs = new List<(Terrain t, int face)>();
        var sv = SceneView.lastActiveSceneView;
        int pivotFace = -1;
        Terrain pivotTile = null;
        if (scope == Scope.SceneViewTile && sv != null)
        {
            pivotFace = atlas.FaceAtFlat(sv.pivot.x, sv.pivot.z);
            pivotTile = atlas.TerrainAt(pivotFace, sv.pivot.x, sv.pivot.z);
        }
        var selected = new HashSet<Terrain>();
        if (scope == Scope.SelectedTerrains)
            foreach (var go in Selection.gameObjects)
                foreach (var t in go.GetComponentsInChildren<Terrain>()) selected.Add(t);

        ZoneMask zmask = null;
        if (scope == Scope.InsideZone)
        {
            var zone = PickedZone();
            if (zone == null) { _status = "No area zone chosen."; return; }
            zmask = new ZoneMask(zone.points, atlas.sphereRadius + seaLevel, zoneFeather);
        }
        var protect = ProtectMasks(atlas.sphereRadius + seaLevel);

        int skippedProtected = 0;
        for (int f = 0; f < 6; f++)
        {
            if (!atlas.faces[f].valid) continue;
            foreach (var t in atlas.faces[f].terrains)
            {
                if (zmask != null)
                {
                    if (zmask.Touches(atlas, f, t)) jobs.Add((t, f));
                    continue;
                }
                bool inScope = scope == Scope.Everything || (scope == Scope.SceneViewTile && t == pivotTile) || selected.Contains(t);
                if (!inScope) continue;
                if (!faceEnabled[f] || excluded.Contains(t)) { skippedProtected++; continue; }
                jobs.Add((t, f));
            }
        }
        if (jobs.Count == 0) { _status = $"Nothing to paint ({skippedProtected} terrain(s) in scope are protected)."; return; }

        if (jobs.Count > 12 && !EditorUtility.DisplayDialog("Auto Texture",
                $"This repaints {jobs.Count} terrains and replaces ALL their layers. It is not undoable at this size.\n\n" +
                "Save the scene / have a backup first. Continue?", "Paint", "Cancel"))
            return;
        if (jobs.Count <= 12)
        {
            var objs = new UnityEngine.Object[jobs.Count];
            for (int i = 0; i < jobs.Count; i++) objs[i] = jobs[i].t.terrainData;
            Undo.RegisterCompleteObjectUndo(objs, "Auto Texture");
        }

        var sw = Stopwatch.StartNew();
        try
        {
            for (int i = 0; i < jobs.Count; i++)
            {
                if (EditorUtility.DisplayCancelableProgressBar("Auto Texture", $"{jobs[i].t.name} ({i + 1}/{jobs.Count})", i / (float)jobs.Count))
                { _status = $"Cancelled after {i} terrain(s)."; return; }
                PaintTerrain(atlas, jobs[i].t, jobs[i].face, zmask, protect);
            }
        }
        finally { EditorUtility.ClearProgressBar(); }

        _status = (zmask != null ? "Zone repaint: " : "") + $"Painted {jobs.Count} terrain(s) in {sw.Elapsed.TotalSeconds:F1} s" +
                  (protect.Count > 0 ? $" · {protect.Count} protected zone(s) kept" : "") +
                  (skippedProtected > 0 ? $" · {skippedProtected} protected terrain(s) skipped." : ".");
        Debug.Log("[AutoTexture] " + _status);
    }

    private static float Smooth(float a, float b, float x)
    {
        if (b <= a) return x >= a ? 1f : 0f;
        float t = Mathf.Clamp01((x - a) / (b - a));
        return t * t * (3f - 2f * t);
    }

    private void PaintTerrain(CubeSphereAtlas atlas, Terrain terrain, int face, ZoneMask zmask = null, List<ZoneMask> protect = null)
    {
        bool blend = zmask != null || (protect != null && protect.Count > 0);   // keep existing paint where not painted
        var td = terrain.terrainData;

        // Make sure the four layers exist on this terrain.
        var layers = new List<TerrainLayer>(td.terrainLayers);
        int Idx(TerrainLayer l)
        {
            int i = layers.IndexOf(l);
            if (i < 0) { layers.Add(l); i = layers.Count - 1; }
            return i;
        }
        int iSand = Idx(sandLayer), iGrass = Idx(grassLayer), iRock = Idx(rockLayer), iSnow = Idx(snowLayer);
        if (layers.Count != td.terrainLayers.Length) td.terrainLayers = layers.ToArray();

        int hres = td.heightmapResolution;
        int ares = td.alphamapResolution;
        Vector3 tp = terrain.GetPosition();
        Vector3 size = td.size;
        float[,] h = td.GetHeights(0, 0, hres, hres);
        float cellX = size.x / (hres - 1), cellZ = size.z / (hres - 1);

        float H(float hx, float hz)
        {
            hx = Mathf.Clamp(hx, 0f, hres - 1.0001f);
            hz = Mathf.Clamp(hz, 0f, hres - 1.0001f);
            int x0 = (int)hx, z0 = (int)hz;
            float fx = hx - x0, fz = hz - z0;
            float a = h[z0, x0] + (h[z0, x0 + 1] - h[z0, x0]) * fx;
            float b = h[z0 + 1, x0] + (h[z0 + 1, x0 + 1] - h[z0 + 1, x0]) * fx;
            return (a + (b - a) * fz) * size.y;
        }

        // Latitude and snowline noise vary slowly: compute on a coarse grid, interpolate per texel.
        const int G = 32;
        var snowGrid = new float[G + 1, G + 1];
        float R = atlas.sphereRadius;
        for (int gz = 0; gz <= G; gz++)
        {
            for (int gx = 0; gx <= G; gx++)
            {
                Vector3 d = atlas.FlatToDir(face, tp.x + gx / (float)G * size.x, tp.z + gz / (float)G * size.z);
                float lat = 90f - Vector3.Angle(d, northPole);
                float line = snowline.Evaluate(Mathf.Abs(lat));
                float n = snowNoise > 0f ? Fbm(d * (R / snowNoiseScale)) * snowNoise : 0f;
                snowGrid[gz, gx] = line + n;               // effective snowline, m above sea
            }
        }
        float Snowline(float u, float v)
        {
            float gx = u * G, gz = v * G;
            int x0 = Mathf.Min((int)gx, G - 1), z0 = Mathf.Min((int)gz, G - 1);
            float fx = gx - x0, fz = gz - z0;
            float a = Mathf.Lerp(snowGrid[z0, x0], snowGrid[z0, x0 + 1], fx);
            float b = Mathf.Lerp(snowGrid[z0 + 1, x0], snowGrid[z0 + 1, x0 + 1], fx);
            return Mathf.Lerp(a, b, fz);
        }

        int L = layers.Count;
        // Zone mode: start from the current paint and only blend inside the zone.
        var maps = blend ? td.GetAlphamaps(0, 0, ares, ares) : new float[ares, ares, L];
        if (maps.GetLength(2) != L) maps = new float[ares, ares, L];

        // Zone mode: sphere direction per texel, from a coarse grid (cheap, smooth enough).
        const int DG = 64;
        Vector3[,] dirGrid = null;
        if (blend)
        {
            dirGrid = new Vector3[DG + 1, DG + 1];
            for (int gz = 0; gz <= DG; gz++)
                for (int gx = 0; gx <= DG; gx++)
                    dirGrid[gz, gx] = atlas.FlatToDir(face, tp.x + gx / (float)DG * size.x, tp.z + gz / (float)DG * size.z);
        }
        Vector3 DirAt(float u, float v)
        {
            float gx = u * DG, gz = v * DG;
            int x0 = Mathf.Min((int)gx, DG - 1), z0 = Mathf.Min((int)gz, DG - 1);
            float fx = gx - x0, fz = gz - z0;
            Vector3 a = Vector3.Lerp(dirGrid[z0, x0], dirGrid[z0, x0 + 1], fx);
            Vector3 b = Vector3.Lerp(dirGrid[z0 + 1, x0], dirGrid[z0 + 1, x0 + 1], fx);
            return Vector3.Lerp(a, b, fz).normalized;
        }

        bool touched = !blend;
        float rb = rockBlend * 0.5f, sb = snowBlend * 0.5f;
        for (int z = 0; z < ares; z++)
        {
            float v = (z + 0.5f) / ares;
            float hz = v * (hres - 1);
            for (int x = 0; x < ares; x++)
            {
                float u = (x + 0.5f) / ares;
                float hx = u * (hres - 1);

                float wZone = 1f;
                if (blend)
                {
                    Vector3 dd = DirAt(u, v);
                    if (zmask != null) wZone = zmask.Weight(dd);
                    if (wZone > 0f && protect != null)
                        foreach (var pm in protect) { wZone *= 1f - pm.Weight(dd); if (wZone <= 0f) break; }
                    if (wZone <= 0f) continue;                  // outside / protected: keep the existing paint
                    touched = true;
                    for (int k = 0; k < L; k++) maps[z, x, k] *= 1f - wZone;
                }

                float above = tp.y + H(hx, hz) - seaLevel;      // metres above sea
                float gxs = (H(hx + 1f, hz) - H(hx - 1f, hz)) / (2f * cellX);
                float gzs = (H(hx, hz + 1f) - H(hx, hz - 1f)) / (2f * cellZ);
                float slope = Mathf.Atan(Mathf.Sqrt(gxs * gxs + gzs * gzs)) * Mathf.Rad2Deg;

                float rock = Smooth(rockSlope - rb, rockSlope + rb, slope);
                float line = Snowline(u, v);
                float snow = Smooth(line - sb, line + sb, above) * (1f - Smooth(snowMaxSlope - rb, snowMaxSlope + rb, slope));
                float sand = above <= 0f ? 1f
                    : (1f - Smooth(beachHeight, beachHeight + beachBlend, above)) * (1f - Smooth(beachMaxSlope - 2.5f, beachMaxSlope + 2.5f, slope));

                // grass → rock over it → snow over that → sand over everything
                float wGrass = 1f - rock, wRock = rock, wSnow = 0f, wSand = 0f;
                wGrass *= 1f - snow; wRock *= 1f - snow; wSnow = snow;
                wGrass *= 1f - sand; wRock *= 1f - sand; wSnow *= 1f - sand; wSand = sand;

                maps[z, x, iGrass] += wGrass * wZone;
                maps[z, x, iRock] += wRock * wZone;
                maps[z, x, iSnow] += wSnow * wZone;
                maps[z, x, iSand] += wSand * wZone;
            }
        }
        if (!touched) return;
        td.SetAlphamaps(0, 0, maps);
        EditorUtility.SetDirty(td);
    }

    // ═══════════════════════════════ zone mask ═══════════════════════════════

    /// <summary>Area zone as a mask on the sphere: gnomonic projection at the zone centroid (great-circle
    /// edges stay straight), even-odd inside test, soft edge from the distance to the border.</summary>
    private sealed class ZoneMask
    {
        private readonly Vector3 _c, _t1, _t2;
        private readonly Vector2[] _poly;
        private readonly float _cosReach, _radius, _feather;
        private readonly bool _outward;

        /// <param name="outward">false: 0 outside, fading up to 1 'feather' m inside the border.
        /// true: 1 inside, fading down to 0 'feather' m outside the border (protection).</param>
        public ZoneMask(List<Vector3> pts, float radius, float featherMetres, bool outward = false)
        {
            _outward = outward;
            _c = ZoneDatabase.Centroid(pts);
            _t1 = Vector3.Cross(_c, Mathf.Abs(_c.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
            _t2 = Vector3.Cross(_c, _t1);
            _poly = new Vector2[pts.Count];
            float maxAng = 0f;
            for (int i = 0; i < pts.Count; i++)
            {
                _poly[i] = P(pts[i]);
                maxAng = Mathf.Max(maxAng, Vector3.Angle(_c, pts[i]));
            }
            float extra = outward ? featherMetres / Mathf.Max(radius, 1f) * Mathf.Rad2Deg : 0f;
            _cosReach = Mathf.Cos(Mathf.Min(89f, maxAng + 0.01f + extra) * Mathf.Deg2Rad);
            _radius = radius;
            _feather = featherMetres;
        }

        private Vector2 P(Vector3 v)
        {
            float d = Mathf.Max(Vector3.Dot(v, _c), 1e-4f);
            Vector3 q = v / d;
            return new Vector2(Vector3.Dot(q, _t1), Vector3.Dot(q, _t2));
        }

        /// <summary>0 outside, rising to 1 at 'feather' metres inside the border.</summary>
        public float Weight(Vector3 dir)
        {
            if (Vector3.Dot(dir, _c) < _cosReach) return 0f;      // quick reject
            Vector2 p = P(dir);
            int n = _poly.Length;
            bool inside = false;
            float minD2 = float.MaxValue;
            Vector2 a = _poly[n - 1];
            for (int i = 0; i < n; i++)
            {
                Vector2 b = _poly[i];
                if ((b.y > p.y) != (a.y > p.y) && p.x < (a.x - b.x) * (p.y - b.y) / (a.y - b.y) + b.x) inside = !inside;
                if (_feather > 0f)
                {
                    Vector2 ab = b - a;
                    float t = ab.sqrMagnitude > 0f ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
                    minD2 = Mathf.Min(minD2, (a + ab * t - p).sqrMagnitude);
                }
                a = b;
            }
            if (_outward)
            {
                if (inside) return 1f;
                if (_feather <= 0f) return 0f;
                return 1f - Smooth(0f, _feather, Mathf.Sqrt(minD2) * _radius);
            }
            if (!inside) return 0f;
            if (_feather <= 0f) return 1f;
            return Smooth(0f, _feather, Mathf.Sqrt(minD2) * _radius);
        }

        /// <summary>Could this terrain contain part of the zone? (coarse grid of sphere directions)</summary>
        public bool Touches(CubeSphereAtlas atlas, int face, Terrain t)
        {
            Vector3 tp = t.GetPosition(), size = t.terrainData.size;
            const int G = 16;
            float cellAng = Mathf.Max(size.x, size.z) / G / atlas.sphereRadius;  // radians per grid step
            float cosLoose = Mathf.Cos(Mathf.Min(Mathf.PI * 0.49f, Mathf.Acos(Mathf.Clamp(_cosReach, -1f, 1f)) + 2f * cellAng));
            for (int gz = 0; gz <= G; gz++)
                for (int gx = 0; gx <= G; gx++)
                {
                    Vector3 d = atlas.FlatToDir(face, tp.x + gx / (float)G * size.x, tp.z + gz / (float)G * size.z);
                    if (Vector3.Dot(d, _c) >= cosLoose) return true;
                }
            return false;
        }
    }

    // ═══════════════════════════════ seamless 3D noise ═══════════════════════════════

    private static float Hash(int x, int y, int z)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393 + y * 668265263 + z * 2147483647);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return (h & 0xFFFFFF) / (float)0xFFFFFF * 2f - 1f;
        }
    }

    private static float ValueNoise(Vector3 p)
    {
        int x0 = Mathf.FloorToInt(p.x), y0 = Mathf.FloorToInt(p.y), z0 = Mathf.FloorToInt(p.z);
        float fx = p.x - x0, fy = p.y - y0, fz = p.z - z0;
        fx = fx * fx * (3f - 2f * fx); fy = fy * fy * (3f - 2f * fy); fz = fz * fz * (3f - 2f * fz);
        float L(int dx, int dy, int dz) => Hash(x0 + dx, y0 + dy, z0 + dz);
        float x00 = Mathf.Lerp(L(0, 0, 0), L(1, 0, 0), fx), x10 = Mathf.Lerp(L(0, 1, 0), L(1, 1, 0), fx);
        float x01 = Mathf.Lerp(L(0, 0, 1), L(1, 0, 1), fx), x11 = Mathf.Lerp(L(0, 1, 1), L(1, 1, 1), fx);
        return Mathf.Lerp(Mathf.Lerp(x00, x10, fy), Mathf.Lerp(x01, x11, fy), fz);
    }

    /// <summary>3 octaves, roughly −1..1, continuous across faces (sampled on the sphere).</summary>
    private static float Fbm(Vector3 p)
    {
        float sum = 0f, amp = 0.6f;
        for (int o = 0; o < 3; o++) { sum += ValueNoise(p) * amp; p *= 2.03f; amp *= 0.5f; }
        return sum / 1.05f;
    }
}
#endif
