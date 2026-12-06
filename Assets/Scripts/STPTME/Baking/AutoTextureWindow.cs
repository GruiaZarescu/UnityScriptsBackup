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

    private enum Scope { SceneViewTile, SelectedTerrains, Everything }
    [SerializeField] private Scope scope = Scope.SceneViewTile;

    private string _status = "";

    // ═══════════════════════════════ GUI ═══════════════════════════════

    private void OnGUI()
    {
        scroll = EditorGUILayout.BeginScrollView(scroll);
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
            if (GUILayout.Button("Set from Scene view", GUILayout.Width(140))) SetPole();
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
        }

        EditorGUILayout.Space();
        scope = (Scope)EditorGUILayout.EnumPopup(new GUIContent("Apply to"), scope);
        bool ready = sandLayer && grassLayer && rockLayer && snowLayer && northPoleSet;
        using (new EditorGUI.DisabledScope(!ready))
            if (GUILayout.Button("Apply", GUILayout.Height(28))) Apply();
        if (!ready) EditorGUILayout.HelpBox("Set all four layers and the north pole first.", MessageType.Info);
        if (!string.IsNullOrEmpty(_status)) EditorGUILayout.HelpBox(_status, MessageType.None);

        EditorGUILayout.EndScrollView();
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

        int skippedProtected = 0;
        for (int f = 0; f < 6; f++)
        {
            if (!atlas.faces[f].valid) continue;
            foreach (var t in atlas.faces[f].terrains)
            {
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
                PaintTerrain(atlas, jobs[i].t, jobs[i].face);
            }
        }
        finally { EditorUtility.ClearProgressBar(); }

        _status = $"Painted {jobs.Count} terrain(s) in {sw.Elapsed.TotalSeconds:F1} s" +
                  (skippedProtected > 0 ? $" · {skippedProtected} protected terrain(s) skipped." : ".");
        Debug.Log("[AutoTexture] " + _status);
    }

    private static float Smooth(float a, float b, float x)
    {
        if (b <= a) return x >= a ? 1f : 0f;
        float t = Mathf.Clamp01((x - a) / (b - a));
        return t * t * (3f - 2f * t);
    }

    private void PaintTerrain(CubeSphereAtlas atlas, Terrain terrain, int face)
    {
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
        var maps = new float[ares, ares, L];
        float rb = rockBlend * 0.5f, sb = snowBlend * 0.5f;
        for (int z = 0; z < ares; z++)
        {
            float v = (z + 0.5f) / ares;
            float hz = v * (hres - 1);
            for (int x = 0; x < ares; x++)
            {
                float u = (x + 0.5f) / ares;
                float hx = u * (hres - 1);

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

                maps[z, x, iGrass] += wGrass;
                maps[z, x, iRock] += wRock;
                maps[z, x, iSnow] += wSnow;
                maps[z, x, iSand] += wSand;
            }
        }
        td.SetAlphamaps(0, 0, maps);
        EditorUtility.SetDirty(td);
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
