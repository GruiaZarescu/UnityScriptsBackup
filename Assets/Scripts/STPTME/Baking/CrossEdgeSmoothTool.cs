#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.TerrainTools;
using UnityEngine;

/// <summary>
/// "Cross-Edge Smooth (Sphere)" in the terrain tool list (Paint Terrain ▸ dropdown). A smooth
/// brush that works on the PLANET surface: heights are gathered from every face under the brush,
/// blurred, and written back to all of them, so smoothing over a face seam or a cube corner keeps
/// both sides joined. Brush Size = diameter (m), Opacity = strength per dab, drag to paint.
/// Needs CubeSphereAuthoring in the scene. Seam repair: Tools/STPTME/Seam Tools.
/// </summary>
public class CrossEdgeSmoothTool : TerrainPaintTool<CrossEdgeSmoothTool>
{
    private const string Prefs = "STPTME.CrossEdgeSmooth.";
    private float _blur = -1f;
    private readonly HashSet<Terrain> _stroke = new HashSet<Terrain>();

    public override string GetName() => "Cross-Edge Smooth (Sphere)";

    public override string GetDescription() =>
        "Smooths heights on the planet surface, across face seams and cube corners. " +
        "Brush Size = diameter in metres, Opacity = strength. Drag to smooth.";

    private float Blur
    {
        get { if (_blur < 0f) _blur = EditorPrefs.GetFloat(Prefs + "blur", 8f); return _blur; }
        set { _blur = Mathf.Max(0.5f, value); EditorPrefs.SetFloat(Prefs + "blur", _blur); }
    }

    private static CubeSphereAuthoring FindAuthoring() => Object.FindFirstObjectByType<CubeSphereAuthoring>();

    public override void OnInspectorGUI(Terrain terrain, IOnInspectorGUI editContext)
    {
        if (FindAuthoring() == null)
            EditorGUILayout.HelpBox("Add a CubeSphereAuthoring component to the scene (with the 6 face containers).", MessageType.Warning);
        Blur = EditorGUILayout.FloatField(new GUIContent("Smoothing distance (m)",
            "How far heights are averaged. Small = removes bumps, keeps shape. Large = flattens broadly."), Blur);
        EditorGUILayout.HelpBox("Seams: check / repair them in Tools/STPTME/Seam Tools.", MessageType.None);
        EditorGUILayout.Space();
        editContext.ShowBrushesGUI(5, BrushGUIEditFlags.Size | BrushGUIEditFlags.Opacity);
    }

    public override void OnSceneGUI(Terrain terrain, IOnSceneGUI editContext)
    {
        Event e = Event.current;
        if ((e.type == EventType.MouseUp || e.type == EventType.MouseLeaveWindow) && _stroke.Count > 0)
            CubeSphereAuthoring.FinishStroke(_stroke);
        if (e.type == EventType.MouseMove) SceneView.RepaintAll();
        if (e.type != EventType.Repaint || !editContext.hitValidTerrain) return;

        var authoring = FindAuthoring();
        if (authoring == null) return;
        authoring.DrawStampPreviewAtFlat(editContext.raycastHit.point, new CubeSphereAuthoring.StampSettings
        {
            size = editContext.brushSize, circular = true, strength = 1f, height = 0f,
            mode = CubeSphereAuthoring.StampMode.Add,
        });
    }

    public override bool OnPaint(Terrain terrain, IOnPaint editContext)
    {
        var authoring = FindAuthoring();
        if (authoring == null) return true;
        var atlas = authoring.GetAtlas();
        if (atlas == null) return true;

        if (Event.current != null && Event.current.type == EventType.MouseDown)
        {
            if (_stroke.Count > 0) CubeSphereAuthoring.FinishStroke(_stroke);
            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName("Cross-Edge Smooth");
        }

        Vector3 tp = terrain.GetPosition();
        Vector3 size = terrain.terrainData.size;
        var flat = new Vector3(tp.x + editContext.uv.x * size.x, tp.y, tp.z + editContext.uv.y * size.z);
        if (!atlas.TryFlatToDir(flat, out _, out Vector3 n)) return true;

        // Opacity → per-dab strength (dabs come every few pixels of mouse travel, so keep each gentle).
        float strength = Mathf.Clamp01(editContext.brushStrength) * 0.5f;
        authoring.SmoothAtDir(n, editContext.brushSize * 0.5f, Blur, strength, _stroke);
        return true;    // handled entirely here
    }
}
#endif
