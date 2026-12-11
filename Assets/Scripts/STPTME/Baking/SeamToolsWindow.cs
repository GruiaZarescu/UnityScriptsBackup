#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Seam Tools: check how well the two sides of each face seam (the lettered edges drawn by
/// CubeSphereAuthoring) agree in height, and repair them. Match = both sides made equal at the
/// seam, with the correction faded over a band so no step appears beside it.
/// </summary>
public class SeamToolsWindow : EditorWindow
{
    [MenuItem("Tools/STPTME/Seam Tools")]
    private static void Open() => GetWindow<SeamToolsWindow>("Seam Tools");

    private const string P = "STPTME.SeamTools.";
    private CubeSphereAuthoring.SeamMatchMode Mode
    {
        get => (CubeSphereAuthoring.SeamMatchMode)EditorPrefs.GetInt(P + "mode", 0);
        set => EditorPrefs.SetInt(P + "mode", (int)value);
    }
    private float Band { get => EditorPrefs.GetFloat(P + "band", 30f); set => EditorPrefs.SetFloat(P + "band", Mathf.Max(0f, value)); }
    private float Tolerance { get => EditorPrefs.GetFloat(P + "tol", 0.05f); set => EditorPrefs.SetFloat(P + "tol", Mathf.Max(0f, value)); }

    private readonly Dictionary<int, CubeSphereAuthoring.SeamReport> _reports = new Dictionary<int, CubeSphereAuthoring.SeamReport>();
    private Vector2 _scroll;
    private string _status = "";

    private static CubeSphereAuthoring Authoring() => FindFirstObjectByType<CubeSphereAuthoring>();

    private void OnGUI()
    {
        var a = Authoring();
        if (a == null || a.Seams == null)
        {
            EditorGUILayout.HelpBox("Needs a CubeSphereAuthoring with the 6 face containers in the open scene.", MessageType.Warning);
            return;
        }
        var seams = a.Seams;

        Mode = (CubeSphereAuthoring.SeamMatchMode)EditorGUILayout.EnumPopup(new GUIContent("Match mode",
            "Average: both sides move half way (default).\nKeep Side A / B: that side stays, the other is pulled onto it " +
            "(use when you edited one side on purpose). Side A = the first face listed."), Mode);
        Band = EditorGUILayout.FloatField(new GUIContent("Blend band (m)",
            "The correction is full at the seam and fades to nothing this far in on each side. 0 = seam pixels only."), Band);
        Tolerance = EditorGUILayout.FloatField(new GUIContent("OK below (m)", "Differences under this count as matched."), Tolerance);

        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("Check all")) { for (int i = 0; i < seams.Count; i++) Check(a, i); }
            if (GUILayout.Button("Match all broken"))
            {
                int fixedCount = 0;
                for (int pass = 0; pass < 2; pass++)              // 2nd pass settles cube corners shared by 3 seams
                    for (int i = 0; i < seams.Count; i++)
                    {
                        if (!Check(a, i) || _reports[i].maxDiff <= Tolerance) continue;
                        if (a.MatchSeam(i, Mode, Band) < 0) { _status = "Cancelled."; GUIUtility.ExitGUI(); }
                        if (pass == 0) fixedCount++;
                        Check(a, i);
                    }
                _status = $"Matched {fixedCount} seam(s).";
            }
        }

        EditorGUILayout.Space();
        _scroll = EditorGUILayout.BeginScrollView(_scroll);
        for (int i = 0; i < seams.Count; i++)
        {
            var s = seams[i];
            using (new EditorGUILayout.HorizontalScope(EditorStyles.helpBox))
            {
                GUILayout.Label(CubeSphereAuthoring.SeamName(s.index), EditorStyles.boldLabel, GUILayout.Width(18));
                GUILayout.Label($"{(FaceId)s.faceA} {CubeSphereAuthoring.SideLabel(s.sideA)} ↔ {(FaceId)s.faceB} {CubeSphereAuthoring.SideLabel(s.sideB)}" +
                                (s.adjacentInFlat ? "  (touching)" : ""), GUILayout.MinWidth(220));
                string res = "—";
                var col = GUI.color;
                if (_reports.TryGetValue(i, out var r))
                {
                    bool ok = r.maxDiff <= Tolerance;
                    GUI.color = ok ? new Color(0.6f, 1f, 0.6f) : new Color(1f, 0.6f, 0.5f);
                    res = ok ? $"OK (max {r.maxDiff:F3} m)" : $"max {r.maxDiff:F2} m · mean {r.meanDiff:F2} m";
                }
                GUILayout.Label(res, GUILayout.Width(190));
                GUI.color = col;
                if (GUILayout.Button("Check", GUILayout.Width(50))) Check(a, i);
                using (new EditorGUI.DisabledScope(!_reports.ContainsKey(i)))
                    if (GUILayout.Button(new GUIContent("Go", "Frame the worst spot."), GUILayout.Width(30)) && SceneView.lastActiveSceneView != null)
                        SceneView.lastActiveSceneView.LookAt(a.SeamPointFlat(i, _reports[i].worstT));
                if (GUILayout.Button("Match", GUILayout.Width(52)))
                {
                    int n = a.MatchSeam(i, Mode, Band);
                    _status = n < 0 ? "Cancelled." : $"Seam {CubeSphereAuthoring.SeamName(s.index)}: {n} terrain(s) updated.";
                    Check(a, i);
                }
            }
        }
        EditorGUILayout.EndScrollView();
        if (!string.IsNullOrEmpty(_status)) EditorGUILayout.HelpBox(_status, MessageType.None);
        EditorGUILayout.HelpBox("Letters match the seam labels drawn on the terrain (CubeSphereAuthoring). " +
                                "Matching is undoable when it touches 12 terrains or fewer.", MessageType.None);
    }

    private bool Check(CubeSphereAuthoring a, int i)
    {
        if (!a.CheckSeam(i, out var r)) { _reports.Remove(i); return false; }
        _reports[i] = r;
        return true;
    }
}
#endif
