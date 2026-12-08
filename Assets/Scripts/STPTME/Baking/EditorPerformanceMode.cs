#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// Editor Performance Mode: cheaper tree rendering while editing, without touching any prefab or asset.
///   - QualitySettings.lodBias lowered (every LOD Group, including terrain trees, switches/culls closer)
///   - Terrain.treeDistance lowered on every terrain in the open scenes
///   - optional: trees & details drawn only on terrains near the Scene view camera
/// The real values are put back automatically before: scene save (and re-applied after), saving project
/// settings, entering Play mode, builds, and quitting. So nothing lowered is ever saved or shipped.
/// Window: Tools/STPTME/Editor Performance Mode. The on/off state is remembered between sessions.
/// </summary>
[InitializeOnLoad]
public static class EditorPerformanceMode
{
    const string P = "STPTME.EditorPerf.";
    public static bool Enabled { get => EditorPrefs.GetBool(P + "on", false); set => EditorPrefs.SetBool(P + "on", value); }
    public static float LodBias { get => EditorPrefs.GetFloat(P + "bias", 0.3f); set => EditorPrefs.SetFloat(P + "bias", value); }
    public static float TreeDistance { get => EditorPrefs.GetFloat(P + "treeDist", 700f); set => EditorPrefs.SetFloat(P + "treeDist", value); }
    public static bool RadiusCulling { get => EditorPrefs.GetBool(P + "radiusOn", false); set => EditorPrefs.SetBool(P + "radiusOn", value); }
    public static float Radius { get => EditorPrefs.GetFloat(P + "radius", 3000f); set => EditorPrefs.SetFloat(P + "radius", value); }

    // originals (bias also kept in EditorPrefs, so a domain reload or crash can't lose it)
    static float OriginalBias { get => EditorPrefs.GetFloat(P + "origBias", -1f); set => EditorPrefs.SetFloat(P + "origBias", value); }
    static readonly Dictionary<Terrain, (float treeDist, bool draw)> originals = new Dictionary<Terrain, (float, bool)>();
    static bool applied;
    static Vector3 lastCamPos = new Vector3(float.MaxValue, 0, 0);

    static EditorPerformanceMode()
    {
        EditorApplication.delayCall += () => { if (Enabled && !EditorApplication.isPlayingOrWillChangePlaymode) Apply(); };
        EditorSceneManager.sceneSaving += (s, p) => RestoreTerrains();
        EditorSceneManager.sceneSaved += s => { if (Enabled) EditorApplication.delayCall += ReapplyIfEnabled; };
        EditorSceneManager.sceneOpened += (s, m) => ReapplyIfEnabled();
        EditorApplication.playModeStateChanged += st =>
        {
            if (st == PlayModeStateChange.ExitingEditMode) Restore();
            else if (st == PlayModeStateChange.EnteredEditMode) ReapplyIfEnabled();
        };
        EditorApplication.quitting += Restore;
        AssemblyReloadEvents.beforeAssemblyReload += Restore;   // static state is lost on reload; re-applied by delayCall
        SceneView.duringSceneGui += OnSceneGUI;
    }

    static void ReapplyIfEnabled() { if (Enabled && !EditorApplication.isPlayingOrWillChangePlaymode) Apply(); }

    public static void Apply()
    {
        // lod bias
        if (!applied || OriginalBias < 0f)
        {
            if (OriginalBias < 0f) OriginalBias = QualitySettings.lodBias;
        }
        QualitySettings.lodBias = LodBias;

        // terrains
        foreach (var t in AllTerrains())
        {
            if (!originals.ContainsKey(t)) originals[t] = (t.treeDistance, t.drawTreesAndFoliage);
            t.treeDistance = Mathf.Min(originals[t].treeDist, TreeDistance);
        }
        applied = true;
        lastCamPos = new Vector3(float.MaxValue, 0, 0);
        UpdateRadius(true);
        SceneView.RepaintAll();
    }

    public static void Restore()
    {
        if (OriginalBias >= 0f) { QualitySettings.lodBias = OriginalBias; OriginalBias = -1f; }
        RestoreTerrains();
        applied = false;
        SceneView.RepaintAll();
    }

    static void RestoreTerrains()
    {
        foreach (var kv in originals)
            if (kv.Key != null) { kv.Key.treeDistance = kv.Value.treeDist; kv.Key.drawTreesAndFoliage = kv.Value.draw; }
        originals.Clear();
    }

    static IEnumerable<Terrain> AllTerrains()
    {
        foreach (var t in Object.FindObjectsByType<Terrain>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (t != null && !EditorUtility.IsPersistent(t)) yield return t;
    }

    static void OnSceneGUI(SceneView sv)
    {
        if (!applied || !RadiusCulling || sv.camera == null) return;
        var pos = sv.camera.transform.position;
        if ((pos - lastCamPos).sqrMagnitude < 200f * 200f) return;   // only re-evaluate after moving 200 m
        lastCamPos = pos;
        UpdateRadius(false);
    }

    static void UpdateRadius(bool force)
    {
        if (!applied) return;
        var cam = SceneView.lastActiveSceneView != null ? SceneView.lastActiveSceneView.camera : null;
        foreach (var kv in originals)
        {
            var t = kv.Key; if (t == null) continue;
            bool draw = kv.Value.draw;
            if (RadiusCulling && cam != null)
            {
                var b = t.terrainData != null ? t.terrainData.bounds : new Bounds();
                b.center += t.transform.position;
                draw &= b.SqrDistance(cam.transform.position) <= Radius * Radius;
            }
            if (t.drawTreesAndFoliage != draw) t.drawTreesAndFoliage = draw;
        }
    }

    // never let a lowered lodBias be written into ProjectSettings/QualitySettings.asset
    public class SaveGuard : AssetModificationProcessor
    {
        static string[] OnWillSaveAssets(string[] paths)
        {
            foreach (var p in paths)
                if (p.Replace('\\', '/').EndsWith("ProjectSettings/QualitySettings.asset") && OriginalBias >= 0f)
                {
                    float bias = OriginalBias;
                    QualitySettings.lodBias = bias;
                    EditorApplication.delayCall += () => { if (Enabled && applied) QualitySettings.lodBias = LodBias; };
                }
            return paths;
        }
    }

    // builds always use the real values
    public class BuildGuard : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        public int callbackOrder => -1000;
        public void OnPreprocessBuild(BuildReport report) => Restore();
        public void OnPostprocessBuild(BuildReport report) => EditorApplication.delayCall += ReapplyIfEnabled;
    }
}

public class EditorPerformanceModeWindow : EditorWindow
{
    [MenuItem("Tools/STPTME/Editor Performance Mode")]
    static void Open() => GetWindow<EditorPerformanceModeWindow>("Editor Perf");

    void OnGUI()
    {
        bool on = EditorPerformanceMode.Enabled;
        var style = new GUIStyle(GUI.skin.button) { fontStyle = FontStyle.Bold, fixedHeight = 34 };
        GUI.backgroundColor = on ? new Color(0.5f, 1f, 0.5f) : Color.white;
        if (GUILayout.Button(on ? "Performance Mode: ON (click to restore real values)" : "Performance Mode: OFF (click to enable)", style))
        {
            EditorPerformanceMode.Enabled = !on;
            if (!on) EditorPerformanceMode.Apply(); else EditorPerformanceMode.Restore();
        }
        GUI.backgroundColor = Color.white;
        EditorGUILayout.Space();

        EditorGUI.BeginChangeCheck();
        float bias = EditorGUILayout.Slider(new GUIContent("LOD Bias while editing",
            "Multiplies every LOD Group's switch/cull distances. 0.3 = everything switches at 30% of its normal distance."),
            EditorPerformanceMode.LodBias, 0.05f, 2f);
        float dist = EditorGUILayout.FloatField(new GUIContent("Terrain Tree Distance (m)",
            "Terrains stop drawing trees beyond this. Only lowers, never raises a terrain's own value."), EditorPerformanceMode.TreeDistance);
        bool rad = EditorGUILayout.Toggle(new GUIContent("Only near Scene camera",
            "Trees & details drawn only on terrains within the radius of the Scene view camera (re-checked every 200 m of camera movement)."),
            EditorPerformanceMode.RadiusCulling);
        float r = EditorPerformanceMode.Radius;
        using (new EditorGUI.DisabledScope(!rad))
            r = EditorGUILayout.FloatField("Radius (m)", r);
        if (EditorGUI.EndChangeCheck())
        {
            EditorPerformanceMode.LodBias = bias;
            EditorPerformanceMode.TreeDistance = Mathf.Max(10f, dist);
            EditorPerformanceMode.RadiusCulling = rad;
            EditorPerformanceMode.Radius = Mathf.Max(100f, r);
            if (EditorPerformanceMode.Enabled) { EditorPerformanceMode.Restore(); EditorPerformanceMode.Apply(); }
        }
        EditorGUILayout.Space();
        EditorGUILayout.HelpBox("Real values are restored automatically before scene saves, project-settings saves, Play mode, builds and quitting, then re-applied. Nothing lowered is saved.", MessageType.Info);
    }
}
#endif
