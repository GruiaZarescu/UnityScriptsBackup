#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

/// <summary>
/// Low-resolution live preview of the planet built from the flat face containers, using the same
/// mapping as the bake (CubeSphereAtlas: container → face orientation → projection → sphere).
///
///   Left-drag / right-drag : orbit          Scroll : zoom
///   Left click             : jump the Scene view to that spot on the flat terrains
///   Red marker             : where the Scene view currently is
///
/// Re-samples only the face whose terrain changed (Unity brushes, cross-edge stamp, undo), throttled.
/// Moving containers or changing MeshSaver's orientations / the projection needs "Rebuild".
/// </summary>
public class PlanetPreviewWindow : EditorWindow
{
    [MenuItem("Tools/STPTME/Planet Preview")]
    public static void Open()
    {
        var w = GetWindow<PlanetPreviewWindow>("Planet Preview");
        w.minSize = new Vector2(320, 320);
        w.Show();
    }

    // ─── settings (persist with the window) ───
    [SerializeField] private int resolution = 96;
    [SerializeField] private float exaggeration = 1f;
    [SerializeField] private float reliefShading = 1f;
    [SerializeField] private bool showFaceEdges = true;
    [SerializeField] private bool autoRefresh = true;
    [SerializeField] private bool showSceneViewMarker = true;
    [SerializeField] private bool showSettings = true;
    [SerializeField] private Gradient heightGradient = DefaultGradient();
    [SerializeField] private float yaw = 30f, pitch = 25f, distance = 3.2f;

    public enum ColourMode { Height, Texture, Blend }
    [SerializeField] private ColourMode colourMode = ColourMode.Texture;
    [SerializeField] private float textureBlend = 0.7f;
    [SerializeField] private bool showLayerColours = false;

    [Tooltip("Painted layer that means 'sea'. Everything else counts as land in the coverage stat.")]
    [SerializeField] private TerrainLayer oceanLayer;
    [Tooltip("Sea level above the planet base (m). Only used for the km² figure; the % doesn't depend on it.")]
    [SerializeField] private float seaLevel = 1000f;

    [Serializable]
    private class LayerColourOverride
    {
        public TerrainLayer layer;
        public bool enabled;
        public Color colour = Color.magenta;
    }
    [SerializeField] private List<LayerColourOverride> layerOverrides = new List<LayerColourOverride>();

    private readonly Dictionary<TerrainLayer, Color> _autoLayerColour = new Dictionary<TerrainLayer, Color>();
    private readonly Dictionary<Terrain, Texture2D[]> _alphaCache = new Dictionary<Terrain, Texture2D[]>();
    private readonly List<Texture2D> _alphaCopies = new List<Texture2D>();
    private readonly List<TerrainLayer> _sceneLayers = new List<TerrainLayer>();

    private class FaceCache
    {
        public Mesh mesh;
        public Vector3[] dirs;
        public float[] heights;
        /// <summary>Layers painted anywhere on this face, and per-vertex weights for them
        /// (vertex k, layer l at k * layers.Length + l). Resolved to colours at colouring time, so
        /// colour overrides apply without resampling.</summary>
        public TerrainLayer[] layers = Array.Empty<TerrainLayer>();
        public float[] weights = Array.Empty<float>();
        public bool valid;
        public int res;
    }

    private CubeSphereAuthoring _authoring;
    private CubeSphereAtlas _atlas;
    private PreviewRenderUtility _pru;
    private Material _mat, _markerMat;
    private Mesh _markerRed, _markerYellow;
    private readonly FaceCache[] _faces = new FaceCache[6];
    private readonly bool[] _faceDirty = new bool[6];
    private bool _anyDirty = true, _atlasDirty = true;
    private double _lastChange;
    private float _minH, _maxH;
    private string _status = "";
    private float _landPercent = -1f;
    private float _landKm2, _sphereKm2;
    private readonly float[] _faceLandPercent = new float[6];

    private Vector2 _mouseDown;
    private bool _dragging;
    private bool _hasHover;
    private int _hoverFace;
    private Vector2 _hoverFlat;
    private Vector3 _hoverDir;
    private Vector3 _lastPivot;
    private Rect _previewRect;

    // ═══════════════════════════════ lifecycle ═══════════════════════════════

    private void OnEnable()
    {
        wantsMouseMove = true;
        _pru = new PreviewRenderUtility();
        _pru.camera.fieldOfView = 30f;
        _pru.camera.nearClipPlane = 0.001f;
        _pru.camera.farClipPlane = 50f;
        _pru.camera.clearFlags = CameraClearFlags.SolidColor;
        _pru.camera.backgroundColor = new Color(0.07f, 0.08f, 0.11f, 1f);

        _mat = MakeMaterial(CullMode.Back);
        _markerMat = MakeMaterial(CullMode.Off);
        _markerRed = MakeMarker(new Color(1f, 0.15f, 0.1f));
        _markerYellow = MakeMarker(new Color(1f, 0.9f, 0.2f));

        TerrainCallbacks.heightmapChanged += OnHeightmapChanged;
        TerrainCallbacks.textureChanged += OnTextureChanged;
        Undo.undoRedoPerformed += OnUndoRedo;
        SceneView.duringSceneGui += OnSceneViewGui;
        EditorApplication.update += OnEditorUpdate;
        MarkAllDirty(true);
    }

    private void OnDisable()
    {
        TerrainCallbacks.heightmapChanged -= OnHeightmapChanged;
        TerrainCallbacks.textureChanged -= OnTextureChanged;
        Undo.undoRedoPerformed -= OnUndoRedo;
        SceneView.duringSceneGui -= OnSceneViewGui;
        EditorApplication.update -= OnEditorUpdate;
        ClearAlphaCache();

        _pru?.Cleanup();
        _pru = null;
        for (int f = 0; f < 6; f++)
        {
            if (_faces[f]?.mesh != null) DestroyImmediate(_faces[f].mesh);
            _faces[f] = null;
        }
        if (_mat != null) DestroyImmediate(_mat);
        if (_markerMat != null) DestroyImmediate(_markerMat);
        if (_markerRed != null) DestroyImmediate(_markerRed);
        if (_markerYellow != null) DestroyImmediate(_markerYellow);
    }

    private static Material MakeMaterial(CullMode cull)
    {
        var m = new Material(Shader.Find("Hidden/Internal-Colored")) { hideFlags = HideFlags.HideAndDontSave };
        m.SetInt("_SrcBlend", (int)BlendMode.One);
        m.SetInt("_DstBlend", (int)BlendMode.Zero);
        m.SetInt("_Cull", (int)cull);
        m.SetInt("_ZWrite", 1);
        m.SetInt("_ZTest", (int)CompareFunction.LessEqual);
        return m;
    }

    /// <summary>Small vertex-coloured octahedron (built-in meshes have no vertex colours).</summary>
    private static Mesh MakeMarker(Color c)
    {
        var m = new Mesh { hideFlags = HideFlags.HideAndDontSave };
        m.vertices = new[] { Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back };
        m.triangles = new[] { 0, 2, 4, 4, 2, 1, 1, 2, 5, 5, 2, 0, 4, 3, 0, 1, 3, 4, 5, 3, 1, 0, 3, 5 };
        var cols = new Color[6];
        for (int i = 0; i < 6; i++) cols[i] = c;
        m.colors = cols;
        return m;
    }

    private static Gradient DefaultGradient()
    {
        var g = new Gradient();
        g.SetKeys(
            new[]
            {
                new GradientColorKey(new Color(0.62f, 0.55f, 0.38f), 0f),
                new GradientColorKey(new Color(0.30f, 0.48f, 0.20f), 0.25f),
                new GradientColorKey(new Color(0.22f, 0.38f, 0.16f), 0.5f),
                new GradientColorKey(new Color(0.45f, 0.38f, 0.30f), 0.75f),
                new GradientColorKey(new Color(0.95f, 0.95f, 0.97f), 1f),
            },
            new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(1f, 1f) });
        return g;
    }

    // ═══════════════════════════════ change tracking ═══════════════════════════════

    private void MarkAllDirty(bool atlasToo)
    {
        if (atlasToo) _atlasDirty = true;
        for (int f = 0; f < 6; f++) _faceDirty[f] = true;
        _anyDirty = true;
        _lastChange = EditorApplication.timeSinceStartup;
    }

    private void OnTextureChanged(Terrain terrain, string textureName, RectInt region, bool synched)
    {
        // The CPU copy is what's read; Unity refreshes it when the stroke syncs (synched == true),
        // which fires another change and re-samples, so mid-stroke stale reads fix themselves.
        if (textureName != TerrainData.AlphamapTextureName) return;
        HandleTerrainChanged(terrain);
    }

    private void OnHeightmapChanged(Terrain terrain, RectInt region, bool synched) => HandleTerrainChanged(terrain);

    // Not "OnTerrainChanged": Unity reserves that name as a message with an int parameter.
    private void HandleTerrainChanged(Terrain terrain)
    {
        if (!autoRefresh) return;
        if (_atlas == null) { MarkAllDirty(true); return; }
        for (int f = 0; f < 6; f++)
        {
            var fc = _atlas.faces[f];
            if (!fc.valid) continue;
            foreach (var t in fc.terrains)
            {
                if (t != terrain) continue;
                _faceDirty[f] = true;
                _anyDirty = true;
                _lastChange = EditorApplication.timeSinceStartup;
                return;
            }
        }
    }

    private void OnUndoRedo()
    {
        if (autoRefresh) MarkAllDirty(false);
    }

    private void OnSceneViewGui(SceneView sv)
    {
        if (!showSceneViewMarker) return;
        if ((sv.pivot - _lastPivot).sqrMagnitude > 1f)
        {
            _lastPivot = sv.pivot;
            Repaint();
        }
    }

    private void OnEditorUpdate()
    {
        // Throttled: brushes fire heightmapChanged every stroke tick.
        if (_anyDirty && EditorApplication.timeSinceStartup - _lastChange > 0.35)
        {
            RebuildDirty();
            Repaint();
        }
    }

    // ═══════════════════════════════ building ═══════════════════════════════

    private bool EnsureAtlas()
    {
        if (!_atlasDirty && _atlas != null) return true;
        if (_authoring == null) _authoring = FindFirstObjectByType<CubeSphereAuthoring>();
        _atlas = _authoring != null ? _authoring.GetAtlas(true) : null;
        _atlasDirty = false;
        if (_atlas == null)
        {
            _status = "No CubeSphereAuthoring with face containers in the open scene.";
            return false;
        }
        return true;
    }

    private void RebuildDirty()
    {
        _anyDirty = false;
        if (!EnsureAtlas()) return;

        var sw = Stopwatch.StartNew();
        int rebuilt = 0;
        for (int f = 0; f < 6; f++)
        {
            if (!_faceDirty[f] && _faces[f] != null && _faces[f].res == resolution) continue;
            SampleFace(f);
            _faceDirty[f] = false;
            rebuilt++;
        }

        CollectSceneLayers();
        if (oceanLayer == null) oceanLayer = _sceneLayers.Find(l => l.name.IndexOf("sand", StringComparison.OrdinalIgnoreCase) >= 0);
        ComputeCoverage();
        ApplyAllGeometry();

        int valid = 0;
        for (int f = 0; f < 6; f++) if (_atlas.faces[f].valid) valid++;
        _status = $"{valid}/6 faces from the scene · {resolution}² per face · {(_atlas.equiAngular ? "equi-angular" : "gnomonic")} · " +
                  $"heights {_minH:F0}…{_maxH:F0} m · resampled {rebuilt} face(s) in {sw.ElapsedMilliseconds} ms";
    }

    /// <summary>Samples the terrain height along a regular grid in the face's PLANE (u, v), so the
    /// preview mesh is laid out exactly like the planet regardless of the container's rotation/mirror.</summary>
    private void SampleFace(int f)
    {
        var cache = _faces[f] ??= new FaceCache();
        int n = Mathf.Clamp(resolution, 8, 512);
        int vn = n + 1;
        cache.res = n;
        cache.dirs = new Vector3[vn * vn];
        cache.heights = new float[vn * vn];

        var face = _atlas.faces[f];
        cache.valid = face.valid;

        // Union of the layers used by this face's terrains (each terrain can list its own).
        var layerIndex = new Dictionary<TerrainLayer, int>();
        var layerList = new List<TerrainLayer>();
        if (face.valid)
        {
            foreach (var t in face.terrains)
            {
                DropAlphamaps(t);   // force a fresh read of the painted weights
                foreach (var l in t.terrainData.terrainLayers)
                {
                    if (l == null || layerIndex.ContainsKey(l)) continue;
                    layerIndex[l] = layerList.Count;
                    layerList.Add(l);
                }
            }
        }
        cache.layers = layerList.ToArray();
        int L = cache.layers.Length;
        cache.weights = new float[vn * vn * L];

        for (int j = 0; j < vn; j++)
        {
            float v = j / (float)n;
            float b = CubeProjection.FactorToCube(v * 2f - 1f, _atlas.equiAngular);
            for (int i = 0; i < vn; i++)
            {
                float u = i / (float)n;
                float a = CubeProjection.FactorToCube(u * 2f - 1f, _atlas.equiAngular);
                int k = j * vn + i;
                cache.dirs[k] = (face.localUp + a * face.axisA + b * face.axisB).normalized;

                if (face.valid)
                {
                    CubeSphereAtlas.PlaneToContainerNormalized(face.orientation, u, v, out float wx, out float wz);
                    float x = face.minX + wx * face.span;
                    float z = face.minZ + wz * face.span;
                    cache.heights[k] = _atlas.SurfaceY(f, x, z) - face.baseY;
                    if (L > 0) SampleWeights(f, x, z, layerIndex, cache.weights, k * L);
                }
            }
        }
    }

    /// <summary>Bilinear painted-layer weights of the terrain under a flat point, written into the
    /// face's weight array (slot = the layer's index in the face's union list).</summary>
    private void SampleWeights(int f, float x, float z, Dictionary<TerrainLayer, int> layerIndex, float[] dst, int offset)
    {
        Terrain t = _atlas.TerrainAt(f, x, z);
        if (t == null) return;
        TerrainData td = t.terrainData;
        TerrainLayer[] tl = td.terrainLayers;
        if (tl == null || tl.Length == 0) return;

        Texture2D[] maps = GetAlphamaps(t);
        if (maps == null) return;

        Vector3 p = t.GetPosition();
        Vector3 size = td.size;
        float nu = Mathf.Clamp01((x - p.x) / size.x);
        float nv = Mathf.Clamp01((z - p.z) / size.z);
        // Alphamap texels are centred like the heightmap: map [0,1] onto texel centres.
        int res = td.alphamapResolution;
        float tu = (nu * (res - 1) + 0.5f) / res;
        float tv = (nv * (res - 1) + 0.5f) / res;

        for (int m = 0; m < maps.Length; m++)
        {
            if (maps[m] == null) continue;
            Color w = maps[m].GetPixelBilinear(tu, tv);
            for (int ch = 0; ch < 4; ch++)
            {
                int li = m * 4 + ch;
                if (li >= tl.Length) break;
                TerrainLayer layer = tl[li];
                if (layer == null || !layerIndex.TryGetValue(layer, out int slot)) continue;
                dst[offset + slot] += w[ch];
            }
        }
    }

    /// <summary>CPU-readable copies of a terrain's alphamap textures (the originals when they're
    /// readable, otherwise a GPU readback), cached until that face is re-sampled.</summary>
    private Texture2D[] GetAlphamaps(Terrain t)
    {
        if (_alphaCache.TryGetValue(t, out var cached)) return cached;

        TerrainData td = t.terrainData;
        int count = td.alphamapTextureCount;
        var result = new Texture2D[count];
        for (int i = 0; i < count; i++)
        {
            Texture2D src = td.GetAlphamapTexture(i);
            if (src == null) continue;
            if (src.isReadable) { result[i] = src; continue; }

            var rt = RenderTexture.GetTemporary(src.width, src.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            Graphics.Blit(src, rt);
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            var copy = new Texture2D(src.width, src.height, TextureFormat.RGBA32, false, true) { hideFlags = HideFlags.HideAndDontSave };
            copy.ReadPixels(new Rect(0, 0, src.width, src.height), 0, 0, false);
            copy.Apply(false, false);
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
            _alphaCopies.Add(copy);
            result[i] = copy;
        }
        _alphaCache[t] = result;
        return result;
    }

    private void DropAlphamaps(Terrain t)
    {
        if (!_alphaCache.TryGetValue(t, out var maps)) return;
        foreach (var m in maps)
            if (m != null && _alphaCopies.Remove(m)) DestroyImmediate(m);
        _alphaCache.Remove(t);
    }

    private void ClearAlphaCache()
    {
        foreach (var c in _alphaCopies) if (c != null) DestroyImmediate(c);
        _alphaCopies.Clear();
        _alphaCache.Clear();
    }

    /// <summary>Preview colour of a terrain layer: the manual override if one is on, otherwise the
    /// average of its diffuse texture (read through the GPU, so Read/Write isn't needed), times its
    /// diffuse remap max.</summary>
    private Color LayerColour(TerrainLayer layer)
    {
        foreach (var o in layerOverrides)
            if (o != null && o.layer == layer && o.enabled) return o.colour;
        return AutoLayerColour(layer);
    }

    private Color AutoLayerColour(TerrainLayer layer)
    {
        if (_autoLayerColour.TryGetValue(layer, out Color c)) return c;

        c = new Color(0.5f, 0.5f, 0.5f, 1f);
        Texture2D tex = layer.diffuseTexture;
        if (tex != null)
        {
            const int S = 32;
            var rt = RenderTexture.GetTemporary(S, S, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            rt.filterMode = FilterMode.Bilinear;
            // Two-step downsample keeps more of the texture in the average than a single 32² blit.
            var mid = RenderTexture.GetTemporary(256, 256, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Graphics.Blit(tex, mid);
            Graphics.Blit(mid, rt);
            RenderTexture.ReleaseTemporary(mid);

            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            var read = new Texture2D(S, S, TextureFormat.RGBA32, false, false);
            read.ReadPixels(new Rect(0, 0, S, S), 0, 0, false);
            read.Apply(false, false);
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);

            Color sum = Color.clear;
            foreach (var px in read.GetPixels()) sum += px;
            DestroyImmediate(read);
            c = sum / (S * S);
        }
        Vector4 remap = layer.diffuseRemapMax;
        if (remap.x > 0f || remap.y > 0f || remap.z > 0f)
        {
            c.r *= remap.x; c.g *= remap.y; c.b *= remap.z;
        }
        c.a = 1f;
        _autoLayerColour[layer] = c;
        return c;
    }

    private void CollectSceneLayers()
    {
        _sceneLayers.Clear();
        if (_atlas == null) return;
        var seen = new HashSet<TerrainLayer>();
        for (int f = 0; f < 6; f++)
        {
            var face = _atlas.faces[f];
            if (!face.valid) continue;
            foreach (var t in face.terrains)
                foreach (var l in t.terrainData.terrainLayers)
                    if (l != null && seen.Add(l)) _sceneLayers.Add(l);
        }
        _sceneLayers.Sort((a, b) => string.CompareOrdinal(a.name, b.name));
    }

    /// <summary>
    /// Share of the planet's surface painted with anything other than the ocean layer. Each grid
    /// cell of the preview counts with its true area on the sphere (so the projection's stretching
    /// near face edges/corners is accounted for); a cell's land share is the painted non-ocean
    /// weight averaged over its 4 corners. Faces with no container count as ocean.
    /// </summary>
    private void ComputeCoverage()
    {
        _landPercent = -1f;
        if (_atlas == null || oceanLayer == null) return;

        double total = 0, land = 0;
        for (int f = 0; f < 6; f++)
        {
            _faceLandPercent[f] = 0f;
            var c = _faces[f];
            if (c == null || c.dirs == null) continue;

            int n = c.res, vn = n + 1, L = c.layers.Length;
            int ocean = Array.IndexOf(c.layers, oceanLayer);

            var landAt = new float[vn * vn];
            if (c.valid && L > 0)
            {
                for (int k = 0; k < landAt.Length; k++)
                {
                    float sum = 0f;
                    for (int l = 0; l < L; l++) sum += c.weights[k * L + l];
                    if (sum <= 1e-3f) continue;                      // nothing painted → ocean
                    float sea = ocean >= 0 ? c.weights[k * L + ocean] : 0f;
                    landAt[k] = Mathf.Clamp01(1f - sea / sum);
                }
            }

            double faceTotal = 0, faceLand = 0;
            for (int j = 0; j < n; j++)
            {
                for (int i = 0; i < n; i++)
                {
                    int a = j * vn + i, b = a + 1, cc = a + vn, d = cc + 1;
                    Vector3 da = c.dirs[a], db = c.dirs[b], dc = c.dirs[cc], dd = c.dirs[d];
                    double area = 0.5 * Vector3.Cross(db - da, dc - da).magnitude
                                + 0.5 * Vector3.Cross(db - dd, dc - dd).magnitude;
                    faceTotal += area;
                    faceLand += area * 0.25 * (landAt[a] + landAt[b] + landAt[cc] + landAt[d]);
                }
            }
            total += faceTotal;
            land += faceLand;
            _faceLandPercent[f] = faceTotal > 0 ? (float)(100.0 * faceLand / faceTotal) : 0f;
        }
        if (total <= 0) return;

        _landPercent = (float)(100.0 * land / total);
        double r = (_atlas.sphereRadius + seaLevel) / 1000.0;
        _sphereKm2 = (float)(4.0 * Math.PI * r * r);
        _landKm2 = _sphereKm2 * _landPercent / 100f;
    }

    private void DrawCoverage()
    {
        using (new EditorGUILayout.HorizontalScope(EditorStyles.helpBox))
        {
            if (_landPercent < 0f)
            {
                EditorGUILayout.LabelField(oceanLayer == null
                    ? "Land coverage: pick the ocean layer in Settings."
                    : "Land coverage: waiting for the preview to build…", EditorStyles.miniLabel);
                return;
            }
            var big = new GUIStyle(EditorStyles.boldLabel) { fontSize = 14 };
            GUILayout.Label($"Land {_landPercent:F1}%", big, GUILayout.Width(110));
            string faces = "";
            for (int f = 0; f < 6; f++)
                if (_faceLandPercent[f] > 0.05f) faces += $"{(FaceId)f} {_faceLandPercent[f]:F1}%  ";
            EditorGUILayout.LabelField(
                new GUIContent($"{_landKm2:F0} of {_sphereKm2:F0} km² at sea level · not \"{oceanLayer.name}\"",
                               "Per face (share of that face): " + (faces.Length > 0 ? faces : "none")),
                EditorStyles.miniLabel);
        }
    }

    private void ApplyAllGeometry()
    {
        _minH = float.MaxValue;
        _maxH = float.MinValue;
        for (int f = 0; f < 6; f++)
        {
            var c = _faces[f];
            if (c == null || !c.valid) continue;
            foreach (float h in c.heights)
            {
                if (h < _minH) _minH = h;
                if (h > _maxH) _maxH = h;
            }
        }
        if (_minH > _maxH) { _minH = 0f; _maxH = 0f; }

        for (int f = 0; f < 6; f++)
            if (_faces[f] != null) ApplyGeometry(_faces[f]);
    }

    private float HeightScale => _atlas != null && _atlas.sphereRadius > 0f ? exaggeration / _atlas.sphereRadius : 0f;

    private void ApplyGeometry(FaceCache c)
    {
        int n = c.res, vn = n + 1, count = vn * vn;
        float k = HeightScale;

        var verts = new Vector3[count];
        for (int i = 0; i < count; i++) verts[i] = c.dirs[i] * (1f + c.heights[i] * k);

        // Winding: make triangles face outward whatever the face's axis handedness.
        Vector3 t0 = Vector3.Cross(verts[vn] - verts[0], verts[1] - verts[0]);
        bool flip = Vector3.Dot(t0, c.dirs[0]) < 0f;

        var tris = new int[n * n * 6];
        int ti = 0;
        for (int j = 0; j < n; j++)
        {
            for (int i = 0; i < n; i++)
            {
                int a = j * vn + i, b = a + 1, cc = a + vn, d = cc + 1;
                if (!flip)
                {
                    tris[ti++] = a; tris[ti++] = cc; tris[ti++] = b;
                    tris[ti++] = b; tris[ti++] = cc; tris[ti++] = d;
                }
                else
                {
                    tris[ti++] = a; tris[ti++] = b; tris[ti++] = cc;
                    tris[ti++] = b; tris[ti++] = d; tris[ti++] = cc;
                }
            }
        }

        if (c.mesh == null) c.mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave, indexFormat = IndexFormat.UInt32 };
        c.mesh.Clear();
        c.mesh.vertices = verts;
        c.mesh.triangles = tris;
        c.mesh.RecalculateNormals();
        Vector3[] normals = c.mesh.normals;

        var layerCols = new Color[c.layers.Length];
        if (colourMode != ColourMode.Height)
            for (int l = 0; l < layerCols.Length; l++) layerCols[l] = LayerColour(c.layers[l]);

        var cols = new Color[count];
        float range = Mathf.Max(_maxH - _minH, 0.001f);
        for (int j = 0; j < vn; j++)
        {
            for (int i = 0; i < vn; i++)
            {
                int idx = j * vn + i;
                Color col = c.valid
                    ? heightGradient.Evaluate((c.heights[idx] - _minH) / range)
                    : new Color(0.32f, 0.32f, 0.34f);

                if (c.valid && colourMode != ColourMode.Height && layerCols.Length > 0)
                {
                    Color tex = Color.clear;
                    float wsum = 0f;
                    int o = idx * layerCols.Length;
                    for (int l = 0; l < layerCols.Length; l++)
                    {
                        float w = c.weights[o + l];
                        if (w <= 0f) continue;
                        tex += layerCols[l] * w;
                        wsum += w;
                    }
                    if (wsum > 1e-3f)
                    {
                        tex /= wsum;
                        col = colourMode == ColourMode.Texture ? tex : Color.Lerp(col, tex, textureBlend);
                    }
                }

                // Local-frame hillshade (light from the local north-west), so relief reads the same all
                // around the planet instead of having a night side.
                Vector3 radial = c.dirs[idx];
                Vector3 east = Vector3.Cross(Vector3.up, radial);
                if (east.sqrMagnitude < 1e-4f) east = Vector3.Cross(Vector3.forward, radial);
                east.Normalize();
                Vector3 north = Vector3.Cross(radial, east);
                Vector3 light = (radial * 1.2f - east * 0.6f + north * 0.6f).normalized;
                float flat = Vector3.Dot(radial, light);
                float s = Vector3.Dot(normals[idx], light);
                float shade = Mathf.Clamp(1f + (s - flat) * 4f * reliefShading, 0.25f, 1.5f) * 0.92f;
                col.r *= shade; col.g *= shade; col.b *= shade;

                if (showFaceEdges && (i == 0 || j == 0 || i == n || j == n)) col *= 0.35f;
                col.a = 1f;
                cols[idx] = col;
            }
        }
        c.mesh.colors = cols;
        c.mesh.RecalculateBounds();
    }

    // ═══════════════════════════════ GUI ═══════════════════════════════

    private void OnGUI()
    {
        DrawToolbar();
        DrawCoverage();

        _previewRect = GUILayoutUtility.GetRect(10, 10, GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
        HandleInput(_previewRect);
        if (Event.current.type == EventType.Repaint) RenderPreview(_previewRect);

        string hover = _hasHover
            ? $"{(FaceId)_hoverFace}  x {_hoverFlat.x:F0}  z {_hoverFlat.y:F0}  —  click to jump the Scene view here"
            : "Drag to orbit · scroll to zoom · click to jump";
        EditorGUILayout.LabelField(hover, EditorStyles.miniLabel);
        EditorGUILayout.LabelField(_status, EditorStyles.miniLabel);
    }

    private void DrawToolbar()
    {
        using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
        {
            if (GUILayout.Button("Rebuild", EditorStyles.toolbarButton, GUILayout.Width(60)))
            {
                _authoring = null;
                _autoLayerColour.Clear();
                ClearAlphaCache();
                MarkAllDirty(true);
                _lastChange = 0;
            }
            if (GUILayout.Button("Go to Scene view", EditorStyles.toolbarButton, GUILayout.Width(110))) LookAtSceneViewPivot();
            GUILayout.FlexibleSpace();
            autoRefresh = GUILayout.Toggle(autoRefresh, "Auto refresh", EditorStyles.toolbarButton);
            showSettings = GUILayout.Toggle(showSettings, "Settings", EditorStyles.toolbarButton);
        }

        if (!showSettings) return;

        EditorGUI.BeginChangeCheck();
        int newRes = EditorGUILayout.IntSlider(new GUIContent("Resolution per face", "Grid cells along one face edge."), resolution, 16, 256);
        if (EditorGUI.EndChangeCheck() && newRes != resolution)
        {
            resolution = newRes;
            MarkAllDirty(false);
        }

        EditorGUI.BeginChangeCheck();
        exaggeration = EditorGUILayout.Slider(new GUIContent("Height exaggeration"), exaggeration, 0f, 20f);
        reliefShading = EditorGUILayout.Slider(new GUIContent("Relief shading"), reliefShading, 0f, 4f);
        heightGradient = EditorGUILayout.GradientField(new GUIContent("Height colours", "Lowest → highest terrain in the scene."), heightGradient);
        using (new EditorGUILayout.HorizontalScope())
        {
            colourMode = (ColourMode)EditorGUILayout.EnumPopup(new GUIContent("Colours", "Height gradient, painted terrain layers, or both."), colourMode);
            if (colourMode == ColourMode.Blend)
                textureBlend = EditorGUILayout.Slider(textureBlend, 0f, 1f, GUILayout.MaxWidth(160));
        }
        DrawLayerColours();
        using (new EditorGUILayout.HorizontalScope())
        {
            EditorGUI.BeginChangeCheck();
            int cur = oceanLayer != null ? _sceneLayers.IndexOf(oceanLayer) : -1;
            var names = new string[_sceneLayers.Count + 1];
            names[0] = "(none)";
            for (int i = 0; i < _sceneLayers.Count; i++) names[i + 1] = _sceneLayers[i].name;
            int pick = EditorGUILayout.Popup(new GUIContent("Ocean layer", "Everything painted with another layer counts as land."), cur + 1, names);
            seaLevel = EditorGUILayout.FloatField(new GUIContent("Sea level", "Above the planet base, metres (km² figure only)."), seaLevel, GUILayout.MaxWidth(200));
            if (EditorGUI.EndChangeCheck())
            {
                oceanLayer = pick > 0 ? _sceneLayers[pick - 1] : null;
                ComputeCoverage();
            }
        }
        using (new EditorGUILayout.HorizontalScope())
        {
            showFaceEdges = EditorGUILayout.ToggleLeft("Face edges", showFaceEdges, GUILayout.Width(100));
            showSceneViewMarker = EditorGUILayout.ToggleLeft("Scene view marker", showSceneViewMarker);
        }
        if (EditorGUI.EndChangeCheck() && _atlas != null) ApplyAllGeometry();
    }

    /// <summary>Every terrain layer used in the scene: its automatic colour, and an optional manual
    /// override (handy for layers painted only as markers).</summary>
    private void DrawLayerColours()
    {
        showLayerColours = EditorGUILayout.Foldout(showLayerColours, $"Layer colours ({_sceneLayers.Count})", true);
        if (!showLayerColours) return;

        EditorGUI.indentLevel++;
        foreach (var layer in _sceneLayers)
        {
            if (layer == null) continue;
            LayerColourOverride o = layerOverrides.Find(x => x != null && x.layer == layer);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(layer.name, GUILayout.MinWidth(80));
                using (new EditorGUI.DisabledScope(true))
                    EditorGUILayout.ColorField(GUIContent.none, AutoLayerColour(layer), false, false, false, GUILayout.Width(40));

                bool on = o != null && o.enabled;
                bool newOn = EditorGUILayout.ToggleLeft("Override", on, GUILayout.Width(70));
                if (newOn != on)
                {
                    if (o == null)
                    {
                        o = new LayerColourOverride { layer = layer, colour = AutoLayerColour(layer) };
                        layerOverrides.Add(o);
                    }
                    o.enabled = newOn;
                }
                using (new EditorGUI.DisabledScope(o == null || !o.enabled))
                {
                    Color cur = o != null ? o.colour : AutoLayerColour(layer);
                    Color nc = EditorGUILayout.ColorField(GUIContent.none, cur, true, false, false, GUILayout.Width(60));
                    if (o != null && nc != cur) o.colour = nc;
                }
            }
        }
        layerOverrides.RemoveAll(x => x == null || x.layer == null);
        EditorGUI.indentLevel--;
    }

    private void SetupCamera(Rect r)
    {
        var cam = _pru.camera;
        Quaternion rot = Quaternion.Euler(pitch, yaw, 0f);
        cam.transform.SetPositionAndRotation(rot * new Vector3(0f, 0f, -distance), rot);
        cam.aspect = r.width / Mathf.Max(1f, r.height);
        cam.nearClipPlane = Mathf.Max(0.0005f, (distance - 1.1f) * 0.05f);
    }

    private void RenderPreview(Rect r)
    {
        if (_pru == null || r.width < 2 || r.height < 2) return;

        _pru.BeginPreview(r, GUIStyle.none);
        SetupCamera(r);

        for (int f = 0; f < 6; f++)
            if (_faces[f]?.mesh != null) _pru.DrawMesh(_faces[f].mesh, Matrix4x4.identity, _mat, 0);

        float markerSize = 0.012f * distance;
        if (showSceneViewMarker && _atlas != null)
        {
            var sv = SceneView.lastActiveSceneView;
            if (sv != null && _atlas.TryFlatToDir(sv.pivot, out int pf, out Vector3 pd))
            {
                float h = _atlas.SurfaceY(pf, sv.pivot.x, sv.pivot.z) - _atlas.faces[pf].baseY;
                _pru.DrawMesh(_markerRed, Matrix4x4.TRS(pd * (1f + h * HeightScale), Quaternion.identity, Vector3.one * markerSize), _markerMat, 0);
            }
        }
        if (_hasHover && _atlas != null)
        {
            float h = _atlas.SurfaceY(_hoverFace, _hoverFlat.x, _hoverFlat.y) - _atlas.faces[_hoverFace].baseY;
            _pru.DrawMesh(_markerYellow, Matrix4x4.TRS(_hoverDir * (1f + h * HeightScale), Quaternion.identity, Vector3.one * markerSize * 0.7f), _markerMat, 0);
        }

        _pru.Render(true);
        Texture tex = _pru.EndPreview();
        GUI.DrawTexture(r, tex, ScaleMode.StretchToFill, false);
    }

    private void HandleInput(Rect r)
    {
        Event e = Event.current;
        int id = GUIUtility.GetControlID(FocusType.Passive, r);

        switch (e.GetTypeForControl(id))
        {
            case EventType.MouseDown:
                if (!r.Contains(e.mousePosition) || e.button > 1) break;
                GUIUtility.hotControl = id;
                _mouseDown = e.mousePosition;
                _dragging = false;
                e.Use();
                break;

            case EventType.MouseDrag:
                if (GUIUtility.hotControl != id) break;
                if ((e.mousePosition - _mouseDown).sqrMagnitude > 9f) _dragging = true;
                if (_dragging)
                {
                    float speed = 0.35f * Mathf.Clamp((distance - 1f) / 2.2f, 0.02f, 1.5f);
                    yaw += e.delta.x * speed;
                    pitch = Mathf.Clamp(pitch + e.delta.y * speed, -89f, 89f);
                    _hasHover = false;
                    Repaint();
                }
                e.Use();
                break;

            case EventType.MouseUp:
                if (GUIUtility.hotControl != id) break;
                GUIUtility.hotControl = 0;
                if (!_dragging && e.button == 0 && Pick(r, e.mousePosition)) JumpTo(_hoverFace, _hoverFlat);
                e.Use();
                break;

            case EventType.MouseMove:
                if (!r.Contains(e.mousePosition)) { if (_hasHover) { _hasHover = false; Repaint(); } break; }
                Pick(r, e.mousePosition);
                Repaint();
                break;

            case EventType.ScrollWheel:
                if (!r.Contains(e.mousePosition)) break;
                distance = Mathf.Clamp(distance * (1f + e.delta.y * 0.04f), 1.03f, 8f);
                Repaint();
                e.Use();
                break;
        }
    }

    /// <summary>Ray from the preview camera onto the (height-displaced) sphere → flat point.</summary>
    private bool Pick(Rect r, Vector2 mouse)
    {
        _hasHover = false;
        if (_atlas == null || _pru == null) return false;

        SetupCamera(r);
        var vp = new Vector3((mouse.x - r.x) / r.width, 1f - (mouse.y - r.y) / r.height, 0f);
        Ray ray = _pru.camera.ViewportPointToRay(vp);

        float k = HeightScale;
        float radius = 1f + (_minH + _maxH) * 0.5f * k;
        Vector3 dir = Vector3.zero;
        int face = -1;
        Vector2 flat = default;
        for (int iter = 0; iter < 4; iter++)
        {
            if (!RaySphere(ray, radius, out Vector3 hit)) return false;
            dir = hit.normalized;
            if (!_atlas.DirToFlat(dir, out face, out flat)) return false;
            float h = _atlas.SurfaceY(face, flat.x, flat.y) - _atlas.faces[face].baseY;
            radius = 1f + h * k;
        }

        _hasHover = true;
        _hoverFace = face;
        _hoverFlat = flat;
        _hoverDir = dir;
        return true;
    }

    private static bool RaySphere(Ray ray, float radius, out Vector3 hit)
    {
        Vector3 o = ray.origin, d = ray.direction;
        float b = Vector3.Dot(o, d);
        float c = o.sqrMagnitude - radius * radius;
        float disc = b * b - c;
        if (disc < 0f) { hit = default; return false; }
        float t = -b - Mathf.Sqrt(disc);
        if (t < 0f) t = -b + Mathf.Sqrt(disc);
        if (t < 0f) { hit = default; return false; }
        hit = o + d * t;
        return true;
    }

    private void JumpTo(int face, Vector2 flat)
    {
        var sv = SceneView.lastActiveSceneView;
        if (sv == null) { Debug.LogWarning("[PlanetPreview] No Scene view to move."); return; }
        float y = _atlas.SurfaceY(face, flat.x, flat.y);
        sv.LookAt(new Vector3(flat.x, y, flat.y), sv.rotation, sv.size);
        sv.Repaint();
    }

    /// <summary>Turns the preview camera to look straight down at the Scene view's current spot.</summary>
    private void LookAtSceneViewPivot()
    {
        var sv = SceneView.lastActiveSceneView;
        if (sv == null || !EnsureAtlas() || !_atlas.TryFlatToDir(sv.pivot, out _, out Vector3 d)) return;
        Quaternion look = Quaternion.LookRotation(-d, Mathf.Abs(d.y) > 0.99f ? Vector3.forward : Vector3.up);
        Vector3 euler = look.eulerAngles;
        pitch = Mathf.DeltaAngle(0f, euler.x);
        yaw = euler.y;
        Repaint();
    }
}
#endif
