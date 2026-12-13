using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

/// <summary>
/// Hi-Z occlusion source. While <see cref="Enabled"/>, a render pass is injected into the target
/// camera (no renderer-asset edits) right after opaques: it reads the camera depth texture and
/// builds a farthest-depth pyramid into a GraphicsBuffer (level 0 = 2x2 depth pixels, each next
/// level halves, ceil). It also records the view-projection the depth was rendered with.
/// ImpostorRenderer's next solve tests instances against this LAST-frame pyramid
/// (ImpostorSolver.compute: SphereOccluded). The build kernels live in ImpostorSolver.compute.
/// </summary>
public static class HiZOcclusion
{
    public const int MaxLevels = 16;

    /// <summary>Set every frame by ImpostorRenderer: build the pyramid for this camera.</summary>
    public static bool Enabled;
    public static Camera Target;
    /// <summary>Probe: build the pyramid even with Hi-Z mode Off (isolates the pass cost).</summary>
    public static bool ForceBuild;

    /// <summary>Words [0, HeaderWords) = level table (uint4 per level: w, h, offset, 0, stored as raw bits);
    /// pyramid texels follow. One buffer because the solver kernel sits at D3D11's 32-buffer limit.</summary>
    public static GraphicsBuffer Pyramid { get; private set; }
    public const int HeaderWords = MaxLevels * 4;
    public static int LevelCount { get; private set; }
    public static Vector2Int DepthSize { get; private set; }
    public static Matrix4x4 ViewProj { get; private set; }
    public static int BuiltFrame { get; private set; } = -1;

    private static ComputeShader _cs;
    private static int _kFromDepth = -1, _kDown = -1;
    private static HiZPass _pass;
    private static readonly uint[] _levelData = new uint[MaxLevels * 4];
    private static readonly Vector3Int[] _levels = new Vector3Int[MaxLevels];  // (w, h, offset)

    /// <summary>True when a pyramid built within the last couple of frames is available.</summary>
    public static bool IsFresh => Pyramid != null && LevelCount > 0 && BuiltFrame >= Time.frameCount - 2;

    public static void Configure(ComputeShader solver)
    {
        if (solver == _cs) return;
        _cs = solver;
        _kFromDepth = _cs != null && _cs.HasKernel("CSHiZFromDepth") ? _cs.FindKernel("CSHiZFromDepth") : -1;
        _kDown = _cs != null && _cs.HasKernel("CSHiZDownsample") ? _cs.FindKernel("CSHiZDownsample") : -1;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void Reset()
    {
        RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
        RenderPipelineManager.beginCameraRendering += OnBeginCamera;
        Enabled = false; ForceBuild = false; Target = null; BuiltFrame = -1;
        Release();
    }

    public static void Release()
    {
        Pyramid?.Release(); Pyramid = null;
        LevelCount = 0;
        DepthSize = Vector2Int.zero;
    }

    private static void OnBeginCamera(ScriptableRenderContext ctx, Camera cam)
    {
        if (!Enabled || cam == null || cam != Target || cam.cameraType != CameraType.Game) return;
        if (_cs == null || _kFromDepth < 0 || _kDown < 0) return;
        var data = cam.GetUniversalAdditionalCameraData();
        if (data == null || data.scriptableRenderer == null) return;
        _pass ??= new HiZPass();
        data.scriptableRenderer.EnqueuePass(_pass);
    }

    /// <summary>(Re)allocates the pyramid for a depth size; returns false if the size is unusable.</summary>
    private static bool EnsureBuffers(int w, int h)
    {
        if (w < 2 || h < 2) return false;
        if (Pyramid != null && DepthSize.x == w && DepthSize.y == h) return true;
        Release();

        int lw = (w + 1) / 2, lh = (h + 1) / 2, offset = HeaderWords, n = 0;
        while (n < MaxLevels)
        {
            _levels[n] = new Vector3Int(lw, lh, offset);
            offset += lw * lh;
            n++;
            if (lw == 1 && lh == 1) break;
            lw = (lw + 1) / 2; lh = (lh + 1) / 2;
        }
        System.Array.Clear(_levelData, 0, _levelData.Length);
        for (int i = 0; i < n; i++)
        {
            _levelData[i * 4] = (uint)_levels[i].x;
            _levelData[i * 4 + 1] = (uint)_levels[i].y;
            _levelData[i * 4 + 2] = (uint)_levels[i].z;
        }
        Pyramid = new GraphicsBuffer(GraphicsBuffer.Target.Structured, offset, sizeof(float)) { name = "HiZPyramid" };
        Pyramid.SetData(_levelData, 0, 0, HeaderWords);
        LevelCount = n;
        DepthSize = new Vector2Int(w, h);
        return true;
    }

    private static readonly int ID_Depth = Shader.PropertyToID("_HZBDepth");
    private static readonly int ID_Pyramid = Shader.PropertyToID("_HZBPyramid");
    private static readonly int ID_SrcW = Shader.PropertyToID("_HZBSrcW");
    private static readonly int ID_SrcH = Shader.PropertyToID("_HZBSrcH");
    private static readonly int ID_SrcOffset = Shader.PropertyToID("_HZBSrcOffset");
    private static readonly int ID_DstW = Shader.PropertyToID("_HZBDstW");
    private static readonly int ID_DstH = Shader.PropertyToID("_HZBDstH");
    private static readonly int ID_DstOffset = Shader.PropertyToID("_HZBDstOffset");
    private static readonly int ID_Reversed = Shader.PropertyToID("_HZBReversed");

    private class HiZPass : ScriptableRenderPass
    {
        private class PassData
        {
            public TextureHandle depth;
            public BufferHandle pyramid;
            public ComputeShader cs;
            public int kFromDepth, kDown, levelCount, depthW, depthH;
            public Vector3Int[] levels;
        }

        public HiZPass()
        {
            // After the depth copy (AfterRenderingSkybox), so the depth holds every opaque incl. instanced trees.
            renderPassEvent = RenderPassEvent.BeforeRenderingTransparents;
            ConfigureInput(ScriptableRenderPassInput.Depth);
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            var resources = frameData.Get<UniversalResourceData>();
            var camData = frameData.Get<UniversalCameraData>();
            TextureHandle depth = resources.cameraDepthTexture;
            if (!depth.IsValid()) return;

            var td = camData.cameraTargetDescriptor;
            if (!EnsureBuffers(td.width, td.height)) return;

            // The matrices this frame's depth is rendered with (GL-style Y, platform Z range).
            Matrix4x4 proj = GL.GetGPUProjectionMatrix(camData.GetProjectionMatrix(), false);
            ViewProj = proj * camData.GetViewMatrix();
            BuiltFrame = Time.frameCount;

            using (var builder = renderGraph.AddComputePass<PassData>("STP Hi-Z Build", out var pd))
            {
                pd.depth = depth;
                builder.UseTexture(depth, AccessFlags.Read);
                pd.pyramid = renderGraph.ImportBuffer(Pyramid);
                builder.UseBuffer(pd.pyramid, AccessFlags.ReadWrite);
                pd.cs = _cs;
                pd.kFromDepth = _kFromDepth;
                pd.kDown = _kDown;
                pd.levelCount = LevelCount;
                pd.levels = _levels;
                pd.depthW = td.width;
                pd.depthH = td.height;
                builder.AllowPassCulling(false);
                builder.SetRenderFunc((PassData d, ComputeGraphContext ctx) => Execute(d, ctx.cmd));
            }
        }

        private static void Execute(PassData d, ComputeCommandBuffer cmd)
        {
            cmd.SetComputeIntParam(d.cs, ID_Reversed, SystemInfo.usesReversedZBuffer ? 1 : 0);

            // Level 0 from the depth texture.
            var l0 = d.levels[0];
            cmd.SetComputeTextureParam(d.cs, d.kFromDepth, ID_Depth, d.depth);
            cmd.SetComputeBufferParam(d.cs, d.kFromDepth, ID_Pyramid, d.pyramid);
            cmd.SetComputeIntParam(d.cs, ID_SrcW, d.depthW);
            cmd.SetComputeIntParam(d.cs, ID_SrcH, d.depthH);
            cmd.SetComputeIntParam(d.cs, ID_SrcOffset, 0);
            cmd.SetComputeIntParam(d.cs, ID_DstW, l0.x);
            cmd.SetComputeIntParam(d.cs, ID_DstH, l0.y);
            cmd.SetComputeIntParam(d.cs, ID_DstOffset, l0.z);
            cmd.DispatchCompute(d.cs, d.kFromDepth, (l0.x + 7) / 8, (l0.y + 7) / 8, 1);

            // Each further level from the previous one (same buffer, disjoint regions).
            cmd.SetComputeBufferParam(d.cs, d.kDown, ID_Pyramid, d.pyramid);
            for (int i = 1; i < d.levelCount; i++)
            {
                var s = d.levels[i - 1];
                var t = d.levels[i];
                cmd.SetComputeIntParam(d.cs, ID_SrcW, s.x);
                cmd.SetComputeIntParam(d.cs, ID_SrcH, s.y);
                cmd.SetComputeIntParam(d.cs, ID_SrcOffset, s.z);
                cmd.SetComputeIntParam(d.cs, ID_DstW, t.x);
                cmd.SetComputeIntParam(d.cs, ID_DstH, t.y);
                cmd.SetComputeIntParam(d.cs, ID_DstOffset, t.z);
                cmd.DispatchCompute(d.cs, d.kDown, (t.x + 7) / 8, (t.y + 7) / 8, 1);
            }
        }
    }
}
