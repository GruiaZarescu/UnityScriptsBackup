using System.Collections.Generic;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
using UnityEngine.Rendering;
#endif

/// <summary>
/// Authoring helpers for the flat "cross" of face containers, working in SPHERE space so they
/// behave correctly across face seams:
///
///  • Seam labels — every container side is drawn in a colour + letter shared with the side it
///    really meets on the planet (A ↔ A), with arrows showing which way they run, so reversed
///    seams are obvious. Sides that already touch in the flat layout are drawn grey. Cube
///    corners get a matching number at each container corner.
///
///  • Cross-edge stamp — stamps a heightmap texture centred on the hovered point, laid out on the
///    planet's surface, and writes it into every terrain it overlaps on every face. A stamp over
///    a seam or a cube corner lands correctly on all faces it touches, and both sides of a seam
///    get identical stamp values, so it never introduces a step at the seam.
///
/// Put this on any GameObject in the flat-terrain scene and assign the 6 face containers
/// (index = FaceId: Up, Down, Left, Right, Forward, Back), or set Terrain Root to auto-fill.
/// </summary>
[ExecuteAlways]
public partial class CubeSphereAuthoring : MonoBehaviour
{
#if UNITY_EDITOR
    public enum StampMode { Add, Subtract, Max, Set }

    [Header("Scene")]
    [Tooltip("Index = FaceId: Up, Down, Left, Right, Forward, Back (same order as MeshSaver's prefab children).")]
    [SerializeField] private Transform[] faceContainers = new Transform[6];
    [Tooltip("Optional: the terrain prefab instance whose first 6 children are the face containers in FaceId order. Fills Face Containers when they're empty.")]
    [SerializeField] private Transform terrainRoot;
    [Tooltip("Face rotations/mirrors are read from this MeshSaver (same as the bake). Auto-found.")]
    [SerializeField] private MeshSaver meshSaver;

    [Header("Seam Labels")]
    [SerializeField] private bool showSeams = true;
    [SerializeField] private bool showCubeCorners = true;
    [SerializeField, Range(0f, 1f)] private float seamAlpha = 0.95f;

    [Header("Cross-Edge Stamp")]
    [Tooltip("While on: hover the flat terrains to preview, LEFT CLICK to stamp. [ / ] = size, , / . = rotate 15°, Esc = off.")]
    [SerializeField] private bool stampActive = false;
    [Tooltip("Grayscale heightmap (any import settings — it's read through the GPU, Read/Write not needed). White = full height.")]
    [SerializeField] private Texture2D stampTexture;
    [SerializeField] private StampMode stampMode = StampMode.Add;
    [Tooltip("Width of the stamp on the planet surface, in metres.")]
    [SerializeField, Min(1f)] private float stampSize = 500f;
    [Tooltip("Height of a white stamp pixel, in metres.")]
    [SerializeField] private float stampHeight = 100f;
    [Tooltip("Max / Set modes: stamp heights are measured from this terrain height (metres).")]
    [SerializeField] private float stampBaseHeight = 0f;
    [SerializeField] private float stampRotation = 0f;
    [Tooltip("Fraction of the stamp's half-width used to fade out toward its border (0 = hard edge).")]
    [SerializeField, Range(0f, 1f)] private float stampEdgeFalloff = 0.15f;
    [Tooltip("Round mask instead of square.")]
    [SerializeField] private bool stampCircular = false;
    [SerializeField, Range(0f, 1f)] private float stampStrength = 1f;

    // ─── runtime state ───
    private CubeSphereAtlas _atlas;
    private List<CubeSphereAtlas.Seam> _seams;
    private bool _dirty = true;


    private bool _hasHover;
    private Vector3 _hoverDir;

    private void OnEnable()
    {
        SceneView.duringSceneGui += OnSceneGUI;
        _dirty = true;
    }

    private void OnDisable()
    {
        SceneView.duringSceneGui -= OnSceneGUI;
    }

    private void OnValidate()
    {
        _dirty = true;
        SceneView.RepaintAll();
    }

    [ContextMenu("Rebuild Atlas")]
    public void Rebuild()
    {
        _dirty = true;
        EnsureAtlas();
        if (_seams != null)
        {
            foreach (var s in _seams)
                Debug.Log($"[CubeSphereAuthoring] Seam {SeamLetter(s.index)}: {(FaceId)s.faceA} {SideName(s.sideA)} ↔ " +
                          $"{(FaceId)s.faceB} {SideName(s.sideB)}{(s.reversed ? " (reversed)" : "")}{(s.adjacentInFlat ? " — already touching" : "")}");
        }
        SceneView.RepaintAll();
    }

    /// <summary>The atlas the seam labels and stamp use (null when there are no face containers).
    /// rebuild = re-read containers, orientations and projection.</summary>
    public CubeSphereAtlas GetAtlas(bool rebuild = false)
    {
        if (rebuild) _dirty = true;
        return EnsureAtlas() ? _atlas : null;
    }

    private bool EnsureAtlas()
    {
        if (!_dirty && _atlas != null) return _atlas.AnyValid;

        if (meshSaver == null) meshSaver = FindFirstObjectByType<MeshSaver>();
        if (terrainRoot != null && (faceContainers == null || faceContainers.Length < 6 || faceContainers[0] == null))
        {
            faceContainers = new Transform[6];
            for (int i = 0; i < 6 && i < terrainRoot.childCount; i++) faceContainers[i] = terrainRoot.GetChild(i);
        }

        _atlas = CubeSphereAtlas.Build(faceContainers, meshSaver);
        _seams = _atlas.ComputeSeams();
        _dirty = false;
        return _atlas.AnyValid;
    }

    // ═══════════════════════════════ scene GUI ═══════════════════════════════

    private void OnSceneGUI(SceneView view)
    {
        if (!showSeams && !stampActive) return;
        if (!EnsureAtlas()) return;

        Event e = Event.current;

        if (stampActive)
            HandleStampInput(view, e);

        if (e.type != EventType.Repaint) return;

        var prevZ = Handles.zTest;
        Handles.zTest = CompareFunction.Always;
        if (showSeams) DrawSeams();
        if (showCubeCorners) DrawCubeCorners();
        if (stampActive && _hasHover) DrawStampPreview(_hoverDir, ComponentStampSettings);
        Handles.zTest = prevZ;
    }

    // ─── seams ───

    private static readonly string Letters = "ABCDEFGHIJKLMNOPQRSTUVWX";
    private static string SeamLetter(int i) => i < Letters.Length ? Letters[i].ToString() : i.ToString();
    private static string SideName(int s) => s switch { 0 => "south", 1 => "east", 2 => "north", _ => "west" };

    private static Color SeamColor(int i, float a)
    {
        Color c = Color.HSVToRGB((i * 0.618034f) % 1f, 0.85f, 1f);
        c.a = a;
        return c;
    }

    private void DrawSeams()
    {
        foreach (var s in _seams)
        {
            Color col = s.adjacentInFlat ? new Color(0.6f, 0.6f, 0.6f, seamAlpha * 0.6f) : SeamColor(s.index, seamAlpha);
            string label = SeamLetter(s.index);
            DrawSide(s.faceA, s.sideA, col, label, false);
            // Side B arrows point the same physical way as side A's: when t on A runs against
            // t on B (reversed), B's arrows are drawn against its own t.
            DrawSide(s.faceB, s.sideB, col, label, s.reversed);
        }
    }

    /// <summary>Draws one container side as a thick line inset a little, with its letter and 3
    /// arrows. flip = arrows drawn against the side's own t direction.</summary>
    private void DrawSide(int f, int side, Color col, string label, bool flip)
    {
        ref var fc = ref _atlas.faces[f];
        Vector2 inward = CubeSphereAtlas.SideInward(side) * (fc.span * 0.004f);
        const int steps = 24;
        var pts = new Vector3[steps + 1];
        for (int i = 0; i <= steps; i++)
        {
            Vector2 p = _atlas.SidePoint(f, side, i / (float)steps) + inward;
            pts[i] = new Vector3(p.x, _atlas.SurfaceY(f, p.x, p.y) + 3f, p.y);
        }
        Handles.color = col;
        Handles.DrawAAPolyLine(6f, pts);

        // Arrows along the side, pointing in the shared physical direction.
        for (int k = 1; k <= 3; k++)
        {
            float t = k / 4f;
            float t0 = flip ? t + 0.02f : t - 0.02f;
            float t1 = flip ? t - 0.02f : t + 0.02f;
            Vector2 a = _atlas.SidePoint(f, side, t0) + inward * 3f;
            Vector2 b = _atlas.SidePoint(f, side, t1) + inward * 3f;
            Vector3 A = new Vector3(a.x, _atlas.SurfaceY(f, a.x, a.y) + 3f, a.y);
            Vector3 B = new Vector3(b.x, _atlas.SurfaceY(f, b.x, b.y) + 3f, b.y);
            Vector3 dir = (B - A).normalized;
            Vector3 side3 = Vector3.Cross(Vector3.up, dir) * (fc.span * 0.006f);
            Handles.DrawAAPolyLine(5f, B - dir * fc.span * 0.012f + side3, B, B - dir * fc.span * 0.012f - side3);
        }

        Vector2 lp = _atlas.SidePoint(f, side, 0.5f) + inward * 8f;
        var style = new GUIStyle(EditorStyles.boldLabel) { fontSize = 18, normal = { textColor = col } };
        Handles.Label(new Vector3(lp.x, _atlas.SurfaceY(f, lp.x, lp.y) + 6f, lp.y), label, style);
    }

    private void DrawCubeCorners()
    {
        var style = new GUIStyle(EditorStyles.boldLabel) { fontSize = 14 };
        for (int f = 0; f < 6; f++)
        {
            ref var fc = ref _atlas.faces[f];
            if (!fc.valid) continue;
            for (int side = 0; side < 4; side++)
            {
                Vector2 corner = _atlas.SidePoint(f, side, 0f);
                Vector3 dir = _atlas.FlatToDir(f, corner.x, corner.y);
                int id = CubeSphereAtlas.CubeCornerId(dir);
                Vector2 inset = (CubeSphereAtlas.SideInward(side) + CubeSphereAtlas.SideInward((side + 3) % 4)) * (fc.span * 0.015f);
                Vector2 p = corner + inset;
                style.normal.textColor = Color.HSVToRGB(id / 8f, 0.6f, 1f);
                Handles.Label(new Vector3(p.x, _atlas.SurfaceY(f, p.x, p.y) + 6f, p.y), $"●{id + 1}", style);
            }
        }
    }

    // ═══════════════════════════════ stamp ═══════════════════════════════

    /// <summary>Everything one stamp needs. The component builds it from its own fields; the
    /// "Cross-Edge Stamp" terrain tool builds it from Unity's active brush (texture, size,
    /// opacity) plus its own height/mode settings.</summary>
    public struct StampSettings
    {
        public Texture texture;       // null = flat (full value everywhere inside the mask)
        public StampMode mode;
        public float size;            // metres on the planet surface (full width)
        public float height;          // metres for a full-value texel
        public float baseHeight;      // Max / Set reference height (metres)
        public float rotation;        // degrees around the surface normal
        public float edgeFalloff;     // fraction of the half-width faded at the border
        public float strength;        // 0..1
        public bool circular;
        /// <summary>Non-null = paint this terrain layer (stamp value × mask = paint amount) instead of heights.</summary>
        public TerrainLayer paintLayer;
        /// <summary>Set mode only: the stamp never writes below this height (m). Lets a Set re-stamp
        /// fix an island while leaving the stamp's sea part at sea level instead of carving it.</summary>
        public float floor;
    }

    public StampSettings ComponentStampSettings => new StampSettings
    {
        texture = stampTexture, mode = stampMode, size = stampSize, height = stampHeight,
        baseHeight = stampBaseHeight, rotation = stampRotation, edgeFalloff = stampEdgeFalloff,
        strength = stampStrength, circular = stampCircular,
    };

    /// <summary>Stamps centred on a flat-scene point. Returns false if the point isn't on a loaded face.</summary>
    public bool ApplyStampAtFlat(Vector3 flat, StampSettings s)
    {
        if (!EnsureAtlas() || !_atlas.TryFlatToDir(flat, out _, out Vector3 n)) return false;
        ApplyStamp(n, s);
        return true;
    }

    /// <summary>The stamp's surface frame at a flat-scene point: n = centre direction, t1 = image right,
    /// t2 = image up (same as the stamp itself). Used to record a stamp's exact placement.</summary>
    public bool TryStampFrameAtFlat(Vector3 flat, float rotationDeg, out Vector3 n, out Vector3 t1, out Vector3 t2)
    {
        n = t1 = t2 = default;
        if (!EnsureAtlas() || !_atlas.TryFlatToDir(flat, out _, out n)) return false;
        StampFrame(n, rotationDeg, out t1, out t2);
        return true;
    }

    /// <summary>Draws the sphere-aware stamp outline (continues across seams onto partner faces).
    /// Call during a Repaint event.</summary>
    public void DrawStampPreviewAtFlat(Vector3 flat, StampSettings s)
    {
        if (!EnsureAtlas() || !_atlas.TryFlatToDir(flat, out _, out Vector3 n)) return;
        var prevZ = Handles.zTest;
        Handles.zTest = CompareFunction.Always;
        DrawStampPreview(n, s);
        Handles.zTest = prevZ;
    }

    private void HandleStampInput(SceneView view, Event e)
    {
        int controlId = GUIUtility.GetControlID(FocusType.Passive);
        if (e.type == EventType.Layout) HandleUtility.AddDefaultControl(controlId);

        if (e.type == EventType.MouseMove || e.type == EventType.MouseDrag || e.type == EventType.Layout)
        {
            _hasHover = TryPickFlat(e.mousePosition, out Vector3 flat) && _atlas.TryFlatToDir(flat, out _, out _hoverDir);
            if (e.type == EventType.MouseMove) view.Repaint();
        }

        if (e.type == EventType.KeyDown)
        {
            bool used = true;
            switch (e.keyCode)
            {
                case KeyCode.LeftBracket: stampSize = Mathf.Max(1f, stampSize / 1.1f); break;
                case KeyCode.RightBracket: stampSize *= 1.1f; break;
                case KeyCode.Comma: stampRotation = Mathf.Repeat(stampRotation - 15f, 360f); break;
                case KeyCode.Period: stampRotation = Mathf.Repeat(stampRotation + 15f, 360f); break;
                case KeyCode.Escape: stampActive = false; break;
                default: used = false; break;
            }
            if (used) { e.Use(); EditorUtility.SetDirty(this); view.Repaint(); }
        }

        if (e.type == EventType.MouseDown && e.button == 0 && !e.alt && _hasHover)
        {
            ApplyStamp(_hoverDir, ComponentStampSettings);
            e.Use();
        }
    }

    private bool TryPickFlat(Vector2 mouse, out Vector3 flat)
    {
        Ray ray = HandleUtility.GUIPointToWorldRay(mouse);
        if (Physics.Raycast(ray, out RaycastHit hit, 1e6f) && hit.collider is TerrainCollider)
        {
            flat = hit.point;
            return _atlas.FaceAtFlat(flat.x, flat.z) >= 0;
        }

        // No collider hit: intersect each face's base plane.
        for (int f = 0; f < 6; f++)
        {
            ref var fc = ref _atlas.faces[f];
            if (!fc.valid) continue;
            var plane = new Plane(Vector3.up, new Vector3(0f, fc.baseY, 0f));
            if (plane.Raycast(ray, out float d))
            {
                Vector3 p = ray.GetPoint(d);
                if (_atlas.FaceAtFlat(p.x, p.z) == f) { flat = p; return true; }
            }
        }
        flat = default;
        return false;
    }

    /// <summary>Tangent frame at the stamp centre: n = up, t1/t2 = the stamp's local X/Y on the
    /// surface, rotated by the stamp rotation. X starts along the centre face's plane axis A.</summary>
    private void StampFrame(Vector3 n, float rotationDeg, out Vector3 t1, out Vector3 t2)
    {
        int f = (int)FaceIdUtility.GetClosestFace(_atlas.sphereCenter + n, _atlas.sphereCenter);
        Vector3 refAxis = _atlas.faces[f].axisA;
        t1 = (refAxis - n * Vector3.Dot(refAxis, n)).normalized;
        if (t1.sqrMagnitude < 0.5f) t1 = Vector3.Cross(n, Vector3.right).normalized;
        // t1 = image right, t2 = image up, seen from OUTSIDE the planet (Cross(n, t1) gave a mirrored stamp).
        t2 = Vector3.Cross(t1, n);
        Quaternion rot = Quaternion.AngleAxis(rotationDeg, n);
        t1 = rot * t1;
        t2 = rot * t2;
    }

    /// <summary>Surface direction of stamp-local metres (x, y) around centre n. Lambert azimuthal
    /// equal-area: the stamp keeps its area on the sphere at any size (the old gnomonic layout
    /// shrank big stamps a lot — Pig Island lost about a quarter of its area). True scale at the
    /// centre; far from it, shapes squash radially / stretch sideways by cos(θ/2).</summary>
    private Vector3 StampLocalToDir(Vector3 n, Vector3 t1, Vector3 t2, float x, float y)
    {
        float rho = Mathf.Sqrt(x * x + y * y);
        if (rho < 1e-4f) return n;
        float R = _atlas.sphereRadius;
        float theta = 2f * Mathf.Asin(Mathf.Min(1f, rho / (2f * R)));
        Vector3 dirT = (t1 * x + t2 * y) / rho;
        return (n * Mathf.Cos(theta) + dirT * Mathf.Sin(theta)).normalized;
    }

    /// <summary>Inverse of StampLocalToDir: stamp-local metres of a surface direction.</summary>
    private Vector2 DirToStampLocal(Vector3 d, Vector3 n, Vector3 t1, Vector3 t2)
    {
        float c = Mathf.Clamp(Vector3.Dot(d, n), -1f, 1f);
        Vector3 p = d - n * c;
        float pm = p.magnitude;
        if (pm < 1e-7f) return Vector2.zero;
        float theta = Mathf.Acos(c);
        float rho = 2f * _atlas.sphereRadius * Mathf.Sin(theta * 0.5f);
        return new Vector2(Vector3.Dot(p, t1), Vector3.Dot(p, t2)) * (rho / pm);
    }

    // ─── image preview: the stamp itself, draped on the flat terrains (rebuilt only when it changes) ───
    private Mesh _previewMesh;
    private Material _previewMat;
    private (Vector3 n, float rot, float size, int tex, bool paint, bool circ) _previewKey;

    private void DrawStampImage(Vector3 n, Vector3 t1, Vector3 t2, StampSettings s)
    {
        if (_previewMat == null)
        {
            _previewMat = new Material(Shader.Find("Hidden/Internal-Colored")) { hideFlags = HideFlags.HideAndDontSave };
            _previewMat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            _previewMat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            _previewMat.SetInt("_Cull", (int)CullMode.Off);
            _previewMat.SetInt("_ZWrite", 0);
            _previewMat.SetInt("_ZTest", (int)CompareFunction.Always);
        }

        var key = (n, s.rotation, s.size, s.texture != null ? s.texture.GetInstanceID() : 0, s.paintLayer != null, s.circular);
        if (_previewMesh == null || !key.Equals(_previewKey))
        {
            _previewKey = key;
            BuildStampImageMesh(n, t1, t2, s);
        }
        _previewMat.SetPass(0);
        Graphics.DrawMeshNow(_previewMesh, Matrix4x4.identity);
    }

    private void BuildStampImageMesh(Vector3 n, Vector3 t1, Vector3 t2, StampSettings s)
    {
        const int G = 80;
        int vn = G + 1;
        float h = s.size * 0.5f;
        float[,] samples = GetStampSamples(s.texture);

        var verts = new Vector3[vn * vn];
        var cols = new Color[vn * vn];
        var face = new int[vn * vn];
        for (int j = 0; j < vn; j++)
        {
            for (int i = 0; i < vn; i++)
            {
                int k = j * vn + i;
                float u = i / (float)G, v = j / (float)G;
                face[k] = -1;
                if (s.circular && (u - 0.5f) * (u - 0.5f) + (v - 0.5f) * (v - 0.5f) > 0.25f) continue;
                Vector3 d = StampLocalToDir(n, t1, t2, (u - 0.5f) * s.size, (v - 0.5f) * s.size);
                if (!_atlas.DirToFlat(d, out int f, out Vector2 xz)) continue;
                face[k] = f;
                verts[k] = new Vector3(xz.x, _atlas.SurfaceY(f, xz.x, xz.y) + 3f, xz.y);
                float val = samples != null ? SampleBilinear(samples, u, v) : 1f;
                cols[k] = s.paintLayer != null
                    ? new Color(1f, 0.55f, 0.1f, 0.75f * val)                         // paint amount
                    : new Color(val, val, val, 0.6f);                                  // height: grey ramp
            }
        }

        var tris = new List<int>(G * G * 6);
        for (int j = 0; j < G; j++)
        {
            for (int i = 0; i < G; i++)
            {
                int a = j * vn + i, b = a + 1, c = a + vn, d = c + 1;
                int f = face[a];
                if (f < 0 || face[b] != f || face[c] != f || face[d] != f) continue;   // skip cells split by a seam
                tris.Add(a); tris.Add(c); tris.Add(b);
                tris.Add(b); tris.Add(c); tris.Add(d);
            }
        }

        if (_previewMesh == null)
            _previewMesh = new Mesh { hideFlags = HideFlags.HideAndDontSave, indexFormat = IndexFormat.UInt32 };
        _previewMesh.Clear();
        _previewMesh.vertices = verts;
        _previewMesh.colors = cols;
        _previewMesh.SetTriangles(tris, 0);
        _previewMesh.RecalculateBounds();
    }

    private void DrawStampPreview(Vector3 n, StampSettings s)
    {
        StampFrame(n, s.rotation, out Vector3 t1, out Vector3 t2);
        DrawStampImage(n, t1, t2, s);
        float h = s.size * 0.5f;

        // Outline sampled on the sphere, then drawn on whichever face each point lands on —
        // across a seam you see it continue on the partner face elsewhere in the cross.
        const int perSide = 32;
        var corners = s.circular ? null : new[] { new Vector2(-h, -h), new Vector2(h, -h), new Vector2(h, h), new Vector2(-h, h) };
        int total = s.circular ? 128 : perSide * 4;

        Handles.color = new Color(1f, 0.85f, 0.2f, 1f);
        Vector3 prevPos = default; int prevFace = -1;
        for (int i = 0; i <= total; i++)
        {
            Vector2 local;
            if (s.circular)
            {
                float a = i / (float)total * Mathf.PI * 2f;
                local = new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * h;
            }
            else
            {
                int side = (i / perSide) % 4;
                float t = (i % perSide) / (float)perSide;
                local = Vector2.Lerp(corners[side], corners[(side + 1) % 4], t);
            }

            Vector3 d = StampLocalToDir(n, t1, t2, local.x, local.y);
            if (!_atlas.DirToFlat(d, out int face, out Vector2 xz)) { prevFace = -1; continue; }
            Vector3 pos = new Vector3(xz.x, _atlas.SurfaceY(face, xz.x, xz.y) + 2f, xz.y);
            if (prevFace == face) Handles.DrawAAPolyLine(4f, prevPos, pos);
            prevPos = pos; prevFace = face;
        }

        // Centre + "up" arrow of the stamp image (its +Y), so rotation is readable.
        if (_atlas.DirToFlat(n, out int cf, out Vector2 cxz))
        {
            Vector3 c = new Vector3(cxz.x, _atlas.SurfaceY(cf, cxz.x, cxz.y) + 2f, cxz.y);
            Vector3 upDir = StampLocalToDir(n, t1, t2, 0f, h * 0.5f);
            if (_atlas.DirToFlat(upDir, out int uf, out Vector2 uxz) && uf == cf)
            {
                Vector3 u = new Vector3(uxz.x, _atlas.SurfaceY(cf, uxz.x, uxz.y) + 2f, uxz.y);
                Handles.DrawAAPolyLine(4f, c, u);
            }
            Handles.Label(c + Vector3.up * 4f,
                $"{s.mode}  {s.size:F0} m  ↑{s.height:F0} m  {s.rotation:F0}°" +
                (s.texture == null ? "  (no texture: flat)" : ""), EditorStyles.whiteBoldLabel);
        }
    }

    // Stamp texture cache (one entry per texture; brush and component textures alternate freely).
    private readonly Dictionary<int, (int hash, float[,] grid)> _stampCache = new Dictionary<int, (int, float[,])>();

    /// <summary>Texture as a float grid (0..1), read through a RenderTexture so it doesn't need
    /// Read/Write enabled. Alpha-only textures (many terrain brushes) use alpha, others red.</summary>
    private float[,] GetStampSamples(Texture tex)
    {
        if (tex == null) return null;
        int id = tex.GetInstanceID();
        int hash = tex.imageContentsHash.GetHashCode() ^ tex.width ^ (tex.height << 16);
        if (_stampCache.TryGetValue(id, out var cached) && cached.hash == hash) return cached.grid;

        int w = Mathf.Min(tex.width, 4096), h = Mathf.Min(tex.height, 4096);
        var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
        var prev = RenderTexture.active;
        Graphics.Blit(tex, rt);
        RenderTexture.active = rt;
        var read = new Texture2D(w, h, TextureFormat.RGBAFloat, false, true);
        read.ReadPixels(new Rect(0, 0, w, h), 0, 0);
        read.Apply();
        RenderTexture.active = prev;
        RenderTexture.ReleaseTemporary(rt);

        var gf = tex.graphicsFormat;
        bool alphaOnly = tex is Texture2D t2 && t2.format == TextureFormat.Alpha8;
        // An sRGB-imported heightmap gets gamma-decoded by the blit in a Linear project; undo that
        // so the stamp uses the grey values as painted. (Import heightmaps with sRGB off to skip this.)
        bool undoGamma = !alphaOnly && PlayerSettings.colorSpace == ColorSpace.Linear
                      && UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsSRGBFormat(gf);

        var px = read.GetPixelData<Color>(0);
        var grid = new float[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                Color c = px[y * w + x];
                float v = alphaOnly ? c.a : c.r;
                if (undoGamma) v = Mathf.LinearToGammaSpace(v);
                grid[y, x] = Mathf.Clamp01(v);
            }
        DestroyImmediate(read);

        _stampCache[id] = (hash, grid);
        return grid;
    }

    private static float SampleBilinear(float[,] g, float u, float v)
    {
        int h = g.GetLength(0), w = g.GetLength(1);
        float fx = Mathf.Clamp(u * (w - 1), 0f, w - 1);
        float fy = Mathf.Clamp(v * (h - 1), 0f, h - 1);
        int x0 = (int)fx, y0 = (int)fy;
        int x1 = Mathf.Min(x0 + 1, w - 1), y1 = Mathf.Min(y0 + 1, h - 1);
        float tx = fx - x0, ty = fy - y0;
        float a = Mathf.Lerp(g[y0, x0], g[y0, x1], tx);
        float b = Mathf.Lerp(g[y1, x0], g[y1, x1], tx);
        return Mathf.Lerp(a, b, ty);
    }

    /// <summary>Stamp value (0..1) at a surface direction, or -1 if outside; mask = edge fade × strength.</summary>
    private float StampValueAt(Vector3 d, Vector3 n, Vector3 t1, Vector3 t2, in StampSettings s, float[,] samples, out float mask)
    {
        mask = 0f;
        Vector2 local = DirToStampLocal(d, n, t1, t2);
        float x = local.x, y = local.y;
        float u = x / s.size + 0.5f;
        float v = y / s.size + 0.5f;
        if (u < 0f || u > 1f || v < 0f || v > 1f) return -1f;

        // Distance to the border, as a fraction of the half-width (1 at centre, 0 at border).
        float edge = s.circular
            ? 1f - Mathf.Sqrt((u - 0.5f) * (u - 0.5f) + (v - 0.5f) * (v - 0.5f)) * 2f
            : Mathf.Min(Mathf.Min(u, 1f - u), Mathf.Min(v, 1f - v)) * 2f;
        if (edge <= 0f) return -1f;
        mask = s.edgeFalloff > 1e-4f ? Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(edge / s.edgeFalloff)) : 1f;
        mask *= s.strength;

        return samples != null ? SampleBilinear(samples, u, v) : 1f;
    }

    /// <summary>Terrains a stamp centred on n can touch, with the bbox of the 17×17 coarse test
    /// samples (0..16 per axis) inside its angular radius.</summary>
    private List<(Terrain t, int face, int gx0, int gz0, int gx1, int gz1)> StampCandidates(Vector3 n, float size)
    {
        const int G = 16;
        float R = _atlas.sphereRadius;
        float stampAng = 2f * Mathf.Asin(Mathf.Min(1f, size * 0.5f * 1.4143f / (2f * R))) * 1.02f;
        var list = new List<(Terrain, int, int, int, int, int)>();
        for (int f = 0; f < 6; f++)
        {
            ref var fc = ref _atlas.faces[f];
            if (!fc.valid) continue;
            foreach (var terrain in fc.terrains)
            {
                Vector3 tp = terrain.GetPosition();
                Vector3 tsize = terrain.terrainData.size;
                float stepX = tsize.x / G, stepZ = tsize.z / G;
                float spacingAng = Mathf.Max(stepX, stepZ) * 1.5f / R;
                float cosLimit = Mathf.Cos(Mathf.Min(stampAng + spacingAng, Mathf.PI));
                int gx0 = int.MaxValue, gx1 = -1, gz0 = int.MaxValue, gz1 = -1;
                for (int gz = 0; gz <= G; gz++)
                    for (int gx = 0; gx <= G; gx++)
                    {
                        Vector3 d = _atlas.FlatToDir(f, tp.x + gx * stepX, tp.z + gz * stepZ);
                        if (Vector3.Dot(d, n) < cosLimit) continue;
                        gx0 = Mathf.Min(gx0, gx); gx1 = Mathf.Max(gx1, gx);
                        gz0 = Mathf.Min(gz0, gz); gz1 = Mathf.Max(gz1, gz);
                    }
                if (gx1 < 0) continue;
                list.Add((terrain, f, gx0, gz0, gx1, gz1));
            }
        }
        return list;
    }

    /// <summary>Pixel rect (of a res×res grid whose pixel i sits at i/(res-1) or (i+0.5)/res) covering
    /// coarse samples gx0..gx1 / gz0..gz1 with one sample of margin.</summary>
    private static void CoarseToPixels(int gx0, int gz0, int gx1, int gz1, int res, int span, out int x0, out int y0, out int w, out int h)
    {
        const int G = 16;
        float pxPerStep = span / (float)G;
        x0 = Mathf.Clamp(Mathf.FloorToInt((gx0 - 1) * pxPerStep), 0, res - 1);
        int x1 = Mathf.Clamp(Mathf.CeilToInt((gx1 + 1) * pxPerStep), 0, res - 1);
        y0 = Mathf.Clamp(Mathf.FloorToInt((gz0 - 1) * pxPerStep), 0, res - 1);
        int y1 = Mathf.Clamp(Mathf.CeilToInt((gz1 + 1) * pxPerStep), 0, res - 1);
        w = x1 - x0 + 1;
        h = y1 - y0 + 1;
    }

    /// <summary>Undo for big stamps would copy every touched heightmap/alphamap (hundreds of MB),
    /// so above this many terrains the stamp asks first and skips Undo.</summary>
    private const int MaxUndoTerrains = 12;

    private static bool ConfirmBigStamp(int count, string what)
    {
        if (count <= MaxUndoTerrains) return true;
        return EditorUtility.DisplayDialog("Big cross-edge stamp",
            $"This {what} touches {count} terrains. To avoid a huge memory spike it will NOT be undoable.\n\n" +
            "Save the scene first if you want a way back. Continue?", "Stamp", "Cancel");
    }

    private void ApplyStamp(Vector3 n, StampSettings s)
    {
        if (s.size <= 0f) return;
        if (s.paintLayer != null) { ApplyTextureStamp(n, s); return; }

        StampFrame(n, s.rotation, out Vector3 t1, out Vector3 t2);
        float[,] samples = GetStampSamples(s.texture);

        // ── 1. Which terrains, and which pixel rectangle of each ──
        var jobs = new List<(Terrain t, int face, int x0, int y0, int w, int h)>();
        foreach (var c in StampCandidates(n, s.size))
        {
            int res = c.t.terrainData.heightmapResolution;
            CoarseToPixels(c.gx0, c.gz0, c.gx1, c.gz1, res, res - 1, out int x0, out int y0, out int w, out int h);
            jobs.Add((c.t, c.face, x0, y0, w, h));
        }
        if (jobs.Count == 0) return;
        if (!ConfirmBigStamp(jobs.Count, "stamp")) return;

        if (jobs.Count <= MaxUndoTerrains)
        {
            var undoObjects = new Object[jobs.Count];
            for (int i = 0; i < jobs.Count; i++) undoObjects[i] = jobs[i].t.terrainData;
            Undo.RegisterCompleteObjectUndo(undoObjects, "Cross-Edge Stamp");
        }

        // ── 2. Write ──
        int touched = 0;
        var clipped = new List<string>();
        foreach (var job in jobs)
        {
            var terrain = job.t;
            var td = terrain.terrainData;
            int f = job.face;

            Vector3 tp = terrain.GetPosition();
            float sizeY = td.size.y;
            int res = td.heightmapResolution;
            float pxToX = td.size.x / (res - 1), pxToZ = td.size.z / (res - 1);
            float[,] heights = td.GetHeights(job.x0, job.y0, job.w, job.h);
            bool changed = false;
            int clipHi = 0, clipLo = 0;

            for (int y = 0; y < job.h; y++)
            {
                float wz = tp.z + (job.y0 + y) * pxToZ;
                for (int x = 0; x < job.w; x++)
                {
                    float wx = tp.x + (job.x0 + x) * pxToX;
                    Vector3 d = _atlas.FlatToDir(f, wx, wz);
                    float v = StampValueAt(d, n, t1, t2, s, samples, out float mask);
                    if (v < 0f || mask <= 0f) continue;

                    float hM = heights[y, x] * sizeY;
                    float newM;
                    switch (s.mode)
                    {
                        case StampMode.Add:      newM = hM + v * s.height * mask; break;
                        case StampMode.Subtract: newM = hM - v * s.height * mask; break;
                        case StampMode.Max:      newM = Mathf.Max(hM, Mathf.Lerp(hM, s.baseHeight + v * s.height, mask)); break;
                        default:                 newM = Mathf.Lerp(hM, Mathf.Max(s.floor, s.baseHeight + v * s.height), mask); break;
                    }
                    float n01 = newM / sizeY;
                    if (n01 > 1f) clipHi++;
                    else if (n01 < 0f) clipLo++;
                    heights[y, x] = Mathf.Clamp01(n01);
                    changed = true;
                }
            }

            if (clipHi > 0 || clipLo > 0)
                clipped.Add($"{terrain.name} (face {(FaceId)f}, Terrain Height {sizeY:F0} m): {clipHi} px above the top, {clipLo} px below 0");
            if (!changed) continue;
            td.SetHeightsDelayLOD(job.x0, job.y0, heights);
            td.SyncHeightmap();
            EditorUtility.SetDirty(td);
            touched++;
        }

        Debug.Log($"[CubeSphereAuthoring] Stamp ({s.mode}, {s.size:F0} m) written to {touched} terrain(s).");
        if (clipped.Count > 0)
            Debug.LogWarning("[CubeSphereAuthoring] Stamp hit the terrain height limit (the result was clamped flat) on " +
                             clipped.Count + " terrain(s). Check their Terrain Height:\n  " + string.Join("\n  ", clipped));
    }

    /// <summary>Paints s.paintLayer where the stamp is: paint amount = stamp value × mask, blended
    /// over what's there (other layers scale down so the weights still sum to 1). Adds the layer to
    /// any touched terrain that doesn't have it yet.</summary>
    private void ApplyTextureStamp(Vector3 n, StampSettings s)
    {
        StampFrame(n, s.rotation, out Vector3 t1, out Vector3 t2);
        float[,] samples = GetStampSamples(s.texture);

        var cands = StampCandidates(n, s.size);
        if (cands.Count == 0) return;
        if (!ConfirmBigStamp(cands.Count, "texture stamp")) return;

        if (cands.Count <= MaxUndoTerrains)
        {
            var undoObjects = new Object[cands.Count];
            for (int i = 0; i < cands.Count; i++) undoObjects[i] = cands[i].t.terrainData;
            Undo.RegisterCompleteObjectUndo(undoObjects, "Cross-Edge Texture Stamp");
        }

        int touched = 0;
        foreach (var c in cands)
        {
            var terrain = c.t;
            var td = terrain.terrainData;
            int f = c.face;

            // Layer index on this terrain (add it if missing).
            var layers = td.terrainLayers;
            int li = System.Array.IndexOf(layers, s.paintLayer);
            if (li < 0)
            {
                var grown = new TerrainLayer[layers.Length + 1];
                layers.CopyTo(grown, 0);
                grown[layers.Length] = s.paintLayer;
                td.terrainLayers = grown;
                li = layers.Length;
            }

            int res = td.alphamapResolution;
            CoarseToPixels(c.gx0, c.gz0, c.gx1, c.gz1, res, res, out int x0, out int y0, out int w, out int h);
            float[,,] maps = td.GetAlphamaps(x0, y0, w, h);
            int L = maps.GetLength(2);

            Vector3 tp = terrain.GetPosition();
            Vector3 size = td.size;
            bool changed = false;
            for (int y = 0; y < h; y++)
            {
                float wz = tp.z + (y0 + y + 0.5f) / res * size.z;
                for (int x = 0; x < w; x++)
                {
                    float wx = tp.x + (x0 + x + 0.5f) / res * size.x;
                    Vector3 d = _atlas.FlatToDir(f, wx, wz);
                    float v = StampValueAt(d, n, t1, t2, s, samples, out float mask);
                    if (v < 0f) continue;
                    float amount = Mathf.Clamp01(v * mask);
                    if (amount <= 0f) continue;

                    float a = maps[y, x, li];
                    float aNew = a + (1f - a) * amount;
                    float rest = 1f - a;
                    float k = rest > 1e-6f ? (1f - aNew) / rest : 0f;
                    for (int l = 0; l < L; l++)
                        maps[y, x, l] = l == li ? aNew : maps[y, x, l] * k;
                    changed = true;
                }
            }
            if (!changed) continue;
            td.SetAlphamaps(x0, y0, maps);
            EditorUtility.SetDirty(td);
            touched++;
        }
        Debug.Log($"[CubeSphereAuthoring] Texture stamp '{s.paintLayer.name}' ({s.size:F0} m) painted on {touched} terrain(s).");
    }
#endif
}
