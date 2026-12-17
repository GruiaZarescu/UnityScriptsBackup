#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Tools > STPTME > Placement Counter: how many of a hand-placed prototype exist vs the goal
/// (Cairn_01 72, Rock_Arch_01 16 by default; add any registry name), and where they are.
/// Counts both ways of placing: terrain-painted instances (every open terrain, shared TerrainData counted once)
/// and Map Object Database entries (Simple Placement Tool). Click Count after placing.
/// Find: ◀ / ▶ step through a prototype's instances, "List" shows them all; each jump frames the Scene view on the
/// instance and marks it with a ring (the ring stays until the next jump or the window closes).
/// </summary>
public class PlacementCounterWindow : EditorWindow
{
    private class Hit { public Vector3 pos; public string where; }

    [System.Serializable] private class Row
    {
        public string name; public int goal; public int terrain = -1, database = -1;
        [System.NonSerialized] public List<Hit> hits;
        [System.NonSerialized] public int cursor = -1;
        [System.NonSerialized] public bool showList;
    }

    private const string PrefsKey = "STPTME.PlacementCounter.Rows";
    private List<Row> rows;
    private string status = "";
    private Vector2 scroll;
    private Vector3? marker;
    private string markerLabel;
    private float markerSize = 3f;

    [MenuItem("Tools/STPTME/Placement Counter")]
    private static void Open() => GetWindow<PlacementCounterWindow>("Placement Counter");

    private void OnEnable()
    {
        rows = new List<Row>();
        string s = EditorPrefs.GetString(PrefsKey, "Cairn_01=72;Rock_Arch_01=16");
        foreach (var part in s.Split(';'))
        {
            var kv = part.Split('=');
            if (kv.Length == 2 && int.TryParse(kv[1], out int g)) rows.Add(new Row { name = kv[0], goal = g });
        }
        SceneView.duringSceneGui += DrawMarker;
    }

    private void OnDisable() => SceneView.duringSceneGui -= DrawMarker;

    private void Save()
    {
        var parts = new List<string>();
        foreach (var r in rows) if (!string.IsNullOrEmpty(r.name)) parts.Add(r.name + "=" + r.goal);
        EditorPrefs.SetString(PrefsKey, string.Join(";", parts));
    }

    private void OnGUI()
    {
        EditorGUILayout.HelpBox("Counts terrain-painted instances in the open scene's terrains plus Map Object Database entries. " +
                                "◀ / ▶ jump the Scene view to each instance.", MessageType.None);
        scroll = EditorGUILayout.BeginScrollView(scroll);
        int remove = -1;
        EditorGUI.BeginChangeCheck();
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            EditorGUILayout.BeginHorizontal();
            r.name = EditorGUILayout.TextField(r.name, GUILayout.MinWidth(130));
            r.goal = EditorGUILayout.IntField(r.goal, GUILayout.Width(45));
            int total = (r.terrain < 0 ? 0 : r.terrain) + (r.database < 0 ? 0 : r.database);
            string txt = r.terrain < 0 ? "–" : $"{total} / {r.goal}  (terrain {r.terrain}, db {r.database})";
            var style = new GUIStyle(EditorStyles.label);
            if (r.terrain >= 0) style.normal.textColor = total == r.goal ? new Color(0.3f, 0.8f, 0.3f) : total > r.goal ? new Color(0.9f, 0.4f, 0.3f) : style.normal.textColor;
            GUILayout.Label(txt, style, GUILayout.MinWidth(190));

            bool any = r.hits != null && r.hits.Count > 0;
            GUI.enabled = any;
            if (GUILayout.Button("◀", GUILayout.Width(24))) Step(r, -1);
            GUILayout.Label(any ? $"{(r.cursor < 0 ? 0 : r.cursor + 1)}/{r.hits.Count}" : "", GUILayout.Width(50));
            if (GUILayout.Button("▶", GUILayout.Width(24))) Step(r, +1);
            r.showList = GUILayout.Toggle(r.showList, "List", GUI.skin.button, GUILayout.Width(40));
            GUI.enabled = true;
            if (GUILayout.Button("x", GUILayout.Width(22))) remove = i;
            EditorGUILayout.EndHorizontal();

            if (r.showList && any)
            {
                EditorGUI.indentLevel++;
                for (int k = 0; k < r.hits.Count; k++)
                {
                    EditorGUILayout.BeginHorizontal();
                    GUILayout.Space(20);
                    var h = r.hits[k];
                    GUILayout.Label($"{k + 1}. {h.where}   ({h.pos.x:F0}, {h.pos.y:F0}, {h.pos.z:F0})", k == r.cursor ? EditorStyles.boldLabel : EditorStyles.label);
                    if (GUILayout.Button("Go", GUILayout.Width(36))) { r.cursor = k; JumpTo(r); }
                    EditorGUILayout.EndHorizontal();
                }
                EditorGUI.indentLevel--;
            }
        }
        if (remove >= 0) rows.RemoveAt(remove);
        if (GUILayout.Button("+ Add prototype")) rows.Add(new Row { name = "", goal = 1 });
        if (EditorGUI.EndChangeCheck()) Save();
        EditorGUILayout.EndScrollView();

        GUILayout.Space(6);
        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Count", GUILayout.Height(28))) Count();
        GUI.enabled = marker.HasValue;
        if (GUILayout.Button("Clear marker", GUILayout.Height(28), GUILayout.Width(100))) { marker = null; SceneView.RepaintAll(); }
        GUI.enabled = true;
        EditorGUILayout.EndHorizontal();
        markerSize = EditorGUILayout.Slider("Frame size (m)", markerSize, 1f, 60f);
        if (!string.IsNullOrEmpty(status)) EditorGUILayout.LabelField(status, EditorStyles.miniLabel);
    }

    private void Step(Row r, int dir)
    {
        if (r.hits == null || r.hits.Count == 0) return;
        r.cursor = r.cursor < 0 ? (dir > 0 ? 0 : r.hits.Count - 1) : (r.cursor + dir + r.hits.Count) % r.hits.Count;
        JumpTo(r);
    }

    private void JumpTo(Row r)
    {
        var h = r.hits[r.cursor];
        marker = h.pos; markerLabel = $"{r.name} {r.cursor + 1}/{r.hits.Count}";
        var sv = SceneView.lastActiveSceneView;
        if (sv != null) { sv.LookAt(h.pos, sv.rotation, markerSize * 4f); sv.Repaint(); }
        Repaint();
    }

    private void DrawMarker(SceneView sv)
    {
        if (!marker.HasValue) return;
        Vector3 p = marker.Value;
        float s = HandleUtility.GetHandleSize(p);
        Handles.color = new Color(1f, 0.85f, 0.1f, 1f);
        Vector3 up = Vector3.up;   // BakingScene faces are flat; good enough as a marker on any face container
        Handles.DrawWireDisc(p, up, Mathf.Max(markerSize, s * 0.6f), 3f);
        Handles.DrawLine(p, p + up * Mathf.Max(markerSize * 3f, s * 2f), 3f);
        Handles.Label(p + up * Mathf.Max(markerSize * 3f, s * 2f), markerLabel, EditorStyles.whiteBoldLabel);
    }

    private void Count()
    {
        var regGuids = AssetDatabase.FindAssets("t:MapObjectPrototypeRegistry");
        var reg = regGuids.Length > 0 ? AssetDatabase.LoadAssetAtPath<MapObjectPrototypeRegistry>(AssetDatabase.GUIDToAssetPath(regGuids[0])) : null;
        if (reg == null) { status = "No MapObjectPrototypeRegistry found."; return; }

        var regIdx = new Dictionary<string, int>();
        for (int i = 0; i < reg.entries.Length; i++) if (reg.entries[i] != null && !regIdx.ContainsKey(reg.entries[i].name)) regIdx[reg.entries[i].name] = i;

        // which terrain prototypes / registry indices we need positions for
        var wantProto = new Dictionary<int, Row>();
        var wantReg = new Dictionary<int, Row>();
        foreach (var r in rows)
        {
            r.hits = new List<Hit>(); r.cursor = -1; r.terrain = r.database = -1;
            if (!regIdx.TryGetValue(r.name ?? "", out int ri)) continue;
            r.terrain = r.database = 0;
            int tp = reg.entries[ri].unityTerrainPrototypeIndex;
            if (tp >= 0) wantProto[tp] = r;
            wantReg[ri] = r;
        }

        var seen = new HashSet<TerrainData>();
        int terrains = 0;
        foreach (var t in Terrain.activeTerrains)
        {
            var td = t.terrainData;
            if (td == null || !seen.Add(td)) continue;
            terrains++;
            Vector3 tpos = t.GetPosition(), size = td.size;
            foreach (var ti in td.treeInstances)
            {
                if (!wantProto.TryGetValue(ti.prototypeIndex, out var r)) continue;
                r.terrain++;
                r.hits.Add(new Hit { pos = tpos + Vector3.Scale(ti.position, size), where = t.name });
            }
        }

        foreach (var g in AssetDatabase.FindAssets("t:MapObjectDatabase"))
        {
            var db = AssetDatabase.LoadAssetAtPath<MapObjectDatabase>(AssetDatabase.GUIDToAssetPath(g));
            if (db == null) continue;
            foreach (var e in db.All)
            {
                if (!wantReg.TryGetValue(e.prototypeIndex, out var r)) continue;
                r.database++;
                r.hits.Add(new Hit { pos = e.worldPosition, where = "Map Object Database #" + e.id });
            }
        }

        status = $"Counted {terrains} terrains at {System.DateTime.Now:HH:mm:ss}" + (terrains == 0 ? " (open the BakingScene)" : "");
        Repaint();
    }
}
#endif
