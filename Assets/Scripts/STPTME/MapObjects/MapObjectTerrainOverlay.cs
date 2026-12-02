using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using CustomTypes;
#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>
/// Editor-only overlay that shows every MapObjectDatabase entry (objects placed through the
/// cell/object path, which live in SPHERE world space) on top of the original FLAT Unity
/// terrains, so both authoring systems can be checked against each other without baking.
///
/// Inverse of the bake projection, step by step:
///   sphere point → closest cube face → gnomonic face-plane (u, v) ∈ [0,1]
///   → inverse face container orientation (the same rotation/mirror MeshSaver bakes with)
///   → container-normalized (wx, wz) → flat world XZ via that face's terrain grid
///   → Y = terrain base Y + radial height above the sphere (terrain heights are baked 1:1 in metres).
/// Orientation and scale are carried through the local Jacobian of that mapping, so an
/// object's footprint on the flat terrain matches what it covers on the sphere (including
/// the gnomonic stretch toward face edges, which the flat terrain itself also has).
///
/// Size matches runtime spawning: prefab root scale × deterministic size variability
/// (BlotchHash.MapObjectSeed), exactly like ChunkObjectLoader / MapPrefabStreamer.
///
/// Toggle: the "Overlay Enabled" checkbox, or Tools > STPTME > Toggle Map Object Overlay (Shift+Alt+O).
/// </summary>
[ExecuteAlways]
public class MapObjectTerrainOverlay : MonoBehaviour
{
#if UNITY_EDITOR
    public enum OverlayMode { Gizmos = 0, Meshes = 1, Both = 2 }

    [Header("Toggle")]
    [SerializeField] private bool overlayEnabled = true;
    [SerializeField] private OverlayMode mode = OverlayMode.Both;
    [Tooltip("Off = overlay only in edit mode (play mode already shows the real objects on the sphere).")]
    [SerializeField] private bool showInPlayMode = false;

    [Header("Sources (auto-found if empty)")]
    [SerializeField] private MapObjectDatabase database;
    [SerializeField] private MapObjectPrototypeRegistry registry;
    [Tooltip("Index = FaceId: Up, Down, Left, Right, Forward, Back (same order as BlotchOverrideGizmoDrawer and MeshSaver's prefab children).")]
    [SerializeField] private Transform[] faceContainers = new Transform[6];
    [Tooltip("Face rotations/mirrors are read from this MeshSaver so the overlay inverts exactly what the bake does. Empty = FaceContainerOrientations.Get defaults.")]
    [SerializeField] private MeshSaver meshSaver;

    [Header("Placement")]
    [Tooltip("Off (faithful): Y comes from the object's radial height above the sphere, i.e. where it really sits. " +
             "On: TerrainSurface objects are dropped onto the CURRENT flat terrain height (useful after re-sculpting).")]
    [SerializeField] private bool snapTerrainSurfaceToFlatHeight = false;

    [Header("Filtering")]
    [Tooltip("Registry prototype indices to show. Empty = all.")]
    [SerializeField] private List<int> prototypeFilter = new List<int>();

    [Header("Distances (from the scene camera)")]
    [SerializeField, Min(0f)] private float gizmoDistance = 800f;
    [SerializeField, Min(0f)] private float meshDistance = 300f;
    [SerializeField, Min(0)] private int maxMeshObjects = 4000;
    [SerializeField, Min(0f)] private float labelDistance = 40f;

    [Header("Look")]
    [Tooltip("Optional. Draws every preview mesh with this material instead of the prefab's own (e.g. a flat tint to tell overlay objects apart).")]
    [SerializeField] private Material meshMaterialOverride;
    [SerializeField, Range(0f, 1f)] private float gizmoAlpha = 0.9f;
    [SerializeField, Range(8, 32)] private int footprintSegments = 16;

    // ───────────────────────────── cached data ─────────────────────────────

    private struct FaceFrame
    {
        public bool valid;
        public FaceContainerOrientation orientation;
        public float minX, minZ, baseY, span;
        public Terrain[] terrains;
    }

    private struct Item
    {
        public ulong id;
        public int proto;
        public Matrix4x4 matrix;   // flat-space object matrix (rotation + scale + mapping Jacobian)
        public Vector3 position;
    }

    private class ProtoVisual
    {
        public readonly List<Mesh> meshes = new List<Mesh>();
        public readonly List<Material[]> materials = new List<Material[]>();
        public readonly List<Matrix4x4> local = new List<Matrix4x4>();
        public Bounds bounds = new Bounds(Vector3.zero, Vector3.one);
        public Color color;
        public string name;
    }

    private readonly FaceFrame[] _frames = new FaceFrame[6];
    private readonly List<Item> _items = new List<Item>();
    private readonly Dictionary<int, ProtoVisual> _visuals = new Dictionary<int, ProtoVisual>();
    private bool _built;
    private int _builtVersion = int.MinValue;
    private int _builtCount = -1;
    private int _skippedNoFace;

    private Vector3 _sphereCenter;
    private float _sphereRadius, _faceWorldSize;

    private Vector3[] _lineBuffer = new Vector3[0];
    private Vector3 _lastLineCam = new Vector3(float.NaN, 0, 0);
    private bool _linesDirty = true;

    private static MapObjectTerrainOverlay _active;

    // ───────────────────────────── lifecycle ─────────────────────────────

    private void OnEnable()
    {
        _active = this;
        SceneView.duringSceneGui += OnSceneGUI;
        RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
        Camera.onPreCull += OnCameraPreCull; // built-in pipeline fallback (not invoked under URP)
        MarkDirty();
    }

    private void OnDisable()
    {
        SceneView.duringSceneGui -= OnSceneGUI;
        RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
        Camera.onPreCull -= OnCameraPreCull;
        if (_active == this) _active = null;
    }

    private void OnValidate() => MarkDirty();

    private void MarkDirty()
    {
        _built = false;
        _linesDirty = true;
    }

    [MenuItem("Tools/STPTME/Toggle Map Object Overlay #&o")]
    private static void ToggleFromMenu()
    {
        var overlay = _active != null ? _active : FindFirstObjectByType<MapObjectTerrainOverlay>();
        if (overlay == null)
        {
            Debug.LogWarning("[MapObjectTerrainOverlay] No MapObjectTerrainOverlay in the open scene(s). Add the component to any GameObject in the flat-terrain scene.");
            return;
        }
        Undo.RecordObject(overlay, "Toggle Map Object Overlay");
        overlay.overlayEnabled = !overlay.overlayEnabled;
        EditorUtility.SetDirty(overlay);
        SceneView.RepaintAll();
    }

    [ContextMenu("Rebuild Overlay")]
    public void RebuildNow()
    {
        MarkDirty();
        EnsureBuilt();
        Debug.Log($"[MapObjectTerrainOverlay] {_items.Count} objects mapped to flat terrains" +
                  (_skippedNoFace > 0 ? $", {_skippedNoFace} skipped (their face container isn't assigned / has no terrains)." : "."));
        SceneView.RepaintAll();
    }

    private bool ShouldDraw()
    {
        if (!overlayEnabled) return false;
        if (EditorApplication.isPlayingOrWillChangePlaymode && !showInPlayMode) return false;
        return true;
    }

    // ───────────────────────────── building ─────────────────────────────

    private void AutoFindSources()
    {
        if (database == null) database = FindAsset<MapObjectDatabase>();
        if (registry == null) registry = FindAsset<MapObjectPrototypeRegistry>();
        if (meshSaver == null) meshSaver = FindFirstObjectByType<MeshSaver>();
    }

    private static T FindAsset<T>() where T : Object
    {
        string[] guids = AssetDatabase.FindAssets("t:" + typeof(T).Name);
        return guids.Length > 0 ? AssetDatabase.LoadAssetAtPath<T>(AssetDatabase.GUIDToAssetPath(guids[0])) : null;
    }

    private void EnsureBuilt()
    {
        AutoFindSources();
        if (database == null) return;

        // Live edits from the placement tools bump Version; Count catches domain-reload resets
        // (Version isn't serialized and restarts at 0).
        if (_built && _builtVersion == database.Version && _builtCount == database.Count) return;

        var settings = TerrainManagementSettings.Instance;
        if (settings == null) return;
        _sphereCenter = settings.sphereCenter;
        _sphereRadius = settings.sphereRadius;
        _faceWorldSize = settings.faceWorldSize;

        for (int f = 0; f < 6; f++) _frames[f] = BuildFrame(f);

        _items.Clear();
        _skippedNoFace = 0;
        var filter = prototypeFilter != null && prototypeFilter.Count > 0 ? new HashSet<int>(prototypeFilter) : null;

        foreach (var e in database.All)
        {
            if (filter != null && !filter.Contains(e.prototypeIndex)) continue;

            FaceId face = FaceIdUtility.GetClosestFace(e.worldPosition, _sphereCenter);
            if (!_frames[(int)face].valid) { _skippedNoFace++; continue; }

            _items.Add(new Item
            {
                id = e.id,
                proto = e.prototypeIndex,
                matrix = BuildFlatMatrix(e, face, out Vector3 flatPos),
                position = flatPos
            });
        }

        _builtVersion = database.Version;
        _builtCount = database.Count;
        _built = true;
        _linesDirty = true;
    }

    private FaceFrame BuildFrame(int f)
    {
        var frame = new FaceFrame();
        if (faceContainers == null || f >= faceContainers.Length || faceContainers[f] == null) return frame;

        var list = new List<Terrain>();
        foreach (var t in faceContainers[f].GetComponentsInChildren<Terrain>())
            if (t != null && t.terrainData != null) list.Add(t);
        if (list.Count == 0) return frame;

        int n = Mathf.RoundToInt(Mathf.Sqrt(list.Count));
        if (n * n != list.Count)
        {
            Debug.LogWarning($"[MapObjectTerrainOverlay] Face {(FaceId)f}: {list.Count} terrains isn't a square grid; skipping this face.");
            return frame;
        }

        float ts = list[0].terrainData.size.x;
        float minX = float.MaxValue, minZ = float.MaxValue;
        foreach (var t in list)
        {
            Vector3 p = t.GetPosition();
            minX = Mathf.Min(minX, p.x);
            minZ = Mathf.Min(minZ, p.z);
        }

        frame.valid = true;
        frame.orientation = ReadOrientation((FaceId)f);
        frame.minX = minX;
        frame.minZ = minZ;
        frame.baseY = list[0].GetPosition().y;
        frame.span = n * ts;
        frame.terrains = list.ToArray();
        return frame;
    }

    /// <summary>Reads the exact rotation + mirror MeshSaver bakes this face with (its fields are
    /// private serialized, so read through SerializedObject — MeshSaver itself stays untouched).</summary>
    private FaceContainerOrientation ReadOrientation(FaceId face)
    {
        if (meshSaver == null) return FaceContainerOrientations.Get(face);

        string prefix = face switch
        {
            FaceId.Up => "upFace",
            FaceId.Down => "downFace",
            FaceId.Left => "leftFace",
            FaceId.Right => "rightFace",
            FaceId.Forward => "forwardFace",
            _ => "backFace",
        };
        var so = new SerializedObject(meshSaver);
        var rot = so.FindProperty(prefix + "Rotation");
        var mir = so.FindProperty(prefix + "Mirror");
        if (rot == null || mir == null) return FaceContainerOrientations.Get(face);
        return FaceContainerOrientations.Compose((FaceContainerRotation)rot.intValue, (FaceContainerMirror)mir.intValue);
    }

    // ───────────────────────────── the inverse projection ─────────────────────────────

    /// <summary>Inverse of FaceContainerOrientations.NormalizedWorldToPlane (same table as GridPlaneToWorld).</summary>
    private static void PlaneToContainerNormalized(FaceContainerOrientation o, float u, float v, out float wx, out float wz)
    {
        switch (o)
        {
            case FaceContainerOrientation.Identity:       wx = u;      wz = v;      break;
            case FaceContainerOrientation.Rot180:         wx = 1f - u; wz = 1f - v; break;
            case FaceContainerOrientation.RotCW:          wx = 1f - v; wz = u;      break;
            case FaceContainerOrientation.RotCCW:         wx = v;      wz = 1f - u; break;
            case FaceContainerOrientation.MirrorX:        wx = 1f - u; wz = v;      break;
            case FaceContainerOrientation.MirrorY:        wx = u;      wz = 1f - v; break;
            case FaceContainerOrientation.MirrorDiag:     wx = v;      wz = u;      break;
            case FaceContainerOrientation.MirrorAntiDiag: wx = 1f - v; wz = 1f - u; break;
            default:                                      wx = u;      wz = v;      break;
        }
    }

    /// <summary>Sphere world point → flat terrain world point, for a fixed face (no bounds
    /// check, so the finite-difference Jacobian stays smooth right at face edges).
    /// Same math as FaceIdUtility.TryProjectWorldPointToFacePlane.</summary>
    private Vector3 SphereToFlat(Vector3 p, FaceId face)
    {
        ref FaceFrame fr = ref _frames[(int)face];
        Vector3 d = p - _sphereCenter;
        float radial = d.magnitude;
        Vector3 dir = d / Mathf.Max(radial, 1e-6f);

        FaceIdUtility.GetFaceAxes(face, out Vector3 localUp, out Vector3 axisA, out Vector3 axisB);
        float upDot = Mathf.Max(Vector3.Dot(dir, localUp), 1e-5f);
        Vector3 offset = dir / upDot - localUp;
        float u = 0.5f + CubeProjection.CubeToFactor(Vector3.Dot(offset, axisA)) * 0.5f;
        float v = 0.5f + CubeProjection.CubeToFactor(Vector3.Dot(offset, axisB)) * 0.5f;

        PlaneToContainerNormalized(fr.orientation, u, v, out float wx, out float wz);
        return new Vector3(fr.minX + wx * fr.span, fr.baseY + (radial - _sphereRadius), fr.minZ + wz * fr.span);
    }

    private Matrix4x4 BuildFlatMatrix(MapObjectDatabase.MapObjectEntry e, FaceId face, out Vector3 flatPos)
    {
        Vector3 p = e.worldPosition;
        Vector3 origin = SphereToFlat(p, face);

        // Runtime scale (ChunkObjectLoader → MapPrefabStreamer.SpawnObject): prefab root scale ×
        // seeded size variability (x = height, y = width). entry.localScale isn't used at runtime.
        Vector3 scale = Vector3.one;
        var entry = registry != null ? registry.GetEntry(e.prototypeIndex) : null;
        if (entry != null)
        {
            Vector3 baseScale = entry.sourcePrefab != null ? entry.sourcePrefab.transform.localScale : Vector3.one;
            Vector2 s = entry.sizeVariability != null
                ? entry.sizeVariability.ComputeSizeScalesCPU(BlotchHash.SizeSeed(BlotchHash.MapObjectSeed(p, e.prototypeIndex)))
                : Vector2.one;
            scale = new Vector3(baseScale.x * s.y, baseScale.y * s.x, baseScale.z * s.y);
        }

        // Local Jacobian of the sphere→flat map applied to the object's scaled axes.
        const float eps = 0.5f;
        Quaternion r = e.worldRotation;
        Vector3 cx = (SphereToFlat(p + r * Vector3.right * eps, face) - origin) / eps * scale.x;
        Vector3 cy = (SphereToFlat(p + r * Vector3.up * eps, face) - origin) / eps * scale.y;
        Vector3 cz = (SphereToFlat(p + r * Vector3.forward * eps, face) - origin) / eps * scale.z;

        flatPos = origin;
        if (snapTerrainSurfaceToFlatHeight && e.anchorMode == MapObjectDatabase.AnchorMode.TerrainSurface)
        {
            Terrain t = FindTerrainAt(face, origin);
            if (t != null) flatPos.y = t.SampleHeight(origin) + t.GetPosition().y;
        }

        var m = Matrix4x4.identity;
        m.SetColumn(0, new Vector4(cx.x, cx.y, cx.z, 0f));
        m.SetColumn(1, new Vector4(cy.x, cy.y, cy.z, 0f));
        m.SetColumn(2, new Vector4(cz.x, cz.y, cz.z, 0f));
        m.SetColumn(3, new Vector4(flatPos.x, flatPos.y, flatPos.z, 1f));
        return m;
    }

    private Terrain FindTerrainAt(FaceId face, Vector3 flat)
    {
        var terrains = _frames[(int)face].terrains;
        if (terrains == null) return null;
        foreach (var t in terrains)
        {
            Vector3 p = t.GetPosition();
            Vector3 s = t.terrainData.size;
            if (flat.x >= p.x && flat.x <= p.x + s.x && flat.z >= p.z && flat.z <= p.z + s.z) return t;
        }
        return null;
    }

    // ───────────────────────────── prototype visuals ─────────────────────────────

    private ProtoVisual GetVisual(int proto)
    {
        if (_visuals.TryGetValue(proto, out var vis)) return vis;

        vis = new ProtoVisual();
        vis.color = Color.HSVToRGB((proto * 0.618034f) % 1f, 0.75f, 1f);
        var entry = registry != null ? registry.GetEntry(proto) : null;
        vis.name = entry != null ? entry.name : $"proto {proto}";

        bool any = false;
        Bounds b = default;

        void Add(Mesh mesh, Material[] mats, Matrix4x4 local)
        {
            if (mesh == null) return;
            vis.meshes.Add(mesh);
            vis.materials.Add(mats ?? new Material[0]);
            vis.local.Add(local);
            Bounds mb = mesh.bounds;
            for (int i = 0; i < 8; i++)
            {
                Vector3 c = mb.center + Vector3.Scale(mb.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                Vector3 w = local.MultiplyPoint3x4(c);
                if (!any) { b = new Bounds(w, Vector3.zero); any = true; }
                else b.Encapsulate(w);
            }
        }

        if (entry != null && entry.sourcePrefab != null)
        {
            // LOD0 only, renderer transforms relative to the prefab root WITHOUT the root's own
            // scale (that's already in the item matrix, as at runtime).
            GameObject root = entry.sourcePrefab;
            Matrix4x4 rootInv = root.transform.worldToLocalMatrix;
            Renderer[] renderers;
            var lodGroup = root.GetComponentInChildren<LODGroup>();
            if (lodGroup != null && lodGroup.lodCount > 0) renderers = lodGroup.GetLODs()[0].renderers;
            else renderers = root.GetComponentsInChildren<MeshRenderer>();

            foreach (var rend in renderers)
            {
                if (!(rend is MeshRenderer mr)) continue;
                var mf = mr.GetComponent<MeshFilter>();
                if (mf == null) continue;
                Add(mf.sharedMesh, mr.sharedMaterials, rootInv * mr.transform.localToWorldMatrix);
            }
        }

        if (!any && entry != null && entry.lodMeshes != null && entry.lodMeshes.Length > 0)
        {
            Material[] mats = entry.submeshMaterialsPerLOD != null && entry.submeshMaterialsPerLOD.Length > 0
                ? entry.submeshMaterialsPerLOD[0]?.submeshMaterials : null;
            Add(entry.lodMeshes[0], mats, Matrix4x4.identity);
        }

        if (any) vis.bounds = b;
        _visuals[proto] = vis;
        return vis;
    }

    // ───────────────────────────── mesh preview ─────────────────────────────

    private void OnBeginCameraRendering(ScriptableRenderContext ctx, Camera cam) => DrawMeshesFor(cam);
    private void OnCameraPreCull(Camera cam) => DrawMeshesFor(cam);

    private void DrawMeshesFor(Camera cam)
    {
        if (cam == null || cam.cameraType != CameraType.SceneView) return;
        if (!ShouldDraw() || mode == OverlayMode.Gizmos) return;
        EnsureBuilt();
        if (_items.Count == 0) return;

        Vector3 camPos = cam.transform.position;
        float maxSq = meshDistance * meshDistance;
        int drawn = 0;

        for (int i = 0; i < _items.Count && drawn < maxMeshObjects; i++)
        {
            var it = _items[i];
            if ((it.position - camPos).sqrMagnitude > maxSq) continue;

            var vis = GetVisual(it.proto);
            for (int m = 0; m < vis.meshes.Count; m++)
            {
                Mesh mesh = vis.meshes[m];
                Matrix4x4 mat = it.matrix * vis.local[m];
                Material[] mats = vis.materials[m];
                for (int sub = 0; sub < mesh.subMeshCount; sub++)
                {
                    Material material = meshMaterialOverride != null ? meshMaterialOverride
                        : (mats.Length > 0 ? mats[Mathf.Min(sub, mats.Length - 1)] : null);
                    if (material == null) continue;
                    Graphics.DrawMesh(mesh, mat, material, gameObject.layer, cam, sub, null,
                        ShadowCastingMode.Off, false);
                }
            }
            drawn++;
        }
    }

    // ───────────────────────────── gizmos ─────────────────────────────

    private void OnSceneGUI(SceneView view)
    {
        if (!ShouldDraw() || mode == OverlayMode.Meshes) return;
        if (Event.current.type != EventType.Repaint) return;

        EnsureBuilt();
        if (_items.Count == 0) return;

        Vector3 camPos = view.camera.transform.position;
        if (_linesDirty || (camPos - _lastLineCam).sqrMagnitude > 4f || float.IsNaN(_lastLineCam.x))
        {
            RebuildLines(camPos);
            _lastLineCam = camPos;
            _linesDirty = false;
        }

        // Lines are grouped per prototype colour.
        var prevZ = Handles.zTest;
        Handles.zTest = CompareFunction.LessEqual;
        int offset = 0;
        foreach (var run in _lineRuns)
        {
            Color c = run.color; c.a = gizmoAlpha;
            Handles.color = c;
            if (run.count > 0)
            {
                if (_runBuffer.Length != run.count) _runBuffer = new Vector3[run.count];
                System.Array.Copy(_lineBuffer, offset, _runBuffer, 0, run.count);
                Handles.DrawLines(_runBuffer);
            }
            offset += run.count;
        }
        Handles.zTest = prevZ;

        if (labelDistance > 0f)
        {
            float lsq = labelDistance * labelDistance;
            int labels = 0;
            Handles.color = Color.white;
            foreach (var it in _items)
            {
                if ((it.position - camPos).sqrMagnitude > lsq) continue;
                var vis = GetVisual(it.proto);
                Handles.Label(it.matrix.MultiplyPoint3x4(new Vector3(0f, vis.bounds.max.y, 0f)),
                    $"{vis.name} [{it.proto}] #{it.id}", EditorStyles.miniLabel);
                if (++labels >= 200) break;
            }
        }
    }

    private struct LineRun { public Color color; public int count; }
    private readonly List<LineRun> _lineRuns = new List<LineRun>();
    private Vector3[] _runBuffer = new Vector3[0];

    /// <summary>Per object: footprint ellipse (prefab LOD0 XZ bounds through the item matrix),
    /// a stalk to the top of the bounds, and a forward tick — grouped by prototype colour.</summary>
    private void RebuildLines(Vector3 camPos)
    {
        float maxSq = gizmoDistance * gizmoDistance;
        var byProto = new Dictionary<int, List<int>>();
        for (int i = 0; i < _items.Count; i++)
        {
            if ((_items[i].position - camPos).sqrMagnitude > maxSq) continue;
            int p = _items[i].proto;
            if (!byProto.TryGetValue(p, out var l)) { l = new List<int>(); byProto[p] = l; }
            l.Add(i);
        }

        int seg = footprintSegments;
        int perItem = seg * 2 + 4;
        int total = 0;
        foreach (var kv in byProto) total += kv.Value.Count * perItem;
        if (_lineBuffer.Length < total) _lineBuffer = new Vector3[total];

        _lineRuns.Clear();
        int w = 0;
        foreach (var kv in byProto)
        {
            var vis = GetVisual(kv.Key);
            Bounds b = vis.bounds;
            float rx = Mathf.Max(b.extents.x, 0.25f), rz = Mathf.Max(b.extents.z, 0.25f);
            Vector3 c0 = new Vector3(b.center.x, b.min.y, b.center.z);
            int start = w;

            foreach (int idx in kv.Value)
            {
                Matrix4x4 m = _items[idx].matrix;
                Vector3 prev = m.MultiplyPoint3x4(c0 + new Vector3(rx, 0f, 0f));
                for (int s = 1; s <= seg; s++)
                {
                    float a = s / (float)seg * Mathf.PI * 2f;
                    Vector3 cur = m.MultiplyPoint3x4(c0 + new Vector3(Mathf.Cos(a) * rx, 0f, Mathf.Sin(a) * rz));
                    _lineBuffer[w++] = prev;
                    _lineBuffer[w++] = cur;
                    prev = cur;
                }
                Vector3 basePt = m.MultiplyPoint3x4(c0);
                _lineBuffer[w++] = basePt;
                _lineBuffer[w++] = m.MultiplyPoint3x4(new Vector3(b.center.x, b.max.y, b.center.z));
                _lineBuffer[w++] = basePt;
                _lineBuffer[w++] = m.MultiplyPoint3x4(c0 + new Vector3(0f, 0f, rz * 1.5f));
            }
            _lineRuns.Add(new LineRun { color = vis.color, count = w - start });
        }
    }
#endif
}
