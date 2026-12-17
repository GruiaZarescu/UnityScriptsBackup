using System.Collections.Generic;
using UnityEngine;
using CustomTypes;
#if UNITY_EDITOR
using UnityEditor;
#endif

[ExecuteAlways]
public class BlotchOverrideGizmoDrawer : MonoBehaviour
{
    [SerializeField] private Transform[] faceContainers = new Transform[6];
    [SerializeField] private BlotchOverrideDatabase database;

    [Header("Distance Tiers")]
    [SerializeField] private float nearDistance = 60f;   // 3D sphere handles, pickable
    [SerializeField] private float mediumDistance = 250f; // batched cross markers

    [Header("Density Color Range")]
    [Tooltip("White at density 0, red at this density and above.")]
    [SerializeField] private float densityColorMax = 30f;
    [SerializeField] private Color defaultPrototypeColor = new Color(0.55f, 0.55f, 0.55f, 0.5f);
    [SerializeField] private Color hoverColor = Color.yellow;
    [SerializeField] private Color selectedColor = new Color(0.2f, 1f, 0.4f);

    [Header("Picking")]
    [SerializeField] private bool enablePicking = false;
    [SerializeField] private float pickMaxDistance = 500f;

    [Header("Placement Defaults")]
    [Tooltip("Radius applied to newly-placed trees, until changed here.")]
    [SerializeField] private float pendingPlacementRadius = 5f;
    [Tooltip("Density applied to newly-placed trees, until changed here.")]
    [SerializeField] private float pendingPlacementDensity = 10f;
    [Tooltip("Height scale applied to newly-placed trees (multiplied on top of the prototype's Size Variability). " +
             "Unity's own Paint Trees height/width is ignored.")]
    [SerializeField] private float pendingPlacementHeight = 1f;
    [Tooltip("Width scale applied to newly-placed trees (multiplied on top of the prototype's Size Variability).")]
    [SerializeField] private float pendingPlacementWidth = 1f;
    [Tooltip("Only auto-register newly placed trees whose prototype index is in this list. " +
             "Leave empty to apply to every newly placed tree.")]
    [SerializeField] private List<int> placementPrototypeFilter = new List<int>();
    private Rect _selectedPanelScreenRect;
    private bool _selectedPanelVisible;

    [Header("Mass Override (draw an enclosing polygon, set every tree inside at once)")]
    [Tooltip("While on, left-click draws polygon points instead of the normal picking/edit " +
             "behavior. The polygon is always treated as CLOSED — the last point connects back " +
             "to the first automatically, so there's no need to click precisely back on your " +
             "starting point.")]
    [SerializeField] private bool massOverrideModeEnabled = false;
    [Tooltip("New radius written to every matching tree inside the polygon.")]
    [SerializeField] private float massOverrideRadius = 0f;
    [Tooltip("New density written to every matching tree inside the polygon.")]
    [SerializeField] private float massOverrideDensity = 1f;
    [Tooltip("New height scale written to every matching tree inside the polygon. 0 = keep each tree's current height.")]
    [SerializeField] private float massOverrideHeight = 0f;
    [Tooltip("New width scale written to every matching tree inside the polygon. 0 = keep each tree's current width.")]
    [SerializeField] private float massOverrideWidth = 0f;

    [Header("Mass Override Filters (only trees passing every enabled filter are changed)")]
    [Tooltip("Only affect trees of the prototype below.")]
    [SerializeField] private bool massFilterByPrototype = true;
    [Tooltip("-1 = match every prototype. Otherwise the registry index to affect.")]
    [SerializeField] private int massOverridePrototypeFilter = -1;
    [Tooltip("Only affect trees whose CURRENT radius (override, or prototype default if none) equals the value below.")]
    [SerializeField] private bool massFilterByRadius = false;
    [SerializeField] private float massFilterRadius = 5f;
    [Tooltip("Only affect trees whose CURRENT density (override, or prototype default if none) equals the value below.")]
    [SerializeField] private bool massFilterByDensity = false;
    [SerializeField] private float massFilterDensity = 1f;
    [Tooltip("How close a tree's current radius/density must be to the filter value to count as equal.")]
    [SerializeField] private float massFilterTolerance = 0.01f;
    private readonly List<Vector3> _massOverridePolygon = new List<Vector3>();

    /// <summary>The polygon currently being drawn in Mass Override mode (world XZ, implicitly
    /// closed). Read by DuplicatedTreeRemoverForEach for its inside-polygon scope.</summary>
    public IReadOnlyList<Vector3> MassOverridePolygon => _massOverridePolygon;

    [Tooltip("Tree thinner (DuplicatedTreeRemoverForEach) used by the T key in Mass Override mode. Auto-found if empty.")]
    // Typed as MonoBehaviour: DuplicatedTreeRemoverForEach is editor-only, and this component is in player builds.
    [SerializeField] private MonoBehaviour treeRemover;

    private struct TerrainCache
    {
        public Terrain terrain;
        public FaceId face;
        public sbyte gridX, gridY;
        public Vector3 boundsCenter;
        public float boundsRadius;
        public Vector3[] treeWorldPos;
        public uint[] treeSeeds;
        public int[] treePrototypeIdx;
        public bool hasAnyOverride;
    }

    private List<TerrainCache> _cache;
    private int[] _cachedTreeCounts;
    // NonSerialized: a script reload restores private fields, but the cache list (non-serializable TerrainCache)
    // comes back null - so the flag must reset with it, or OnSceneGUI loops over a null cache (NRE + GUIClip errors).
    [System.NonSerialized] private bool _cacheBuilt;

    private List<Vector3> _medLines = new List<Vector3>();
    private List<Color> _medLineColors = new List<Color>(); // parallel; Handles.DrawLines has no per-segment color, so medium tier draws per-color-group instead (see below)
    private Vector3 _lastCamPos;
    private bool _linesDirty = true;

    // Near-tier sphere entries rebuilt alongside line batches; drawn/picked in OnSceneGUI.
    private struct SphereEntry { public int terrainIdx; public int treeIdx; public Vector3 pos; public float radius; public Color color; public float height, width; }
    private List<SphereEntry> _nearSpheres = new List<SphereEntry>();

    private int _hoverTerrain = -1, _hoverTree = -1;
    private int _selTerrain = -1, _selTree = -1;

#if UNITY_EDITOR
    private void OnEnable()
    {
        SceneView.duringSceneGui += OnSceneGUI;
        EditorApplication.update += PollForTreeChanges;
    }

    private void OnDisable()
    {
        SceneView.duringSceneGui -= OnSceneGUI;
        EditorApplication.update -= PollForTreeChanges;
    }

    // Unity tree-prototype index -> bake registry index (defaults are keyed by registry index).
    private Dictionary<int, int> _unityToRegistry;

    /// <summary>Uses the same face containers and override database the bake uses
    /// (CubeSphereAuthoring / MeshSaver). A different container order or a different database
    /// asset makes every lookup miss, so the gizmo would show radius 0 / density 0 for trees
    /// the bake reads fine.</summary>
    private void SyncWithBakeSetup()
    {
        var authoring = FindFirstObjectByType<CubeSphereAuthoring>();
        if (authoring != null)
        {
            var p = new SerializedObject(authoring).FindProperty("faceContainers");
            if (p != null && p.isArray && p.arraySize >= 6)
            {
                var bake = new Transform[6];
                bool differs = faceContainers == null || faceContainers.Length < 6;
                for (int f = 0; f < 6; f++)
                {
                    bake[f] = p.GetArrayElementAtIndex(f).objectReferenceValue as Transform;
                    if (!differs && faceContainers[f] != bake[f]) differs = true;
                }
                if (differs && bake[0] != null)
                {
                    var sb = new System.Text.StringBuilder("[BlotchOverrideGizmoDrawer] Face containers differed from CubeSphereAuthoring; now using its order:");
                    for (int f = 0; f < 6; f++)
                    {
                        string mine = faceContainers != null && f < faceContainers.Length && faceContainers[f] != null ? faceContainers[f].name : "none";
                        sb.Append($"\n  {(FaceId)f}: {mine} -> {(bake[f] != null ? bake[f].name : "none")}");
                    }
                    Debug.LogWarning(sb.ToString(), this);
                    Undo.RecordObject(this, "Sync gizmo face containers");
                    faceContainers = bake;
                    EditorUtility.SetDirty(this);
                }
            }
        }

        _unityToRegistry = new Dictionary<int, int>();
        var ms = FindFirstObjectByType<MeshSaver>();
        if (ms == null) return;
        var so = new SerializedObject(ms);
        var dbProp = so.FindProperty("blotchOverrideDatabase");
        if (dbProp != null && dbProp.objectReferenceValue is BlotchOverrideDatabase bakeDb && bakeDb != database)
        {
            Debug.LogWarning($"[BlotchOverrideGizmoDrawer] Database was '{(database != null ? database.name : "none")}', " +
                $"the bake uses '{bakeDb.name}'; now using the bake's.", this);
            Undo.RecordObject(this, "Sync gizmo override database");
            database = bakeDb;
            EditorUtility.SetDirty(this);
        }
        var regProp = so.FindProperty("prototypeRegistryForBake");
        if (regProp != null && regProp.objectReferenceValue is MapObjectPrototypeRegistry reg && reg.entries != null)
            for (int i = 0; i < reg.entries.Length; i++)
            {
                var e = reg.entries[i];
                if (e != null && e.unityTerrainPrototypeIndex >= 0 && !_unityToRegistry.ContainsKey(e.unityTerrainPrototypeIndex))
                    _unityToRegistry[e.unityTerrainPrototypeIndex] = i;
            }
    }

    /// <summary>Prototype default for a Unity tree-prototype index, looked up by registry index
    /// like BlotchBaker does.</summary>
    private bool TryGetDefault(int unityProtoIdx, out BlotchOverrideDatabase.PrototypeDefault d)
    {
        d = default;
        if (database == null) return false;
        if (_unityToRegistry == null) SyncWithBakeSetup();
        return _unityToRegistry.TryGetValue(unityProtoIdx, out int reg) && database.TryGetPrototypeDefault(reg, out d);
    }

    [ContextMenu("Rebuild Tree Cache")]
    public void RebuildCache()
    {
        SyncWithBakeSetup();
        _cache = new List<TerrainCache>();
        for (int f = 0; f < faceContainers.Length && f < 6; f++)
        {
            if (faceContainers[f] == null) continue;
            FaceId face = (FaceId)f;
            Terrain[] terrains = faceContainers[f].GetComponentsInChildren<Terrain>();
            if (terrains.Length == 0) continue;

            float terrainSize = terrains[0].terrainData.size.x;
            float minX = float.MaxValue, minZ = float.MaxValue;
            foreach (var t in terrains)
            {
                Vector3 p = t.GetPosition();
                minX = Mathf.Min(minX, p.x);
                minZ = Mathf.Min(minZ, p.z);
            }

            foreach (var terrain in terrains)
            {
                var td = terrain.terrainData;
                if (td == null) continue;
                Vector3 pos = terrain.GetPosition();
                sbyte gridX = (sbyte)Mathf.RoundToInt((pos.x - minX) / terrainSize);
                sbyte gridY = (sbyte)Mathf.RoundToInt((pos.z - minZ) / terrainSize);

                var tc = BuildTerrainCache(terrain, face, gridX, gridY);
                _cache.Add(tc);
            }
        }

        _cachedTreeCounts = new int[_cache.Count];
        for (int i = 0; i < _cache.Count; i++)
            _cachedTreeCounts[i] = _cache[i].terrain.terrainData.treeInstances.Length;

        _cacheBuilt = true;
        _linesDirty = true;
    }

    private TerrainCache BuildTerrainCache(Terrain terrain, FaceId face, sbyte gridX, sbyte gridY)
    {
        var td = terrain.terrainData;
        Vector3 pos = terrain.GetPosition();
        var trees = td.treeInstances;
        var worldPos = new Vector3[trees.Length];
        var seeds = new uint[trees.Length];
        var protoIdx = new int[trees.Length];
        bool anyOverride = false;

        for (int i = 0; i < trees.Length; i++)
        {
            var tr = trees[i];
            worldPos[i] = pos + Vector3.Scale(tr.position, td.size);
            uint seed = BlotchHash.PositionSeed(tr.position, tr.prototypeIndex);
            seeds[i] = seed;
            protoIdx[i] = tr.prototypeIndex;
            if (database != null && database.TryGetOverride(face, gridX, gridY, seed, out _))
                anyOverride = true;
        }

        Vector3 center = pos + new Vector3(td.size.x, td.size.y, td.size.z) * 0.5f;
        float radius = new Vector3(td.size.x, td.size.y, td.size.z).magnitude * 0.5f;

        return new TerrainCache
        {
            terrain = terrain, face = face, gridX = gridX, gridY = gridY,
            boundsCenter = center, boundsRadius = radius,
            treeWorldPos = worldPos, treeSeeds = seeds, treePrototypeIdx = protoIdx,
            hasAnyOverride = anyOverride
        };
    }

    /// <summary>
    /// Cheap per-frame poll (O(1) length read per terrain). When a terrain's tree count
    /// INCREASES, the newly added tree(s) are diffed out and auto-registered in the
    /// database with the currently configured pending radius/density — this is what
    /// makes "place with pre-selected parameters" work without hooking Unity's paint tool
    /// directly, which has no public per-placement callback.
    /// </summary>
    private void PollForTreeChanges()
    {
        if (!_cacheBuilt || _cache == null) return;

        for (int i = 0; i < _cache.Count; i++)
        {
            var tc = _cache[i];
            if (tc.terrain == null || tc.terrain.terrainData == null) continue;

            var currentTrees = tc.terrain.terrainData.treeInstances;
            int currentCount = currentTrees.Length;
            int prevCount = _cachedTreeCounts[i];
            if (currentCount == prevCount) continue;

            if (currentCount > prevCount)
                RegisterNewlyPlacedTrees(tc, currentTrees, prevCount);

            var rebuilt = BuildTerrainCache(tc.terrain, tc.face, tc.gridX, tc.gridY);
            _cache[i] = rebuilt;
            _cachedTreeCounts[i] = currentCount;
            _linesDirty = true;
            SceneView.RepaintAll();
        }
    }

    /// <summary>
    /// Unity appends newly painted trees to the END of treeInstances, so anything at
    /// index >= prevCount is new. Registers each against the database with the current
    /// pending placement radius/density, subject to the optional prototype filter.
    /// </summary>
    private void RegisterNewlyPlacedTrees(TerrainCache tc, TreeInstance[] currentTrees, int prevCount)
    {
        if (database == null) return;

        if (pendingPlacementRadius <= 0f && pendingPlacementDensity <= 0f)
            Debug.LogWarning("[BlotchOverrideGizmoDrawer] Placing with (radius=0, density=0) pending values. " +
                "Convention for single-instance blotches is (radius=0, density=1) — if this was unintentional, " +
                "set Pending Placement Density before painting.");

        for (int i = prevCount; i < currentTrees.Length; i++)
        {
            var tr = currentTrees[i];
            if (placementPrototypeFilter.Count > 0 && !placementPrototypeFilter.Contains(tr.prototypeIndex))
                continue;

            uint seed = BlotchHash.PositionSeed(tr.position, tr.prototypeIndex);

            // Skip writing an override entirely if the pending values match this prototype's
            // default — keeps the override table small (only exceptions get an entry), which
            // is the entire point of separating defaults from per-instance overrides.
            bool matchesDefault = TryGetDefault(tr.prototypeIndex, out var def)
                && Mathf.Approximately(def.radius, pendingPlacementRadius)
                && Mathf.Approximately(def.density, pendingPlacementDensity)
                && Mathf.Approximately(def.HeightScale, PendingHeight)
                && Mathf.Approximately(def.WidthScale, PendingWidth);
            if (matchesDefault) continue;

            Undo.RecordObject(database, "Register Placed Tree Override");
            database.SetOverride(tc.face, tc.gridX, tc.gridY, seed, pendingPlacementRadius, pendingPlacementDensity,
                PendingHeight, PendingWidth);
            EditorUtility.SetDirty(database);
        }
    }


    private void RebuildDrawBatches(Vector3 camPos)
    {
        _medLines.Clear();
        _nearSpheres.Clear();

        for (int ti = 0; ti < _cache.Count; ti++)
        {
            var tc = _cache[ti];
            float distToBounds = Vector3.Distance(camPos, tc.boundsCenter) - tc.boundsRadius;
            if (distToBounds > mediumDistance) continue;

            for (int i = 0; i < tc.treeWorldPos.Length; i++)
            {
                Vector3 wp = tc.treeWorldPos[i];
                float d = Vector3.Distance(camPos, wp);
                if (d > mediumDistance) continue;

                BlotchOverrideDatabase.Entry ov = default;
                bool hasOverride = database != null &&
                    database.TryGetOverride(tc.face, tc.gridX, tc.gridY, tc.treeSeeds[i], out ov);
                float radius = hasOverride ? ov.radius : GetDefaultRadius(tc.treePrototypeIdx[i]);
                float density = hasOverride ? ov.density : GetDefaultDensity(tc.treePrototypeIdx[i]);
                GetCurrentScale(hasOverride, ov, tc.treePrototypeIdx[i], out float hScale, out float wScale);
                if (radius <= 0.01f) radius = 0.5f;

                Color color = hasOverride ? DensityColor(density) : defaultPrototypeColor;

                if (d <= nearDistance)
                {
                    _nearSpheres.Add(new SphereEntry { terrainIdx = ti, treeIdx = i, pos = wp, radius = radius, color = color,
                        height = hScale, width = wScale });
                }
                else
                {
                    AppendCross(_medLines, wp, Mathf.Min(radius, 2f));
                    // Medium tier: color isn't per-segment in a single DrawLines call, so we
                    // draw medium markers grouped by a coarse color bucket instead of true gradient.
                }
            }
        }
    }

    private Color DensityColor(float density)
    {
        float t = densityColorMax > 0f ? Mathf.Clamp01(density / densityColorMax) : 0f;
        return Color.Lerp(Color.white, Color.red, t);
    }

    private static void AppendCross(List<Vector3> lines, Vector3 center, float size)
    {
        lines.Add(center + new Vector3(-size, 0f, 0f)); lines.Add(center + new Vector3(size, 0f, 0f));
        lines.Add(center + new Vector3(0f, 0f, -size)); lines.Add(center + new Vector3(0f, 0f, size));
    }

    private void DrawMediumTierLines()
    {
        if (_medLines.Count == 0) return;
        Handles.color = defaultPrototypeColor;
        Handles.DrawLines(_medLines.ToArray());
    }

    private void DrawFarTerrainMarkers(Vector3 camPos)
    {
        foreach (var tc in _cache)
        {
            float dist = Vector3.Distance(camPos, tc.boundsCenter) - tc.boundsRadius;
            if (dist <= mediumDistance || !tc.hasAnyOverride) continue;

            Handles.color = new Color(1f, 0.6f, 0f, 0.4f);
            Vector3 size = tc.terrain.terrainData.size;
            Handles.DrawWireCube(tc.boundsCenter, size);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Mass Override — draw an enclosing polygon, set every tree inside at once.
    // Operates on the flat pre-bake authoring terrain (real Unity TerrainCollider,
    // no play-mode dependency) — a different domain from the runtime sphere tools.
    // ═══════════════════════════════════════════════════════════════════════

    private void HandleMassOverrideMode(SceneView view)
    {
        Event e = Event.current;

        int controlID = GUIUtility.GetControlID(FocusType.Passive);
        if (e.type == EventType.Layout)
            HandleUtility.AddDefaultControl(controlID);

        if (e.type == EventType.KeyDown)
        {
            if (e.keyCode == KeyCode.Escape)
            {
                _massOverridePolygon.Clear();
                e.Use(); view.Repaint(); return;
            }
            if (e.keyCode == KeyCode.Backspace && _massOverridePolygon.Count > 0)
            {
                _massOverridePolygon.RemoveAt(_massOverridePolygon.Count - 1);
                e.Use(); view.Repaint(); return;
            }
            if (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter)
            {
                CommitMassOverride();
                e.Use(); view.Repaint(); return;
            }
            if (e.keyCode == KeyCode.T)
            {
                ThinTreesInsidePolygon();
                e.Use(); view.Repaint(); return;
            }
        }

        int matchCount = DrawMassOverridePreview();
        DrawMassOverrideBanner(matchCount);

        if (e.type == EventType.MouseDown && e.button == 0 && HandleUtility.nearestControl == controlID)
        {
            Ray ray = HandleUtility.GUIPointToWorldRay(e.mousePosition);
            if (Physics.Raycast(ray, out RaycastHit hit, 5000f))
            {
                if (e.shift) LoadZoneAsPolygon(hit.point);   // Shift+click inside a Zone Planner zone = use its outline
                else _massOverridePolygon.Add(hit.point);
                e.Use();
                view.Repaint();
            }
        }
    }

    /// <summary>Replaces the polygon with the outline of the smallest Zone Planner zone (ZoneDatabase,
    /// hidden zones skipped) containing the clicked point. Zone edges are great circles on the sphere,
    /// so they are sampled every ~30 m and converted to the flat layout. A zone that crosses between
    /// faces that aren't neighbours in the flat layout can't be one flat polygon: a warning is logged.</summary>
    private void LoadZoneAsPolygon(Vector3 worldPoint)
    {
        var db = ZoneOverlay.Database;
        var atlas = ZoneOverlay.Atlas();
        if (db == null || atlas == null)
        {
            Debug.LogWarning("[BlotchOverrideGizmoDrawer] No zone database or terrain layout found (Zone Planner).");
            return;
        }
        if (!atlas.TryFlatToDir(worldPoint, out _, out Vector3 dir)) return;

        ZoneDatabase.Zone best = null; float bestArea = float.MaxValue;
        foreach (var z in db.zones)
        {
            if (z.hidden || db.IsLine(z) || z.points.Count < 3 || !ZoneDatabase.Contains(z, dir)) continue;
            float a = ZoneDatabase.Area(z, 1f);
            if (a < bestArea) { bestArea = a; best = z; }
        }
        if (best == null)
        {
            Debug.Log("[BlotchOverrideGizmoDrawer] Shift+click: no zone contains this point.");
            return;
        }

        var outline = new List<Vector3>();
        float stepAng = 30f / atlas.sphereRadius;
        int n = best.points.Count;
        for (int i = 0; i < n; i++)
        {
            Vector3 a = best.points[i], b = best.points[(i + 1) % n];
            int steps = Mathf.Clamp(Mathf.CeilToInt(Vector3.Angle(a, b) * Mathf.Deg2Rad / stepAng), 1, 2000);
            for (int k = 0; k < steps; k++)                       // end point = next edge's start
                if (ZoneOverlay.ToFlat(Vector3.Slerp(a, b, k / (float)steps), out Vector3 p)) outline.Add(p);
        }
        bool broken = false;
        for (int i = 0; i < outline.Count; i++)
        {
            Vector3 p = outline[i], q = outline[(i + 1) % outline.Count];
            if (new Vector2(p.x - q.x, p.z - q.z).magnitude > 500f) { broken = true; break; }
        }
        if (outline.Count < 3) return;
        _massOverridePolygon.Clear();
        _massOverridePolygon.AddRange(outline);
        Debug.Log($"[BlotchOverrideGizmoDrawer] Polygon set from zone '{best.name}' ({outline.Count} points)." +
                  (broken ? " WARNING: this zone crosses a face seam that isn't continuous in the flat layout; " +
                            "the flat polygon is wrong there. Split the zone at that seam for mass overrides." : ""));
    }

    /// <summary>Even-odd point-in-polygon test on the X/Z plane. The polygon is treated as
    /// implicitly closed (j starts at the last index, wrapping to the first) — the user never
    /// needs to click back on their starting point.</summary>
    private static bool PointInPolygonXZ(Vector3 point, List<Vector3> polygon)
    {
        bool inside = false;
        int n = polygon.Count;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            float xi = polygon[i].x, zi = polygon[i].z;
            float xj = polygon[j].x, zj = polygon[j].z;
            bool crosses = ((zi > point.z) != (zj > point.z)) &&
                (point.x < (xj - xi) * (point.z - zi) / (zj - zi) + xi);
            if (crosses) inside = !inside;
        }
        return inside;
    }

    private void GetPolygonBoundsXZ(out float minX, out float maxX, out float minZ, out float maxZ)
    {
        minX = minZ = float.MaxValue;
        maxX = maxZ = float.MinValue;
        foreach (var p in _massOverridePolygon)
        {
            minX = Mathf.Min(minX, p.x); maxX = Mathf.Max(maxX, p.x);
            minZ = Mathf.Min(minZ, p.z); maxZ = Mathf.Max(maxZ, p.z);
        }
    }

    /// <summary>Draws the polygon-in-progress and highlights every currently-matched tree.
    /// Returns the match count so the banner doesn't need a second, duplicate scan. Terrains
    /// are cheaply rejected by bounding-circle-vs-bbox BEFORE testing individual trees — a
    /// naive per-frame scan of all ~200k trees across all 216 terrains would reintroduce the
    /// exact performance problem this component's tiered rendering exists to avoid.</summary>
    private int DrawMassOverridePreview()
    {
        for (int i = 0; i < _massOverridePolygon.Count; i++)
        {
            Handles.color = Color.yellow;
            Handles.DrawWireDisc(_massOverridePolygon[i], Vector3.up, 0.4f);
        }

        if (_massOverridePolygon.Count >= 2)
        {
            Handles.color = new Color(1f, 0.6f, 0.1f);
            var loop = new Vector3[_massOverridePolygon.Count + 1];
            _massOverridePolygon.CopyTo(loop);
            loop[loop.Length - 1] = _massOverridePolygon[0]; // draw the implicit closing edge
            Handles.DrawAAPolyLine(3f, loop);
        }

        if (_massOverridePolygon.Count < 3 || _cache == null) return 0;

        GetPolygonBoundsXZ(out float minX, out float maxX, out float minZ, out float maxZ);

        int count = 0;
        Handles.color = Color.cyan;
        foreach (var tc in _cache)
        {
            if (tc.boundsCenter.x + tc.boundsRadius < minX || tc.boundsCenter.x - tc.boundsRadius > maxX) continue;
            if (tc.boundsCenter.z + tc.boundsRadius < minZ || tc.boundsCenter.z - tc.boundsRadius > maxZ) continue;

            for (int i = 0; i < tc.treeWorldPos.Length; i++)
            {
                if (!PassesMassPrototypeFilter(tc, i)) continue;
                if (!PointInPolygonXZ(tc.treeWorldPos[i], _massOverridePolygon)) continue;
                if (!PassesMassValueFilters(tc, i)) continue;

                Handles.DrawWireDisc(tc.treeWorldPos[i], Vector3.up, 0.6f);
                count++;
            }
        }
        return count;
    }

    private void CommitMassOverride()
    {
        if (_massOverridePolygon.Count < 3 || database == null || _cache == null)
        {
            _massOverridePolygon.Clear();
            return;
        }

        GetPolygonBoundsXZ(out float minX, out float maxX, out float minZ, out float maxZ);

        // ONE RecordObject call before the whole batch — every SetOverride below collapses
        // into a single undo step, so Ctrl+Z reverts the entire mass edit at once.
        Undo.RecordObject(database, "Mass Override Blotches");

        // Collect every match BEFORE writing: SetOverride marks the database lookup dirty, so
        // reading current values (the radius/density filters) between writes would rebuild the
        // whole lookup once per tree.
        var matches = new List<(TerrainCache tc, int i, float h, float w)>();
        foreach (var tc in _cache)
        {
            if (tc.boundsCenter.x + tc.boundsRadius < minX || tc.boundsCenter.x - tc.boundsRadius > maxX) continue;
            if (tc.boundsCenter.z + tc.boundsRadius < minZ || tc.boundsCenter.z - tc.boundsRadius > maxZ) continue;

            for (int i = 0; i < tc.treeWorldPos.Length; i++)
            {
                if (!PassesMassPrototypeFilter(tc, i)) continue;
                if (!PointInPolygonXZ(tc.treeWorldPos[i], _massOverridePolygon)) continue;
                if (!PassesMassValueFilters(tc, i)) continue;

                // Current height/width, read now (before any write), for the "0 = keep" option.
                BlotchOverrideDatabase.Entry ov = default;
                bool hasOv = database.TryGetOverride(tc.face, tc.gridX, tc.gridY, tc.treeSeeds[i], out ov);
                GetCurrentScale(hasOv, ov, tc.treePrototypeIdx[i], out float curH, out float curW);
                matches.Add((tc, i, curH, curW));
            }
        }

        int changed = 0;
        foreach (var (tc, i, curH, curW) in matches)
        {
            database.SetOverride(tc.face, tc.gridX, tc.gridY, tc.treeSeeds[i], massOverrideRadius, massOverrideDensity,
                massOverrideHeight > 0f ? massOverrideHeight : curH, massOverrideWidth > 0f ? massOverrideWidth : curW);
            changed++;
        }

        EditorUtility.SetDirty(database);
        Debug.Log($"[BlotchOverrideGizmoDrawer] Mass override: set {changed} tree(s) to " +
            $"radius={massOverrideRadius:F2}, density={massOverrideDensity:F2}, height={ScaleLabel(massOverrideHeight)}, width={ScaleLabel(massOverrideWidth)} " +
            $"(filters: {MassFilterSummary()}).");

        _massOverridePolygon.Clear();
        _linesDirty = true; // refresh gizmo colors so the change is visible immediately
    }

    private void DrawMassOverrideBanner(int matchCount)
    {
        Handles.BeginGUI();
        var rect = new Rect(10, 10, 520, 102);
        EditorGUI.DrawRect(rect, new Color(0.5f, 0.2f, 0.55f, 0.85f));
        GUI.Label(new Rect(rect.x + 8, rect.y + 4, rect.width - 16, 18),
            "● MASS OVERRIDE — draw an enclosing polygon", EditorStyles.whiteBoldLabel);
        GUI.Label(new Rect(rect.x + 8, rect.y + 24, rect.width - 16, 18),
            "Click = point · Shift+click = use the zone under the cursor · Backspace = undo · Enter = apply · Esc = cancel", EditorStyles.whiteMiniLabel);
        GUI.Label(new Rect(rect.x + 8, rect.y + 44, rect.width - 16, 18),
            $"Matches: {matchCount}  →  R={massOverrideRadius:F2}  D={massOverrideDensity:F2}  H={ScaleLabel(massOverrideHeight)}  W={ScaleLabel(massOverrideWidth)}",
            EditorStyles.whiteMiniLabel);
        GUI.Label(new Rect(rect.x + 8, rect.y + 62, rect.width - 16, 18),
            $"Filters: {MassFilterSummary()}", EditorStyles.whiteMiniLabel);
        GUI.Label(new Rect(rect.x + 8, rect.y + 80, rect.width - 16, 18),
            "T = thin trees inside (DuplicatedTreeRemoverForEach rules) · polygon is kept", EditorStyles.whiteMiniLabel);
        Handles.EndGUI();
    }

    /// <summary>Runs the duplicated-tree remover inside the current polygon. The polygon stays,
    /// so you can thin with T and then set overrides for the same area with Enter.</summary>
    private void ThinTreesInsidePolygon()
    {
        if (_massOverridePolygon.Count < 3)
        {
            Debug.LogWarning("[BlotchOverrideGizmoDrawer] Draw at least 3 polygon points before thinning (T).");
            return;
        }
        var remover = treeRemover as DuplicatedTreeRemoverForEach;
        if (remover == null) treeRemover = remover = FindFirstObjectByType<DuplicatedTreeRemoverForEach>();
        if (remover == null)
        {
            Debug.LogWarning("[BlotchOverrideGizmoDrawer] No DuplicatedTreeRemoverForEach in the scene — add one and set its rules.");
            return;
        }

        remover.RemoveInPolygon(_massOverridePolygon);
        RebuildCache(); // tree indices changed; refresh gizmos and the match preview
    }

    private static string ScaleLabel(float v) => v > 0f ? v.ToString("F2") : "keep";

    private bool PassesMassPrototypeFilter(TerrainCache tc, int i)
        => !massFilterByPrototype || massOverridePrototypeFilter < 0
           || tc.treePrototypeIdx[i] == massOverridePrototypeFilter;

    /// <summary>Radius/density filters compare against the tree's CURRENT values: its override
    /// if it has one, otherwise its prototype default (same rule the gizmo colors use).</summary>
    private bool PassesMassValueFilters(TerrainCache tc, int i)
    {
        if (!massFilterByRadius && !massFilterByDensity) return true;
        int proto = tc.treePrototypeIdx[i];
        BlotchOverrideDatabase.Entry ov = default;
        bool hasOverride = database != null &&
            database.TryGetOverride(tc.face, tc.gridX, tc.gridY, tc.treeSeeds[i], out ov);
        float radius = hasOverride ? ov.radius : GetDefaultRadius(proto);
        float density = hasOverride ? ov.density : GetDefaultDensity(proto);
        if (massFilterByRadius && Mathf.Abs(radius - massFilterRadius) > massFilterTolerance) return false;
        if (massFilterByDensity && Mathf.Abs(density - massFilterDensity) > massFilterTolerance) return false;
        return true;
    }

    private string MassFilterSummary()
    {
        var parts = new List<string>(3);
        if (massFilterByPrototype && massOverridePrototypeFilter >= 0) parts.Add($"proto={massOverridePrototypeFilter}");
        if (massFilterByRadius) parts.Add($"radius={massFilterRadius:F2}");
        if (massFilterByDensity) parts.Add($"density={massFilterDensity:F2}");
        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    private void OnSceneGUI(SceneView view)
    {
        if (!_cacheBuilt || _cache == null) RebuildCache();

        if (massOverrideModeEnabled)
        {
            HandleMassOverrideMode(view);
            return; // owns all interaction while active — normal picking/edit panel is skipped entirely
        }

        Vector3 camPos = view.camera.transform.position;
        if (_linesDirty || (camPos - _lastCamPos).sqrMagnitude > 1f)
        {
            RebuildDrawBatches(camPos);
            _lastCamPos = camPos;
            _linesDirty = false;
        }

        if (Event.current.type == EventType.Repaint)
        {
            DrawNearSpheres();
            DrawMediumTierLines();
            DrawFarTerrainMarkers(camPos);
        }

        // Draw the panel first so its rect is current before we decide whether to pick.
        DrawSelectedPanel();

        if (!enablePicking || !_cacheBuilt) { _hoverTerrain = -1; return; }

        Event e = Event.current;

        // If the cursor is over the floating panel, let its own controls handle the event —
        // don't raycast/deselect underneath it. This is what let clicks on the panel "fall
        // through" to the 3D pick logic and immediately deselect before the button could work.
        bool overPanel = _selectedPanelVisible && _selectedPanelScreenRect.Contains(e.mousePosition);
        if (overPanel)
        {
            _hoverTerrain = -1; // don't highlight a tree gizmo while interacting with its own panel
            return;
        }

        Ray ray = HandleUtility.GUIPointToWorldRay(e.mousePosition);
        int bestTerrain = -1, bestTree = -1;
        float bestT = float.MaxValue;

        foreach (var s in _nearSpheres)
        {
            if (Vector3.Distance(ray.origin, s.pos) > pickMaxDistance) continue;
            if (RaySphereIntersect(ray, s.pos, Mathf.Max(s.radius, 0.5f), out float t) && t < bestT)
            {
                bestT = t; bestTerrain = s.terrainIdx; bestTree = s.treeIdx;
            }
        }

        if (bestTerrain < 0)
        {
            if(_cache==null) RebuildCache();
            for (int ti = 0; ti < _cache.Count; ti++)
            {
                var tc = _cache[ti];
                if (!RaySphereIntersect(ray, tc.boundsCenter, tc.boundsRadius, out _)) continue;

                for (int i = 0; i < tc.treeWorldPos.Length; i++)
                {
                    Vector3 wp = tc.treeWorldPos[i];
                    if (Vector3.Distance(ray.origin, wp) > pickMaxDistance) continue;

                    BlotchOverrideDatabase.Entry ov = default;
                    bool hasOverride = database != null &&
                        database.TryGetOverride(tc.face, tc.gridX, tc.gridY, tc.treeSeeds[i], out ov);
                    float radius = hasOverride ? ov.radius : GetDefaultRadius(tc.treePrototypeIdx[i]);
                    if (radius <= 0.01f) radius = 0.75f;

                    if (RaySphereIntersect(ray, wp, Mathf.Max(radius, 0.5f), out float t) && t < bestT)
                    {
                        bestT = t; bestTerrain = ti; bestTree = i;
                    }
                }
            }
        }

        if (bestTerrain != _hoverTerrain || bestTree != _hoverTree)
        {
            _hoverTerrain = bestTerrain; _hoverTree = bestTree;
            view.Repaint();
        }

        if (e.type == EventType.MouseDown && e.button == 0)
        {
            if (bestTerrain >= 0)
            {
                _selTerrain = bestTerrain; _selTree = bestTree;
                e.Use();
            }
            else
            {
                _selTerrain = -1; _selTree = -1;
            }
            view.Repaint();
        }
    }

    private void DrawNearSpheres()
    {
        foreach (var s in _nearSpheres)
        {
            bool isHover = s.terrainIdx == _hoverTerrain && s.treeIdx == _hoverTree;
            bool isSel   = s.terrainIdx == _selTerrain   && s.treeIdx == _selTree;

            Color c = isSel ? selectedColor : (isHover ? hoverColor : s.color);
            float r = (isHover || isSel) ? s.radius * 1.08f : s.radius;

            // Three orthogonal wire discs = clearly 3D wireframe sphere, no occlusion.
            Handles.color = c;
            Handles.DrawWireDisc(s.pos, Vector3.up,      r);  // XZ plane (horizontal ring)
            Handles.DrawWireDisc(s.pos, Vector3.right,    r);  // YZ plane
            Handles.DrawWireDisc(s.pos, Vector3.forward,  r);  // XY plane

            // Authored size: only labelled when it differs from 1x1, to keep the view readable.
            if (!Mathf.Approximately(s.height, 1f) || !Mathf.Approximately(s.width, 1f))
                Handles.Label(s.pos + Vector3.up * (r + 0.3f), $"H{s.height:0.##} W{s.width:0.##}", EditorStyles.miniBoldLabel);
        }
    }

    private static bool RaySphereIntersect(Ray ray, Vector3 center, float radius, out float t)
    {
        Vector3 oc = ray.origin - center;
        float b = Vector3.Dot(oc, ray.direction);
        float c = Vector3.Dot(oc, oc) - radius * radius;
        float disc = b * b - c;
        if (disc < 0f) { t = 0f; return false; }
        t = -b - Mathf.Sqrt(disc);
        if (t < 0f) t = -b + Mathf.Sqrt(disc);
        return t >= 0f;
    }

    private float GetDefaultRadius(int protoIdx)
        => TryGetDefault(protoIdx, out var d) ? d.radius : 0f;

    private float GetDefaultDensity(int protoIdx)
        => TryGetDefault(protoIdx, out var d) ? d.density : 0f;

    private float PendingHeight => pendingPlacementHeight > 0f ? pendingPlacementHeight : 1f;
    private float PendingWidth => pendingPlacementWidth > 0f ? pendingPlacementWidth : 1f;

    /// <summary>Current authored height/width: override if present, else prototype default, else 1.
    /// Same rule BlotchBaker uses.</summary>
    private void GetCurrentScale(bool hasOverride, BlotchOverrideDatabase.Entry ov, int protoIdx, out float height, out float width)
    {
        if (hasOverride) { height = ov.HeightScale; width = ov.WidthScale; return; }
        if (TryGetDefault(protoIdx, out var d)) { height = d.HeightScale; width = d.WidthScale; return; }
        height = 1f; width = 1f;
    }

    private void DrawSelectedPanel()
    {
        _selectedPanelVisible = false;

        if(_cache==null) RebuildCache();
        if (_selTerrain < 0 || _selTerrain >= _cache.Count) return;
        var tc = _cache[_selTerrain];
        if (_selTree < 0 || _selTree >= tc.treeWorldPos.Length) return;

        Vector3 wp = tc.treeWorldPos[_selTree];
        uint seed = tc.treeSeeds[_selTree];
        int proto = tc.treePrototypeIdx[_selTree];

        BlotchOverrideDatabase.Entry ov = default;
        bool hasOverride = database != null && database.TryGetOverride(tc.face, tc.gridX, tc.gridY, seed, out ov);
        float curRadius = hasOverride ? ov.radius : GetDefaultRadius(proto);
        float curDensity = hasOverride ? ov.density : GetDefaultDensity(proto);
        GetCurrentScale(hasOverride, ov, proto, out float curHeight, out float curWidth);

        Vector2 guiPos = HandleUtility.WorldToGUIPoint(wp + Vector3.up * (curRadius + 1f));
        Rect panelRect = new Rect(guiPos.x - 90, guiPos.y - 112, 180, 112);

        _selectedPanelScreenRect = panelRect;
        _selectedPanelVisible = true;

        Handles.BeginGUI();
        GUILayout.BeginArea(panelRect, GUI.skin.box);
        GUILayout.Label($"Proto {proto}  seed 0x{seed:X8}");

        GUILayout.BeginHorizontal();
        GUILayout.Label("R", GUILayout.Width(12));
        float newRadius = EditorGUILayout.FloatField(curRadius, GUILayout.Width(55));
        GUILayout.Label("D", GUILayout.Width(12));
        float newDensity = EditorGUILayout.FloatField(curDensity, GUILayout.Width(55));
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();
        GUILayout.Label("H", GUILayout.Width(12));
        float newHeight = EditorGUILayout.FloatField(curHeight, GUILayout.Width(55));
        GUILayout.Label("W", GUILayout.Width(12));
        float newWidth = EditorGUILayout.FloatField(curWidth, GUILayout.Width(55));
        GUILayout.EndHorizontal();

        if (!Mathf.Approximately(newRadius, curRadius) || !Mathf.Approximately(newDensity, curDensity)
            || !Mathf.Approximately(newHeight, curHeight) || !Mathf.Approximately(newWidth, curWidth))
        {
            Undo.RecordObject(database, "Edit Blotch Override");
            database.SetOverride(tc.face, tc.gridX, tc.gridY, seed, newRadius, newDensity,
                newHeight > 0f ? newHeight : 1f, newWidth > 0f ? newWidth : 1f);
            EditorUtility.SetDirty(database);
            _linesDirty = true;
        }

        if (hasOverride && GUILayout.Button("Remove Override"))
        {
            Undo.RecordObject(database, "Remove Blotch Override");
            database.RemoveOverride(tc.face, tc.gridX, tc.gridY, seed);
            EditorUtility.SetDirty(database);
            _linesDirty = true;
            _selTerrain = -1; _selTree = -1;
            _selectedPanelVisible = false;
        }

        GUILayout.EndArea();
        Handles.EndGUI();

        // Absorb any mouse event still within the panel bounds so it never reaches the
        // scene view's own click handling (which would otherwise deselect/move the camera focus).
        Event e = Event.current;
        if (panelRect.Contains(e.mousePosition) &&
            (e.type == EventType.MouseDown || e.type == EventType.MouseUp || e.type == EventType.MouseDrag))
        {
            e.Use();
        }
    }

#endif
}
