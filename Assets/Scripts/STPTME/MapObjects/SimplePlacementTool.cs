#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;

/// <summary>
/// Single-object placement tool with a live hover-preview ghost: the selected prefab follows
/// the cursor, can be rotated before committing (Q/E = 15° steps, Shift+Q/E = 1° steps), and
/// only becomes a real database entry on click. Ctrl+Click an existing object to remove it.
/// </summary>
public class SimplePlacementTool : IMapObjectAuthoringTool
{
    public string DisplayName => "Simple Placement";

    private enum EditMode { Off, Place }
    private EditMode _mode = EditMode.Off;

    private int _selectedPrototypeIndex = 0;
    private string[] _prototypeNames = new string[0];

    // ── Hover-preview ghost ──────────────────────────────────────────────────
    private GameObject _ghost;
    private int _ghostPrototypeIndex = -1;
    private float _pendingYawDegrees = 0f;
    private bool _ghostValidHit = false;
    private Vector3 _ghostHitPoint;
    private Quaternion _ghostBaseRot; // terrain-aligned "up", before the user's yaw offset

    // ── Shape before placing: tilt, roll, sink, scale ─────────────────────────
    private float _tiltDegrees = 0f;    // lean forward/back (about the object's own X), R / F
    private float _rollDegrees = 0f;    // lean left/right (about the object's own Z), T / G
    private float _sinkMeters = 0f;     // + = pushed into the ground along the vertical
    private bool _alignToSlope = false; // start from the ground's normal instead of the vertical
    private float _heightScale = 1f, _widthScale = 1f;   // multipliers of the prefab ([ / ] = both)
    private Vector3 _ghostPosition;
    private Quaternion _ghostRotation = Quaternion.identity;

    private bool HasCustomScale => Mathf.Abs(_heightScale - 1f) > 0.005f || Mathf.Abs(_widthScale - 1f) > 0.005f;
    // Terrain-anchored entries keep only heading + one tilt and always sit on the ground; anything else
    // is saved world-fixed so the bake keeps it exactly.
    private bool NeedsWorldFixed => _alignToSlope || Mathf.Abs(_tiltDegrees) > 0.01f
                                 || Mathf.Abs(_rollDegrees) > 0.01f || Mathf.Abs(_sinkMeters) > 0.01f;

    private static int PickMask
    {
        get
        {
            int layer = LayerMask.NameToLayer("MapObjectPicking");
            if (layer < 0)
            {
                Debug.LogError("[SimplePlacementTool] Layer 'MapObjectPicking' does not exist. " +
                    "Add it in Project Settings > Tags and Layers.");
                return 0;
            }
            return 1 << layer;
        }
    }

    public void OnDashboardGUI(MapObjectDatabase database, MapObjectPrototypeRegistry registry)
    {
        if (registry == null || registry.entries == null)
        {
            EditorGUILayout.HelpBox("Assign a MapObjectPrototypeRegistry to place objects.", MessageType.Warning);
            return;
        }

        if (_prototypeNames.Length != registry.entries.Length)
        {
            _prototypeNames = new string[registry.entries.Length];
            for (int i = 0; i < registry.entries.Length; i++)
                _prototypeNames[i] = $"[{i}] {(registry.entries[i]?.name ?? "null")}";
        }

        bool placing = _mode == EditMode.Place;
        GUI.backgroundColor = placing ? new Color(0.4f, 1f, 0.5f) : Color.white;
        if (GUILayout.Button(placing ? "PLACEMENT MODE: ON  (click to exit)" : "Placement Mode: OFF  (click to enter)",
                GUILayout.Height(30)))
        {
            _mode = placing ? EditMode.Off : EditMode.Place;
            if (_mode == EditMode.Off) DestroyGhost();
            SceneView.RepaintAll();
        }
        GUI.backgroundColor = Color.white;

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Prototype To Place", EditorStyles.boldLabel);
        int newIndex = EditorGUILayout.Popup(_selectedPrototypeIndex, _prototypeNames);
        newIndex = Mathf.Clamp(newIndex, 0, Mathf.Max(0, registry.entries.Length - 1));
        if (newIndex != _selectedPrototypeIndex)
        {
            _selectedPrototypeIndex = newIndex;
            DestroyGhost(); // rebuilt lazily next tick for the new prototype
        }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Orientation", EditorStyles.boldLabel);
        _pendingYawDegrees = EditorGUILayout.Slider("Turn (Q / E)", _pendingYawDegrees, 0f, 360f);
        _tiltDegrees = EditorGUILayout.Slider("Tilt fwd/back (R / F)", _tiltDegrees, -90f, 90f);
        _rollDegrees = EditorGUILayout.Slider("Tilt sideways (T / G)", _rollDegrees, -90f, 90f);
        _alignToSlope = EditorGUILayout.Toggle("Start from slope", _alignToSlope);
        _sinkMeters = EditorGUILayout.FloatField("Sink into ground (m)", _sinkMeters);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Scale (x prefab)", EditorStyles.boldLabel);
        _heightScale = Mathf.Max(0.1f, EditorGUILayout.FloatField("Height", _heightScale));
        _widthScale = Mathf.Max(0.1f, EditorGUILayout.FloatField("Width", _widthScale));

        if (GUILayout.Button("Reset Turn, Tilt, Sink and Scale"))
        {
            _pendingYawDegrees = 0f; _tiltDegrees = 0f; _rollDegrees = 0f; _sinkMeters = 0f;
            _alignToSlope = false; _heightScale = 1f; _widthScale = 1f;
        }

        EditorGUILayout.LabelField("Saves as: " + (NeedsWorldFixed ? "World-fixed (exact rotation and height)" : "Terrain-anchored (sits on the ground)")
            + " · size: " + (NeedsWorldFixed || HasCustomScale ? "as set" : "random range of the prototype"), EditorStyles.miniLabel);

        EditorGUILayout.Space();
        EditorGUILayout.HelpBox(
            "PLACEMENT MODE ON:\n" +
            "  Move mouse over terrain → preview follows cursor\n" +
            "  Q / E → turn 15°   R / F → tilt 5°   T / G → tilt sideways 5°   (Shift = 1°)\n" +
            "  [ / ] → scale down / up 5% (height and width together)\n" +
            "  Click terrain → place selected prototype\n" +
            "  Ctrl+Click an object → remove it\n" +
            "  Escape → exit placement mode\n\n" +
            "PLACEMENT MODE OFF: normal Unity selection and editing.",
            MessageType.Info);
    }

    public void OnToolDeactivated()
    {
        _mode = EditMode.Off;
        DestroyGhost();
    }

    public void OnSceneGUI(SceneView view, MapObjectDatabase database, MapObjectPrototypeRegistry registry)
    {
        if (database == null || registry == null) return;

        if (_mode == EditMode.Place)
            DrawModeBanner(view);

        if (!Application.isPlaying || _mode != EditMode.Place)
        {
            DestroyGhost();
            return;
        }

        Event e = Event.current;

        int controlID = GUIUtility.GetControlID(FocusType.Passive);
        if (e.type == EventType.Layout)
            HandleUtility.AddDefaultControl(controlID);

        if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape)
        {
            _mode = EditMode.Off;
            DestroyGhost();
            e.Use();
            view.Repaint();
            return;
        }

        if (e.type == EventType.KeyDown && (e.keyCode == KeyCode.Q || e.keyCode == KeyCode.E))
        {
            float step = e.shift ? 1f : 15f;
            _pendingYawDegrees += (e.keyCode == KeyCode.E ? step : -step);
            _pendingYawDegrees = Mathf.Repeat(_pendingYawDegrees, 360f);
            e.Use();
            view.Repaint();
        }

        if (e.type == EventType.KeyDown && (e.keyCode == KeyCode.R || e.keyCode == KeyCode.F
                                         || e.keyCode == KeyCode.T || e.keyCode == KeyCode.G))
        {
            float step = e.shift ? 1f : 5f;
            if (e.keyCode == KeyCode.R) _tiltDegrees += step;
            if (e.keyCode == KeyCode.F) _tiltDegrees -= step;
            if (e.keyCode == KeyCode.T) _rollDegrees += step;
            if (e.keyCode == KeyCode.G) _rollDegrees -= step;
            _tiltDegrees = Mathf.Clamp(_tiltDegrees, -90f, 90f);
            _rollDegrees = Mathf.Clamp(_rollDegrees, -90f, 90f);
            e.Use();
            view.Repaint();
        }

        if (e.type == EventType.KeyDown && (e.keyCode == KeyCode.LeftBracket || e.keyCode == KeyCode.RightBracket))
        {
            float f = e.keyCode == KeyCode.RightBracket ? 1.05f : 1f / 1.05f;
            _heightScale = Mathf.Max(0.1f, _heightScale * f);
            _widthScale = Mathf.Max(0.1f, _widthScale * f);
            e.Use();
            view.Repaint();
        }

        // Hide the placement ghost while remove-intent (Ctrl/Cmd) is held — showing a "place
        // here" preview while the user is clearly trying to remove something is confusing.
        if (e.control || e.command)
        {
            if (_ghost != null) _ghost.SetActive(false);
            _ghostValidHit = false;
        }
        else
        {
            UpdateGhostPreview(registry, e);
        }

        if (e.type != EventType.MouseDown || e.button != 0) return;
        if (HandleUtility.nearestControl != controlID) return;

        Ray ray = HandleUtility.GUIPointToWorldRay(e.mousePosition);

        if (e.control || e.command)
        {
            if (TryPickMapObject(ray, 2000f, out var meta, out _))
            {
                Vector3 removedPos = meta.transform.position;
                database.Remove(meta.id);
                Debug.Log($"[SimplePlacementTool] Removed entry id={meta.id} ('{meta.gameObject.name}')");

                var loader = UnityEngine.Object.FindAnyObjectByType<ChunkObjectLoader>();
                loader?.ForceReprocessChunkObjectsAt(removedPos);

                GUIUtility.hotControl = 0;
                e.Use();
                view.Repaint();
            }
            return;
        }

        if (!_ghostValidHit) return;

        var anchor = NeedsWorldFixed ? MapObjectDatabase.AnchorMode.WorldFixed : MapObjectDatabase.AnchorMode.TerrainSurface;
        // (1,1,1) on a terrain-anchored object = use the prototype's random size range.
        Vector3 scale = new Vector3(_widthScale, _heightScale, _widthScale);
        ulong id = database.Add(_selectedPrototypeIndex, _ghostPosition, _ghostRotation, scale, anchor);
        Debug.Log($"[SimplePlacementTool] Added entry id={id} prototype={_selectedPrototypeIndex} at {_ghostPosition} " +
                  $"turn={_pendingYawDegrees:F1} tilt={_tiltDegrees:F1} side={_rollDegrees:F1} sink={_sinkMeters:F2} scale(h,w)=({_heightScale:F2},{_widthScale:F2}) {anchor}");

        var reprocessLoader = UnityEngine.Object.FindAnyObjectByType<ChunkObjectLoader>();
        reprocessLoader?.ForceReprocessChunkObjectsAt(_ghostHitPoint);

        GUIUtility.hotControl = 0;
        e.Use();
        view.Repaint();
    }

    private void UpdateGhostPreview(MapObjectPrototypeRegistry registry, Event e)
    {
        EnsureGhost(registry);
        if (_ghost == null) { _ghostValidHit = false; return; }

        Ray ray = HandleUtility.GUIPointToWorldRay(e.mousePosition);

        // Terrain-only: previously the ghost simply disappeared whenever a tree or an existing
        // fence was the nearest thing under the cursor, instead of previewing on the ground
        // behind it.
        if (STPTME.MapObjects.AuthoringRaycast.TryRaycastTerrain(ray, 2000f, out RaycastHit hit))
        {
            Vector3 sphereCenter = TerrainManagementSettings.Instance.sphereCenter;
            Vector3 radialUp = (hit.point - sphereCenter).normalized;
            Vector3 baseUp = _alignToSlope ? hit.normal : radialUp;
            if (Vector3.Dot(baseUp, radialUp) < 0f) baseUp = -baseUp;
            _ghostBaseRot = Quaternion.FromToRotation(Vector3.up, baseUp);

            _ghostHitPoint = hit.point;
            _ghostValidHit = true;
            // Turn first, then tilt about the turned object's own axes.
            _ghostRotation = _ghostBaseRot * Quaternion.Euler(0f, _pendingYawDegrees, 0f)
                           * Quaternion.Euler(_tiltDegrees, 0f, 0f) * Quaternion.Euler(0f, 0f, _rollDegrees);
            _ghostPosition = hit.point - radialUp * _sinkMeters;

            _ghost.SetActive(true);
            _ghost.transform.position = _ghostPosition;
            _ghost.transform.rotation = _ghostRotation;
            var proto = registry.entries[_selectedPrototypeIndex];
            Vector3 b = proto != null && proto.sourcePrefab != null ? proto.sourcePrefab.transform.localScale : Vector3.one;
            _ghost.transform.localScale = new Vector3(b.x * _widthScale, b.y * _heightScale, b.z * _widthScale);
        }
        else
        {
            _ghostValidHit = false;
            _ghost.SetActive(false);
        }
    }

    private void EnsureGhost(MapObjectPrototypeRegistry registry)
    {
        if (_ghost != null && _ghostPrototypeIndex == _selectedPrototypeIndex) return;

        DestroyGhost();

        if (_selectedPrototypeIndex < 0 || _selectedPrototypeIndex >= registry.entries.Length) return;
        var entry = registry.entries[_selectedPrototypeIndex];
        if (entry?.sourcePrefab == null) return;

        _ghost = Object.Instantiate(entry.sourcePrefab);
        _ghost.name = "__PlacementGhost";
        _ghost.hideFlags = HideFlags.DontSave;

        foreach (var col in _ghost.GetComponentsInChildren<Collider>())
            col.enabled = false;

        foreach (var meta in _ghost.GetComponentsInChildren<STPTME.MapObjects.MapObjectMetadata>())
            Object.DestroyImmediate(meta);

        _ghostPrototypeIndex = _selectedPrototypeIndex;
    }

    private void DestroyGhost()
    {
        if (_ghost != null)
            Object.Destroy(_ghost);
        _ghost = null;
        _ghostPrototypeIndex = -1;
        _ghostValidHit = false;
    }

    /// <summary>
    /// Resolves which placed map object is under the ray. Mesh geometry first (accurate, and
    /// unambiguous when bounding volumes overlap), falling back to pick spheres only when no
    /// real geometry was hit — e.g. clicking through a gap in a fence. In the fallback the
    /// SMALLEST sphere wins, so a small object enclosed by a larger object's sphere stays
    /// selectable instead of always losing to the enclosing volume.
    /// </summary>
    public static bool TryPickMapObject(Ray ray, float maxDist, out STPTME.MapObjects.MapObjectMetadata meta, out Vector3 hitPoint)
    {
        meta = null;
        hitPoint = Vector3.zero;

        int pickLayer = LayerMask.NameToLayer("MapObjectPicking");
        int pickMask = pickLayer >= 0 ? 1 << pickLayer : 0;
        int meshMask = ~pickMask;

        RaycastHit[] hits = Physics.RaycastAll(ray, maxDist, meshMask, QueryTriggerInteraction.Ignore);
        float bestDist = float.MaxValue;
        for (int i = 0; i < hits.Length; i++)
        {
            var m = hits[i].collider.GetComponentInParent<STPTME.MapObjects.MapObjectMetadata>();
            if (m == null || m.id == 0) continue;
            if (hits[i].distance < bestDist)
            {
                bestDist = hits[i].distance;
                meta = m;
                hitPoint = hits[i].point;
            }
        }
        if (meta != null) return true;

        if (!STPTME.MapObjects.MapObjectMetadata.PickSpheresEnabled) return false; // mesh-only mode
        if (pickMask == 0) return false;
        RaycastHit[] sphereHits = Physics.RaycastAll(ray, maxDist, pickMask, QueryTriggerInteraction.Collide);
        float smallestRadius = float.MaxValue;
        for (int i = 0; i < sphereHits.Length; i++)
        {
            var m = sphereHits[i].collider.GetComponentInParent<STPTME.MapObjects.MapObjectMetadata>();
            if (m == null || m.id == 0) continue;

            var sc = sphereHits[i].collider as SphereCollider;
            float worldRadius = sc != null
                ? sc.radius * Mathf.Max(Mathf.Abs(sc.transform.lossyScale.x),
                    Mathf.Max(Mathf.Abs(sc.transform.lossyScale.y), Mathf.Abs(sc.transform.lossyScale.z)))
                : float.MaxValue;

            if (worldRadius < smallestRadius)
            {
                smallestRadius = worldRadius;
                meta = m;
                hitPoint = sphereHits[i].point;
            }
        }
        return meta != null;
    }

    private void DrawModeBanner(SceneView view)
    {
        Handles.BeginGUI();
        var rect = new Rect(10, 10, 300, 64);
        EditorGUI.DrawRect(rect, new Color(0.1f, 0.5f, 0.2f, 0.85f));
        GUI.Label(new Rect(rect.x + 8, rect.y + 4, rect.width - 16, 18),
            "● PLACEMENT MODE ACTIVE", EditorStyles.whiteBoldLabel);
        GUI.Label(new Rect(rect.x + 8, rect.y + 24, rect.width - 16, 18),
            "Click = place · Ctrl+Click = remove · Esc = exit", EditorStyles.whiteMiniLabel);
        GUI.Label(new Rect(rect.x + 8, rect.y + 42, rect.width - 16, 18),
            $"Q/E turn {_pendingYawDegrees:F0}° · R/F tilt {_tiltDegrees:F0}° · T/G side {_rollDegrees:F0}° · [/] size {_heightScale:F2}x{_widthScale:F2} · sink {_sinkMeters:F1} m", EditorStyles.whiteMiniLabel);
        Handles.EndGUI();
    }
}
#endif