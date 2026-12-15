using UnityEngine;
using UnityEngine.Rendering;
using System.Collections;
using System.Collections.Generic;
using CustomTypes;

/// <summary>
/// GPU-instanced impostor renderer for all LOD1+ map objects.
///
/// Replaces the old TreeRenderer. Every object placed on the map that
/// uses the instancing pathway (LOD1+ chunks) is rendered here.
///
/// Architecture overview:
///
///   [CPU → GPU upload, once at scene load]
///     - Global blotch buffer (BlotchData[] — all blotches across the entire map)
///     - Per-chunk visibility data (centerDir, cosThetaC, sinThetaC, boundCenterAlt, boundHalfH)
///
///   [CPU → GPU upload, every frame]
///     - Camera frustum planes (6 × float4 = 96 bytes)
///     - Player position / altitude (1 × float4 = 16 bytes)
///
///   [GPU-only, no CPU involvement]
///     1. CSVisibility    — Replicates VisibilitySystem.ClassifyChunk on GPU
///     2. CSExpandBlotches — Expands visible chunks' blotches, competes for grid cells
///     3. CSFillArgs      — Counts visible instances, writes indirect draw args
///     4. DrawMeshInstancedIndirect — GPU reads args and draws
///
/// The CPU never iterates instances. It only sets a few shader constants
/// and issues dispatch + draw calls.
/// =========================================================================
[DefaultExecutionOrder(1000)]
public class ImpostorRenderer : MonoBehaviour
{
    // ===== SERIALIZED FIELDS =====

    [Header("References")]
    [SerializeField] private ComputeShader impostorSolverCompute;
    [SerializeField] private MapObjectPrototypeRegistry prototypeRegistry;
    [SerializeField] private bool systemEnabled = true;
    [SerializeField] private bool enableRendering = true;
    [SerializeField] private bool castShadows = true;
    [SerializeField] private bool receiveShadows = true;

    [Header("Auto Thinning (global quality — applies to every prototype with Auto Thinning on)")]
    [Tooltip("A prototype starts thinning (d0) where its LOD0 width shrinks to this many pixels on " +
             "screen, unless it sets its own autoStartDistance. Higher = thinning starts closer " +
             "(cheaper), lower = later (prettier). Follows camera FOV and resolution live.")]
    [SerializeField, Min(0.5f)] private float autoThinPixelThreshold = 6f;

    [Tooltip("Added to every prototype's autoFalloff. Positive = thin harder everywhere (performance), " +
             "negative = gentler (quality). The intended hook for Low/Medium/High presets.")]
    [SerializeField, Range(-1f, 1f)] private float autoThinFalloffOffset = 0f;

    [Header("Per-LOD Configuration")]
    [Tooltip("Density multiplier per chunk LOD. Index = LOD. "
           + "1.0 = full density, 0.5 = half, etc. "
           + "Overrides BlotchExpansionDefines.DefaultDensityMultiplierPerLOD when provided.")]
    [SerializeField] private float[] densityMultiplierPerLOD;

    [Tooltip("Width multiplier per chunk LOD. Applied in vertex shader to fill gaps from reduced density. "
           + "Overrides BlotchExpansionDefines.DefaultWidthMultiplierPerLOD when provided.")]
    [SerializeField] private float[] widthMultiplierPerLOD;

    [Header("Wind")]
    [SerializeField] private bool enableWind = true;
    [SerializeField] private float windSpeed = 1.0f;
    [SerializeField] private float windFrequency = 1.0f;
    [SerializeField] private float windStrength = 1.0f;

    [Header("Culling")]
    [Tooltip("Horizon margin for the analytic horizon test. Matches VisibilitySystem.DEFAULT_HORIZON_MARGIN.")]
    [SerializeField] private float horizonMargin = 0f;

    [Tooltip("Maximum distance (in meters) at which instanced impostors are drawn.")]
    [SerializeField] private float impostorCullDistance = 1000f; 

    [Header("Debug")]
    [SerializeField] private bool debugDrawVisibleChunks = false;
    [SerializeField] private bool debugLogStats = false;
    [SerializeField] private bool logBucketOverflow = true;
    [Tooltip("Print the per-bucket OVERFLOW / 'at N% capacity' messages. Off = demand is still read back " +
             "(capacity tools keep working), just not printed.")]
    [SerializeField] private bool bucketCapacityLogs = false;
    [Tooltip("Print the long startup reports (bucket map, proto flags, capacities, shadow groups, chunk bounds).")]
    [SerializeField] private bool logStartupReports = false;
    [Tooltip("Seconds between bucket-demand readbacks while logBucketOverflow is on.")]
    [SerializeField] private float overflowCheckInterval = 1f;
    private float _lastOverflowCheckTime;
    private float _nextOverflowSummary;

    // ── Capacity survey hooks (used by CapacitySurveyAutopilot) ─────────────────────────
    public bool LogBucketOverflow { get => logBucketOverflow; set => logBucketOverflow = value; }
    public float OverflowCheckInterval { get => overflowCheckInterval; set => overflowCheckInterval = Mathf.Max(0.05f, value); }
    /// <summary>Peaks are still tracked, but the per-bucket overflow / near-limit lines aren't printed
    /// (with capacities at 1 they'd flood the console several times a second).</summary>
    public bool QuietOverflowLogging { get; set; }
    /// <summary>Increments every time a bucket-demand readback completes.</summary>
    public int DemandReadbackCount { get; private set; }
    /// <summary>Sum of all buckets' wanted instances in the latest readback.</summary>
    public ulong LastTotalDemand { get; private set; }
    public MapObjectPrototypeRegistry PrototypeRegistry => prototypeRegistry;

    /// <summary>Forgets all session high-water marks.</summary>
    public void ResetBucketPeakDemand() { _bucketPeakDemand = null; }

    // ── LOD mode A/B test hooks (LODModeABTest) ────────────────────────────────────────
    /// <summary>Chunk edge length (m): the unit of chunkRingsPerLOD.</summary>
    public float ChunkLinearSize => halfChunkLinearSize * 2f;
    public float ImpostorCullDistance => impostorCullDistance;
    public int MaxDistanceBatches => maxDistanceBatches;
    /// <summary>Distance batches the count kernel wanted in the latest readback (needs logBucketOverflow).</summary>
    public uint LastWantedDistanceBatches { get; private set; }
    /// <summary>Highest of those since <see cref="ResetDistanceBatchPeak"/>.</summary>
    public uint PeakWantedDistanceBatches { get; private set; }
    public void ResetDistanceBatchPeak() { PeakWantedDistanceBatches = 0; }

    /// <summary>Buckets whose peak demand (since ResetBucketPeakDemand) went over capacity, and the worst one.</summary>
    public int CountOverflowedBuckets(out string worst)
    {
        worst = null;
        if (_bucketPeakDemand == null || buckets == null) return 0;
        int n = 0; float worstRatio = 1f;
        for (int b = 0; b < bucketCount && b < _bucketPeakDemand.Length; b++)
        {
            int cap = buckets[b].instanceCapacity;
            if (cap <= 0 || _bucketPeakDemand[b] <= cap) continue;
            n++;
            float r = (float)_bucketPeakDemand[b] / cap;
            if (r > worstRatio) { worstRatio = r; worst = $"{BucketLabel(b)} {_bucketPeakDemand[b]}/{cap}"; }
        }
        return n;
    }

    /// <summary>
    /// Re-reads every prototype's LOD mode (useDistanceLOD) and distance/keep/band tables from the registry
    /// and re-uploads them, in play mode, without touching blotches, buckets or meshes. Used by LODModeABTest
    /// to switch prototypes between chunk-ring and distance LOD on the fly. Optionally resizes the distance
    /// batch list (0 = keep the current size).
    /// </summary>
    /// <summary>_ProtoLODModeBuffer: 0 = chunk-ring LOD, 1 = distance path (two-phase batches),
    /// 2 = chunk path with per-instance distance LOD (distanceLODInExpand).</summary>
    private uint[] BuildLODModes()
    {
        var modes = new uint[prototypeRegistry.entries.Length];
        for (int i = 0; i < modes.Length; i++)
        {
            var e = prototypeRegistry.entries[i];
            modes[i] = e == null ? 0u : e.useDistanceLOD ? 1u : (e.distanceLODInExpand && e.lodDistancesVariable != null && e.lodDistancesVariable.Length > 0) ? 2u : 0u;
        }
        return modes;
    }

    public void RebuildPrototypeLODTables(int distanceBatchCap = 0)
    {
        if (!IsInitialized || prototypeRegistry == null) return;
        protoLODModeBuffer?.Release();          protoLODModeBuffer = null;
        protoLODInfoBuffer?.Release();          protoLODInfoBuffer = null;
        protoLODDistancesFlatBuffer?.Release(); protoLODDistancesFlatBuffer = null;
        protoKeepFractionsBuffer?.Release();    protoKeepFractionsBuffer = null;
        protoWidthMultipliersBuffer?.Release(); protoWidthMultipliersBuffer = null;
        protoLODBandBuffer?.Release();          protoLODBandBuffer = null;
        protoLODBand2Buffer?.Release();         protoLODBand2Buffer = null;
        protoAutoParamsBuffer?.Release();       protoAutoParamsBuffer = null;
        protoAutoParams2Buffer?.Release();      protoAutoParams2Buffer = null;
        debugTraceOutputBuffer?.Release();      debugTraceOutputBuffer = null;
        debugBlotchTraceBuffer?.Release();      debugBlotchTraceBuffer = null;
        debugChunkTraceBuffer?.Release();       debugChunkTraceBuffer = null;

        if (distanceBatchCap > 0 && distanceBatchCap != maxDistanceBatches)
        {
            batchListBuffer?.Release();
            maxDistanceBatches = distanceBatchCap;
            batchListBuffer = new ComputeBuffer(maxDistanceBatches, sizeof(uint) * 4, ComputeBufferType.Structured);
        }

        var lodModes = BuildLODModes();
        protoLODModeBuffer = new ComputeBuffer(lodModes.Length, sizeof(uint));
        protoLODModeBuffer.SetData(lodModes);

        BuildVariableLODBuffers();
        BindComputeBuffers();
        if (globalHeightmapArrays != null) BindGlobalHeightmapsToKernel(kernelGenerateDistance);
        MarkSolveDirty();
    }

    // ===== Culling measurement (CullingStatsProbe) =====
    // While enabled, the expand kernels count per bucket how many instances they emit and how many
    // of those lie outside the camera frustum on their own (what per-instance culling would add on
    // top of per-chunk culling). Read back every frame and summed here.
    private ComputeBuffer cullStatsBuffer;      // 2 uints per bucket
    private ComputeBuffer protoBoundsBuffer;    // float2 per prototype: (centre height, radius)
    private ComputeBuffer mixTableBuffer;       // uint: 4 header words per mix (abs entry offset, count, patchiness·65536, max LOD dist bits), then entries (proto | cumulative bound << 16)
    private ulong[] cullEmittedSum, cullOutsideSum;
    private int cullStatsSamples;
    private int cullStatsPending;
    /// <summary>Turns the per-instance frustum counters on/off (costs a little GPU time while on).</summary>
    public bool CullStatsEnabled { get; set; }

    [Header("Per-instance frustum culling")]
    [Tooltip("Drops instances outside the camera frustum before they take a bucket slot (chunk-level culling " +
             "alone keeps every instance of a partly visible chunk).")]
    [SerializeField] private bool perInstanceCulling = true;
    [Tooltip("Only meshes with at least this many vertices are tested: a 3-vertex billboard is cheaper to draw than to test.")]
    [SerializeField, Min(0)] private int perInstanceCullMinVertices = 8;
    [Tooltip("Test spheres (instances and chunks) are stretched this far (m) along the sun's direction, so objects " +
             "just off screen still cast their shadows into view. 0 = plain frustum.")]
    [SerializeField, Min(0f)] private float shadowCasterMargin = 20f;
    [Tooltip("Directional light for the shadow margin. Empty = RenderSettings.sun, else the first directional light.")]
    [SerializeField] private Light shadowLight;
    private ComputeBuffer bucketCullableBuffer;   // uint per bucket: 1 = mesh has >= perInstanceCullMinVertices
    private int _builtCullMinVertices = -1;
    private float _nextLightSearch;
    public bool PerInstanceCulling { get => perInstanceCulling; set => perInstanceCulling = value; }

    [Header("Instanced shadows")]
    [Tooltip("Mesh-LOD0 instances within the URP shadow distance (+ margin) go to a separate shadow-caster list " +
             "drawn shadow-only with a cheaper proxy LOD; the visible LOD0 draws cast no shadows. Off = old " +
             "behaviour (every LOD0 instance casts, at full detail, into every cascade).")]
    [SerializeField] private bool instancedShadowCasters = true;
    [Tooltip("Default mesh LOD for the shadow casters (per prototype: shadowProxyLODOverride). Clamped below the billboard LOD.")]
    [SerializeField, Min(0)] private int shadowProxyLOD = 2;
    [Tooltip("Casters this far (m) beyond the URP shadow distance are kept, so shadows reaching back into range don't pop.")]
    [SerializeField, Min(0f)] private float shadowRangeMargin = 15f;
    private ComputeBuffer shadowGroupOfProtoBuffer, shadowGroupLimitsBuffer, shadowArgsBuffer, shadowDrawGroupBuffer;
    private int shadowSlotsTotal;     // caster slots reserved at the end of instanceOutputBuffer
    private int shadowCounterBase;    // first shadow-group counter in atomicCounters
    private struct ShadowDraw { public int bucket; public int group; public int offset; }
    private ShadowDraw[] shadowDraws = new ShadowDraw[0];
    private int shadowGroupCount;
    private bool[] protoHasShadowGroup = new bool[0];
    private MaterialPropertyBlock shadowDrawProps;
    public bool InstancedShadowCasters { get => instancedShadowCasters; set => instancedShadowCasters = value; }

    public enum HiZMode { Off, CountOnly, Cull }

    [Header("Hi-Z occlusion culling")]
    [Tooltip("Off: no occlusion test. CountOnly: test every in-view instance against last frame's depth pyramid " +
             "but cull nothing; logs every 2 s how much would be culled (instances and vertices, per LOD). " +
             "Cull: drop occluded instances of meshes with >= perInstanceCullMinVertices vertices. " +
             "Shadow casters are never occlusion-culled.")]
    [SerializeField] private HiZMode hiZMode = HiZMode.Cull;
    public HiZMode HiZ { get => hiZMode; set => hiZMode = value; }
    [Tooltip("In Cull mode, also skip whole chunks (beyond shadow range) whose bounds are hidden: their " +
             "blotches are never expanded, which saves solve work while moving.")]
    [SerializeField] private bool hiZChunkTest = true;
    public bool HiZChunkTest { get => hiZChunkTest; set => hiZChunkTest = value; }
    /// <summary>GpuCostProbe: solve every frame (simulates moving; the static gate would hide solve cost).</summary>
    public static bool ProbeForceSolve;
    private int _hizActiveMode;                       // what the GPU got this frame (0 when no fresh pyramid)
    private GraphicsBuffer hizDummyPyramid;
    private ulong[] hizTestedSum, hizOccludedSum;
    private int hizSamples, hizPending;
    private float hizLogStart;

    // ===== Draw stats (GpuCostProbe): instances / vertices actually submitted per solved frame =====
    public bool DrawStatsEnabled { get; set; }
    private double drawInstSum, drawVertSum, drawShadowInstSum;
    private int drawStatsSamples, drawStatsPending;
    public void ResetDrawStats() { drawInstSum = drawVertSum = drawShadowInstSum = 0; drawStatsSamples = 0; }
    /// <summary>Averages since the last reset (visible draws clamped to capacity; shadow casters separate).</summary>
    public bool TryGetDrawStats(out double instances, out double vertices, out double shadowInstances)
    {
        int s = Mathf.Max(drawStatsSamples, 1);
        instances = drawInstSum / s; vertices = drawVertSum / s; shadowInstances = drawShadowInstSum / s;
        return drawStatsSamples > 0;
    }

    [Header("Static-camera gate / empty buckets")]
    [Tooltip("Skip the whole GPU solve (visibility, expansion, args) when the camera, player, prefab bubble, sun " +
             "and every chunk input are unchanged since the last solve; last frame's instances are drawn again.")]
    [SerializeField] private bool skipSolveWhenStatic = true;
    [Tooltip("Safety net: re-solve at least this often (s) even when nothing seems to have changed.")]
    [SerializeField, Min(0.1f)] private float staticResolveInterval = 2f;
    [Tooltip("Don't submit draws (or shadow draws) for prototypes that no loaded chunk contains.")]
    [SerializeField] private bool skipAbsentPrototypes = true;
    private int _solveVersion, _solvedVersion = -1;
    private Vector3 _solvedCamPos, _solvedPlayerPos;
    private Quaternion _solvedCamRot;
    private float _solvedFov, _solvedAspect, _solvedPlayerAlt, _solvedShadowRange, _lastSolveTime;
    private Vector4 _solvedBubble, _solvedSweep, _currentSweep;
    private int _solvedSettingsHash;
    /// <summary>Frames whose GPU solve was skipped by the static-camera gate (diagnostics).</summary>
    public int SolvesSkipped { get; private set; }
    /// <summary>Indirect draws submitted last frame (main + shadow).</summary>
    public int LastDrawCalls { get; private set; }
    // Prototypes present in each loaded chunk (mix members included) and how many loaded chunks hold each.
    private Dictionary<int, int[]> slotPrototypes;
    private int[] protoActiveChunks = new int[0];

    /// <summary>Anything that changes what the GPU solve would produce calls this.</summary>
    private void MarkSolveDirty() { _solveVersion++; }
    private void OnValidate() { _solveVersion++; }
    public int CullStatsSamples => cullStatsSamples;

    public void ResetCullStats()
    {
        cullEmittedSum = new ulong[Mathf.Max(bucketCount, 1)];
        cullOutsideSum = new ulong[Mathf.Max(bucketCount, 1)];
        cullStatsSamples = 0;
    }

    /// <summary>Summed counters since the last reset, per bucket.</summary>
    public void GetCullStats(out ulong[] emitted, out ulong[] outside, out int samples)
    {
        if (cullEmittedSum == null) ResetCullStats();
        emitted = cullEmittedSum; outside = cullOutsideSum; samples = cullStatsSamples;
    }

    public int BucketCount => bucketCount;

    /// <summary>What a bucket draws, for reports. vertsPerInstance = the whole mesh (all submeshes).
    /// Counters are only written to the first bucket of each (prototype, LOD).</summary>
    public bool TryGetBucketInfo(int b, out int protoIdx, out int lod, out int vertsPerInstance,
        out bool distanceMode, out bool castsShadows, out string label)
    {
        protoIdx = lod = vertsPerInstance = 0; distanceMode = castsShadows = false; label = null;
        if (buckets == null || b < 0 || b >= bucketCount) return false;
        var bk = buckets[b];
        protoIdx = bk.protoIdx; lod = bk.lod;
        vertsPerInstance = bk.mesh != null ? bk.mesh.vertexCount : 0;
        castsShadows = castShadows && bk.lod == 0;   // what DrawIndirect actually does (bk.shadowMode is ignored there)
        var e = prototypeRegistry != null ? prototypeRegistry.GetEntry(bk.protoIdx) : null;
        distanceMode = e != null && e.useDistanceLOD;
        label = $"{(e != null ? e.name : "?")} LOD{bk.lod}";
        return true;
    }

    private void RequestCullStatsReadback()
    {
        if (cullStatsBuffer == null || cullStatsPending > 3) return;   // don't pile up if readbacks lag
        cullStatsPending++;
        AsyncGPUReadback.Request(cullStatsBuffer, req =>
        {
            cullStatsPending--;
            if (req.hasError || !CullStatsEnabled) return;
            if (cullEmittedSum == null || cullEmittedSum.Length != bucketCount) ResetCullStats();
            var d = req.GetData<uint>();
            int n = Mathf.Min(bucketCount, d.Length / 2);
            for (int b = 0; b < n; b++)
            {
                cullEmittedSum[b] += d[b * 2];
                cullOutsideSum[b] += d[b * 2 + 1];
            }
            cullStatsSamples++;
        });
    }

    /// <summary>Peak demand per (registry entry index, lodInstanceCapacityOverride slot), max over that
    /// slot's submesh buckets. Returns false if nothing has been read back yet.</summary>
    public bool TryGetSlotPeaks(Dictionary<(int proto, int lod), uint> peaks)
    {
        peaks.Clear();
        if (_bucketPeakDemand == null || buckets == null) return false;
        int n = Mathf.Min(bucketCount, _bucketPeakDemand.Length);
        for (int b = 0; b < n; b++)
        {
            var key = (buckets[b].protoIdx, buckets[b].lod);
            uint v = _bucketPeakDemand[b];
            if (!peaks.TryGetValue(key, out uint cur) || v > cur) peaks[key] = v;
        }
        return true;
    }

    private Texture2DArray activeLOD0HeightmapArray;
    // Per-face max height (metres) for the R16 height textures, packed 4 per Vector4 (6 faces -> 2).
    private readonly Vector4[] faceMaxHeightsPacked = new Vector4[2];

    /// <summary>Height textures (global LOD1..7 and active LOD0) store raw 16-bit normalised heights;
    /// this sets each face's metres-per-unit scale. Called by ChunkManager before any dispatch.</summary>
    public void SetFaceMaxHeights(float[] perFace)
    {
        MarkSolveDirty();
        for (int f = 0; f < 8; f++)
        {
            float v = (perFace != null && f < perFace.Length) ? perFace[f] : 0f;
            Vector4 p = faceMaxHeightsPacked[f >> 2];
            p[f & 3] = v;
            faceMaxHeightsPacked[f >> 2] = p;
        }
        if (impostorSolverCompute != null)
            impostorSolverCompute.SetVectorArray("_FaceMaxHeights", faceMaxHeightsPacked);
    }
    private ComputeBuffer activeLOD0SliceMap;
    private ComputeBuffer activeLOD0ResolutionMap;
    private uint[] cpuActiveLOD0SliceMap;

    private ComputeBuffer chunkWidthRatioBuffer;
    private Vector2[] cpuChunkWidthRatio;
    private Vector2Int[] cpuActiveLOD0ResolutionMap;
    private Dictionary<int, int> slotToSliceMap = new Dictionary<int, int>();
    private Queue<int> freeSlices = new Queue<int>();
    private const int MAX_LOD0_SLICES = 255; // 255 * 128 * 128 * 2 bytes ≈ 8.4 MB VRAM

    // One slice's worth of heights, uploaded through a 32 KB staging texture and copied on the GPU
    // into the array slice: Texture2DArray.Apply would re-upload all 255 slices every time.
    private Texture2D lod0StagingTexture;
    private ushort[] lod0SliceScratch;
    private bool lod0UseCopyTexture;
    private int lod0Evictions;          // since the last log line
    private int lod0EvictionsTotal;     // whole session
    private int lod0FullEpisodes;       // times the pool went from 'room' to 'full'
    private bool lod0PoolWasFull;
    private float lod0NextPoolLog;

    // ===== CONSTANTS =====
    // Must match GrassSolver.compute and BlotchTypes.cs definitions.

    private const int MAX_LODS_PER_BUCKET = 16;
    // Per-LOD instance capacities. A single flat cap for every bucket is enormously wasteful:
    // the buffer is sized bucketCount * cap, so raising it high enough for the densest far-LOD
    // bucket also inflates every near-LOD bucket, which never needs more than a few thousand.
    //
    // The compute shader does InterlockedAdd then discards anything past the cap, and
    // InterlockedAdd assigns slots in nondeterministic GPU thread order — so an overflowing
    // bucket renders a DIFFERENT random subset of its instances every frame, which reads as
    // strobing rather than as missing geometry. Sizing far LODs generously is what stops that.
    //
    // Index = LOD level; the last entry is reused for any LOD beyond the array.
    // Tune per project: dense ground foliage (wheat) needs far more at high LOD than trees do.
    [SerializeField]
    private int[] lodInstanceCapacitiesToBeDeprecatedSoonInFavorOrPerProto = new int[]
    {
        16384,   // LOD0 — few, close, full detail
        32768,   // LOD1
        65536,   // LOD2
        131072,  // LOD3
        262144,  // LOD4
        524288,  // LOD5
        1048576, // LOD6 — billboards; by far the most numerous
    };

    /// <summary>Total slots across all buckets (prefix-sum end). Set by BuildBuckets.</summary>
    private int totalInstanceCapacity;
    private const int BLOTCH_STRIDE = 20; // BlotchData is 20 bytes (added packedRotation for explicit-yaw objects)
    private const int INSTANCE_STRIDE = 24; // InstanceData is 24 bytes on GPU (pos, packedMeta, f16x2 scales, packedUp)
    [Tooltip("Upper bound for any one bucket's instance capacity (32 B each). Anything above is clamped with an error.")]
    [SerializeField] private int maxInstancesPerBucket = 1_000_000;
    private const int LOD0_HM_RES = 128;//CHUNKS HAVE VARIABLE RESOLUTION, so we'll need to make this variable at some point pehaps. A chunk can either be 64 or 128 

    // ===== COMPUTE SHADER KERNEL IDS =====

    private int kernelVisibility;
    private int kernelExpand;
    private int kernelFillArgs;
    private int kernelClear;

    // ===== GPU BUFFERS (permanent, allocated once) =====

    // -- Input (read-only on GPU, uploaded once at init) --
    private ComputeBuffer globalBlotchBuffer;           // StructuredBuffer<BlotchData>
    private ComputeBuffer blotchOffsetBuffer;
    private ComputeBuffer chunkVisibilityBuffer;        // StructuredBuffer<ChunkVisibilityData>
    private ComputeBuffer prototypeScalesBuffer;
    private ComputeBuffer protoFlagsBuffer;
    private ComputeBuffer protoHeightOffsetBuffer;
    private ComputeBuffer protoSizeParamsBuffer;    // x=minScale/minH, y=maxScale/maxH, z=minW, w=maxW
    private ComputeBuffer protoSizeModeBuffer;      // x=mode, y=steepness
    private ComputeBuffer protoColorParamsBuffer;   // color override for impostors

    private ComputeBuffer protoLODModeBuffer;      //0 - chunk LOD, 1- distance LOD

    // -- CPU-side cache of chunk visibility data (for debug hash comparison) --
    private ChunkVisibilityData[] cpuChunkVisibilityCache;

    // -- Arena (read-write, GPU manages internally) --
    // Baked ground-cover conflicts (ConflictBake) — replace the old per-frame conflict grid arena.
    private ComputeBuffer conflictDataBuffer;           // per-blotch (bitStart, bitCount) pairs, then the bits (1 = rejected)
    private bool conflictBitsActive;
    private uint[] _cpuConflictRanges, _cpuConflictWords;   // CPU copy for the prefab bubble (null while inactive)
    private BlotchData[] _cpuSortedBlotches;                // GPU blotch order (conflict bits are indexed by it)
    private BlotchRange[] _cpuBlotchOffsets;
    private STPTMEUtils.GlobalIndexCalculator _cpuIndexCalc;

    /// <summary>Index of this blotch in the GPU blotch buffer (the conflict bits' index), or -1.</summary>
    public int FindBlotchIndex(in BlotchData b)
    {
        if (_cpuSortedBlotches == null || _cpuBlotchOffsets == null) return -1;
        int slot = FaceIdUtility.GetStorageIndex(_cpuIndexCalc.GetIndex(b.chunkPacked), b.Face);
        if (slot < 0 || slot >= _cpuBlotchOffsets.Length) return -1;
        var r = _cpuBlotchOffsets[slot];
        for (uint i = r.start; i < r.start + r.count && i < _cpuSortedBlotches.Length; i++)
        {
            ref readonly var o = ref _cpuSortedBlotches[i];
            if (o.packedPos == b.packedPos && o.seedAndDensity == b.seedAndDensity && o.packedMeta == b.packedMeta
                && o.chunkPacked == b.chunkPacked) return (int)i;
        }
        return -1;
    }

    /// <summary>CPU mirror of the GPU's ConflictRejected: true = the baked bits drop this instance.</summary>
    public bool ConflictRejectedCPU(int blotchIdx, uint inst)
    {
        if (!conflictBitsActive || _cpuConflictRanges == null || blotchIdx < 0 || blotchIdx * 2 + 1 >= _cpuConflictRanges.Length) return false;
        uint start = _cpuConflictRanges[blotchIdx * 2];
        if (start == ConflictBake.NoRange || inst >= _cpuConflictRanges[blotchIdx * 2 + 1]) return false;
        ulong bit = (ulong)start + inst;
        ulong w = bit >> 5;
        return w < (ulong)_cpuConflictWords.Length && ((_cpuConflictWords[w] >> (int)(bit & 31)) & 1u) != 0u;
    }
    public string ConflictBitsStatus { get; private set; } = "not loaded";
    private ComputeBuffer instanceOutputBuffer;         // RWStructuredBuffer<InstanceData>
    // -- Args buffer (structured + indirect, written by compute shader, consumed by DrawMeshInstancedIndirect) --
    private ComputeBuffer argsBuffer;                   // RWStructuredBuffer<uint> + IndirectArguments
    private ComputeBuffer atomicCounters;               // RWStructuredBuffer<uint> — [0]=instance count, [1+N]=per-bucket counts
    private ComputeBuffer bucketLimitsBuffer;           // StructuredBuffer<uint> — 2 per bucket: [cap, offset]

    // -- Bucket map lookup (protoIdx * MAX_LODS_PER_BUCKET + lod) -> bucketIdx --
    private ComputeBuffer bucketMapBuffer;              // StructuredBuffer<uint>

    // -- Temporary (read-write, per-frame) --
    private ComputeBuffer visibleChunkListBuffer;       // RWStructuredBuffer<uint>
    private ComputeBuffer visibilityCountBuffer;        // RWStructuredBuffer<uint> — single counter for visible chunks

    private ComputeBuffer globalChunkLODBuffer;
    private ComputeBuffer protoMaxLODBuffer;
    private ComputeBuffer protoBillboardStartBuffer;   // uint per prototype: first billboard mesh LOD (0xFFFFFFFF = none)

    // -- Chunk-ring LOD (chunk-LOD-mode prototypes with a chunkRingsPerLOD table) --
    // Per storage slot: Chebyshev BFS ring distance from the centre chunk (255 = unknown/far).
    private ComputeBuffer globalChunkRingBuffer;        // StructuredBuffer<uint>
    // Per prototype, MAX_LODS_PER_BUCKET entries: first ring of each mesh LOD.
    // Entry 0 == 0xFFFFFFFF means "no table — mesh LOD = chunk LOD (legacy 1:1)".
    private ComputeBuffer protoLODRingsBuffer;          // StructuredBuffer<uint>
    private uint[] cpuChunkRings;
    private bool ringsDirty = false;

    // ---- Two-phase distance-mode expansion ----
    private ComputeBuffer batchListBuffer;
    private ComputeBuffer batchCounterBuffer;
    private ComputeBuffer batchDispatchArgsBuffer;
    private ComputeBuffer protoLODInfoBuffer;
    private ComputeBuffer protoLODDistancesFlatBuffer;
    private ComputeBuffer protoKeepFractionsBuffer;
    private ComputeBuffer protoWidthMultipliersBuffer;  // per-proto per-LOD width scale
    private ComputeBuffer protoLODBandBuffer;           // per band: mode (0 Auto/1 Bias/2 Manual), bias, band centre, half transition width
    private ComputeBuffer protoAutoParamsBuffer;        // per proto: meshWidth, startDistance override (0=auto), falloff (-1=off), maxWidth
    private ComputeBuffer protoAutoParams2Buffer;       // per proto: max density bias over its bands (batch sizing), slopeAlign, unused x2
    private ComputeBuffer protoLODBand2Buffer;          // per band: falloff offset, dither half-width, unused x2
    private ComputeBuffer debugTraceOutputBuffer;        // per-instance distance/culling trace
    private ComputeBuffer debugBlotchTraceBuffer;        // blotch-level gate trace (CSCountDistanceBlotches)
    private ComputeBuffer debugChunkTraceBuffer;         // chunk-level trace, independent of prototype
    private ComputeBuffer cellStartPosBuffer;

    private int kernelCountDistance;
    private int kernelFillBatchArgs;
    private int kernelGenerateDistance;

    private const int BATCH_SIZE = 64;
    // 65536 batches * 64 = ~4.2M instance capacity for distance-mode foliage.
    // Bump if a single frame's visible grass exceeds this; each batch is 16 bytes.
    private const int MAX_DISTANCE_BATCHES = 65535;
    private int maxDistanceBatches = MAX_DISTANCE_BATCHES;   // raised at runtime by LODModeABTest only

    private uint[] cpuChunkLODs;

    /// <summary>Reads the CPU-side chunk LOD array directly for one storage slot, bypassing the
    /// GPU entirely. 255 means SetChunkLOD has never been called for this slot — i.e. neither
    /// CreateChunk (LOD0) nor CreateBatchedChunk (LOD1+) in ChunkRegistry has created this chunk
    /// yet, regardless of what any GPU-side visibility/culling trace reports.</summary>
    public uint GetCpuChunkLOD(int storageSlot)
    {
        if (cpuChunkLODs == null || storageSlot < 0 || storageSlot >= cpuChunkLODs.Length) return 255;
        return cpuChunkLODs[storageSlot];
    }
    private bool lodsDirty = false;

    // ===== PER-FRAME STATE =====

    // Debug counters
    private int lastVisibleChunkCount;
    private int lastInstanceCount;
    private int lastBucketCount;

    // Per chunk blotch buckets.

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public struct BlotchRange {
        public uint start;
        public uint count;
    }

    // Active indirect-draw buckets. Built once at init; args are zeroed each frame.
    private struct IndirectBucket
    {
        public Mesh mesh;
        public Material material;
        public ShadowCastingMode shadowMode;
        public bool receiveShadows;
        public int indexCount;
        public int startIndex;
        public int baseVertex;
        public int submeshIndex;     // which submesh of `mesh` this bucket draws
        public int instanceGroupId;  // buckets sharing this id share one instance region
        public int protoIdx;
        public int lod;
        public int argsBufferOffset; // in uints from start of argsBuffer
        public int instanceCapacity; // max instances this bucket may emit
        public int instanceOffset;   // start slot in the shared instance buffer (prefix sum)
    }
    private IndirectBucket[] buckets;
    private int bucketCount;

    // Bounds for DrawMeshInstancedIndirect (whole planet sphere).
    private Bounds planetBounds;

    //Planet's sphere center and radius, used for horizon culling. Set at init.
    private Vector3 sphereCenter;
    private float sphereRadius;
    private float halfChunkLinearSize;

    // Grid parameters for blotch world position calculation.
    private int minX;
    private int numberOfChunks;
    private int mapsPerRow;

    // ===== SINGLETON =====

    public static ImpostorRenderer Instance { get; private set; }

    // ===== PUBLIC PROPERTIES =====

    public bool SystemEnabled => systemEnabled && IsInitialized;
    public bool IsInitialized { get; private set; }

    /// <summary>
    /// Called by ChunkManager every frame to keep visibility in sync.
    /// Uploads camera data and dispatches all 3 compute kernels.
    /// Safe to call multiple times per frame (idempotent within a frame).
    /// </summary>
    private int lastFrameDrawn = -1;

    /// <summary>
    /// Called by ChunkManager every frame to keep visibility in sync.
    /// Uploads camera data and dispatches all 3 compute kernels.
    /// Idempotent within a frame.
    /// </summary>
    private Vector3 lastPlayerPosition;
    private float lastPlayerAltitude;

    private Texture2DArray[] globalHeightmapArrays; // index 0 = LOD1, index i = LOD(i+1)
    private int[] terrainGridSizePerLOD;
    private ComputeBuffer terrainGridSizeBuffer; // uploaded so the shader can pick the right grid math per chunkLOD

    // ===== Streamed LOD1/LOD2 global heightmaps (GlobalHeightmapStreamer) =====
    private GlobalHeightmapStreamer hmStreamer;
    private ComputeBuffer hmDummySlotMap;
    private int hmReqBase, hmReqCount;            // request flags region in _CullStats (0 count = disabled)
    private uint[] hmReqZeros;
    private int hmReqPending;
    private float hmReqLastTime;
    /// <summary>ChunkManager hands over the streamer before Initialize(); chunk-LOD changes feed it.</summary>
    public void SetHeightmapStreamer(GlobalHeightmapStreamer streamer)
    {
        hmStreamer = streamer;
        MarkSolveDirty();
    }

    public void PrepareFrame(Vector3 playerPosition, float playerAltitude)
    {
        if (!systemEnabled || !IsInitialized) return;
        lastPlayerPosition = playerPosition;
        lastPlayerAltitude = playerAltitude;
        // Let LateUpdate handle the double-fire guard to avoid clearing it prematurely
        LateUpdate();
    }

    // ===== LIFECYCLE =====

    private void Awake()
    {
        if (Instance == null) Instance = this;
        CubeProjection.Refresh(); // main thread, before any compute constants are bound
    }

    private int _boundCubeProjection = -1;

    /// <summary>Per bucket: 1 when its mesh has at least perInstanceCullMinVertices vertices. Rebuilt
    /// (and rebound) when the threshold changes in the inspector.</summary>
    private void BuildBucketCullable()
    {
        // bit 1: cullable; bit 2: the visible draw itself casts the shadow (needs the shadow sweep).
        var flags = new uint[Mathf.Max(bucketCount, 1)];
        for (int b = 0; b < bucketCount; b++)
        {
            var bk = buckets[b];
            uint f = bk.mesh != null && bk.mesh.vertexCount >= perInstanceCullMinVertices ? 1u : 0u;
            bool viaGroup = instancedShadowCasters && bk.protoIdx < protoHasShadowGroup.Length && protoHasShadowGroup[bk.protoIdx];
            if (castShadows && bk.lod == 0 && !viaGroup) f |= 2u;
            flags[b] = f;
        }
        if (bucketCullableBuffer == null || bucketCullableBuffer.count != flags.Length)
        {
            bucketCullableBuffer?.Release();
            bucketCullableBuffer = new ComputeBuffer(flags.Length, sizeof(uint));
            if (kernelExpand >= 0 && kernelGenerateDistance >= 0)
                foreach (int k in new[] { kernelExpand, kernelGenerateDistance })
                    impostorSolverCompute.SetBuffer(k, "_BucketCullable", bucketCullableBuffer);
        }
        bucketCullableBuffer.SetData(flags);
        _builtCullMinVertices = perInstanceCullMinVertices;
        _builtCullShadowKey = CullShadowKey;
    }

    private int _builtCullShadowKey = -1;
    private int CullShadowKey => (castShadows ? 1 : 0) | (instancedShadowCasters ? 2 : 0);

    /// <summary>Per frame: culling toggle and the shadow sweep (half of sunDirection · margin, and its length).</summary>
    private void UploadCullingParams()
    {
        if ((_builtCullMinVertices != perInstanceCullMinVertices || _builtCullShadowKey != CullShadowKey) && bucketCullableBuffer != null)
            BuildBucketCullable();
        impostorSolverCompute.SetInt("_PerInstanceCulling", perInstanceCulling ? 1 : 0);
        impostorSolverCompute.SetInt("_NumShadowGroups", shadowGroupCount);
        impostorSolverCompute.SetInt("_ShadowCounterBase", shadowCounterBase);
        impostorSolverCompute.SetInt("_NumShadowDraws", shadowDraws.Length);
        float sr = castShadows && instancedShadowCasters && shadowGroupCount > 0 ? ShadowRange() : 0f;
        impostorSolverCompute.SetFloat("_ShadowRange2", sr * sr);

        if ((shadowLight == null || shadowLight.type != LightType.Directional) && Time.unscaledTime >= _nextLightSearch)
        {
            _nextLightSearch = Time.unscaledTime + 2f;   // don't scan the scene every frame when there is none
            shadowLight = RenderSettings.sun;
            if (shadowLight == null)
                foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None))
                    if (l.type == LightType.Directional && l.isActiveAndEnabled) { shadowLight = l; break; }
        }
        Vector4 sweep = Vector4.zero;
        if (shadowLight != null && shadowLight.shadows != LightShadows.None && shadowCasterMargin > 0f)
        {
            Vector3 half = shadowLight.transform.forward * (shadowCasterMargin * 0.5f);
            sweep = new Vector4(half.x, half.y, half.z, shadowCasterMargin * 0.5f);
        }
        impostorSolverCompute.SetVector("_ShadowSweep", sweep);
        _currentSweep = sweep;
        // Chunks beyond this hold no needed shadow casters: no sweep, and Hi-Z may skip them whole.
        impostorSolverCompute.SetFloat("_ShadowRelevantDist", sweep.w > 0f && castShadows ? ShadowRange() : -1f);
    }

    private int SettingsHash()
    {
        unchecked
        {
            int h = perInstanceCulling ? 1 : 0;
            h = h * 31 + perInstanceCullMinVertices;
            h = h * 31 + (instancedShadowCasters ? 1 : 0);
            h = h * 31 + (castShadows ? 1 : 0);
            h = h * 31 + shadowProxyLOD;
            h = h * 31 + (CullStatsEnabled ? 1 : 0);
            h = h * 31 + _hizActiveMode;
            h = h * 31 + (hiZChunkTest ? 1 : 0);
            return h;
        }
    }

    /// <summary>True when the GPU solve must run this frame (see skipSolveWhenStatic).</summary>
    private bool NeedsSolve()
    {
        if (_solvedVersion != _solveVersion) return true;
        if (CullStatsEnabled || DebugTraceProto >= 0) return true;              // measurement / debug want every frame
        if (_hizActiveMode == (int)HiZMode.CountOnly || ProbeForceSolve) return true;
        if (Time.unscaledTime - _lastSolveTime >= staticResolveInterval) return true;
        Camera cam = GetActiveCamera();
        if (cam == null) return true;
        var t = cam.transform;
        if ((t.position - _solvedCamPos).sqrMagnitude > 1e-6f) return true;
        if (Quaternion.Angle(t.rotation, _solvedCamRot) > 0.01f) return true;
        if (cam.fieldOfView != _solvedFov || cam.aspect != _solvedAspect) return true;
        if ((lastPlayerPosition - _solvedPlayerPos).sqrMagnitude > 1e-6f || lastPlayerAltitude != _solvedPlayerAlt) return true;
        if (_prefabBubble != _solvedBubble || _currentSweep != _solvedSweep) return true;
        if (ShadowRange() != _solvedShadowRange || SettingsHash() != _solvedSettingsHash) return true;
        return false;
    }

    private void RecordSolveState()
    {
        Camera cam = GetActiveCamera();
        if (cam != null)
        {
            _solvedCamPos = cam.transform.position; _solvedCamRot = cam.transform.rotation;
            _solvedFov = cam.fieldOfView; _solvedAspect = cam.aspect;
        }
        _solvedPlayerPos = lastPlayerPosition; _solvedPlayerAlt = lastPlayerAltitude;
        _solvedBubble = _prefabBubble; _solvedSweep = _currentSweep;
        _solvedShadowRange = ShadowRange(); _solvedSettingsHash = SettingsHash();
        _solvedVersion = _solveVersion;
        _lastSolveTime = Time.unscaledTime;
    }

    /// <summary>Per-chunk prototype sets (from the uploaded blotches; forest mixes add all their members),
    /// for skipAbsentPrototypes. Built once in Initialize; SetChunkLOD keeps protoActiveChunks current.</summary>
    private void BuildSlotPrototypes(BlotchData[] sortedBlotches, BlotchRange[] ranges)
    {
        int protoCount = prototypeRegistry != null && prototypeRegistry.entries != null ? prototypeRegistry.entries.Length : 0;
        protoActiveChunks = new int[protoCount];
        slotPrototypes = new Dictionary<int, int[]>();
        if (sortedBlotches == null || ranges == null) return;
        var pal = prototypeRegistry != null ? prototypeRegistry.forestMixPalette : null;
        var set = new HashSet<int>();
        for (int slot = 0; slot < ranges.Length; slot++)
        {
            var r = ranges[slot];
            if (r.count == 0) continue;
            set.Clear();
            for (uint i = r.start; i < r.start + r.count; i++)
            {
                var b = sortedBlotches[i];
                if (!b.IsMix) { set.Add(b.PrototypeIndex); continue; }
                if (pal != null) foreach (var kv in pal.Shares(b.MixIndex)) set.Add(kv.Key);
            }
            var arr = new int[set.Count]; set.CopyTo(arr);
            slotPrototypes[slot] = arr;
        }
    }

    private void UpdateProtoActive(int storageSlot, int delta)
    {
        if (slotPrototypes == null || !slotPrototypes.TryGetValue(storageSlot, out var protos)) return;
        foreach (int p in protos) if (p >= 0 && p < protoActiveChunks.Length) protoActiveChunks[p] += delta;
    }

    /// <summary>
    /// Replaces the flat VisibilitySystem.TREE_MARGIN (+50 m on every chunk) in the GPU's copy of the
    /// chunk bounds with the tallest object really in the chunk: LOD mesh top × max size variation ×
    /// the blotch's authored height + height offsets (+1 m). Chunks without blotches get no margin.
    /// Tighter spheres reject more chunks in CSVisibility (frustum and horizon). The CPU VisibilitySystem
    /// (terrain chunks, prefabs) keeps its own margin.
    /// </summary>
    private void TightenChunkBounds(ChunkVisibilityData[] chunkData, BlotchData[] sortedBlotches, BlotchRange[] ranges)
    {
        if (chunkData == null || ranges == null || prototypeRegistry?.entries == null) return;
        var entries = prototypeRegistry.entries;
        var protoTop = new float[entries.Length];
        for (int p = 0; p < entries.Length; p++)
        {
            var e = entries[p];
            if (e == null || e.lodMeshes == null) continue;
            float meshTop = 0f;
            foreach (var m in e.lodMeshes) if (m != null) meshTop = Mathf.Max(meshTop, m.bounds.max.y);
            var sv = e.sizeVariability;
            float maxH = sv != null && sv.enabled
                ? (sv.mode == SizeVariabilityMode.Uniform ? sv.maxUniformScale : sv.maxHeightScale) : 1f;
            protoTop[p] = meshTop * maxH + e.heightOffset + Mathf.Max(0f, e.lod1PlusHeightOffset);
        }
        var pal = prototypeRegistry.forestMixPalette;
        float R = sphereRadius;
        double savedSum = 0; int tightened = 0;
        int n = Mathf.Min(chunkData.Length, ranges.Length);
        for (int slot = 0; slot < n; slot++)
        {
            ref var c = ref chunkData[slot];
            float terrainMin = c.boundCenterAlt - c.boundHalfH;
            float effMax = c.boundCenterAlt + c.boundHalfH;
            float terrainMax = effMax - VisibilitySystem.TREE_MARGIN;
            float objTop = 0f;
            var r = ranges[slot];
            for (uint i = r.start; i < r.start + r.count; i++)
            {
                var b = sortedBlotches[i];
                float authored = Mathf.Max(0.01f, b.AuthoredScale.x);
                if (!b.IsMix)
                {
                    int p = b.PrototypeIndex;
                    if (p >= 0 && p < protoTop.Length) objTop = Mathf.Max(objTop, protoTop[p] * authored);
                }
                else if (pal != null && b.MixIndex >= 0 && b.MixIndex < pal.MixCount && pal.mixes[b.MixIndex]?.members != null)
                    foreach (var mb in pal.mixes[b.MixIndex].members)   // members may be scaled up (size override)
                        if (mb.weight > 0f && mb.prototypeIndex >= 0 && mb.prototypeIndex < protoTop.Length)
                            objTop = Mathf.Max(objTop, protoTop[mb.prototypeIndex] * authored * mb.HeightScale);
            }
            float newMax = terrainMax + (r.count > 0 ? objTop + 1f : 0f);
            if (newMax >= effMax) continue;   // never loosen
            savedSum += effMax - newMax; tightened++;
            c.boundCenterAlt = 0.5f * (terrainMin + newMax);
            c.boundHalfH = 0.5f * (newMax - terrainMin);
            float cosC = R / (R + newMax);
            c.cosThetaC = cosC;
            c.sinThetaC = Mathf.Sqrt(Mathf.Max(0f, 1f - cosC * cosC));
        }
        if (logStartupReports) Debug.Log($"[ImpostorRenderer] Chunk bounds: {tightened:N0} of {n:N0} chunks tightened from the flat " +
                  $"+{VisibilitySystem.TREE_MARGIN:F0} m margin, by {(tightened > 0 ? savedSum / tightened : 0):F1} m on average.");
    }

    private bool ProtoAbsent(int protoIdx) =>
        skipAbsentPrototypes && slotPrototypes != null && protoIdx >= 0 && protoIdx < protoActiveChunks.Length && protoActiveChunks[protoIdx] <= 0;

    /// <summary>Uploads the registry's forest mix palette (ForestMixPalette.cs). Always creates the
    /// buffers (1 dummy element without a palette) since the expand kernel binds them; _MixCount = 0
    /// makes every mix blotch skip. Problems with a mix are logged once here.</summary>
    private void BuildForestMixBuffers()
    {
        mixTableBuffer?.Release();
        var pal = prototypeRegistry != null ? prototypeRegistry.forestMixPalette : null;
        uint[] headers = { 0u, 0u, 0u, 0u }, entries = { 0u };
        int mixCount = 0;
        if (pal != null)
        {
            pal.MarkDirty();
            pal.GetTables(out headers, out entries);
            mixCount = pal.MixCount;
            for (int m = 0; m < mixCount; m++)
            {
                string problem = pal.Validate(m, prototypeRegistry);
                if (problem != null)
                    Debug.LogWarning($"[ImpostorRenderer] Forest mix {m} '{pal.MixName(m)}' has problems (renders using its first member's per-blotch settings):\n{problem}");
            }
        }
        // Single table: headers (entry offsets made absolute, w = largest max-LOD distance of the members,
        // for distance-path mixes) followed by the entries.
        int hLen = Mathf.Max(4, headers.Length);
        // ...then 2 floats per entry: the member's size override (height, width).
        float[] mScales = pal != null ? pal.GetEntryScales() : null;
        int nEnt = Mathf.Max(1, entries.Length);
        var table = new uint[hLen + nEnt + 2 * nEnt];
        for (int m = 0; m * 4 < headers.Length; m++)
        {
            table[m * 4]     = headers[m * 4] + (uint)hLen;
            table[m * 4 + 1] = headers[m * 4 + 1];
            table[m * 4 + 2] = headers[m * 4 + 2];
            float maxDist = 0f;
            for (uint k = 0; k < headers[m * 4 + 1]; k++)
            {
                int proto = (int)(entries[headers[m * 4] + k] & 0xFFFFu);
                var me = prototypeRegistry != null ? prototypeRegistry.GetEntry(proto) : null;
                if (me != null && me.useDistanceLOD && me.lodDistancesVariable != null && me.lodDistancesVariable.Length > 0)
                {
                    float d = me.lodDistancesVariable[me.lodDistancesVariable.Length - 1];
                    var bs = me.lodBandSettings;
                    if (bs != null && bs.Length >= me.lodDistancesVariable.Length && bs[me.lodDistancesVariable.Length - 1] != null)
                        d += bs[me.lodDistancesVariable.Length - 1].transitionWidth;   // dissolve zone (upper bound of the half-width)
                    maxDist = Mathf.Max(maxDist, d);
                }
            }
            table[m * 4 + 3] = System.BitConverter.ToUInt32(System.BitConverter.GetBytes(maxDist), 0);
        }
        for (int i = 0; i < entries.Length; i++) table[hLen + i] = entries[i];
        int scaleBase = hLen + nEnt;
        for (int i = 0; i < nEnt; i++)
        {
            float hs = mScales != null && i * 2 + 1 < mScales.Length ? mScales[i * 2] : 1f;
            float ws = mScales != null && i * 2 + 1 < mScales.Length ? mScales[i * 2 + 1] : 1f;
            table[scaleBase + i * 2] = System.BitConverter.ToUInt32(System.BitConverter.GetBytes(hs), 0);
            table[scaleBase + i * 2 + 1] = System.BitConverter.ToUInt32(System.BitConverter.GetBytes(ws), 0);
        }
        // Absolute entry index E (= hLen + i) -> scale at 2E + offset = scaleBase + 2i.
        impostorSolverCompute.SetInt("_MixScaleOffset", scaleBase - 2 * hLen);
        mixTableBuffer = new ComputeBuffer(table.Length, sizeof(uint));
        mixTableBuffer.SetData(table);
        impostorSolverCompute.SetInt("_MixCount", mixCount);
    }

    private void OnDestroy()
    {
        if (Instance == this) Instance = null;
        HiZOcclusion.Enabled = false;
        HiZOcclusion.Release();
        ReleaseBuffers();
    }

    /// <summary>Unity-object-safe .name accessor. `obj?.name` does NOT protect against a
    /// destroyed/missing Unity object reference — Unity overloads `==`/`!=` to treat those as
    /// null, but the null-conditional operator uses the raw C# reference check, which does not,
    /// so a stale reference sails through `?.` and throws inside Object.get_name's native
    /// getter. This funnels every diagnostic name lookup through the overloaded check instead.</summary>
    private static string SafeName(UnityEngine.Object obj) => (obj != null) ? obj.name : "null";

    /// <summary>
    /// "proto 31 'Sunflower0' slot 2": registry entry index + name + the index into that entry's
    /// lodInstanceCapacityOverride array. Used by the capacity logs so a line maps straight onto
    /// the registry field (mesh names alone are ambiguous — several prototypes share mesh names).
    /// </summary>
    private string BucketLabel(int b)
    {
        int p = buckets[b].protoIdx;
        string n = (prototypeRegistry != null && prototypeRegistry.entries != null &&
                    p >= 0 && p < prototypeRegistry.entries.Length && prototypeRegistry.entries[p] != null)
                   ? prototypeRegistry.entries[p].name : "?";
        return $"proto {p} '{n}' slot {buckets[b].lod}";
    }

    private bool ValidateState()
    {
        if (!systemEnabled) return false;
        if (impostorSolverCompute == null)
        {
            Debug.LogWarning("[ImpostorRenderer] No compute shader assigned. Disabling.");
            return false;
        }
        if (prototypeRegistry == null || prototypeRegistry.entries == null || prototypeRegistry.entries.Length == 0)
        {
            Debug.LogWarning("[ImpostorRenderer] No prototype registry assigned or empty. Disabling.");
            return false;
        }
        return true;
    }

    /// <summary>
    /// Initialize the renderer. Called once by ChunkManager at scene start.
    ///
    /// Uploads:
    ///   1. Global blotch buffer — all BlotchData from the baked map
    ///   2. Chunk visibility data — per-chunk spheres, horizon angles (matches CPU VisibilitySystem)
    ///   3. Conflict grid arena — pre-allocated slab storage (~45 MB)
    ///   4. Instance output buffer — scratch space for solved instances
    ///   5. Builds bucket metadata — mesh/material per prototype
    /// </summary>
    public void Initialize(
    MapObjectPrototypeRegistry registry,
    Vector3 sphereCenter,
    float sphereRadius,
    BlotchData[] allBlotches,
    ChunkVisibilityData[] chunkData,
    Vector2[] cellStartPositions,   // NEW
    float halfChunkLinearSize,
    Vector3 halfExtent,
    int minX, int numberOfChunks, int mapsPerRow,
    Texture2DArray globalHeightmap = null, int terrainGridSize = 0)
    {
        Instance = this;
        this.sphereCenter = sphereCenter;
        this.sphereRadius = sphereRadius;
        this.halfChunkLinearSize = halfChunkLinearSize;
        this.minX = minX;
        this.numberOfChunks = numberOfChunks;
        this.mapsPerRow = mapsPerRow;
        prototypeRegistry = registry;

        // Legacy single-texture params: kept for signature compatibility, but the real per-LOD
        // heightmap data always arrives via SetGlobalHeightmaps(), called by ChunkManager right
        // after BuildGlobalHeightmapArray() finishes building every LOD. A single texture handed
        // in here (if ever non-null) is treated as LOD1-only, with every coarser LOD simply
        // absent — acceptable as a degraded fallback, never the normal path.
        if (globalHeightmap != null && globalHeightmapArrays == null)
        {
            globalHeightmapArrays = new Texture2DArray[] { globalHeightmap };
            terrainGridSizePerLOD = new int[] { terrainGridSize };
        }

        planetBounds = new Bounds(sphereCenter, halfExtent * 2f);

        if (!ValidateState()) return;

        // Resolve kernel IDs.
        kernelVisibility = impostorSolverCompute.FindKernel("CSVisibility");
        kernelExpand = impostorSolverCompute.FindKernel("CSExpandBlotches");
        kernelFillArgs = impostorSolverCompute.FindKernel("CSFillArgs");
        kernelClear = impostorSolverCompute.FindKernel("CSClearCounters");
        kernelCountDistance   = impostorSolverCompute.FindKernel("CSCountDistanceBlotches");
        kernelFillBatchArgs   = impostorSolverCompute.FindKernel("CSFillBatchDispatchArgs");
        kernelGenerateDistance= impostorSolverCompute.FindKernel("CSGenerateDistanceInstances");
        HiZOcclusion.Configure(impostorSolverCompute);
        hizDummyPyramid?.Release();
        // Header (level 0 = 1x1 at offset HeaderWords) + one texel; only bound while Hi-Z is inactive.
        hizDummyPyramid = new GraphicsBuffer(GraphicsBuffer.Target.Structured, HiZOcclusion.HeaderWords + 1, sizeof(float));
        var dummy = new uint[HiZOcclusion.HeaderWords + 1];
        dummy[0] = 1; dummy[1] = 1; dummy[2] = (uint)HiZOcclusion.HeaderWords;
        hizDummyPyramid.SetData(dummy);

        if (kernelCountDistance < 0 || kernelFillBatchArgs < 0 || kernelGenerateDistance < 0)
        {
            Debug.LogError("[ImpostorRenderer] Missing distance-mode kernels (CSCountDistanceBlotches / "
                + "CSFillBatchDispatchArgs / CSGenerateDistanceInstances). Reimport the compute shader.");
            return;
        }

        bool hasVisibility = kernelVisibility >= 0;
        bool hasExpand = kernelExpand >= 0;
        bool hasFillArgs = kernelFillArgs >= 0;

        if (!hasVisibility || !hasExpand || !hasFillArgs)
        {
            Debug.LogError($"[ImpostorRenderer] Compute shader missing kernels: "
                + $"CSVisibility={hasVisibility} CSExpandBlotches={hasExpand} CSFillArgs={hasFillArgs}");
            return;
        }

         float chunkSize = halfChunkLinearSize * 2.0f; 
         ConflictGridDefines.CalculateMaxVisibleChunks(impostorCullDistance, chunkSize);

        // Registry limit: bucket map, atomic counters and the 12-bit InstanceData proto field are
        // sized for BlotchData.MaxPrototypes. Entries past it would alias other prototypes' buckets.
        if (prototypeRegistry != null && prototypeRegistry.entries != null &&
            prototypeRegistry.entries.Length > BlotchData.MaxPrototypes)
            Debug.LogError($"[ImpostorRenderer] Prototype registry has {prototypeRegistry.entries.Length} entries; " +
                           $"the GPU path supports {BlotchData.MaxPrototypes}. Entries past that will not render correctly.");

        // ---- 1. Global blotch buffer & Offset Buffer ----
        int totalStorageSlots = chunkData.Length; // chunkData is sized to totalStorageSlots

        if (allBlotches != null && allBlotches.Length > 0)
        {
            // We must sort the blotches by their global storageSlot so they are contiguous per chunk!
            int maxX = minX + mapsPerRow - 1;
            var globalIndexCalculator = new STPTMEUtils.GlobalIndexCalculator((sbyte)minX, (sbyte)maxX, numberOfChunks);
            
            System.Array.Sort(allBlotches, (a, b) => {
                int slotA = FaceIdUtility.GetStorageIndex(globalIndexCalculator.GetIndex(a.chunkPacked), a.Face);
                int slotB = FaceIdUtility.GetStorageIndex(globalIndexCalculator.GetIndex(b.chunkPacked), b.Face);
                return slotA.CompareTo(slotB);
            });

            // Build the offset lookup array
            BlotchRange[] blotchOffsets = new BlotchRange[totalStorageSlots];
            int currentSlot = -1;
            int currentStart = 0;
            int currentCount = 0;

            for (int i = 0; i < allBlotches.Length; i++)
            {
                int slot = FaceIdUtility.GetStorageIndex(globalIndexCalculator.GetIndex(allBlotches[i].chunkPacked), allBlotches[i].Face);
                if (slot != currentSlot)
                {
                    if (currentSlot != -1)
                    {
                        blotchOffsets[currentSlot] = new BlotchRange { start = (uint)currentStart, count = (uint)currentCount };
                    }
                    currentSlot = slot;
                    currentStart = i;
                    currentCount = 1;
                }
                else
                {
                    currentCount++;
                }
            }
            if (currentSlot != -1)
            {
                blotchOffsets[currentSlot] = new BlotchRange { start = (uint)currentStart, count = (uint)currentCount };
            }

            // Upload sorted blotches
            globalBlotchBuffer = new ComputeBuffer(allBlotches.Length, BLOTCH_STRIDE, ComputeBufferType.Structured);
            globalBlotchBuffer.SetData(allBlotches);

            // Upload offset lookup map
            blotchOffsetBuffer = new ComputeBuffer(totalStorageSlots, sizeof(uint) * 2, ComputeBufferType.Structured);
            blotchOffsetBuffer.SetData(blotchOffsets);

            BuildSlotPrototypes(allBlotches, blotchOffsets);
            TightenChunkBounds(chunkData, allBlotches, blotchOffsets);
            _cpuSortedBlotches = allBlotches; _cpuBlotchOffsets = blotchOffsets; _cpuIndexCalc = globalIndexCalculator;
            LoadConflictBits(allBlotches);
        }
        else
        {
            globalBlotchBuffer = new ComputeBuffer(1, BLOTCH_STRIDE, ComputeBufferType.Structured);
            blotchOffsetBuffer = new ComputeBuffer(1, sizeof(uint) * 2, ComputeBufferType.Structured);
            LoadConflictBits(null);
        }

        // ---- 2. Chunk visibility data ----
        if (chunkData != null && chunkData.Length > 0)
        {
            cpuChunkVisibilityCache = chunkData; // cache CPU copy for debug comparison
            chunkVisibilityBuffer = new ComputeBuffer(chunkData.Length, ChunkVisibilityData.Stride,
                ComputeBufferType.Structured);
            chunkVisibilityBuffer.SetData(chunkData);
        }
        else
        {
            chunkVisibilityBuffer = new ComputeBuffer(1, ChunkVisibilityData.Stride, ComputeBufferType.Structured);
        }

        // ---- 2b. Global Chunk LOD Buffer ----
        cpuChunkLODs = new uint[chunkData.Length];
        for (int i = 0; i < cpuChunkLODs.Length; i++) cpuChunkLODs[i] = 255; // 255 = no chunk
        globalChunkLODBuffer = new ComputeBuffer(chunkData.Length, sizeof(uint), ComputeBufferType.Structured);
        globalChunkLODBuffer.SetData(cpuChunkLODs);

        // ---- 2b'. Global Chunk Ring Buffer: BFS ring distance per slot (255 = unknown/far) ----
        cpuChunkRings = new uint[chunkData.Length];
        for (int i = 0; i < cpuChunkRings.Length; i++) cpuChunkRings[i] = 255;
        globalChunkRingBuffer = new ComputeBuffer(chunkData.Length, sizeof(uint), ComputeBufferType.Structured);
        globalChunkRingBuffer.SetData(cpuChunkRings);

        // ---- 2c. Active LOD0 slice map ----

        cpuActiveLOD0SliceMap = new uint[chunkData.Length];
        for (int i = 0; i < cpuActiveLOD0SliceMap.Length; i++) cpuActiveLOD0SliceMap[i] = 0xFFFFFFFF;
        activeLOD0SliceMap = new ComputeBuffer(chunkData.Length, sizeof(uint), ComputeBufferType.Structured);
        activeLOD0SliceMap.SetData(cpuActiveLOD0SliceMap);

        // ---- 2c-bis. Active LOD0 resolution map (per-chunk width/height in texels) ----
        cpuActiveLOD0ResolutionMap = new Vector2Int[chunkData.Length];
        for (int i = 0; i < cpuActiveLOD0ResolutionMap.Length; i++) cpuActiveLOD0ResolutionMap[i] = new Vector2Int(0, 0);
        activeLOD0ResolutionMap = new ComputeBuffer(chunkData.Length, sizeof(uint) * 2, ComputeBufferType.Structured);
        activeLOD0ResolutionMap.SetData(cpuActiveLOD0ResolutionMap);

        // R16 UNORM: the chunk's raw 16-bit heights, lossless; the GPU scales by _FaceMaxHeights.
        activeLOD0HeightmapArray = new Texture2DArray(LOD0_HM_RES, LOD0_HM_RES, MAX_LOD0_SLICES, TextureFormat.R16, false, true);
        activeLOD0HeightmapArray.filterMode = FilterMode.Bilinear;
        activeLOD0HeightmapArray.wrapMode = TextureWrapMode.Clamp;
        activeLOD0HeightmapArray.Apply(false, false);   // once, so the GPU resource exists before slice copies
        lod0SliceScratch = new ushort[LOD0_HM_RES * LOD0_HM_RES];
        lod0UseCopyTexture = SystemInfo.copyTextureSupport != UnityEngine.Rendering.CopyTextureSupport.None;
        if (lod0UseCopyTexture)
            lod0StagingTexture = new Texture2D(LOD0_HM_RES, LOD0_HM_RES, TextureFormat.R16, false, true)
                { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };

        for (int i = 0; i < MAX_LOD0_SLICES; i++) freeSlices.Enqueue(i);

        // ---- 2c-ter. Chunk width ratio — corrects the last-chunk-in-a-cell sample-count
        // deviation baked in by MeshSaver's cell-border overlap logic. Defaults to (1,1);
        // only updated when a chunk's actual LOD0 sample count differs from the nominal.
        cpuChunkWidthRatio = new Vector2[chunkData.Length];
        for (int i = 0; i < cpuChunkWidthRatio.Length; i++) cpuChunkWidthRatio[i] = Vector2.one;
        chunkWidthRatioBuffer = new ComputeBuffer(chunkData.Length, sizeof(float) * 2, ComputeBufferType.Structured);
        chunkWidthRatioBuffer.SetData(cpuChunkWidthRatio);

        // ---- 2d. Cell start position buffer — exact baked cell origin per storage slot.
        // Feeds the exact cube-face reconstruction on GPU; replaces the tangent-plane approximation
        // that only agreed with the mesh at chunk center.
        if (cellStartPositions != null && cellStartPositions.Length > 0)
        {
            cellStartPosBuffer = new ComputeBuffer(cellStartPositions.Length, sizeof(float) * 2, ComputeBufferType.Structured);
            cellStartPosBuffer.SetData(cellStartPositions);
        }
        else
        {
            cellStartPosBuffer = new ComputeBuffer(1, sizeof(float) * 2, ComputeBufferType.Structured);
        }

        // ---- 3. (Conflict grid arena removed: ground-cover conflicts are baked, see LoadConflictBits.) ----

        // ---- 4. Instance output buffer (re-allocated below after bucketCount is known) ----

        // ---- 5. Visible chunk list ----
        visibleChunkListBuffer = new ComputeBuffer(
            ConflictGridDefines.MaxVisibleChunks, sizeof(uint),
            ComputeBufferType.Structured);
        // ---- 5b. Visibility count buffer (single uint, reset to 0 each frame) ----
        visibilityCountBuffer = new ComputeBuffer(1, sizeof(uint), ComputeBufferType.Structured);


        // ---- 7. Atomic counters ----
        // Must match MAX_BUCKET_LODS in the compute shader (16) for correct bucket indexing.
        int maxBucketsTotal = ConflictGridDefines.MaxBuckets * MAX_LODS_PER_BUCKET;
        // + one counter per shadow group (at most one per prototype), after the bucket counters.
        shadowCounterBase = 1 + maxBucketsTotal;
        atomicCounters = new ComputeBuffer(
            1 + maxBucketsTotal + BlotchData.MaxPrototypes,
            sizeof(uint), ComputeBufferType.Structured);

        // ---- 6. Args buffer ----
        bucketCount = BuildBuckets();

        // Culling measurement buffers (always bound; only written while CullStatsEnabled).
        // [0, 2B): frustum stats; [2B, 4B): Hi-Z count-mode stats (tested, occluded) per bucket;
        // [4B, 4B + 2*slices): heightmap slice requests (GPU sampled a streamed level that wasn't resident).
        hmReqBase = Mathf.Max(bucketCount, 1) * 4;
        hmReqCount = hmStreamer != null ? GlobalHeightmapStreamer.Levels * hmStreamer.TotalSlices : 0;
        hmReqZeros = new uint[Mathf.Max(hmReqCount, 1)];
        cullStatsBuffer = new ComputeBuffer(hmReqBase + hmReqCount, sizeof(uint));
        cullStatsBuffer.SetData(new uint[hmReqBase + hmReqCount]);
        impostorSolverCompute.SetInt("_HMReqBase", hmReqCount > 0 ? hmReqBase : 0);
        var protoBounds = new Vector2[Mathf.Max(prototypeRegistry.entries.Length, 1)];
        for (int i = 0; i < prototypeRegistry.entries.Length; i++)
        {
            var e = prototypeRegistry.entries[i];
            Mesh m0 = e != null && e.lodMeshes != null && e.lodMeshes.Length > 0 ? e.lodMeshes[0] : null;
            if (m0 == null) { protoBounds[i] = new Vector2(0f, 1f); continue; }
            Bounds bb = m0.bounds;
            // Sphere around the mesh bounds, centred on the vertical axis (instances only rotate about it).
            float horiz = new Vector2(Mathf.Abs(bb.center.x) + bb.extents.x, Mathf.Abs(bb.center.z) + bb.extents.z).magnitude;
            protoBounds[i] = new Vector2(bb.center.y, Mathf.Sqrt(horiz * horiz + bb.extents.y * bb.extents.y));
        }
        protoBoundsBuffer = new ComputeBuffer(protoBounds.Length, sizeof(float) * 2);
        protoBoundsBuffer.SetData(protoBounds);
        BuildForestMixBuffers();
        // Sized from the prefix sum of per-bucket capacities, not bucketCount * flatCap — that
        // is the entire memory saving of per-LOD capacities.
        BuildShadowGroups();   // reserves the caster region after the buckets (totalInstanceCapacity + ...)
        int instanceBufSize = Mathf.Max(totalInstanceCapacity + shadowSlotsTotal, 1);
        instanceOutputBuffer = new ComputeBuffer(
        Mathf.Max(instanceBufSize, 1024), INSTANCE_STRIDE, ComputeBufferType.Structured);

        // Per-bucket (capacity, offset) table for the compute shader. Packed as two uints per
        // bucket in one buffer so a thread fetches both in a single cache line rather than
        // hitting two separate buffers.
        // 3 uints per bucket: [capacity, offset, countSourceBucket].
        // countSourceBucket = the bucket whose atomic counter holds this group's instance count:
        // itself for the group's first bucket, otherwise that first bucket. Extra submesh buckets
        // never get instances written to their own counter, so without this they'd draw zero.
        var firstOfGroup = new Dictionary<int, int>();
        for (int b = 0; b < bucketCount; b++)
            if (!firstOfGroup.ContainsKey(buckets[b].instanceGroupId))
                firstOfGroup[buckets[b].instanceGroupId] = b;

        var bucketLimits = new uint[Mathf.Max(bucketCount, 1) * 3];
        for (int b = 0; b < bucketCount; b++)
        {
            bucketLimits[b * 3 + 0] = (uint)buckets[b].instanceCapacity;
            bucketLimits[b * 3 + 1] = (uint)buckets[b].instanceOffset;
            bucketLimits[b * 3 + 2] = (uint)firstOfGroup[buckets[b].instanceGroupId];
        }
        bucketLimitsBuffer = new ComputeBuffer(Mathf.Max(bucketCount, 1) * 3, sizeof(uint), ComputeBufferType.Structured);
        bucketLimitsBuffer.SetData(bucketLimits);
        BuildBucketCullable();
        argsBuffer = new ComputeBuffer(
            Mathf.Max(bucketCount, 1) * 5, sizeof(uint),
            ComputeBufferType.IndirectArguments | ComputeBufferType.Structured);
        ResetArgsBuffer();

        // ---- 6b. Bucket map buffer: protoIdx * MAX_LODS_PER_BUCKET + lod -> bucketIdx ----
        uint[] bucketMap = new uint[ConflictGridDefines.MaxBuckets * MAX_LODS_PER_BUCKET];
        for (int i = 0; i < bucketMap.Length; i++) bucketMap[i] = 0xFFFFFFFF;
        for (int b = 0; b < bucketCount; b++)
        {
            // First submesh bucket wins: the compute shader increments exactly ONE counter per
            // (proto, LOD); CSFillArgs mirrors that count onto the group's other submesh buckets.
            // Without first-wins this pointed at the LAST submesh, leaving the rest at zero.
            int mapIdx = buckets[b].protoIdx * MAX_LODS_PER_BUCKET + buckets[b].lod;
            if (bucketMap[mapIdx] == 0xFFFFFFFF)
                bucketMap[mapIdx] = (uint)b;
        }
        
        // DEBUG: Log bucket map entries for every shouldInstance prototype (previously only
        // instanceAlways ones were logged, which made it impossible to see whether normal
        // shouldInstance trees actually got buckets at LOD1+ or not).
        var bucketMapDebug = new System.Text.StringBuilder();
        bucketMapDebug.AppendLine("[ImpostorRenderer] Bucket map for ALL shouldInstance prototypes:");
        for (int pi = 0; pi < prototypeRegistry.entries.Length; pi++)
        {
            var entry = prototypeRegistry.entries[pi];
            if (entry != null && entry.shouldInstance)
            {
                bucketMapDebug.AppendLine($"  [{pi}] '{entry.name}' (instanceAlways={entry.instanceAlways}, maxLOD={(entry.lodMeshes != null ? entry.lodMeshes.Length - 1 : -1)}):");
                for (int lod = 0; lod < MAX_LODS_PER_BUCKET; lod++)
                {
                    uint bucketIdx = bucketMap[pi * MAX_LODS_PER_BUCKET + lod];
                    if (bucketIdx != 0xFFFFFFFF)
                    {
                        bucketMapDebug.AppendLine($"    LOD{lod} -> bucket {bucketIdx} (mesh={SafeName(buckets[bucketIdx].mesh)})");
                    }
                }
            }
        }
        if (logStartupReports) Debug.Log(bucketMapDebug.ToString());
        
        bucketMapBuffer = new ComputeBuffer(bucketMap.Length, sizeof(uint), ComputeBufferType.Structured);
        bucketMapBuffer.SetData(bucketMap);

        // ---- 6c. Prototype scales buffer
        Vector3[] scales = new Vector3[prototypeRegistry.entries.Length];
        uint[] maxLods = new uint[prototypeRegistry.entries.Length];
        for (int i = 0; i < scales.Length; i++)
        {
            if (prototypeRegistry.entries[i] != null && prototypeRegistry.entries[i].sourcePrefab != null)
                scales[i] = prototypeRegistry.entries[i].sourcePrefab.transform.localScale;
            else
                scales[i] = Vector3.one;

             // Store the max LOD index for this prototype
            if (prototypeRegistry.entries[i] != null && prototypeRegistry.entries[i].lodMeshes != null && prototypeRegistry.entries[i].lodMeshes.Length > 0)
                maxLods[i] = (uint)(prototypeRegistry.entries[i].lodMeshes.Length - 1);
            else
                maxLods[i] = 0;
        }
        prototypeScalesBuffer = new ComputeBuffer(scales.Length, sizeof(float) * 3);
        prototypeScalesBuffer.SetData(scales);

        protoMaxLODBuffer = new ComputeBuffer(maxLods.Length, sizeof(uint));
        protoMaxLODBuffer.SetData(maxLods);

        // ---- 6c. Per-prototype first billboard LOD (ImpostorInstanced.shader) ----
        // Replaces the shader's old implicit "LOD >= max LOD" billboard test so several
        // tail LODs can be billboards (see MapObjectPrototypeEntry.billboardStartLOD).
        // Default (-1) resolves to the last LOD, i.e. identical to the old behaviour.
        uint[] billboardStarts = new uint[prototypeRegistry.entries.Length];
        for (int i = 0; i < billboardStarts.Length; i++)
        {
            var e = prototypeRegistry.entries[i];
            int start = e != null ? e.GetBillboardStartLOD() : int.MaxValue;
            billboardStarts[i] = start == int.MaxValue ? 0xFFFFFFFFu : (uint)start;
        }
        protoBillboardStartBuffer = new ComputeBuffer(billboardStarts.Length, sizeof(uint));
        protoBillboardStartBuffer.SetData(billboardStarts);

        // ---- 6c'. Per-prototype chunk-ring LOD tables ----
        BuildProtoLODRingsBuffer();

        // ---- 6d. Prototype flags buffer
        // Bit 0: shouldInstance
        // Bit 1: instanceAlways
        uint[] protoFlags = new uint[prototypeRegistry.entries.Length];
        for (int i = 0; i < protoFlags.Length; i++)
        {
            uint flags = 0;
            if (prototypeRegistry.entries[i] != null)
            {
                if (prototypeRegistry.entries[i].shouldInstance) flags |= 1u;
                if (prototypeRegistry.entries[i].instanceAlways) flags |= 2u;
                if (prototypeRegistry.entries[i].UsesPrefabBubble) flags |= 4u;   // PrefabBubble prototype
            }
            protoFlags[i] = flags;
        }
        
        // DEBUG: Log proto flags for instanceAlways prototypes
        var flagsDebug = new System.Text.StringBuilder();
        flagsDebug.AppendLine("[ImpostorRenderer] Proto flags for instanceAlways prototypes:");
        for (int i = 0; i < prototypeRegistry.entries.Length; i++)
        {
            var entry = prototypeRegistry.entries[i];
            if (entry != null && entry.instanceAlways)
            {
                flagsDebug.AppendLine($"  [{i}] '{entry.name}': flags={protoFlags[i]:X2} (shouldInstance={entry.shouldInstance}, instanceAlways={entry.instanceAlways})");
            }
        }
        if (logStartupReports) Debug.Log(flagsDebug.ToString());
        
        protoFlagsBuffer = new ComputeBuffer(protoFlags.Length, sizeof(uint));
        protoFlagsBuffer.SetData(protoFlags);

         // ---- 6e. Prototype height offsets buffer (x = base, y = lod1Plus)
        Vector2[] heightOffsets = new Vector2[prototypeRegistry.entries.Length];
        for (int i = 0; i < heightOffsets.Length; i++)
        {
            if (prototypeRegistry.entries[i] != null)
                heightOffsets[i] = new Vector2(prototypeRegistry.entries[i].heightOffset, prototypeRegistry.entries[i].lod1PlusHeightOffset);
            else
                heightOffsets[i] = Vector2.zero;
        }
        protoHeightOffsetBuffer = new ComputeBuffer(heightOffsets.Length, sizeof(float) * 2);
        protoHeightOffsetBuffer.SetData(heightOffsets);

        // ---- 6g. Prototype size variability buffers
        Vector4[] sizeParams = new Vector4[prototypeRegistry.entries.Length];
        Vector2[] sizeMode = new Vector2[prototypeRegistry.entries.Length];
        Vector4[] colorParams = new Vector4[prototypeRegistry.entries.Length];
        for (int i = 0; i < prototypeRegistry.entries.Length; i++)
        {
            if (prototypeRegistry.entries[i] != null && prototypeRegistry.entries[i].sizeVariability.enabled)
            {
                sizeParams[i] = prototypeRegistry.entries[i].sizeVariability.PackForGPU();
                sizeMode[i] = prototypeRegistry.entries[i].sizeVariability.PackModeAndSteepness();
                colorParams[i] = prototypeRegistry.entries[i].impostorColorOverride;
            }
            else
            {
                // Disabled: use scale 1.0 for everything
                sizeParams[i] = new Vector4(1f, 1f, 1f, 1f);
                sizeMode[i] = new Vector2(0f, 1f); // Uniform mode, steepness 1
                colorParams[i] = new Vector4(1f, 1f, 1f, 1f); // No override (white = use material color)
            }
        }
        protoSizeParamsBuffer = new ComputeBuffer(sizeParams.Length, sizeof(float) * 4);
        protoSizeParamsBuffer.SetData(sizeParams);
        protoSizeModeBuffer = new ComputeBuffer(sizeMode.Length, sizeof(float) * 2);
        protoSizeModeBuffer.SetData(sizeMode);
        protoColorParamsBuffer = new ComputeBuffer(colorParams.Length, sizeof(float) * 4);
        protoColorParamsBuffer.SetData(colorParams);

        // ---- 6h. Prototype LOD mode buffer
        // _ProtoLODModeBuffer: 0 = chunk LOD, 1 = distance LOD, 2 = chunk path + per-instance distance LOD.
        // Distance thresholds come from lodDistancesVariable via BuildVariableLODBuffers().
        uint[] lodModes = BuildLODModes();
        protoLODModeBuffer = new ComputeBuffer(lodModes.Length, sizeof(uint));
        protoLODModeBuffer.SetData(lodModes);

        // ---- Two-phase batch buffers ----
        batchListBuffer = new ComputeBuffer(maxDistanceBatches, sizeof(uint) * 4, ComputeBufferType.Structured);
        batchCounterBuffer = new ComputeBuffer(1, sizeof(uint), ComputeBufferType.Structured);
        batchDispatchArgsBuffer = new ComputeBuffer(3, sizeof(uint), ComputeBufferType.IndirectArguments);
        batchDispatchArgsBuffer.SetData(new uint[] { 0, 1, 1 });

        // ---- Variable-length LOD distance + keep-fraction buffers ----
        BuildVariableLODBuffers();

        // ---- 7. Bind buffers to compute shader ----
        BindComputeBuffers();

        // ---- 8. Upload per-LOD config ----
        UploadLODConfig();


        IsInitialized = true;

        // SetGlobalHeightmaps() is called by ChunkManager.BuildGlobalHeightmapArray() BEFORE
        // this Initialize() runs, so its own internal bind attempt correctly no-oped (IsInitialized
        // was still false, kernels didn't exist yet). Re-bind now that kernels are real, or every
        // LOD texture stays unset and every dispatch errors despite the data having arrived and
        // been stored correctly.
        if (globalHeightmapArrays != null)
        {
            BindGlobalHeightmapsToKernel(kernelExpand);
            BindGlobalHeightmapsToKernel(kernelGenerateDistance);
        }
    }

    // ===== PER-FRAME UPDATE =====

    private int debugLogInterval = 60; // Log every 60 frames
    private int debugLogCounter = 0;

    private void LateUpdate()
    {
        if (!systemEnabled || !enableRendering) return;
        if (!IsInitialized) return; // Initialize() may have thrown partway through and left buffers null
        if (!ValidateState()) return;

        int curFrame = Time.frameCount;
        if (curFrame == lastFrameDrawn) return;
        lastFrameDrawn = curFrame;

        // Upload camera data first (needed by all kernels)
        impostorSolverCompute.SetInt(ShaderIDs.TimeMS, (int)(Time.time * 1000f));
        UploadCameraData();

        // OPTIMIZATION 1: Only upload LODs if the CPU array was modified!
        if (lodsDirty && globalChunkLODBuffer != null && cpuChunkLODs != null)
        {
            globalChunkLODBuffer.SetData(cpuChunkLODs);
            lodsDirty = false;
        }
        if (ringsDirty && globalChunkRingBuffer != null && cpuChunkRings != null)
        {
            globalChunkRingBuffer.SetData(cpuChunkRings);
            ringsDirty = false;
        }

        // OPTIMIZATION 2: The GPU clears the counters via CSClearCounters!
        // We do NOT need to call SetData on visibilityCountBuffer or atomicCounters anymore!
        // This eliminates massive CPU-GPU sync stalls.

        // OPTIMIZATION 3: Do NOT call ResetArgsBuffer() here!
        // The argsBuffer was initialized once in Initialize(). CSFillArgs updates the instance count.
        // Calling SetData here overwrites the GPU's data and causes a stall.

        impostorSolverCompute.SetInt("_CullStatsEnabled", CullStatsEnabled ? 1 : 0);
        UploadCullingParams();
        UploadHiZParams();
        if (hmStreamer != null && hmStreamer.FlushSlotMap()) MarkSolveDirty();   // a slice became resident / was evicted

        // Static-camera gate: nothing that feeds the solve has changed -> redraw last frame's instances.
        if (skipSolveWhenStatic && !NeedsSolve())
        {
            SolvesSkipped++;
            DrawIndirect();
            return;
        }
        RecordSolveState();

        // Clear (also zeroes the batch counter)
        int clearGroups = (Mathf.Max(bucketCount + 1, shadowGroupCount) + 63) / 64;
        impostorSolverCompute.Dispatch(kernelClear, clearGroups, 1, 1);

        // Visibility
        int chunkCount = chunkVisibilityBuffer?.count ?? 0;
        if (chunkCount > 0)
        {
            int vGroups = (chunkCount + 63) / 64;
            impostorSolverCompute.Dispatch(kernelVisibility, vGroups, 1, 1);
        }

        // Clear debug trace buffers before ANY dispatch that could write them this cycle
        // (kernelExpand's chunk-LOD trace runs before the distance-mode dispatches below, so
        // this must happen before kernelExpand too — clearing afterward would wipe out whatever
        // kernelExpand had just written, before the async readback ever saw it).
        if (DebugTraceProto >= 0)
        {
            if (debugTraceOutputBuffer != null)
                debugTraceOutputBuffer.SetData(new uint[3 * 4]);
            if (debugBlotchTraceBuffer != null)
                debugBlotchTraceBuffer.SetData(new uint[2 * 4]);
            if (debugChunkTraceBuffer != null)
                debugChunkTraceBuffer.SetData(new uint[2 * 4]);
        }

        // Chunk-LOD expansion (trees + conflict-grid foliage). Skips distance-mode blotches.
        if (globalBlotchBuffer != null)
            impostorSolverCompute.Dispatch(kernelExpand, ConflictGridDefines.MaxVisibleChunks, 1, 1);

        // Distance-mode grass: Phase A (count/emit batches) -> args -> Phase B (instance-parallel)
        if (globalBlotchBuffer != null)
        {
            impostorSolverCompute.Dispatch(kernelCountDistance, ConflictGridDefines.MaxVisibleChunks, 1, 1);
            impostorSolverCompute.Dispatch(kernelFillBatchArgs, 1, 1, 1);
            impostorSolverCompute.DispatchIndirect(kernelGenerateDistance, batchDispatchArgsBuffer);
        }

        // (A debug readback of instance slot 0 every 60 frames used to live here; its result was unused.)
        if (CullStatsEnabled) RequestCullStatsReadback();
        if (hmReqCount > 0 && Time.unscaledTime - hmReqLastTime > 0.2f) RequestHeightmapRequestReadback();
        if (_hizActiveMode == (int)HiZMode.CountOnly) RequestHiZStatsReadback();
        if (DrawStatsEnabled) RequestDrawStatsReadback();
        if (hiZMode == HiZMode.CountOnly && Time.unscaledTime - hizLogStart >= 2f)
        {
            LogHiZStats();
            hizLogStart = Time.unscaledTime;
        }

        // Fill draw args
        if (bucketCount > 0)
        {
            int aGroups = (Mathf.Max(bucketCount, shadowDraws.Length) + 63) / 64;
            impostorSolverCompute.Dispatch(kernelFillArgs, aGroups, 1, 1);
        }

        if (logBucketOverflow && Time.time - _lastOverflowCheckTime > overflowCheckInterval)
        {
            _lastOverflowCheckTime = Time.time;
            CheckBucketOverflow();
        }

        // Runs after the solve dispatches, so the buffer holds this frame's instances.
        DebugInstanceScale();

        DrawIndirect();
    }

    private System.Collections.IEnumerator LogInstanceAlwaysCounters()
    {
        // Read back debug counters from GPU
        var request = AsyncGPUReadback.Request(atomicCounters);
        yield return new WaitUntil(() => request.done);

        if (request.hasError)
        {
            Debug.LogWarning("[ImpostorRenderer] Failed to read instanceAlways debug counters");
            yield break;
        }

        var data = request.GetData<uint>();
        uint lod0Blotches = data[4002];
        uint lod1PlusBlotches = data[4003];
        uint lod0Instances = data[4000];
        uint lod1PlusInstances = data[4001];

        Debug.Log($"[ImpostorRenderer] instanceAlways debug: " +
            $"LOD0 blotches={lod0Blotches}, instances={lod0Instances} | " +
            $"LOD1+ blotches={lod1PlusBlotches}, instances={lod1PlusInstances}");
    }

    // ===== CAMERA DATA (the only CPU→GPU upload every frame) =====

    private void UploadCameraData()
    {
        Camera cam = GetActiveCamera();
        if (cam == null) return;

        // Frustum planes (from the camera — needs correct camera position).
        var planes = GeometryUtility.CalculateFrustumPlanes(cam);
        var frustumArray = new Vector4[6];
        for (int i = 0; i < 6; i++)
            frustumArray[i] = new Vector4(planes[i].normal.x, planes[i].normal.y, planes[i].normal.z, planes[i].distance);

        impostorSolverCompute.SetVectorArray(ShaderIDs.FrustumPlanes, frustumArray);

        // Horizon test position (must match VisibilitySystem's playerPosition).
        Vector3 pos = lastPlayerPosition;
        impostorSolverCompute.SetVector(ShaderIDs.CameraPos, new Vector4(pos.x, pos.y, pos.z, 0f));

        // Player altitude (from player height above sphere surface).
        float alt = lastPlayerAltitude;

        // Player altitude (also used for horizon test).
        impostorSolverCompute.SetFloat(ShaderIDs.PlayerAltitude, alt);
        impostorSolverCompute.SetFloat(ShaderIDs.PlayerAltitude, alt);
        impostorSolverCompute.SetFloat("_ImpostorCullDistance", impostorCullDistance);

        // LOD distance must come from a LIVE, per-frame position. lastPlayerPosition is only
        // refreshed by ChunkManager on chunk transitions, which freezes the LOD band field
        // between crossings — that's the "rings pinned to the map / camera does nothing" bug.
        Vector3 eye = cam.transform.position;          // live every frame; billboards already prove this updates
        impostorSolverCompute.SetVector("_EyePos", eye);
        impostorSolverCompute.SetVector(ShaderIDs.PrefabBubble, _prefabBubble);

        // Projection: re-sent every frame (free) so the GPU can never keep a stale value from
        // init order or a settings change; logged once whenever it changes.
        int cubeProj = CubeProjection.IsEquiAngular ? 1 : 0;
        impostorSolverCompute.SetInt("_CubeProjection", cubeProj);
        if (cubeProj != _boundCubeProjection)
        {
            _boundCubeProjection = cubeProj;
            if (logStartupReports) Debug.Log($"[ImpostorRenderer] GPU cube projection = {(cubeProj == 1 ? "EquiAngular" : "Gnomonic")} " +
                      $"(settings: {TerrainManagementSettings.Instance?.projection})");
        }

        // Auto thinning: focal length in pixels (screen height / (2 tan(fov/2))), so each
        // prototype's automatic start distance follows FOV and resolution live.
        float focalPx = cam.orthographic ? 1e6f
            : cam.pixelHeight / (2f * Mathf.Tan(0.5f * cam.fieldOfView * Mathf.Deg2Rad));
        impostorSolverCompute.SetFloat("_AutoPixelFocal", focalPx);
        impostorSolverCompute.SetFloat("_AutoPixelThreshold", autoThinPixelThreshold);
        impostorSolverCompute.SetFloat("_AutoFalloffOffset", autoThinFalloffOffset);

        // Per-face height scale for the R16 height textures (normalised 16-bit -> metres).
        impostorSolverCompute.SetVectorArray("_FaceMaxHeights", faceMaxHeightsPacked);

        // Leave the horizon reference as the player position (must match VisibilitySystem):
        // impostorSolverCompute.SetVector(ShaderIDs.CameraPos, new Vector4(pos.x, pos.y, pos.z, 0f));  // unchanged
    }

    public void SetChunkWidthRatio(int storageSlot, float ratioX, float ratioZ)
    {
        if (storageSlot < 0 || storageSlot >= cpuChunkWidthRatio.Length) return;
        var r = new Vector2(ratioX, ratioZ);
        if (cpuChunkWidthRatio[storageSlot] == r) return; // avoid redundant uploads
        cpuChunkWidthRatio[storageSlot] = r;
        chunkWidthRatioBuffer.SetData(cpuChunkWidthRatio, storageSlot, storageSlot, 1);   // one entry, not 221k
        MarkSolveDirty();
    }

    public void SetActiveLOD0Heightmap(int storageSlot, ushort[,] heights, float maxHeight, int xOffset, int yOffset, int width, int height)
    {
        if (slotToSliceMap.TryGetValue(storageSlot, out int existingSlice))
            return;
        MarkSolveDirty();

        int slice;
        if (freeSlices.Count > 0)
        {
            slice = freeSlices.Dequeue();
            // Back to having room: just note it. The counters are NOT reset here — they were, so
            // every short full-then-free episode logged '1 eviction(s) so far' forever.
            if (lod0PoolWasFull && freeSlices.Count > MAX_LOD0_SLICES / 10)
                lod0PoolWasFull = false;
        }
        else
        {
            // Full: take the slice of the LOD0 chunk farthest from the player (by BFS ring). That
            // chunk is stale and about to be demoted; its instances fall back to LOD1 heights.
            // Before, the NEW chunk (the one next to the player) got no slice at all.
            int victim = -1, victimRing = -1;
            foreach (var kv in slotToSliceMap)
            {
                int ring = cpuChunkRings != null && kv.Key < cpuChunkRings.Length ? (int)cpuChunkRings[kv.Key] : 255;
                if (ring > victimRing) { victimRing = ring; victim = kv.Key; }
            }
            if (victim < 0) return;
            slice = slotToSliceMap[victim];
            slotToSliceMap.Remove(victim);
            cpuActiveLOD0SliceMap[victim] = 0xFFFFFFFF;
            cpuActiveLOD0ResolutionMap[victim] = new Vector2Int(0, 0);
            activeLOD0SliceMap.SetData(cpuActiveLOD0SliceMap, victim, victim, 1);
            activeLOD0ResolutionMap.SetData(cpuActiveLOD0ResolutionMap, victim, victim, 1);
            lod0Evictions++;
            lod0EvictionsTotal++;
            if (!lod0PoolWasFull) lod0FullEpisodes++;
            lod0PoolWasFull = true;
            // At most one line per 10 s, however many times the pool fills and frees in between.
            if (Time.unscaledTime >= lod0NextPoolLog)
            {
                Debug.LogWarning($"[ImpostorRenderer] LOD0 heightmap slice pool full (cap={MAX_LOD0_SLICES}): " +
                    $"evicted the farthest LOD0 chunk (ring {victimRing}). {lod0Evictions} eviction(s) since the last " +
                    $"message, {lod0EvictionsTotal} in total over {lod0FullEpisodes} full episode(s). " +
                    "Stale LOD0 chunks are piling up faster than they're demoted.");
                lod0Evictions = 0;
                lod0NextPoolLog = Time.unscaledTime + 10f;
            }
        }
        slotToSliceMap[storageSlot] = slice;

        int srcResX = heights.GetLength(1);
        int srcResY = heights.GetLength(0);

        // Use the chunk's NATIVE resolution (width × height) so we get 1:1
        // texel-to-vertex mapping. No bilinear interpolation loss vs the mesh.
        // The texture array is sized at LOD0_HM_RES (128, the max), so smaller
        // chunks (64) just use the upper-left quadrant — the GPU samples only
        // within [0, width/LOD0_HM_RES] which we scale the UV to below.
        int dstResX = width;
        int dstResY = height;
        ushort[] sliceData = lod0SliceScratch;   // R16: raw heights (maxHeight is applied on the GPU per face); reused

        for (int y = 0; y < dstResY; y++)
        {
            // 1:1 mapping — no resampling, direct source pixel read
            int srcY = Mathf.Clamp(yOffset + y, 0, srcResY - 1);

            for (int x = 0; x < dstResX; x++)
            {
                int srcX = Mathf.Clamp(xOffset + x, 0, srcResX - 1);

                sliceData[y * LOD0_HM_RES + x] = heights[srcY, srcX];
            }
        }

        if (lod0UseCopyTexture)
        {
            lod0StagingTexture.SetPixelData(sliceData, 0);
            lod0StagingTexture.Apply(false, false);                                   // 32 KB
            Graphics.CopyTexture(lod0StagingTexture, 0, 0, activeLOD0HeightmapArray, slice, 0);
        }
        else
        {
            activeLOD0HeightmapArray.SetPixelData(sliceData, 0, slice);
            activeLOD0HeightmapArray.Apply(false, false);                             // fallback: whole array
        }

        cpuActiveLOD0SliceMap[storageSlot] = (uint)slice;
        cpuActiveLOD0ResolutionMap[storageSlot] = new Vector2Int(dstResX, dstResY);
        activeLOD0SliceMap.SetData(cpuActiveLOD0SliceMap, storageSlot, storageSlot, 1);
        activeLOD0ResolutionMap.SetData(cpuActiveLOD0ResolutionMap, storageSlot, storageSlot, 1);
    }

    public void ClearActiveLOD0Heightmap(int storageSlot)
    {
        if (slotToSliceMap.TryGetValue(storageSlot, out int slice))
        {
            slotToSliceMap.Remove(storageSlot);
            freeSlices.Enqueue(slice);
            MarkSolveDirty();
            cpuActiveLOD0SliceMap[storageSlot] = 0xFFFFFFFF;
            cpuActiveLOD0ResolutionMap[storageSlot] = new Vector2Int(0, 0);
            activeLOD0SliceMap.SetData(cpuActiveLOD0SliceMap, storageSlot, storageSlot, 1);
            activeLOD0ResolutionMap.SetData(cpuActiveLOD0ResolutionMap, storageSlot, storageSlot, 1);
        }
    }

    // ===== INDIRECT DRAW =====

    private MaterialPropertyBlock drawProps;
    // One-element scratch array for MaterialPropertyBlock.CopySHCoefficientArraysFrom (no per-frame alloc).
    private readonly SphericalHarmonicsL2[] ambientSH = new SphericalHarmonicsL2[1];

    private void DrawIndirect()
    {
        if (drawProps == null)
            drawProps = new MaterialPropertyBlock();

        drawProps.Clear();
        drawProps.SetBuffer(ShaderIDs.InstanceOutputBuffer, instanceOutputBuffer);
        
        if (prototypeScalesBuffer != null)
            drawProps.SetBuffer("_PrototypeScales", prototypeScalesBuffer);

        if (protoBillboardStartBuffer != null)
            drawProps.SetBuffer("_ProtoBillboardStartLODs", protoBillboardStartBuffer);

        // ADD THIS: Bind the color params buffer!
        if (protoColorParamsBuffer != null)
            drawProps.SetBuffer("_ProtoColorParamsBuffer", protoColorParamsBuffer);

        drawProps.SetVector("_SphereCenter", sphereCenter);

        // Ambient: give every indirect draw the scene's sky ambient probe, the same SH a probe-less
        // prefab (URP Lit) gets. With the default BlendProbes, Unity picks ONE set of SH values per
        // draw call at the bounds centre — planetBounds is centred on the planet core — so instanced
        // objects got a different (weaker, wrong-hued) ambient than prefabs: darker, more saturated.
        // Read every frame so Lighting-window changes (intensity multiplier, colours) apply live.
        ambientSH[0] = RenderSettings.ambientProbe;
        drawProps.CopySHCoefficientArraysFrom(ambientSH);
        
        // Pass Camera Position for billboarding!
        Camera cam = GetActiveCamera();
        if (cam != null)
            drawProps.SetVector("_CameraPos", cam.transform.position);

        var shadowMode = castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
        int drawCalls = 0;

        for (int i = 0; i < bucketCount; i++)
        {
            ref var bucket = ref buckets[i];
            if (bucket.mesh == null || bucket.material == null) continue;
            if (ProtoAbsent(bucket.protoIdx)) continue;   // no loaded chunk holds this prototype: zero instances
            drawCalls++;

            drawProps.SetFloat("_InstanceOffset", bucket.instanceOffset);

            // LOD0 casts shadows; LOD1+ impostors don't. With instanced shadow casters on, prototypes that
            // have a shadow group cast through it instead (near instances only, proxy LOD).
            bool viaShadowGroup = instancedShadowCasters && bucket.protoIdx < protoHasShadowGroup.Length && protoHasShadowGroup[bucket.protoIdx];
            var bucketShadowMode = (castShadows && bucket.lod == 0 && !viaShadowGroup)
                ? ShadowCastingMode.On
                : ShadowCastingMode.Off;

            Graphics.DrawMeshInstancedIndirect(
                bucket.mesh, 0, bucket.material,
                planetBounds,
                argsBuffer, bucket.argsBufferOffset,
                drawProps, bucketShadowMode, bucket.receiveShadows, 0, null,
                LightProbeUsage.CustomProvided);   // SH comes from drawProps (see ambientSH above)
        }

        LastDrawCalls = drawCalls + DrawShadowCasters(cam);
    }

    /// <summary>Shadow-only draws of the near LOD0 instances (see BuildShadowGroups). Bounds are the
    /// shadow range around the camera, so URP can skip cascades that don't reach them.</summary>
    private int DrawShadowCasters(Camera cam)
    {
        if (!castShadows || !instancedShadowCasters || shadowDraws.Length == 0 || cam == null || instanceOutputBuffer == null) return 0;
        int n = 0;
        if (shadowDrawProps == null) shadowDrawProps = new MaterialPropertyBlock();
        shadowDrawProps.Clear();
        shadowDrawProps.SetBuffer(ShaderIDs.InstanceOutputBuffer, instanceOutputBuffer);
        if (prototypeScalesBuffer != null) shadowDrawProps.SetBuffer("_PrototypeScales", prototypeScalesBuffer);
        if (protoBillboardStartBuffer != null) shadowDrawProps.SetBuffer("_ProtoBillboardStartLODs", protoBillboardStartBuffer);
        if (protoColorParamsBuffer != null) shadowDrawProps.SetBuffer("_ProtoColorParamsBuffer", protoColorParamsBuffer);
        shadowDrawProps.SetVector("_SphereCenter", sphereCenter);
        shadowDrawProps.SetVector("_CameraPos", cam.transform.position);
        shadowDrawProps.CopySHCoefficientArraysFrom(ambientSH);

        float range = ShadowRange() + 50f;   // + tall objects
        var bounds = new Bounds(cam.transform.position, Vector3.one * (2f * range));
        for (int d = 0; d < shadowDraws.Length; d++)
        {
            ref var bk = ref buckets[shadowDraws[d].bucket];
            if (bk.mesh == null || bk.material == null) continue;
            if (ProtoAbsent(bk.protoIdx)) continue;
            n++;
            shadowDrawProps.SetFloat("_InstanceOffset", shadowDraws[d].offset);
            Graphics.DrawMeshInstancedIndirect(
                bk.mesh, 0, bk.material, bounds,
                shadowArgsBuffer, d * 5 * sizeof(uint),
                shadowDrawProps, ShadowCastingMode.ShadowsOnly, false, 0, null,
                LightProbeUsage.CustomProvided);
        }
        return n;
    }

    /// <summary>URP main-light shadow distance + margin (m).</summary>
    private float ShadowRange()
    {
        var urp = (QualitySettings.renderPipeline != null ? QualitySettings.renderPipeline : GraphicsSettings.currentRenderPipeline)
                  as UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset;
        float dist = urp != null ? urp.shadowDistance : QualitySettings.shadowDistance;
        return dist + shadowRangeMargin;
    }

    /// <summary>One shadow group per prototype that has mesh-LOD0 buckets: its own region at the end of
    /// instanceOutputBuffer (2 × the LOD0 capacity, 1024..16384) and one shadow-only draw per submesh of
    /// its proxy LOD (renderer default or the prototype's override, below the billboard LOD). Ground cover
    /// (instanceAlways) gets no group unless its shadowProxyLODOverride is set: tens of thousands of grass
    /// casters within the shadow range cost far more than the shadows add. Call before instanceOutputBuffer
    /// is allocated (it reserves shadowSlotsTotal at its end).</summary>
    private void BuildShadowGroups()
    {
        ReleaseShadowBuffers();
        int protoCount = prototypeRegistry != null && prototypeRegistry.entries != null ? prototypeRegistry.entries.Length : 0;
        var groupOfProto = new uint[Mathf.Max(1, protoCount)];
        for (int i = 0; i < groupOfProto.Length; i++) groupOfProto[i] = 0xFFFFFFFFu;
        protoHasShadowGroup = new bool[protoCount];
        var limits = new List<uint>();
        var draws = new List<ShadowDraw>();
        int running = 0;
        var report = new System.Text.StringBuilder("[ImpostorRenderer] Instanced shadow groups:\n");
        for (int p = 0; p < protoCount; p++)
        {
            var e = prototypeRegistry.entries[p];
            if (e == null || e.noInstancedShadows || e.lodMeshes == null || e.lodMeshes.Length == 0) continue;
            if (e.instanceAlways && e.shadowProxyLODOverride <= 0) continue;   // ground cover: opt-in only
            int lod0Cap = -1;
            for (int b = 0; b < bucketCount; b++)
                if (buckets[b].protoIdx == p && buckets[b].lod == 0) { lod0Cap = buckets[b].instanceCapacity; break; }
            if (lod0Cap < 0) continue;   // no mesh-LOD0 bucket: nothing ever casts

            int maxLOD = e.lodMeshes.Length - 1;
            int below = Mathf.Min(maxLOD, e.GetBillboardStartLOD() == int.MaxValue ? maxLOD : e.GetBillboardStartLOD() - 1);
            int proxy = e.shadowProxyLODOverride > 0 ? e.shadowProxyLODOverride - 1 : shadowProxyLOD;
            proxy = Mathf.Clamp(proxy, 0, Mathf.Max(0, below));
            var proxyBuckets = new List<int>();
            for (int b = 0; b < bucketCount; b++)
                if (buckets[b].protoIdx == p && buckets[b].lod == proxy) proxyBuckets.Add(b);
            if (proxyBuckets.Count == 0)
            {
                proxy = 0;
                for (int b = 0; b < bucketCount; b++)
                    if (buckets[b].protoIdx == p && buckets[b].lod == 0) proxyBuckets.Add(b);
            }

            int g = limits.Count / 2;
            int cap = Mathf.Clamp(lod0Cap * 2, 1024, 16384);
            int offset = totalInstanceCapacity + running;
            limits.Add((uint)cap); limits.Add((uint)offset);
            foreach (int b in proxyBuckets) draws.Add(new ShadowDraw { bucket = b, group = g, offset = offset });
            running += cap;
            groupOfProto[p] = (uint)g;
            protoHasShadowGroup[p] = true;
            report.AppendLine($"  [{p}] '{e.name}': proxy LOD{proxy} ({proxyBuckets.Count} submesh draw(s)), capacity {cap}");
        }
        shadowGroupCount = limits.Count / 2;
        shadowDraws = draws.ToArray();
        shadowSlotsTotal = running;

        shadowGroupOfProtoBuffer = new ComputeBuffer(groupOfProto.Length, sizeof(uint));
        shadowGroupOfProtoBuffer.SetData(groupOfProto);
        if (limits.Count == 0) { limits.Add(0); limits.Add(0); }
        shadowGroupLimitsBuffer = new ComputeBuffer(limits.Count / 2, sizeof(uint) * 2);
        shadowGroupLimitsBuffer.SetData(limits.ToArray());
        var drawGroup = new uint[Mathf.Max(1, shadowDraws.Length)];
        var args = new uint[Mathf.Max(1, shadowDraws.Length) * 5];
        for (int d = 0; d < shadowDraws.Length; d++)
        {
            drawGroup[d] = (uint)shadowDraws[d].group;
            ref var bk = ref buckets[shadowDraws[d].bucket];
            args[d * 5 + 0] = (uint)bk.indexCount;
            args[d * 5 + 2] = (uint)bk.startIndex;
            args[d * 5 + 3] = (uint)bk.baseVertex;
        }
        shadowDrawGroupBuffer = new ComputeBuffer(drawGroup.Length, sizeof(uint));
        shadowDrawGroupBuffer.SetData(drawGroup);
        shadowArgsBuffer = new ComputeBuffer(args.Length, sizeof(uint), ComputeBufferType.IndirectArguments | ComputeBufferType.Structured);
        shadowArgsBuffer.SetData(args);
        report.Append($"  {shadowGroupCount} groups, {shadowDraws.Length} draws, {running:N0} caster slots ({running * 32 / 1024f / 1024f:F1} MB).");
        if (logStartupReports) Debug.Log(report.ToString());
    }

    private void ReleaseShadowBuffers()
    {
        shadowGroupOfProtoBuffer?.Release(); shadowGroupOfProtoBuffer = null;
        shadowGroupLimitsBuffer?.Release();  shadowGroupLimitsBuffer = null;
        shadowArgsBuffer?.Release();         shadowArgsBuffer = null;
        shadowDrawGroupBuffer?.Release();    shadowDrawGroupBuffer = null;
    }

    /// <summary>Legacy single-array entry point, kept for any external caller that hasn't moved
    /// to the multi-LOD path. Treated as LOD1-only.</summary>
    public void SetGlobalHeightmap(Texture2DArray heightmapArray, int gridSize)
        => SetGlobalHeightmaps(new Texture2DArray[] { heightmapArray }, new int[] { gridSize });

    /// <summary>
    /// Binds one heightmap array PER chunk LOD level, so BlotchWorldPosDir's non-LOD0 branch and
    /// CSGenerateDistanceInstances' coarseAlt sample can read elevation at a resolution matching
    /// the instance's ACTUAL rendered chunk LOD, instead of always reading the single finest
    /// array regardless of how coarse that chunk's own geometry is.
    ///
    /// heightmapArrays[i] = chunk LOD (i+1)'s heightmap (index 0 = LOD1; chunkLOD 0 uses the
    /// exact active-terrain sampling path in BlotchWorldPosDir and never reads these arrays).
    /// </summary>
    public void SetGlobalHeightmaps(Texture2DArray[] heightmapArrays, int[] gridSizePerLOD)
    {
        MarkSolveDirty();
        globalHeightmapArrays = heightmapArrays;
        terrainGridSizePerLOD = gridSizePerLOD;

        if (globalHeightmapArrays == null || globalHeightmapArrays.Length == 0) return;

        terrainGridSizeBuffer?.Release();
        var gridSizesUint = new uint[globalHeightmapArrays.Length];
        for (int i = 0; i < globalHeightmapArrays.Length; i++)
            gridSizesUint[i] = (uint)(gridSizePerLOD != null && i < gridSizePerLOD.Length ? gridSizePerLOD[i] : 0);
        terrainGridSizeBuffer = new ComputeBuffer(Mathf.Max(1, gridSizesUint.Length), sizeof(uint), ComputeBufferType.Structured);
        terrainGridSizeBuffer.SetData(gridSizesUint);

        BindGlobalHeightmapsToKernel(kernelExpand);
        BindGlobalHeightmapsToKernel(kernelGenerateDistance);
    }

    /// <summary>Binds every available LOD's heightmap array to one kernel under its own named
    /// property (_GlobalHeightmapArray_LOD1.._LOD{N}), plus the shared grid-size buffer.</summary>
    private void BindGlobalHeightmapsToKernel(int kernel)
    {
        if (!IsInitialized || impostorSolverCompute == null || kernel < 0 || globalHeightmapArrays == null) return;

        for (int i = 0; i < globalHeightmapArrays.Length; i++)
        {
            if (globalHeightmapArrays[i] == null) continue;
            impostorSolverCompute.SetTexture(kernel, $"_GlobalHeightmapArray_LOD{i + 1}", globalHeightmapArrays[i]);
        }
        if (terrainGridSizeBuffer != null)
            impostorSolverCompute.SetBuffer(kernel, "_TerrainGridSizePerLOD", terrainGridSizeBuffer);
        impostorSolverCompute.SetInt("_GlobalHeightmapLODCount", globalHeightmapArrays.Length);

        // LOD1/LOD2 arrays are slot pools when streamed: the GPU maps slice -> slot through this.
        if (hmStreamer != null && hmStreamer.SlotMap != null)
        {
            impostorSolverCompute.SetBuffer(kernel, "_GlobalHMSlotMap", hmStreamer.SlotMap);
            impostorSolverCompute.SetInt("_GlobalHMTotalSlices", hmStreamer.TotalSlices);
            impostorSolverCompute.SetInt("_GlobalHMStreamedLevels", GlobalHeightmapStreamer.Levels);
        }
        else
        {
            if (hmDummySlotMap == null) { hmDummySlotMap = new ComputeBuffer(1, sizeof(uint)); hmDummySlotMap.SetData(new uint[] { 0xFFFFFFFFu }); }
            impostorSolverCompute.SetBuffer(kernel, "_GlobalHMSlotMap", hmDummySlotMap);
            impostorSolverCompute.SetInt("_GlobalHMTotalSlices", 0);
            impostorSolverCompute.SetInt("_GlobalHMStreamedLevels", 0);
        }
        impostorSolverCompute.SetInt("_HMReqBase", hmReqCount > 0 ? hmReqBase : 0);

        if (globalHeightmapArrays.Length > 0 && terrainGridSizePerLOD != null && terrainGridSizePerLOD.Length > 0)
            impostorSolverCompute.SetInt("_TerrainGridSize", terrainGridSizePerLOD[0]);
    }

    public void SetChunkLOD(int storageSlot, byte lod)
    {
        if (storageSlot >= 0 && storageSlot < cpuChunkLODs.Length)
        {
            if (cpuChunkLODs[storageSlot] != lod)
            {
                uint old = cpuChunkLODs[storageSlot];
                hmStreamer?.OnChunkLODChanged(storageSlot, (int)old, lod);
                if (old == 255 && lod != 255) UpdateProtoActive(storageSlot, +1);
                else if (old != 255 && lod == 255) UpdateProtoActive(storageSlot, -1);
                cpuChunkLODs[storageSlot] = lod;
                lodsDirty = true;
                MarkSolveDirty();
            }
        }
        else
        {
            Debug.LogError($"[ImpostorRenderer] SetChunkLOD out of bounds! Slot: {storageSlot}, Length: {cpuChunkLODs.Length}");
        }
    }

    /// <summary>
    /// Records a chunk's ring distance (Chebyshev BFS depth from the centre chunk — the same value
    /// ChunkRegistry feeds into LODFromDistance for the terrain's own chunk LOD). Read only by
    /// chunk-LOD-mode prototypes that have a chunkRingsPerLOD table. Unlike chunk LOD, ring distance
    /// changes whenever the centre chunk moves, so ChunkRegistry calls this for every chunk its BFS
    /// visits each generation cycle, not only on chunk (re)creation.
    /// </summary>
    public void SetChunkRing(int storageSlot, int ring)
    {
        if (cpuChunkRings == null || storageSlot < 0 || storageSlot >= cpuChunkRings.Length) return;
        uint r = (uint)Mathf.Clamp(ring, 0, 254); // 255 is reserved for "unknown/far"
        if (cpuChunkRings[storageSlot] != r)
        {
            cpuChunkRings[storageSlot] = r;
            ringsDirty = true;
            MarkSolveDirty();
        }
    }

    /// <summary>
    /// Flattens every prototype's chunkRingsPerLOD into MAX_LODS_PER_BUCKET uints per prototype.
    /// Entry i = first ring of mesh LOD i; entries past the table's end are 0xFFFFFFFF (never
    /// reached). An empty table writes 0xFFFFFFFF into entry 0, which the compute shader reads as
    /// "no table: mesh LOD = chunk LOD", so prototypes without a table behave exactly as before.
    /// </summary>
    private void BuildProtoLODRingsBuffer()
    {
        int protoCount = prototypeRegistry.entries.Length;
        uint[] rings = new uint[Mathf.Max(1, protoCount) * MAX_LODS_PER_BUCKET];
        for (int i = 0; i < rings.Length; i++) rings[i] = 0xFFFFFFFFu;

        for (int pi = 0; pi < protoCount; pi++)
        {
            var e = prototypeRegistry.entries[pi];
            int[] table = e?.chunkRingsPerLOD;
            if (table == null || table.Length == 0) continue; // legacy 1:1

            int baseIdx = pi * MAX_LODS_PER_BUCKET;
            int n = Mathf.Min(table.Length, MAX_LODS_PER_BUCKET);
            if (table.Length > MAX_LODS_PER_BUCKET)
                Debug.LogWarning($"[ImpostorRenderer] '{e.name}' chunkRingsPerLOD has {table.Length} entries; " +
                    $"only the first {MAX_LODS_PER_BUCKET} are used.");

            int prev = 0;
            for (int lod = 0; lod < n; lod++)
            {
                int v = lod == 0 ? 0 : Mathf.Max(0, table[lod]);
                if (lod == 0 && table[0] != 0)
                    Debug.LogWarning($"[ImpostorRenderer] '{e.name}' chunkRingsPerLOD[0] = {table[0]}; " +
                        $"LOD0 always starts at ring 0, treating it as 0.");
                if (v < prev)
                {
                    Debug.LogWarning($"[ImpostorRenderer] '{e.name}' chunkRingsPerLOD is not non-decreasing " +
                        $"(LOD{lod} = {table[lod]} < previous {prev}); clamping to {prev}.");
                    v = prev;
                }
                rings[baseIdx + lod] = (uint)v;
                prev = v;
            }
        }

        protoLODRingsBuffer?.Release();
        protoLODRingsBuffer = new ComputeBuffer(rings.Length, sizeof(uint));
        protoLODRingsBuffer.SetData(rings);
    }


    // ===== BUCKET BUILDING =====

    /// <summary>
    /// Resolves how many instance slots a (prototype, LOD) bucket gets. A prototype's own
    /// lodInstanceCapacityOverride wins when present and non-zero at that LOD index (index
    /// clamps to the array's last entry beyond its length, same convention as
    /// lodWidthMultipliers); otherwise falls back to the global lodInstanceCapacities table.
    ///
    /// This exists because the global table is sized for worst-case dense ground cover — every
    /// instanced prototype used to pay that same flat per-LOD cost whether it needed it or not,
    /// which is what pushed the shared instance buffer over the 2 GiB single-ComputeBuffer limit
    /// as more sparse things (trees) were added. Sparse prototypes should override this down.
    /// </summary>
    private int ResolveInstanceCapacity(MapObjectPrototypeRegistry.MapObjectPrototypeEntry entry, int lod, out bool usedOverride)
    {
        var overrideArr = entry?.lodInstanceCapacityOverride;
        if (overrideArr != null && overrideArr.Length > 0)
        {
            int oIdx = Mathf.Clamp(lod, 0, overrideArr.Length - 1);
            int oVal = overrideArr[oIdx];
            if (oVal > 0)
            {
                usedOverride = true;
                return oVal;
            }
        }
        usedOverride = false;
        int gIdx = Mathf.Clamp(lod, 0, lodInstanceCapacitiesToBeDeprecatedSoonInFavorOrPerProto.Length - 1);
        return lodInstanceCapacitiesToBeDeprecatedSoonInFavorOrPerProto[gIdx];
    }

    /// <summary>
    /// Builds bucket metadata from the prototype registry.
    /// Each (prototypeIndex, LOD) pair gets a bucket slot.
    /// The bucket holds the mesh + material for that LOD.
    /// Args buffer offsets are: slot = (protoIndex * MAX_LODS_PER_BUCKET + lod).
    /// </summary>
    private int BuildBuckets()
    {
        var entries = prototypeRegistry.entries;
        int protoCount = entries.Length;
        var bucketList = new List<IndirectBucket>();

        // DEBUG: Track instanceAlways prototypes
        var instanceAlwaysProtos = new System.Text.StringBuilder();
        int instanceGroupCounter = 0;
        instanceAlwaysProtos.AppendLine("[ImpostorRenderer] BuildBuckets - instanceAlways prototypes:");

        for (int pi = 0; pi < protoCount; pi++)
        {
            var entry = entries[pi];
            if (entry == null || !entry.shouldInstance) continue;
            if (entry.lodMeshes == null) continue;

            // DEBUG: Log instanceAlways prototypes
            if (entry.instanceAlways)
            {
                // NOTE: intentionally NOT `?.name` — Unity overloads `==`/`!=` to treat a
                // destroyed/missing object reference as null, but the null-conditional operator
                // uses the raw C# reference check underneath, which does NOT see it as null. A
                // missing material reference (e.g. deleted after being assigned) sails through
                // `?.` and throws inside Object.get_name's native getter instead.
                var lod0Sub0Mat = entry.GetSubmeshMaterial(0, 0);
                string lod0Sub0MatName = (lod0Sub0Mat != null) ? lod0Sub0Mat.name : "null";
                instanceAlwaysProtos.AppendLine($"  [{pi}] '{entry.name}': lodMeshes.Length={entry.lodMeshes.Length}, LOD0 submesh0 material={lod0Sub0MatName}");
                for (int lod = 0; lod < entry.lodMeshes.Length; lod++)
                {
                    instanceAlwaysProtos.AppendLine($"    LOD{lod}: mesh={SafeName(entry.lodMeshes[lod])}");
                }
            }

            // FIX: Only iterate up to the actual number of LODs!
            int maxLod = entry.lodMeshes.Length;
            for (int lod = 0; lod < maxLod; lod++)
            {
                Mesh mesh = entry.lodMeshes[lod];
                if (mesh == null)
                {
                    // DEBUG: Log if instanceAlways prototype is missing LOD0 mesh
                    if (lod == 0 && entry.instanceAlways)
                    {
                        Debug.LogWarning($"[ImpostorRenderer] instanceAlways prototype '{entry.name}' (index {pi}) has no LOD0 mesh! " +
                            $"It will not render at LOD0. Assign lodMeshes[0] to fix this.");
                    }
                    continue;
                }
                if (entry.GetSubmeshMaterial(lod, 0) == null) continue;

                // ONE BUCKET PER SUBMESH. A multi-material prefab is one mesh with several
                // submeshes (separate index ranges). Drawing only submesh 0 renders a PARTIAL
                // mesh: with the connecting triangles absent, the object looks torn into offset
                // fragments rather than simply missing a colour. (A texture atlas can make that
                // partial geometry still show several colours, which makes the symptom look like
                // distortion rather than a missing submesh.)
                //
                // Per-LOD, NOT a single shared list: submesh count genuinely varies by LOD (a
                // hand-authored single-triangle LOD6 has 1 submesh even when LOD0 has 3) — a flat
                // array shared across every LOD cannot represent that and silently mismatches
                // whichever LOD it doesn't fit, which is exactly what caused this to be reworked.
                //
                // All submeshes of a (proto, LOD) share the SAME instance data, linked by
                // instanceGroupId and given one shared capacity/offset below — the compute shader
                // fills that region once and the extra submeshes are pure draw calls over it.
                int submeshCount = Mathf.Max(1, mesh.subMeshCount);
                int authoredSlots = entry.GetSubmeshMaterialCount(lod);
                if (submeshCount != authoredSlots)
                {
                    Debug.LogWarning($"[ImpostorRenderer] '{entry.name}' LOD{lod} mesh '{mesh.name}' has {submeshCount} " +
                        $"submesh(es) but {authoredSlots} material slot(s) are authored for this LOD. " +
                        (submeshCount > authoredSlots
                            ? $"Submeshes {authoredSlots}..{submeshCount - 1} will NOT render (partial mesh)."
                            : "The mesh may have been re-imported with merged/fewer submeshes.") +
                        " Run 'Sync Submesh Materials From Meshes' on the registry to fix.");
                    submeshCount = Mathf.Min(submeshCount, authoredSlots);
                }

                int instanceGroupId = instanceGroupCounter++;

                for (int sm = 0; sm < submeshCount; sm++)
                {
                    Material submeshMat = entry.GetSubmeshMaterial(lod, sm);
                    if (submeshMat == null)
                    {
                        Debug.LogError($"[ImpostorRenderer] '{entry.name}' LOD{lod} submesh {sm} has a null material " +
                            "— that submesh will NOT render (missing geometry, not a colour/texture bug). " +
                            "Check submeshMaterialsPerLOD for this LOD on this prototype.");
                        continue;
                    }

                    int bucketIdx = bucketList.Count;
                    bucketList.Add(new IndirectBucket
                    {
                        mesh = mesh,
                        material = submeshMat,
                        shadowMode = castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off,
                        receiveShadows = receiveShadows,
                        indexCount = (int)mesh.GetIndexCount(sm),
                        startIndex = (int)mesh.GetIndexStart(sm),
                        baseVertex = (int)mesh.GetBaseVertex(sm),
                        argsBufferOffset = bucketIdx * 5 * sizeof(uint),
                        protoIdx = pi,
                        lod = lod,
                        submeshIndex = sm,
                        instanceGroupId = instanceGroupId
                    });
                }
            }
        }

        // DEBUG: Log instanceAlways summary
        if (logStartupReports) Debug.Log(instanceAlwaysProtos.ToString());

        buckets = bucketList.ToArray();

        // Assign per-bucket capacities from the LOD table and prefix-sum them into offsets.
        // Buckets are no longer at fixed stride in the instance buffer — each starts where the
        // previous ended — so both the compute shader (writes) and DrawIndirect (reads) must
        // use these offsets rather than bucketIdx * flatCap.
        int running = 0;
        // Submeshes of one (proto, LOD) share identical instance data — allocating a region per
        // submesh bucket would multiply instance memory by the submesh count for no benefit.
        var groupAlloc = new Dictionary<int, (int cap, int offset)>();
        var capReport = new System.Text.StringBuilder();
        capReport.AppendLine("[ImpostorRenderer] Per-bucket instance capacities:");
        long defaultCapBytes = 0, overrideCapBytes = 0;
        for (int b = 0; b < buckets.Length; b++)
        {
            int lod = buckets[b].lod;
            var protoEntry = entries[buckets[b].protoIdx];
            bool usedOverride;
            int cap = Mathf.Max(1, ResolveInstanceCapacity(protoEntry, lod, out usedOverride));
            if (cap > maxInstancesPerBucket)
            {
                // A corrupt or absurd capacity (e.g. a bogus survey peak) must not take the whole
                // renderer down: 95M slots once exceeded the GPU buffer limit, the instance buffer
                // failed to allocate and no chunks spawned at all.
                Debug.LogError($"[ImpostorRenderer] Capacity {cap:N0} for '{protoEntry?.name}' LOD{lod} is above the " +
                    $"sanity limit ({maxInstancesPerBucket:N0}); clamped. Fix lodInstanceCapacityOverride in the registry.");
                cap = maxInstancesPerBucket;
            }

            int gid = buckets[b].instanceGroupId;
            if (!groupAlloc.TryGetValue(gid, out var alloc))
            {
                alloc = (cap, running);
                groupAlloc[gid] = alloc;
                running += cap;   // one region per GROUP, not per submesh bucket
                if (usedOverride) overrideCapBytes += cap * (long)INSTANCE_STRIDE;
                else defaultCapBytes += cap * (long)INSTANCE_STRIDE;
            }
            buckets[b].instanceCapacity = alloc.cap;
            buckets[b].instanceOffset = alloc.offset;

            capReport.AppendLine($"  bucket {b} (proto {buckets[b].protoIdx} '{protoEntry?.name}', LOD {buckets[b].lod}, " +
                $"mesh={SafeName(buckets[b].mesh)}): cap={cap}{(usedOverride ? " [override]" : "")}, offset={buckets[b].instanceOffset}");
        }
        totalInstanceCapacity = running;

        capReport.AppendLine($"  TOTAL: {totalInstanceCapacity} slots " +
            $"({(totalInstanceCapacity * 32L) / (1024 * 1024)} MB at 32 B/instance) — " +
            $"{defaultCapBytes / (1024 * 1024)} MB at global defaults, {overrideCapBytes / (1024 * 1024)} MB from per-prototype overrides");
        if (logStartupReports) Debug.Log(capReport.ToString());

        return buckets.Length;
    }

    private void BuildVariableLODBuffers()
    {
        int protoCount = prototypeRegistry.entries.Length;
        var infoPacked   = new uint[protoCount * 2]; // (offset, count) per proto
        var flatDistances = new List<float>();
        var flatKeeps     = new List<float>();
        var flatWidths    = new List<float>();
        var flatBands     = new List<Vector4>(); // per band: mode, bias, centre distance, half transition width
        var flatBands2    = new List<Vector4>(); // per band: falloff offset
        var autoParams    = new Vector4[protoCount];
        var autoParams2   = new Vector4[protoCount];

        for (int i = 0; i < protoCount; i++)
        {
            var e = prototypeRegistry.entries[i];
            int offset = flatDistances.Count;

            // Distances are only meaningful for useDistanceLOD prototypes. Keep fractions and
            // width multipliers are read from this SAME table by the per-chunk-LOD kernel too
            // (via selectedLOD = mesh LOD), independent of useDistanceLOD — so gating the whole
            // table's length behind useDistanceLOD leaves count==0 for non-distance prototypes,
            // making KeepFractionForLOD/WidthMultiplierForLOD silently no-op for them.
            int distCount = (e != null && (e.useDistanceLOD || e.distanceLODInExpand) && e.lodDistancesVariable != null)
                ? e.lodDistancesVariable.Length : 0;
            int keepCount = (e?.lodKeepFractions != null) ? e.lodKeepFractions.Length : 0;
            int widthCount = (e?.lodWidthMultipliers != null) ? e.lodWidthMultipliers.Length : 0;

            // For a distance-mode prototype count must be EXACTLY distCount: SelectLODByDistance
            // treats "no threshold matched within count" as cull, and the padding sentinel below
            // (float.MaxValue) is greater than any real distance — so extending count past
            // distCount would create a slot that matches everything, disabling culling.
            int count = (distCount > 0) ? distCount : Mathf.Max(keepCount, widthCount);

            for (int l = 0; l < count; l++)
            {
                flatDistances.Add(l < distCount ? e.lodDistancesVariable[l] : float.MaxValue);

                float keep = (l < keepCount) ? Mathf.Clamp01(e.lodKeepFractions[l]) : 1f;
                flatKeeps.Add(keep);

                float width = (l < widthCount) ? e.lodWidthMultipliers[l] : 1f;
                flatWidths.Add(Mathf.Max(0.001f, width));
            }

            float maxBias = AppendBands(e, offset, count, distCount, flatDistances, flatBands, flatBands2);
            autoParams[i]  = BuildAutoParams(e, i);
            autoParams2[i] = new Vector4(maxBias, e != null ? Mathf.Clamp01(e.slopeAlign) : 0f,
                                         (e != null && e.fadePastMaxWidth) ? 1f : 0f, 0f);

            infoPacked[i * 2 + 0] = (uint)offset;
            infoPacked[i * 2 + 1] = (uint)count;
        }

        // Buffers must be non-empty even if no prototype has any per-LOD table.
        if (flatDistances.Count == 0)
        {
            flatDistances.Add(0f); flatKeeps.Add(1f); flatWidths.Add(1f);
            flatBands.Add(new Vector4(2f, 1f, 0f, 0f)); flatBands2.Add(Vector4.zero);
        }

        protoLODInfoBuffer = new ComputeBuffer(protoCount, sizeof(uint) * 2, ComputeBufferType.Structured);
        protoLODInfoBuffer.SetData(infoPacked);

        protoLODDistancesFlatBuffer = new ComputeBuffer(flatDistances.Count, sizeof(float), ComputeBufferType.Structured);
        protoLODDistancesFlatBuffer.SetData(flatDistances.ToArray());

        protoKeepFractionsBuffer = new ComputeBuffer(flatKeeps.Count, sizeof(float), ComputeBufferType.Structured);
        protoKeepFractionsBuffer.SetData(flatKeeps.ToArray());

        // WITHOUT THIS the compute shader's _ProtoWidthMultipliers is an UNBOUND buffer. It is
        // declared and read (WidthMultiplierForLOD, multiplied into scales.y at both instance
        // write sites), so an unbound read returns undefined values that differ per dispatch —
        // instances render at wildly wrong scale (tiny one moment, astronomic the next) while
        // their POSITION stays correct, because only the scale term is affected.
        protoWidthMultipliersBuffer = new ComputeBuffer(flatWidths.Count, sizeof(float), ComputeBufferType.Structured);
        protoWidthMultipliersBuffer.SetData(flatWidths.ToArray());

        // Per-band overrides + transition zones (LODBandSettings), and per-prototype auto thinning.
        protoLODBandBuffer = new ComputeBuffer(flatBands.Count, sizeof(float) * 4, ComputeBufferType.Structured);
        protoLODBandBuffer.SetData(flatBands.ToArray());
        protoLODBand2Buffer = new ComputeBuffer(flatBands2.Count, sizeof(float) * 4, ComputeBufferType.Structured);
        protoLODBand2Buffer.SetData(flatBands2.ToArray());
        protoAutoParamsBuffer = new ComputeBuffer(Mathf.Max(protoCount, 1), sizeof(float) * 4, ComputeBufferType.Structured);
        protoAutoParamsBuffer.SetData(protoCount > 0 ? autoParams : new[] { new Vector4(0f, 0f, -1f, 1f) });
        protoAutoParams2Buffer = new ComputeBuffer(Mathf.Max(protoCount, 1), sizeof(float) * 4, ComputeBufferType.Structured);
        protoAutoParams2Buffer.SetData(protoCount > 0 ? autoParams2 : new[] { new Vector4(1f, 0f, 0f, 0f) });

        // 4 uints per slot (instDist bits, coarseAlt bits, survived, distBandLOD), 3 slots.
        debugTraceOutputBuffer = new ComputeBuffer(3, sizeof(uint) * 4, ComputeBufferType.Structured);
        debugBlotchTraceBuffer = new ComputeBuffer(2, sizeof(uint) * 4, ComputeBufferType.Structured);
        debugChunkTraceBuffer = new ComputeBuffer(2, sizeof(uint) * 4, ComputeBufferType.Structured);
    }

    /// <summary>
    /// Appends one float4 per band: (mode, densityBias, band centre distance, transition half-width).
    /// Missing LODBandSettings entries = Auto, no transition. Transition half-widths are clamped so
    /// neighbouring dither zones never overlap. Returns the highest bias among non-Manual bands
    /// (used to size distance batches conservatively).
    /// </summary>
    private static float AppendBands(
        MapObjectPrototypeRegistry.MapObjectPrototypeEntry e, int offset, int count, int distCount,
        List<float> flatDistances, List<Vector4> flatBands, List<Vector4> flatBands2)
    {
        var bands = e?.lodBandSettings;
        float maxBias = 1f;
        for (int l = 0; l < count; l++)
        {
            var bs = (distCount > 0 && bands != null && l < bands.Length) ? bands[l] : null;
            float start = l == 0 ? 0f : flatDistances[offset + l - 1];
            float end   = l < distCount ? flatDistances[offset + l] : start;

            float hw = 0f;
            if (bs != null && l < distCount && bs.transitionWidth > 0f)
            {
                float lenThis = Mathf.Max(0f, end - start);
                float lenNext = (l + 1 < distCount) ? Mathf.Max(0f, flatDistances[offset + l + 1] - end) : lenThis;
                hw = Mathf.Min(bs.transitionWidth * 0.5f, 0.5f * lenThis, 0.5f * lenNext);
            }

            int mode = bs != null ? (int)bs.mode : 0;
            float bias = (bs != null && bs.mode == MapObjectPrototypeRegistry.LODBandMode.Bias) ? Mathf.Max(0f, bs.densityBias) : 1f;
            if (mode != 2) maxBias = Mathf.Max(maxBias, bias);
            flatBands.Add(new Vector4(mode, bias, 0.5f * (start + end), hw));
            flatBands2.Add(new Vector4(bs != null ? bs.falloffOffset : 0f, hw, 0f, 0f));   // y: dither half-width for the expand kernel
        }
        return maxBias;
    }

    /// <summary>
    /// Per-prototype auto-thinning parameters: (LOD0 world width, start distance override or 0 =
    /// automatic, falloff or -1 = disabled, max width). The automatic start distance itself is
    /// resolved on the GPU from the live camera (FOV + resolution), so it tracks the screen.
    /// </summary>
    private static Vector4 BuildAutoParams(MapObjectPrototypeRegistry.MapObjectPrototypeEntry e, int index)
    {
        if (e == null || !e.autoThinning || e.hasConnectors) return new Vector4(0f, 0f, -1f, 1f);
        Mesh m = (e.lodMeshes != null && e.lodMeshes.Length > 0) ? e.lodMeshes[0] : null;
        float w = 1f;
        if (m != null)
        {
            Vector3 size = m.bounds.size;
            w = Mathf.Max(size.x, size.z);
            if (e.sourcePrefab != null)
            {
                Vector3 sc = e.sourcePrefab.transform.localScale;
                w *= Mathf.Max(Mathf.Abs(sc.x), Mathf.Abs(sc.z));
            }
        }
        return new Vector4(Mathf.Max(w, 0.001f), Mathf.Max(0f, e.autoStartDistance),
                           Mathf.Clamp(e.autoFalloff, 0f, 2f), Mathf.Max(1f, e.autoMaxWidth));
    }

    private void ResetArgsBuffer()
    {
        if (argsBuffer == null || buckets == null) return;
        var argsData = new uint[bucketCount * 5];
        for (int i = 0; i < bucketCount; i++)
        {
            ref var b = ref buckets[i];
            int offset = i * 5;
            argsData[offset + 0] = (uint)b.indexCount;
            argsData[offset + 1] = 0; // instance count — reset to 0 each frame
            argsData[offset + 2] = (uint)b.startIndex;
            argsData[offset + 3] = (uint)b.baseVertex;
            argsData[offset + 4] = 0; // start instance location
        }
        argsBuffer.SetData(argsData);
    }

    // ===== SHADER BINDING =====

    private void BindComputeBuffers()
    {
        // Visibility kernel.
        impostorSolverCompute.SetBuffer(kernelVisibility, ShaderIDs.ChunkVisibilityBuffer, chunkVisibilityBuffer);
        impostorSolverCompute.SetBuffer(kernelVisibility, ShaderIDs.VisibleChunkList, visibleChunkListBuffer);
        impostorSolverCompute.SetBuffer(kernelVisibility, ShaderIDs.VisibilityCount, visibilityCountBuffer);
        
        // Bind LOD buffer to BOTH kernels!
        impostorSolverCompute.SetBuffer(kernelVisibility, ShaderIDs.GlobalChunkLODBuffer, globalChunkLODBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.GlobalChunkLODBuffer, globalChunkLODBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.ActiveLOD0SliceMap, activeLOD0SliceMap);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.ActiveLOD0ResolutionMap, activeLOD0ResolutionMap);
        impostorSolverCompute.SetTexture(kernelExpand, ShaderIDs.ActiveLOD0HeightmapArray, activeLOD0HeightmapArray);

        if (bucketMapBuffer != null)
            impostorSolverCompute.SetBuffer(kernelVisibility, ShaderIDs.BucketMapBuffer, bucketMapBuffer);

        // Expand kernel.
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.ChunkVisibilityBuffer, chunkVisibilityBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.GlobalBlotchBuffer, globalBlotchBuffer);
        BindConflictBits();
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.VisibleChunkList, visibleChunkListBuffer);
         impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.VisibilityCount, visibilityCountBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.InstanceOutputBuffer, instanceOutputBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.BlotchOffsetBuffer, blotchOffsetBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.AtomicCounters, atomicCounters);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.BucketLimits, bucketLimitsBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.ProtoFlagsBuffer, protoFlagsBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.ProtoHeightOffsetBuffer, protoHeightOffsetBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.ProtoSizeParamsBuffer, protoSizeParamsBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.ProtoSizeModeBuffer, protoSizeModeBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.ProtoColorParamsBuffer, protoColorParamsBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.ProtoLODModeBuffer, protoLODModeBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.GlobalChunkRingBuffer, globalChunkRingBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.ProtoLODRings, protoLODRingsBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, "_ProtoMaxLODs", protoMaxLODBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, "_CellStartPosBuffer", cellStartPosBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, "_ChunkWidthRatioBuffer", chunkWidthRatioBuffer);
        if (bucketMapBuffer != null)
            impostorSolverCompute.SetBuffer(kernelExpand, ShaderIDs.BucketMapBuffer, bucketMapBuffer);

        // Fill-args kernel.
        impostorSolverCompute.SetBuffer(kernelFillArgs, ShaderIDs.InstanceOutputBuffer, instanceOutputBuffer);
        impostorSolverCompute.SetBuffer(kernelFillArgs, ShaderIDs.ArgsBuffer, argsBuffer);
        impostorSolverCompute.SetBuffer(kernelFillArgs, ShaderIDs.AtomicCounters, atomicCounters);
        impostorSolverCompute.SetBuffer(kernelFillArgs, ShaderIDs.BucketLimits, bucketLimitsBuffer);
        if (bucketMapBuffer != null)
            impostorSolverCompute.SetBuffer(kernelFillArgs, ShaderIDs.BucketMapBuffer, bucketMapBuffer);

        //Clear kernel.
        impostorSolverCompute.SetBuffer(kernelClear, ShaderIDs.AtomicCounters, atomicCounters);
        impostorSolverCompute.SetBuffer(kernelClear, ShaderIDs.VisibilityCount, visibilityCountBuffer);
        impostorSolverCompute.SetBuffer(kernelClear, "_BatchCounter", batchCounterBuffer);
        impostorSolverCompute.SetBuffer(kernelClear, "_CullStats", cullStatsBuffer);
        foreach (int k in new[] { kernelExpand, kernelGenerateDistance })
        {
            impostorSolverCompute.SetBuffer(k, "_CullStats", cullStatsBuffer);
            impostorSolverCompute.SetBuffer(k, "_ProtoBounds", protoBoundsBuffer);
        }
        foreach (int k in new[] { kernelExpand, kernelGenerateDistance })
        {
            impostorSolverCompute.SetBuffer(k, "_BucketCullable", bucketCullableBuffer);
            impostorSolverCompute.SetBuffer(k, "_ShadowGroupOfProto", shadowGroupOfProtoBuffer);
            impostorSolverCompute.SetBuffer(k, "_ShadowGroupLimits", shadowGroupLimitsBuffer);
        }
        impostorSolverCompute.SetBuffer(kernelFillArgs, "_ShadowGroupLimits", shadowGroupLimitsBuffer);
        impostorSolverCompute.SetBuffer(kernelFillArgs, "_ShadowArgs", shadowArgsBuffer);
        impostorSolverCompute.SetBuffer(kernelFillArgs, "_ShadowDrawGroup", shadowDrawGroupBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, "_MixTable", mixTableBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, "_MixTable", mixTableBuffer);      // distance-path mixes
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_MixTable", mixTableBuffer);

        // ---- Count kernel (Phase A) ----
        impostorSolverCompute.SetBuffer(kernelCountDistance, ShaderIDs.ChunkVisibilityBuffer, chunkVisibilityBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, ShaderIDs.GlobalBlotchBuffer, globalBlotchBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, ShaderIDs.BlotchOffsetBuffer, blotchOffsetBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, ShaderIDs.GlobalChunkLODBuffer, globalChunkLODBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, ShaderIDs.VisibleChunkList, visibleChunkListBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, ShaderIDs.VisibilityCount, visibilityCountBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, ShaderIDs.ProtoLODModeBuffer, protoLODModeBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, "_ProtoLODInfo", protoLODInfoBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, "_ProtoLODDistancesFlat", protoLODDistancesFlatBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, "_ProtoKeepFractions", protoKeepFractionsBuffer);   // batch sizing by keep fraction
        impostorSolverCompute.SetBuffer(kernelCountDistance, "_ProtoWidthMultipliers", protoWidthMultipliersBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, "_ProtoLODBand", protoLODBandBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, "_ProtoAutoParams", protoAutoParamsBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, "_ProtoAutoParams2", protoAutoParams2Buffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, "_ProtoLODBand2", protoLODBand2Buffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, "_BatchList", batchListBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, "_BatchCounter", batchCounterBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, "_CellStartPosBuffer", cellStartPosBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, "_ChunkWidthRatioBuffer", chunkWidthRatioBuffer);

        // ---- Fill batch dispatch args kernel ----
        impostorSolverCompute.SetBuffer(kernelFillBatchArgs, "_BatchCounter", batchCounterBuffer);
        impostorSolverCompute.SetBuffer(kernelFillBatchArgs, "_BatchDispatchArgs", batchDispatchArgsBuffer);

        // ---- Generate kernel (Phase B) ----
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, ShaderIDs.ChunkVisibilityBuffer, chunkVisibilityBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, ShaderIDs.ProtoFlagsBuffer, protoFlagsBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, ShaderIDs.GlobalBlotchBuffer, globalBlotchBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, ShaderIDs.GlobalChunkLODBuffer, globalChunkLODBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, ShaderIDs.InstanceOutputBuffer, instanceOutputBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, ShaderIDs.AtomicCounters, atomicCounters);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, ShaderIDs.BucketLimits, bucketLimitsBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, ShaderIDs.BucketMapBuffer, bucketMapBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, ShaderIDs.ProtoHeightOffsetBuffer, protoHeightOffsetBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, ShaderIDs.ProtoSizeParamsBuffer, protoSizeParamsBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, ShaderIDs.ProtoSizeModeBuffer, protoSizeModeBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, ShaderIDs.ProtoLODModeBuffer, protoLODModeBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_ProtoLODInfo", protoLODInfoBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_ProtoLODDistancesFlat", protoLODDistancesFlatBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_ProtoKeepFractions", protoKeepFractionsBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_ProtoWidthMultipliers", protoWidthMultipliersBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_ProtoLODBand", protoLODBandBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_ProtoAutoParams", protoAutoParamsBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_ProtoAutoParams2", protoAutoParams2Buffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_ProtoLODBand2", protoLODBand2Buffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_DebugTraceOutputBuffer", debugTraceOutputBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, "_DebugTraceOutputBuffer", debugTraceOutputBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, "_DebugBlotchTraceBuffer", debugBlotchTraceBuffer);
        impostorSolverCompute.SetBuffer(kernelCountDistance, "_DebugChunkTraceBuffer", debugChunkTraceBuffer);
        // Also bound here so the shader compiles cleanly against a single global declaration
        // even though this kernel never writes it.
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_DebugBlotchTraceBuffer", debugBlotchTraceBuffer);
        impostorSolverCompute.SetInt("_DebugTraceProtoIdx", DebugTraceProto);
        // kernelExpand reads WidthMultiplierForLOD too, which indexes via _ProtoLODInfo.
        impostorSolverCompute.SetBuffer(kernelExpand, "_ProtoWidthMultipliers", protoWidthMultipliersBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, "_ProtoKeepFractions", protoKeepFractionsBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, "_ProtoAutoParams", protoAutoParamsBuffer);   // auto thinning in chunk-ring mode
        impostorSolverCompute.SetBuffer(kernelExpand, "_ProtoAutoParams2", protoAutoParams2Buffer); // slopeAlign
        // Referenced by AutoKeepWidth's band path (unused in chunk mode, but Unity requires every
        // buffer a kernel references to be bound):
        impostorSolverCompute.SetBuffer(kernelExpand, "_ProtoLODDistancesFlat", protoLODDistancesFlatBuffer);
        impostorSolverCompute.SetBuffer(kernelExpand, "_ProtoLODBand2", protoLODBand2Buffer);
        impostorSolverCompute.SetBuffer(kernelExpand, "_ProtoLODInfo", protoLODInfoBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, ShaderIDs.ActiveLOD0SliceMap, activeLOD0SliceMap);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, ShaderIDs.ActiveLOD0ResolutionMap, activeLOD0ResolutionMap);
        impostorSolverCompute.SetTexture(kernelGenerateDistance, ShaderIDs.ActiveLOD0HeightmapArray, activeLOD0HeightmapArray);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_BatchList", batchListBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_BatchCounter", batchCounterBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_ProtoMaxLODs", protoMaxLODBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_CellStartPosBuffer", cellStartPosBuffer);
        impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_ChunkWidthRatioBuffer", chunkWidthRatioBuffer);
        if (globalHeightmapArrays != null)
            BindGlobalHeightmapsToKernel(kernelGenerateDistance);

        // Global constants.
        impostorSolverCompute.SetInt(ShaderIDs.BucketCount, bucketCount);
        impostorSolverCompute.SetInt(ShaderIDs.MaxLodsPerBucket, MAX_LODS_PER_BUCKET);
        impostorSolverCompute.SetInt(ShaderIDs.MaxVisibleChunks, ConflictGridDefines.MaxVisibleChunks);
        impostorSolverCompute.SetInt(ShaderIDs.MinX, minX);
        impostorSolverCompute.SetInt(ShaderIDs.NumberOfChunks, numberOfChunks);
        impostorSolverCompute.SetInt(ShaderIDs.MapsPerFace, mapsPerRow);
        impostorSolverCompute.SetInt(ShaderIDs.TotalBlotchCount, globalBlotchBuffer?.count ?? 0);
        impostorSolverCompute.SetVector(ShaderIDs.SphereCenter, new Vector4(sphereCenter.x, sphereCenter.y, sphereCenter.z, 0f));
        impostorSolverCompute.SetFloat(ShaderIDs.SphereRadius, sphereRadius);
        impostorSolverCompute.SetInt("_CubeProjection", CubeProjection.IsEquiAngular ? 1 : 0);
        impostorSolverCompute.SetFloat(ShaderIDs.HalfChunkLinearSize, halfChunkLinearSize);
        impostorSolverCompute.SetInt("_MaxDistanceBatches", maxDistanceBatches);
        
        impostorSolverCompute.SetInt(ShaderIDs.NumBuckets, bucketCount);

        if (globalHeightmapArrays != null)
            BindGlobalHeightmapsToKernel(kernelExpand);
    }

    /// <summary>The density multiplier the GPU applies at a chunk LOD (same table UploadLODConfig
    /// sends). CPU cluster expansion uses LOD 0 so its instance count matches the GPU's.</summary>
    // ---- Prefab bubble ----
    // xyz = centre direction, w = radius² in unit-sphere chord units; w <= 0 = nothing hidden.
    private Vector4 _prefabBubble = new Vector4(0f, 1f, 0f, -1f);

    /// <summary>Called by PrefabBubble every frame: on chunk-LOD0 chunks, instances of bubble
    /// prototypes closer than radiusMeters to centreDir are not drawn (they're prefabs).
    /// radiusMeters <= 0 hides nothing.</summary>
    public void SetPrefabBubble(Vector3 centreDir, float radiusMeters)
    {
        float r = sphereRadius > 0f ? radiusMeters / sphereRadius : 0f;
        _prefabBubble = new Vector4(centreDir.x, centreDir.y, centreDir.z, radiusMeters > 0f ? r * r : -1f);
    }

    public float DensityMultiplierForLOD(int chunkLOD) =>
        PerLODValue(densityMultiplierPerLOD, BlotchExpansionDefines.DefaultDensityMultiplierPerLOD, chunkLOD);

    /// <summary>One rule for CPU and GPU: the inspector array's entry if it has one, otherwise the
    /// default table's entry for that LOD.</summary>
    private static float PerLODValue(float[] custom, float[] defaults, int lod)
    {
        lod = Mathf.Clamp(lod, 0, 7);
        if (custom != null && lod < custom.Length) return custom[lod];
        if (defaults != null && defaults.Length > 0) return defaults[Mathf.Min(lod, defaults.Length - 1)];
        return 1f;
    }

    /// <summary>HLSL 'float x[8]' in a constant buffer puts each element in its own 16-byte register,
    /// and ComputeShader.SetFloats copies raw bytes. So 8 values need 32 floats, value i at [i*4].
    /// Passing the 8 (or, from the inspector, 2) values packed left elements 1-7 reading
    /// uninitialised constant-buffer memory: arbitrary density multipliers per chunk LOD, which is
    /// how a blotch of 23 spruces could expand to thousands.</summary>
    private static float[] PackPerLODForCBuffer(float[] custom, float[] defaults)
    {
        var packed = new float[8 * 4];
        for (int i = 0; i < 8; i++) packed[i * 4] = PerLODValue(custom, defaults, i);
        return packed;
    }

    private void UploadLODConfig()
    {
        // Density multipliers.
        var density = densityMultiplierPerLOD != null && densityMultiplierPerLOD.Length > 0
            ? densityMultiplierPerLOD
            : BlotchExpansionDefines.DefaultDensityMultiplierPerLOD;
        // float[8] in a cbuffer = 16-byte stride: pack (see PackPerLODForCBuffer).
        impostorSolverCompute.SetFloats(ShaderIDs.DensityMultiplierPerLOD,
            PackPerLODForCBuffer(densityMultiplierPerLOD, BlotchExpansionDefines.DefaultDensityMultiplierPerLOD));

        // Width multipliers.
        var width = widthMultiplierPerLOD != null && widthMultiplierPerLOD.Length > 0
            ? widthMultiplierPerLOD
            : BlotchExpansionDefines.DefaultWidthMultiplierPerLOD;
        impostorSolverCompute.SetFloats(ShaderIDs.WidthMultiplierPerLOD,
            PackPerLODForCBuffer(widthMultiplierPerLOD, BlotchExpansionDefines.DefaultWidthMultiplierPerLOD));

        // Wind constants.
        impostorSolverCompute.SetFloat(ShaderIDs.WindSpeed, windSpeed);
        impostorSolverCompute.SetFloat(ShaderIDs.WindFrequency, windFrequency);
        impostorSolverCompute.SetFloat(ShaderIDs.WindStrength, windStrength);
        impostorSolverCompute.SetFloat(ShaderIDs.HorizonMargin, horizonMargin);
    }

    // ===== RESOURCE MANAGEMENT =====

    private void ReleaseBuffers()
    {
        globalBlotchBuffer?.Release();        globalBlotchBuffer = null;
        chunkVisibilityBuffer?.Release();     chunkVisibilityBuffer = null;
        conflictDataBuffer?.Release();        conflictDataBuffer = null;
        instanceOutputBuffer?.Release();      instanceOutputBuffer = null;
        argsBuffer?.Release();                argsBuffer = null;
        visibleChunkListBuffer?.Release();    visibleChunkListBuffer = null;
        visibilityCountBuffer?.Release();     visibilityCountBuffer = null;
        atomicCounters?.Release();            atomicCounters = null;
        cullStatsBuffer?.Release();           cullStatsBuffer = null;
        hizDummyPyramid?.Release();           hizDummyPyramid = null;
        protoBoundsBuffer?.Release();         protoBoundsBuffer = null;
        mixTableBuffer?.Release();            mixTableBuffer = null;
        bucketCullableBuffer?.Release();      bucketCullableBuffer = null;
        ReleaseShadowBuffers();
        bucketLimitsBuffer?.Release();        bucketLimitsBuffer = null;
        bucketMapBuffer?.Release();           bucketMapBuffer = null;
        blotchOffsetBuffer?.Release();        blotchOffsetBuffer = null;
        prototypeScalesBuffer?.Release();     prototypeScalesBuffer = null;
        globalChunkLODBuffer?.Release();      globalChunkLODBuffer = null;
        globalChunkRingBuffer?.Release();     globalChunkRingBuffer = null;
        protoLODRingsBuffer?.Release();       protoLODRingsBuffer = null;
        protoMaxLODBuffer?.Release();         protoMaxLODBuffer = null;
        protoBillboardStartBuffer?.Release(); protoBillboardStartBuffer = null;
        protoFlagsBuffer?.Release();          protoFlagsBuffer = null;
        protoHeightOffsetBuffer?.Release();  protoHeightOffsetBuffer = null;
        protoSizeParamsBuffer?.Release();    protoSizeParamsBuffer = null;
        protoSizeModeBuffer?.Release();     protoSizeModeBuffer = null;
        protoColorParamsBuffer?.Release();  protoColorParamsBuffer = null;
        activeLOD0SliceMap?.Release();      activeLOD0SliceMap = null;
        activeLOD0ResolutionMap?.Release();  activeLOD0ResolutionMap = null;
        if (lod0StagingTexture != null) { Destroy(lod0StagingTexture); lod0StagingTexture = null; }
        protoLODModeBuffer?.Release();      protoLODModeBuffer = null;
        batchListBuffer?.Release();            batchListBuffer = null;
        batchCounterBuffer?.Release();         batchCounterBuffer = null;
        batchDispatchArgsBuffer?.Release();    batchDispatchArgsBuffer = null;
        protoLODInfoBuffer?.Release();         protoLODInfoBuffer = null;
        protoLODDistancesFlatBuffer?.Release();protoLODDistancesFlatBuffer = null;
        protoKeepFractionsBuffer?.Release();   protoKeepFractionsBuffer = null;
        protoWidthMultipliersBuffer?.Release(); protoWidthMultipliersBuffer = null;
        protoLODBandBuffer?.Release();          protoLODBandBuffer = null;
        protoAutoParamsBuffer?.Release();       protoAutoParamsBuffer = null;
        protoAutoParams2Buffer?.Release();      protoAutoParams2Buffer = null;
        protoLODBand2Buffer?.Release();         protoLODBand2Buffer = null;
        debugTraceOutputBuffer?.Release();       debugTraceOutputBuffer = null;
        debugBlotchTraceBuffer?.Release();       debugBlotchTraceBuffer = null;
        debugChunkTraceBuffer?.Release();        debugChunkTraceBuffer = null;
        terrainGridSizeBuffer?.Release();        terrainGridSizeBuffer = null;
        hmDummySlotMap?.Release();               hmDummySlotMap = null;
        cellStartPosBuffer?.Release(); cellStartPosBuffer = null;
        chunkWidthRatioBuffer?.Release(); chunkWidthRatioBuffer = null;
    }

    // ===== HELPERS (stubs — to be wired to ChunkManager data) =====

    // ===== Hi-Z occlusion =====

    private void UploadHiZParams()
    {
        HiZOcclusion.Enabled = hiZMode != HiZMode.Off || HiZOcclusion.ForceBuild;
        HiZOcclusion.Target = GetActiveCamera();
        bool ready = hiZMode != HiZMode.Off && HiZOcclusion.IsFresh
                     && hizDummyPyramid != null && kernelExpand >= 0 && kernelGenerateDistance >= 0;
        _hizActiveMode = ready ? (int)hiZMode : 0;
        impostorSolverCompute.SetInt("_HiZMode", _hizActiveMode);
        impostorSolverCompute.SetInt("_HiZChunkTest", hiZChunkTest ? 1 : 0);
        impostorSolverCompute.SetInt("_HiZStatsBase", Mathf.Max(bucketCount, 1) * 2);
        if (ready)
        {
            impostorSolverCompute.SetMatrix("_HiZViewProj", HiZOcclusion.ViewProj);
            impostorSolverCompute.SetInt("_HiZLevelCount", HiZOcclusion.LevelCount);
            impostorSolverCompute.SetVector("_HiZDepthSize", new Vector4(HiZOcclusion.DepthSize.x, HiZOcclusion.DepthSize.y, 0, 0));
            impostorSolverCompute.SetInt("_HiZReversedZ", SystemInfo.usesReversedZBuffer ? 1 : 0);
        }
        if (hizDummyPyramid == null || kernelExpand < 0 || kernelGenerateDistance < 0) return;
        GraphicsBuffer pyr = ready ? HiZOcclusion.Pyramid : hizDummyPyramid;
        foreach (int k in new[] { kernelExpand, kernelGenerateDistance })
            impostorSolverCompute.SetBuffer(k, "_HiZPyramid", pyr);
        if (kernelVisibility >= 0) impostorSolverCompute.SetBuffer(kernelVisibility, "_HiZPyramid", pyr);   // chunk-level test
    }

    /// <summary>Reads the GPU's heightmap slice requests, hands them to the streamer, clears them.</summary>
    // ===== Baked ground-cover conflicts =====

    [Header("Baked ground-cover conflicts")]
    [Tooltip("Apply the baked rejections (spacing + footprints) on every chunk LOD. Off = only chunk-LOD0 chunks " +
             "at mesh LOD0, exactly where the old runtime conflict grid worked.")]
    [SerializeField] private bool conflictBitsAllLODs = false;
    private bool conflictBakeRunning;
    private int conflictBitsBase = 2;

    private float ChunkSizeMeters => halfChunkLinearSize * 2f;

    private ConflictBake.Layout BakeLayout() => new ConflictBake.Layout
    {
        chunkSize = ChunkSizeMeters, minX = minX, numChunks = numberOfChunks, mapsPerRow = mapsPerRow
    };

    /// <summary>Loads ConflictBits.bytes, checks it against the current blotches + registry and uploads it.
    /// Stale / missing bits are an ERROR (ground cover then spawns without any conflict rejection).</summary>
    private void LoadConflictBits(BlotchData[] blotches)
    {
        conflictDataBuffer?.Release(); conflictDataBuffer = null;
        conflictBitsActive = false;
        conflictBitsBase = 2;
        _cpuConflictRanges = null; _cpuConflictWords = null;

        uint[] ranges = null;
        ulong totalBits = 0;
        string problem = null;
        if (blotches == null || blotches.Length == 0) problem = "no blotches";
        else
        {
            float dm0 = DensityMultiplierForLOD(0);
            ranges = ConflictBake.BuildRanges(blotches, prototypeRegistry, dm0, out totalBits);
            if (totalBits > 0)
            {
                ulong fp = ConflictBake.Fingerprint(blotches, prototypeRegistry, dm0, ChunkSizeMeters);
                uint[] words = ConflictBake.Read(ConflictBake.FilePath, out ulong fileFp, out ulong fileBits, out string err);
                if (words == null) problem = err;
                else if (fileFp != fp || fileBits != totalBits)
                    problem = "STALE: blotches, prototype conflict settings (clear radius, instanceAlways, conflict category, " +
                              "auto thinning, LOD0 keep fraction), the forest mix palette or the LOD0 density multiplier changed since the bake";
                else
                {
                    conflictDataBuffer = new ComputeBuffer(ranges.Length + Mathf.Max(1, words.Length), sizeof(uint));
                    conflictDataBuffer.SetData(ranges, 0, 0, ranges.Length);
                    conflictDataBuffer.SetData(words, 0, ranges.Length, words.Length);
                    conflictBitsBase = ranges.Length;
                    conflictBitsActive = true;
                    _cpuConflictRanges = ranges; _cpuConflictWords = words;
                    ConflictBitsStatus = $"active: {totalBits:N0} candidate instances, {words.Length * 4 / 1048576f:F1} MB";
                }
            }
            else problem = "no ground-cover cluster blotches";
        }

        if (!conflictBitsActive)
        {
            ConflictBitsStatus = "INACTIVE: " + problem;
            if (problem != "no blotches" && problem != "no ground-cover cluster blotches")
                Debug.LogError("[ConflictBits] Conflict bits are NOT applied: " + problem + ". " +
                    "Ground cover spawns without spacing / clearing and objects (rocks, trees, mixes) may overlap until you re-bake: enter play mode and run " +
                    "ImpostorRenderer > 'Bake Conflict Bits' (context menu).");
            conflictDataBuffer = new ComputeBuffer(3, sizeof(uint));
            conflictDataBuffer.SetData(new uint[] { ConflictBake.NoRange, 0u, 0u });
            conflictBitsBase = 2;
        }
        else Debug.Log("[ConflictBits] " + ConflictBitsStatus);
        if (IsInitialized) BindConflictBits();
    }

    private void BindConflictBits()
    {
        if (impostorSolverCompute == null || kernelExpand < 0 || conflictDataBuffer == null) return;
        impostorSolverCompute.SetBuffer(kernelExpand, "_ConflictData", conflictDataBuffer);
        if (kernelGenerateDistance >= 0) impostorSolverCompute.SetBuffer(kernelGenerateDistance, "_ConflictData", conflictDataBuffer);
        impostorSolverCompute.SetInt("_ConflictBitsBase", conflictBitsBase);
        impostorSolverCompute.SetInt("_ConflictBitsMode", !conflictBitsActive ? 0 : (conflictBitsAllLODs ? 2 : 1));
        MarkSolveDirty();
    }

    /// <summary>Bakes ground-cover conflicts for the loaded map (play mode): reads the blotches back from
    /// the GPU (exact runtime order), bakes on worker threads, writes ConflictBits.bytes and applies it.</summary>
    [ContextMenu("Bake Conflict Bits")]
    public void BakeConflictBits()
    {
        if (!Application.isPlaying || globalBlotchBuffer == null) { Debug.LogError("[ConflictBits] Enter play mode first (the bake reads the loaded map)."); return; }
        if (conflictBakeRunning) { Debug.LogWarning("[ConflictBits] A bake is already running."); return; }
        StartCoroutine(BakeConflictBitsRoutine());
    }

    private IEnumerator BakeConflictBitsRoutine()
    {
        conflictBakeRunning = true;
        var blotches = new BlotchData[globalBlotchBuffer.count];
        globalBlotchBuffer.GetData(blotches);
        float dm0 = DensityMultiplierForLOD(0);
        uint[] ranges = ConflictBake.BuildRanges(blotches, prototypeRegistry, dm0, out ulong totalBits);
        ulong fp = ConflictBake.Fingerprint(blotches, prototypeRegistry, dm0, ChunkSizeMeters);
        var layout = BakeLayout();
        var reg = prototypeRegistry;
        float progress = 0f;
        string report = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Debug.Log($"[ConflictBits] Baking {totalBits:N0} candidate instances on {System.Environment.ProcessorCount} threads...");
        float[] protoHeights = ConflictBake.ProtoHeights(reg);   // Mesh.bounds: main thread only
        var task = System.Threading.Tasks.Task.Run(() =>
            ConflictBake.Bake(blotches, reg, dm0, layout, ranges, totalBits, protoHeights, p => progress = p, out report));
        float lastLog = Time.realtimeSinceStartup;
        while (!task.IsCompleted)
        {
            if (Time.realtimeSinceStartup - lastLog > 5f) { lastLog = Time.realtimeSinceStartup; Debug.Log($"[ConflictBits] {progress * 100f:F0}%..."); }
            yield return null;
        }
        conflictBakeRunning = false;
        if (task.IsFaulted || task.IsCanceled) { Debug.LogError("[ConflictBits] Bake failed: " + task.Exception); yield break; }
        ConflictBake.Write(ConflictBake.FilePath, fp, totalBits, task.Result);
        Debug.Log($"[ConflictBits] Baked in {sw.Elapsed.TotalSeconds:F1} s: {report}. Written to {ConflictBake.FilePath}.");
        Debug.LogWarning("[ConflictBits] Prefabs already spawned around the player keep their old placement: re-enter play mode to see the new bits near you.");
        LoadConflictBits(blotches);
    }

    private void RequestHeightmapRequestReadback()
    {
        if (cullStatsBuffer == null || hmStreamer == null || hmReqPending > 2) return;
        hmReqLastTime = Time.unscaledTime;
        hmReqPending++;
        var streamer = hmStreamer;
        AsyncGPUReadback.Request(cullStatsBuffer, hmReqCount * sizeof(uint), hmReqBase * sizeof(uint), req =>
        {
            hmReqPending--;
            if (req.hasError || streamer != hmStreamer) return;
            streamer.OnGpuRequests(req.GetData<uint>());
        });
        // Queued after the readback copy on the GPU timeline, so nothing between is lost.
        cullStatsBuffer.SetData(hmReqZeros, 0, hmReqBase, hmReqCount);
    }

    private void RequestDrawStatsReadback()
    {
        if (atomicCounters == null || buckets == null || drawStatsPending > 3) return;
        drawStatsPending++;
        int nb = bucketCount, sBase = shadowCounterBase, sCount = shadowGroupCount;
        AsyncGPUReadback.Request(atomicCounters, req =>
        {
            drawStatsPending--;
            if (req.hasError || !DrawStatsEnabled || buckets == null) return;
            var d = req.GetData<uint>();
            double inst = 0, verts = 0, sh = 0;
            for (int b = 0; b < nb && 1 + b < d.Length; b++)
            {
                double n = Mathf.Min((int)Mathf.Min(d[1 + b], int.MaxValue), Mathf.Max(buckets[b].instanceCapacity, 0));
                inst += n;
                verts += n * (buckets[b].mesh != null ? buckets[b].mesh.vertexCount : 0);
            }
            for (int g = 0; g < sCount && sBase + g < d.Length; g++) sh += d[sBase + g];
            drawInstSum += inst; drawVertSum += verts; drawShadowInstSum += sh;
            drawStatsSamples++;
        });
    }

    private void RequestHiZStatsReadback()
    {
        if (cullStatsBuffer == null || hizPending > 3) return;
        int nb = Mathf.Max(bucketCount, 1);
        hizPending++;
        AsyncGPUReadback.Request(cullStatsBuffer, nb * 2 * sizeof(uint), nb * 2 * sizeof(uint), req =>
        {
            hizPending--;
            if (req.hasError || hiZMode != HiZMode.CountOnly) return;
            if (hizTestedSum == null || hizTestedSum.Length != nb)
            {
                hizTestedSum = new ulong[nb];
                hizOccludedSum = new ulong[nb];
                hizSamples = 0;
            }
            var d = req.GetData<uint>();
            int n = Mathf.Min(nb, d.Length / 2);
            for (int b = 0; b < n; b++)
            {
                hizTestedSum[b] += d[b * 2];
                hizOccludedSum[b] += d[b * 2 + 1];
            }
            hizSamples++;
        });
    }

    /// <summary>Count mode: logs what Hi-Z would cull, then resets the sums.</summary>
    private void LogHiZStats()
    {
        if (hizSamples == 0 || hizTestedSum == null || buckets == null)
        {
            Debug.Log(HiZOcclusion.IsFresh ? "[HiZ count] waiting for samples..."
                : "[HiZ count] no depth pyramid yet (is the Game view visible?)");
            return;
        }
        int n = Mathf.Min(bucketCount, hizTestedSum.Length);
        double tI = 0, oI = 0, tV = 0, oV = 0, tVc = 0, oVc = 0;
        var lodT = new double[16]; var lodO = new double[16];
        var top = new List<(double occV, int b)>();
        for (int b = 0; b < n; b++)
        {
            double t = hizTestedSum[b], o = hizOccludedSum[b];
            if (t <= 0) continue;
            int verts = buckets[b].mesh != null ? buckets[b].mesh.vertexCount : 0;
            tI += t; oI += o; tV += t * verts; oV += o * verts;
            if (verts >= perInstanceCullMinVertices) { tVc += t * verts; oVc += o * verts; }
            int l = Mathf.Clamp(buckets[b].lod, 0, 15);
            lodT[l] += t * verts; lodO[l] += o * verts;
            top.Add((o * verts, b));
        }
        string Pct(double o, double t) => t > 0 ? (100.0 * o / t).ToString("F1") + "%" : "-";
        double s = hizSamples;
        var sb = new System.Text.StringBuilder();
        sb.Append($"[HiZ count] {hizSamples} frames | in view: {tI / s:N0} instances/frame, {Pct(oI, tI)} occluded | ");
        sb.Append($"vertices: {tV / s:N0}/frame, {Pct(oV, tV)} occluded (cullable meshes: {Pct(oVc, tVc)}) | by LOD (vertex-weighted):");
        for (int l = 0; l < 16; l++)
            if (lodT[l] > 0) sb.Append($" LOD{l} {Pct(lodO[l], lodT[l])} of {lodT[l] / s:N0}");
        top.Sort((a, c) => c.occV.CompareTo(a.occV));
        sb.Append("\n  top occluded (vertices/frame): ");
        for (int i = 0; i < Mathf.Min(5, top.Count); i++)
        {
            int b = top[i].b;
            TryGetBucketInfo(b, out _, out _, out _, out _, out _, out string label);
            sb.Append($"{label} {top[i].occV / s:N0} ({Pct(hizOccludedSum[b], hizTestedSum[b])})  ");
        }
        Debug.Log(sb.ToString());
        System.Array.Clear(hizTestedSum, 0, hizTestedSum.Length);
        System.Array.Clear(hizOccludedSum, 0, hizOccludedSum.Length);
        hizSamples = 0;
    }

    private static Camera GetActiveCamera()
    {
        Camera cam = VisibilitySystem.IsReady ? VisibilitySystem.Instance?.ActiveCamera : null;
        if (cam != null && cam.isActiveAndEnabled) return cam;
        return Camera.main;
    }

        public IEnumerator DebugAllBuckets()
    {
        if (argsBuffer == null || buckets == null) yield break;
        yield return new WaitForEndOfFrame();

        int totalBytes = bucketCount * 5 * sizeof(uint);
        var request = AsyncGPUReadback.Request(argsBuffer, totalBytes, 0, (req) =>
        {
            if (req.hasError) { Debug.LogError("Readback error"); return; }
            var data = req.GetData<uint>();
            
            Debug.Log($"<color=orange>===== ALL BUCKETS REPORT =====</color>");
            for (int i = 0; i < bucketCount; i++)
            {
                int offset = i * 5;
                uint indexCount = data[offset + 0];
                uint instanceCount = data[offset + 1];
                
                int protoIdx = buckets[i].protoIdx;
                int lod = buckets[i].lod;
                string protoName = prototypeRegistry.entries[protoIdx]?.name ?? "Unknown";
                
                Debug.Log($"[Bucket {i}] Proto: {protoIdx} ({protoName}) | LOD: {lod} | IndexCount: {indexCount} | <b>InstanceCount: {instanceCount}</b>");
            }
        });
        while (!request.done) yield return null;
    }

    public IEnumerator DebugBucketMap()
    {
        if (bucketMapBuffer == null) yield break;
        yield return new WaitForEndOfFrame();

        int totalBytes = ConflictGridDefines.MaxBuckets * MAX_LODS_PER_BUCKET * sizeof(uint);
        var request = AsyncGPUReadback.Request(bucketMapBuffer, totalBytes, 0, (req) =>
        {
            if (req.hasError) return;
            var data = req.GetData<uint>();
            
            Debug.Log($"<color=cyan>===== BUCKET MAP REPORT =====</color>");
            for (int pi = 0; pi < prototypeRegistry.entries.Length; pi++)
            {
                if (prototypeRegistry.entries[pi] == null) continue;
                
                for (int lod = 0; lod < MAX_LODS_PER_BUCKET; lod++)
                {
                    uint bucketIdx = data[pi * MAX_LODS_PER_BUCKET + lod];
                    if (bucketIdx != 0xFFFFFFFF)
                    {
                        Debug.Log($"Proto {pi} ({prototypeRegistry.entries[pi].name}) LOD {lod} -> Maps to Bucket {bucketIdx}");
                    }
                }
            }
        });
        while (!request.done) yield return null;
    }

 
    public IEnumerator DebugInstancePositions()
    {
        if (instanceOutputBuffer == null || !IsInitialized) yield break;

        yield return new WaitForEndOfFrame();

        // Read first 5 instances from Bucket 0
        const int instancesToRead = 5;
        int byteSize = instancesToRead * 32; // 32 bytes per instance
        int bucket0ByteOffset = 0; 

        var request = AsyncGPUReadback.Request(instanceOutputBuffer, byteSize, bucket0ByteOffset, (req) =>
        {
            if (req.hasError) { Debug.LogError("Readback error"); return; }

            var data = req.GetData<uint>();
            for (int i = 0; i < instancesToRead; i++)
            {
                int offset = i * 8; // 32 bytes / 4 = 8 uints per instance

                float x = System.BitConverter.Int32BitsToSingle((int)data[offset + 0]);
                float y = System.BitConverter.Int32BitsToSingle((int)data[offset + 1]);
                float z = System.BitConverter.Int32BitsToSingle((int)data[offset + 2]);
                
                uint protoAndLod = data[offset + 4];
                uint seed = data[offset + 5];

                Debug.Log($"<color=green>[GPU Debug] Bucket 0 Instance {i}: WorldPos ({x:F2}, {y:F2}, {z:F2}) | Proto/Lod: {protoAndLod}</color>");
            }
        });

        while (!request.done) yield return null;
        
        // Also check the counters
        if (atomicCounters != null)
        {
            var counterReq = AsyncGPUReadback.Request(atomicCounters, sizeof(uint) * 5, 0, (req) =>
            {
                if (req.hasError) return;
                var data = req.GetData<uint>();
                Debug.Log($"<color=yellow>[GPU Debug] Total Instances: {data[0]} | Bucket 0: {data[1]} | Bucket 1: {data[2]}</color>");
            });
            while (!counterReq.done) yield return null;
        }
    }

    public IEnumerator DebugCounters()
    {
        if (atomicCounters == null) yield break;

        yield return new WaitForEndOfFrame();

        // Read standard counters (Total, B0, B1)
        var request = AsyncGPUReadback.Request(atomicCounters, sizeof(uint) * 5, 0, (req) =>
        {
            if (req.hasError) { Debug.LogError("Counter Readback error"); return; }
            var data = req.GetData<uint>();
            Debug.Log($"<color=yellow>[GPU Debug] Total: {data[0]} | B0: {data[1]} | B1: {data[2]}</color>");
        });
        while (!request.done) yield return null;

        // Read debug counters at index 4000
        var debugReq = AsyncGPUReadback.Request(atomicCounters, sizeof(uint) * 4, 4000 * 4, (req) =>
        {
            if (req.hasError) { Debug.LogError("Debug Counter Readback error"); return; }
            var data = req.GetData<uint>();
            Debug.Log($"<color=cyan>[GPU Debug] Blotches Processed: {data[0]} | Passed LOD: {data[1]} | Valid Bucket: {data[2]} | Won Claim: {data[3]}</color>");
        });
        while (!debugReq.done) yield return null;
    }

    public IEnumerator DebugVisibilityAndBlotches()
    {
        if (visibilityCountBuffer == null || globalBlotchBuffer == null)
        {
            Debug.LogWarning("Buffers not ready.");
            yield break;
        }

        yield return new WaitForEndOfFrame();

        // 1. Read how many chunks passed visibility
        var visRequest = AsyncGPUReadback.Request(visibilityCountBuffer, sizeof(uint), 0, (req) =>
        {
            if (req.hasError) return;
            uint visibleChunks = req.GetData<uint>()[0];
            Debug.Log($"<color=cyan>[GPU Debug] Visible Chunks count: {visibleChunks}</color>");
        });
        while (!visRequest.done) yield return null;

        // 2. Read the first 5 visible chunks
        if (visibleChunkListBuffer != null)
        {
            var chunkRequest = AsyncGPUReadback.Request(visibleChunkListBuffer, sizeof(uint) * 5, 0, (req) =>
            {
                if (req.hasError) return;
                var data = req.GetData<uint>();
                Debug.Log($"[GPU Debug] First 5 visible chunks packed: {data[0]}, {data[1]}, {data[2]}, {data[3]}, {data[4]}");
            });
            while (!chunkRequest.done) yield return null;
        }

        // 3. Read the first 5 blotches from the GlobalBlotchBuffer
        if (globalBlotchBuffer != null)
        {
            // BlotchData is 16 bytes (4 uints)
            var blotchRequest = AsyncGPUReadback.Request(globalBlotchBuffer, 20 * 5, 0, (req) =>
            {
                if (req.hasError) return;
                var data = req.GetData<uint>();
                for (int i = 0; i < 5; i++)
                {
                    int offset = i * 5; // BlotchData is 20 bytes (5 uints)
                    int chunkPacked = (int)data[offset + 0];
                    uint packedMeta = data[offset + 1];
                    
                    // Extract face and prototype just to see what it is
                    uint face = packedMeta & (uint)BlotchData.FaceMask;
                    uint proto = (packedMeta >> BlotchData.IndexShift) & BlotchData.IndexMask;

                    Debug.Log($"[GPU Debug] Blotch {i}: chunkPacked={chunkPacked} | Face={face} | Proto={proto}");
                }
            });
            while (!blotchRequest.done) yield return null;
        }
    }

    public IEnumerator DebugArgsBuffer()
    {
        if (argsBuffer == null) yield break;
        yield return new WaitForEndOfFrame();

        // Args buffer is 5 uints per bucket: indexCount, instanceCount, startIndex, baseVertex, startInstance
        uint[] args = new uint[5];
        // Read the first bucket (bucket 0)
        var request = AsyncGPUReadback.Request(argsBuffer, sizeof(uint) * 5, 20, (req) =>
        {
            if (req.hasError) return;
            var data = req.GetData<uint>();
            for (int i = 0; i < 5; i++) args[i] = data[i];

            Debug.Log($"<color=orange>[GPU Debug] Args Buffer (Bucket this bucket):</color>");
            Debug.Log($"  Index Count: {args[0]}");
            Debug.Log($"  <b>Instance Count: {args[1]}</b>"); // THIS IS THE CRITICAL ONE
            Debug.Log($"  Start Index: {args[2]}");
            Debug.Log($"  Base Vertex: {args[3]}");
            Debug.Log($"  Start Instance: {args[4]}");
        });
        while (!request.done) yield return null;
    }

    public IEnumerator DebugSpecificBucket(int bucketIndex)
    {
        if (instanceOutputBuffer == null || !IsInitialized) yield break;

        yield return new WaitForEndOfFrame();

        const int instancesToRead = 5;
        int byteSize = instancesToRead * 32; // 32 bytes per instance
        int bucketByteOffset = buckets[bucketIndex].instanceOffset * 32; // per-bucket prefix-sum offset

        var request = AsyncGPUReadback.Request(instanceOutputBuffer, byteSize, bucketByteOffset, (req) =>
        {
            if (req.hasError) { Debug.LogError("Readback error"); return; }

            var data = req.GetData<uint>();
            for (int i = 0; i < instancesToRead; i++)
            {
                int offset = i * 8; // 32 bytes / 4 = 8 uints per instance

                float x = System.BitConverter.Int32BitsToSingle((int)data[offset + 0]);
                float y = System.BitConverter.Int32BitsToSingle((int)data[offset + 1]);
                float z = System.BitConverter.Int32BitsToSingle((int)data[offset + 2]);
                
                uint protoAndLod = data[offset + 4];

                // Calculate the exact height above the sphere surface!
                Vector3 worldPos = new Vector3(x, y, z);
                float altitude = Vector3.Distance(worldPos, sphereCenter) - sphereRadius;

                Debug.Log($"<color=green>[GPU Debug] Bucket {bucketIndex} Instance {i}: WorldPos ({x:F2}, {y:F2}, {z:F2}) | Altitude: {altitude:F2}m</color>");
            }
        });

        while (!request.done) yield return null;
    }

    // Peak instance demand per bucket across the session. Walk the whole map, then dump this to
    // find which prototypes/LODs are near or over capacity — a single-frame sample misses the
    // worst spot unless you happen to be standing in it.
    private uint[] _bucketPeakDemand;

    [Header("Scale Debug")]
    [Tooltip("Turns the GPU debug traces + scale readback on for Debug Scale Proto Index. Costs GPU time " +
             "(every instance of that prototype writes one shared trace slot) and disables the static-camera gate.")]
    [SerializeField] private bool debugTraceEnabled = false;
    [Tooltip("Prototype index to inspect with the instance scale readback (only while Debug Trace Enabled). " +
             "Reads the FIRST instance of that prototype's largest-count bucket.")]
    [SerializeField] private int debugScaleProtoIndex = 25;
    /// <summary>Prototype traced on the GPU, or -1 when tracing is off.</summary>
    private int DebugTraceProto => debugTraceEnabled ? debugScaleProtoIndex : -1;
    private float _lastScaleDebugTime;

    /// <summary>
    /// Reads back one real instance for a chosen prototype and reports its final scale factors.
    /// Targets that prototype's own bucket — reading slot 0 blindly is useless because slot 0
    /// belongs to bucket 0, whose region is only written if that particular prototype has
    /// instances nearby (otherwise it reads as all zeros and tells you nothing).
    /// </summary>
    private void DebugInstanceScale()
    {
        if (impostorSolverCompute != null) impostorSolverCompute.SetInt("_DebugTraceProtoIdx", DebugTraceProto);   // live toggle
        if (DebugTraceProto < 0 || buckets == null || instanceOutputBuffer == null) return;
        if (Time.time - _lastScaleDebugTime < 1f) return;
        _lastScaleDebugTime = Time.time;

        // Keep the shader's copy in sync with live Inspector edits — the value set at init
        // won't reflect changes made while playing otherwise.
        if (impostorSolverCompute != null)
            impostorSolverCompute.SetInt("_DebugTraceProtoIdx", debugScaleProtoIndex);

        if (debugTraceOutputBuffer != null)
        {
            AsyncGPUReadback.Request(debugTraceOutputBuffer, (treq) =>
            {
                if (treq.hasError) return;
                var td = treq.GetData<uint>();
                if (td.Length < 12) return; // 3 slots * 4 uints

                for (int slot = 0; slot < 3; slot++)
                {
                    int o = slot * 4;
                    if (td[o] == 0 && td[o + 1] == 0 && td[o + 2] == 0 && td[o + 3] == 0) continue; // never written

                    float instDist = System.BitConverter.Int32BitsToSingle((int)td[o + 0]);
                    float coarseAlt = System.BitConverter.Int32BitsToSingle((int)td[o + 1]);
                    bool survived = td[o + 2] != 0;
                    uint distBandLOD = td[o + 3];
                    /*Debug.Log($"[DistTrace] proto={debugScaleProtoIndex} inst={slot}: instDist={instDist:F2} " +
                        $"coarseAlt={coarseAlt:F2} survived={survived} distBandLOD={distBandLOD}");*/

                    // Same physical slot, written by kernelExpand's chunk-LOD bucket lookup with
                    // RAW uint semantics instead — printed separately since DistTrace's read above
                    // would bit-cast these as floats and show nonsense. For a non-distance-mode
                    // prototype only THIS interpretation is meaningful (kernelGenerateDistance
                    // never runs for it, so DistTrace's own line above will be garbage/stale).
                    uint bucketIdx = td[o + 2];
                    string bucketNote = bucketIdx == 0xFFFFFFFFu ? " <<< NO BUCKET (0xFFFFFFFF) — this LOD was never created" : "";
                    /*Debug.Log($"[ChunkLODTrace] proto={debugScaleProtoIndex}: chunkLOD={td[o + 0]} " +
                        $"selectedLOD={td[o + 1]} bucketIdx={bucketIdx}{bucketNote} protoMaxLOD={td[o + 3]}");*/
                }
            });
        }

        if (debugBlotchTraceBuffer != null)
        {
            AsyncGPUReadback.Request(debugBlotchTraceBuffer, (breq) =>
            {
                if (breq.hasError) return;
                var bd = breq.GetData<uint>();
                if (bd.Length < 8) return; // 2 slots * 4 uints

                if (bd[0] == 0 && bd[1] == 0 && bd[2] == 0 && bd[3] == 0)
                {
                    /*Debug.Log($"[BlotchTrace] proto={debugScaleProtoIndex}: NEVER WRITTEN this frame — " +
                        "no thread in CSCountDistanceBlotches reached the trace line for this prototype " +
                        "(chunk not visible, blotch range empty, or LOD mode routed elsewhere).");*/
                    return;
                }

                float centerDist = System.BitConverter.Int32BitsToSingle((int)bd[0]);
                float radius = System.BitConverter.Int32BitsToSingle((int)bd[1]);
                float maxLODDist = System.BitConverter.Int32BitsToSingle((int)bd[2]);
                bool blotchInRange = bd[3] != 0;

                float boundCenterAlt = System.BitConverter.Int32BitsToSingle((int)bd[4]);
                float eyeX = System.BitConverter.Int32BitsToSingle((int)bd[5]);
                float eyeY = System.BitConverter.Int32BitsToSingle((int)bd[6]);
                float eyeZ = System.BitConverter.Int32BitsToSingle((int)bd[7]);

                Debug.Log($"[BlotchTrace] proto={debugScaleProtoIndex}: centerDist={centerDist:F2} radius={radius:F2} " +
                    $"maxLODDist={maxLODDist:F2} blotchInRange={blotchInRange} " +
                    $"boundCenterAlt={boundCenterAlt:F2} eyePos=({eyeX:F1},{eyeY:F1},{eyeZ:F1})" +
                    (float.IsNaN(centerDist) || float.IsInfinity(centerDist) ? "   <<< centerDist NOT FINITE" : ""));
            });
        }

        if (debugChunkTraceBuffer != null)
        {
            AsyncGPUReadback.Request(debugChunkTraceBuffer, (creq) =>
            {
                if (creq.hasError) return;
                var cd = creq.GetData<uint>();
                if (cd.Length < 8) return;

                if (cd[0] == 0 && cd[1] == 0 && cd[2] == 0 && cd[3] == 0)
                {
                    Debug.Log("[ChunkTrace] NEVER WRITTEN — CSCountDistanceBlotches dispatched zero threads " +
                        "that reached the chunk-level trace, meaning _VisibilityCount[0] was 0 or every " +
                        "storageSlot in _VisibleChunkList was 0xFFFFFFFF this frame.");
                    return;
                }

                float chunkCenterDist = System.BitConverter.Int32BitsToSingle((int)cd[0]);
                uint storageSlot = cd[1];
                uint chunkLOD = cd[2];
                uint blotchCount = cd[3];
                uint blotchStart = cd[4];
                float boundCenterAlt = System.BitConverter.Int32BitsToSingle((int)cd[5]);

                /*Debug.Log($"[ChunkTrace] CLOSEST chunk to eye: dist={chunkCenterDist:F2} storageSlot={storageSlot} " +
                    $"chunkLOD={chunkLOD}{(chunkLOD == 255 ? " <<< SKIP SENTINEL" : "")} " +
                    $"blotchRange=[{blotchStart}, count={blotchCount}]{(blotchCount == 0 ? " <<< EMPTY — no blotches of ANY prototype in this chunk" : "")} " +
                    $"boundCenterAlt={boundCenterAlt:F2}");*/

                Vector3 knownTomatoPosition = new Vector3(-4006.0061f, 7126.51563f, 21.7850056f);
                uint lod = ChunkManager.Instance.DebugGetChunkLODForPosition(knownTomatoPosition);
                /*Debug.Log($"[CpuChunkLOD] = {lod}{(lod == 255 ? " <<< NEVER CREATED" : "")}");*/

            });
        }

        // Find a bucket belonging to this prototype.
        int targetBucket = -1;
        for (int b = 0; b < bucketCount; b++)
        {
            if (buckets[b].protoIdx == debugScaleProtoIndex) { targetBucket = b; break; }
        }
        if (targetBucket < 0)
        {
            Debug.LogWarning($"[ScaleDebug] No bucket found for prototype {debugScaleProtoIndex}.");
            return;
        }

        int byteOffset = buckets[targetBucket].instanceOffset * INSTANCE_STRIDE;
        int lod = buckets[targetBucket].lod;

        AsyncGPUReadback.Request(instanceOutputBuffer, INSTANCE_STRIDE, byteOffset, (req) =>
        {
            if (req.hasError) { Debug.LogError("[ScaleDebug] Readback error."); return; }
            var d = req.GetData<uint>();
            if (d.Length < 6) return;

            // InstanceData (24 B): worldPos(3f), packedMeta(u), packedScales(f16 height | f16 width << 16), packedUp(u)
            float px = System.BitConverter.Int32BitsToSingle((int)d[0]);
            float py = System.BitConverter.Int32BitsToSingle((int)d[1]);
            float pz = System.BitConverter.Int32BitsToSingle((int)d[2]);
            uint packedMeta = d[3];
            float hScale = Mathf.HalfToFloat((ushort)(d[4] & 0xFFFFu));
            float wScale = Mathf.HalfToFloat((ushort)(d[4] >> 16));

            uint protoFromMeta = packedMeta & 0xFFFu;
            bool allZero = (d[0] | d[1] | d[2] | d[3] | d[4]) == 0u;

            if (allZero)
            {
                /*Debug.Log($"[ScaleDebug] proto={debugScaleProtoIndex} bucket={targetBucket} LOD{lod}: " +
                    "slot empty this frame (no instances emitted here) — move closer or pick another prototype.");
                return;*/
            }

           /* Debug.Log($"[ScaleDebug] proto={debugScaleProtoIndex} (meta says {protoFromMeta}) bucket={targetBucket} LOD{lod}: " +
                $"pos=({px:F1},{py:F1},{pz:F1}) heightScale={hScale:F4} widthScale={wScale:F4}" +
                (Mathf.Abs(hScale) > 100f || Mathf.Abs(wScale) > 100f || hScale <= 0f || wScale <= 0f
                    ? "   <<< OUT OF SANE RANGE" : ""));*/

            // The instance data is correct — but that only means it was WRITTEN. Whether it's
            // DRAWN depends on the indirect args for this bucket, and on the prototype base
            // scale the shader multiplies in. Read both: an instanceCount of 0 means the draw
            // call renders nothing regardless of buffer contents, and a zero baseScale collapses
            // the geometry to a point while position/scale factors still look perfect.
            var b = buckets[targetBucket];
            AsyncGPUReadback.Request(argsBuffer, 5 * sizeof(uint), b.argsBufferOffset, (areq) =>
            {
                if (areq.hasError) { Debug.LogError("[ScaleDebug] Args readback error."); return; }
                var a = areq.GetData<uint>();
                if (a.Length < 5) return;

                string flag = a[1] == 0 ? "   <<< instanceCount is ZERO — nothing will be drawn" : "";
                /*Debug.Log($"[ScaleDebug] bucket={targetBucket} ARGS: indexCount={a[0]} instanceCount={a[1]} " +
                    $"startIndex={a[2]} baseVertex={a[3]} startInstance={a[4]}" +
                    $"  (expected indexCount={b.indexCount}, startIndex={b.startIndex}, baseVertex={b.baseVertex}, " +
                    $"submesh={b.submeshIndex}, capacity={b.instanceCapacity}, offset={b.instanceOffset}){flag}");*/
            });

            AsyncGPUReadback.Request(prototypeScalesBuffer, sizeof(float) * 3, debugScaleProtoIndex * sizeof(float) * 3, (sreq) =>
            {
                if (sreq.hasError) return;
                var sc = sreq.GetData<uint>();
                if (sc.Length < 3) return;
                float sx = System.BitConverter.Int32BitsToSingle((int)sc[0]);
                float sy = System.BitConverter.Int32BitsToSingle((int)sc[1]);
                float sz = System.BitConverter.Int32BitsToSingle((int)sc[2]);
                string zflag = (sx == 0f || sy == 0f || sz == 0f) ? "   <<< ZERO base scale — geometry collapses to a point" : "";
                //Debug.Log($"[ScaleDebug] proto={debugScaleProtoIndex} baseScale=({sx:F4},{sy:F4},{sz:F4}) " +
                    //$"-> finalScale=({sx * wScale:F4},{sy * hScale:F4},{sz * wScale:F4}){zflag}");
            });
        });
    }

    private void CheckBucketOverflow()
    {
        if (atomicCounters == null || bucketCount <= 0 || buckets == null) return;

        AsyncGPUReadback.Request(atomicCounters, (req) =>
        {
            if (req.hasError) return;
            var data = req.GetData<uint>();

            if (_bucketPeakDemand == null || _bucketPeakDemand.Length != bucketCount)
                _bucketPeakDemand = new uint[bucketCount];

            ulong total = 0;
            int overGroups = 0; string worstLine = null; float worstRatio = 1f;
            for (int b = 0; b < bucketCount; b++)
            {
                int idx = 1 + b;
                if (idx >= data.Length) break;

                uint wanted = data[idx];
                total += wanted;
                if (wanted > _bucketPeakDemand[b]) _bucketPeakDemand[b] = wanted;

                int cap = buckets[b].instanceCapacity;
                if (cap > 0 && wanted > cap && (b == 0 || buckets[b - 1].instanceGroupId != buckets[b].instanceGroupId))
                {
                    overGroups++;
                    float ratio = (float)wanted / cap;
                    if (ratio > worstRatio) { worstRatio = ratio; worstLine = $"{BucketLabel(b)} {wanted}/{cap}"; }
                }
                if (cap <= 0 || QuietOverflowLogging || !bucketCapacityLogs) continue;

                if (wanted > cap)
                {
                    Debug.LogWarning($"[ImpostorRenderer] Bucket {b} OVERFLOW: wanted {wanted}, cap {cap}, " +
                        $"dropped {wanted - cap} ({BucketLabel(b)}, mesh={SafeName(buckets[b].mesh)}). " +
                        $"Dropped instances vary per frame → strobing.");
                }
                else if (wanted > cap * 0.5f)
                {
                    // Early warning while authoring: this spot is close to the ceiling, so a
                    // slightly denser area elsewhere would start strobing.
                    Debug.Log($"[ImpostorRenderer] Bucket {b} at {(wanted * 100f / cap):F0}% capacity " +
                        $"({wanted}/{cap}, {BucketLabel(b)}, mesh={SafeName(buckets[b].mesh)}).");
                }
            }
            LastTotalDemand = total;
            DemandReadbackCount++;
            // One summary line even with per-bucket lines off: overflow = instances dropped in a
            // view-dependent pattern (the same trees vanish at the same camera pose).
            if (overGroups > 0 && !QuietOverflowLogging && Time.unscaledTime >= _nextOverflowSummary)
            {
                _nextOverflowSummary = Time.unscaledTime + 10f;
                Debug.LogWarning($"[ImpostorRenderer] {overGroups} bucket(s) OVERFLOWING right now (worst: {worstLine}) — instances are being dropped. " +
                                 "Re-run the capacity survey (CapacitySurveyAutopilot, RaiseOnly) over the new content, or turn on " +
                                 "bucketCapacityLogs for per-bucket lines.");
            }
        });

        // Distance-mode batch-list overflow. CSCountDistanceBlotches InterlockedAdds every blotch's
        // batch count into _BatchCounter but only writes batches below MAX_DISTANCE_BATCHES; the
        // rest are dropped with no other trace. Whole BLOTCHES vanish (in dispatch order, so it can
        // change frame to frame), which looks like grass bunched into isolated circular clumps.
        if (batchCounterBuffer != null)
        {
            AsyncGPUReadback.Request(batchCounterBuffer, (breq) =>
            {
                if (breq.hasError) return;
                var bdata = breq.GetData<uint>();
                if (bdata.Length == 0) return;
                uint wantedBatches = bdata[0];
                LastWantedDistanceBatches = wantedBatches;
                if (wantedBatches > PeakWantedDistanceBatches) PeakWantedDistanceBatches = wantedBatches;
                if (wantedBatches > maxDistanceBatches)
                    Debug.LogWarning($"[ImpostorRenderer] DISTANCE BATCH LIST OVERFLOW: wanted {wantedBatches} batches, " +
                        $"cap {maxDistanceBatches} — {wantedBatches - maxDistanceBatches} batch(es) of " +
                        $"{BATCH_SIZE} instances dropped (whole blotches, appear as missing patches / clumps). " +
                        "Lower far-band lodKeepFractions, shorten the last lodDistancesVariable entry, or raise MAX_DISTANCE_BATCHES.");
                else if (wantedBatches > maxDistanceBatches * 0.8f)
                    Debug.Log($"[ImpostorRenderer] Distance batch list at {(wantedBatches * 100f / maxDistanceBatches):F0}% " +
                        $"({wantedBatches}/{maxDistanceBatches}).");
            });
        }

        // Visible-chunk-list overflow. Same InterlockedAdd-then-drop pattern as the bucket
        // overflow above, but for _VisibilityCount/_VisibleChunkList — chunk-level visibility,
        // upstream of everything else in this pipeline. If the true number of frustum-visible
        // chunks exceeds ConflictGridDefines.MaxVisibleChunks, InterlockedAdd's nondeterministic
        // thread order means a DIFFERENT random subset of chunks wins a slot each frame — a
        // chunk can drop in and out of the visible list purely because of which OTHER chunks won
        // the race that frame, not because its own visibility genuinely changed. This looks
        // exactly like "content flickers depending on camera angle while standing still", since
        // panning the camera changes which chunks get tested and in what order threads reach the
        // InterlockedAdd — nothing to do with any one prototype's density or poly count.
        if (visibilityCountBuffer != null)
        {
            AsyncGPUReadback.Request(visibilityCountBuffer, (vreq) =>
            {
                if (vreq.hasError) return;
                var vdata = vreq.GetData<uint>();
                if (vdata.Length == 0) return;

                uint wantedChunks = vdata[0];
                int cap = ConflictGridDefines.MaxVisibleChunks;
                if (wantedChunks > cap)
                {
                    Debug.LogWarning($"[ImpostorRenderer] VISIBLE CHUNK LIST OVERFLOW: wanted {wantedChunks} chunks, " +
                        $"cap {cap} — {wantedChunks - cap} chunk(s) randomly dropped EACH FRAME. Foliage in the " +
                        "dropped chunks flickers in/out based on which OTHER chunks win the race, which can look " +
                        "like it's tied to camera angle even while standing still. This affects EVERY prototype " +
                        "in the dropped chunks, not just one — raise ConflictGridDefines.MaxVisibleChunks.");
                }
                else if (wantedChunks > cap * 0.8f)
                {
                    Debug.Log($"[ImpostorRenderer] Visible chunk list at {(wantedChunks * 100f / cap):F0}% " +
                        $"({wantedChunks}/{cap}).");
                }
            });
        }
    }

    /// <summary>Dumps peak demand per bucket for the whole session. Call after walking the map.</summary>
    [ContextMenu("Dump Bucket Peak Demand")]
    public void DumpBucketPeakDemand()
    {
        if (_bucketPeakDemand == null || buckets == null)
        {
            Debug.LogWarning("[ImpostorRenderer] No peak data yet — enable logBucketOverflow and move around first.");
            return;
        }

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("[ImpostorRenderer] Peak instance demand per bucket (session high-water marks):");

        // Sort by how close each got to its ceiling — the ones needing authoring attention first.
        var order = new List<int>();
        for (int b = 0; b < bucketCount; b++) order.Add(b);
        order.Sort((x, y) =>
        {
            float rx = buckets[x].instanceCapacity > 0 ? (float)_bucketPeakDemand[x] / buckets[x].instanceCapacity : 0f;
            float ry = buckets[y].instanceCapacity > 0 ? (float)_bucketPeakDemand[y] / buckets[y].instanceCapacity : 0f;
            return ry.CompareTo(rx);
        });

        foreach (int b in order)
        {
            int cap = buckets[b].instanceCapacity;
            uint peak = _bucketPeakDemand[b];
            if (peak == 0) continue; // never rendered — nothing to report

            float pct = cap > 0 ? peak * 100f / cap : 0f;
            string flag = peak > cap ? "  ** OVERFLOWED **" : (pct > 80f ? "  (near limit)" : "");
            sb.AppendLine($"  bucket {b} {BucketLabel(b)} {SafeName(buckets[b].mesh)}: " +
                $"peak {peak}/{cap} ({pct:F0}%){flag}");
        }
        Debug.Log(sb.ToString());
    }


    void Update()
    {
#if UNITY_EDITOR
        // Debug dumps (editor only; legacy Input). Not compiled into builds.
        if (Input.GetKeyDown(KeyCode.P))
        {
            StartCoroutine(DebugInstancePositions());
            StartCoroutine(DebugArgsBuffer());
            StartCoroutine(DebugCounters());
            StartCoroutine(DebugVisibilityAndBlotches());
        }
        if (Input.GetKeyDown(KeyCode.O))
        {
            StartCoroutine(DebugAllBuckets());
            StartCoroutine(DebugBucketMap());
        }
        
        // ADD THIS
        if (Input.GetKeyDown(KeyCode.I))
        {
            // 37 is the bucket index for Grass0 LOD0 from your previous debug report
            StartCoroutine(DebugSpecificBucket(37)); 
        }
#endif
        // (The per-frame 'slice pool EXHAUSTED' warning lived here: a stack-traced log every frame
        //  while full. Pool state is now logged when it changes, in SetActiveLOD0Heightmap.)
    }

    

}


// =========================================================================
// CHUNK VISIBILITY DATA — uploaded to GPU for the visibility pass.
//
// Mirrors the CPU-side VisibilitySystem's per-chunk arrays.
// One entry per storage slot: (packed × 6 faces + face).
// =========================================================================

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1)]
public struct ChunkVisibilityData
{
    public float centerDirX;
    public float centerDirY;
    public float centerDirZ;
    public float cosThetaC;
    public float sinThetaC;
    public float boundCenterAlt;
    public float boundHalfH;
    public int chunkPacked;
    public const int Stride = 32; // 7 floats + 1 int = 32 bytes
}

// =========================================================================
// SHADER ID CONSTANTS — centralised string-to-id mapping.
// =========================================================================

public static class ShaderIDs
{
    // Buffers
    public static readonly int ChunkVisibilityBuffer = Shader.PropertyToID("_ChunkVisibilityBuffer");
    public static readonly int VisibleChunkList = Shader.PropertyToID("_VisibleChunkList");
    public static readonly int GlobalBlotchBuffer = Shader.PropertyToID("_GlobalBlotchBuffer");
    public static readonly int ConflictGridArena = Shader.PropertyToID("_ConflictGridArena");
    public static readonly int InstanceOutputBuffer = Shader.PropertyToID("_InstanceOutputBuffer");
    public static readonly int ArgsBuffer = Shader.PropertyToID("_ArgsBuffer");
    public static readonly int GlobalChunkLODBuffer = Shader.PropertyToID("_GlobalChunkLODBuffer");
    public static readonly int AtomicCounters = Shader.PropertyToID("_AtomicCounters");
    public static readonly int BucketLimits = Shader.PropertyToID("_BucketLimits");
    // New buffer IDs
    public static readonly int BucketMapBuffer = Shader.PropertyToID("_BucketMap");
    public static readonly int ProtoFlagsBuffer = Shader.PropertyToID("_ProtoFlags");
    public static readonly int PrefabBubble = Shader.PropertyToID("_PrefabBubble");
    public static readonly int VisibilityCount = Shader.PropertyToID("_VisibilityCount");
    public static readonly int ProtoHeightOffsetBuffer = Shader.PropertyToID("_ProtoHeightOffsetBuffer");
    public static readonly int ProtoSizeParamsBuffer = Shader.PropertyToID("_ProtoSizeParamsBuffer");
    public static readonly int ProtoSizeModeBuffer = Shader.PropertyToID("_ProtoSizeModeBuffer");
    public static readonly int ProtoColorParamsBuffer = Shader.PropertyToID("_ProtoColorParamsBuffer");

    // Per-frame constants
    public static readonly int FrustumPlanes = Shader.PropertyToID("_FrustumPlanes");
    public static readonly int CameraPos = Shader.PropertyToID("_CameraPos");
    public static readonly int PlayerAltitude = Shader.PropertyToID("_PlayerAltitude");
    public static readonly int SphereCenter = Shader.PropertyToID("_SphereCenter");
    public static readonly int SphereRadius = Shader.PropertyToID("_SphereRadius");

    // LOD config
    public static readonly int DensityMultiplierPerLOD = Shader.PropertyToID("_DensityMultiplierPerLOD");
    public static readonly int WidthMultiplierPerLOD = Shader.PropertyToID("_WidthMultiplierPerLOD");
    public static readonly int WindSpeed = Shader.PropertyToID("_WindSpeed");
    public static readonly int WindFrequency = Shader.PropertyToID("_WindFrequency");
    public static readonly int WindStrength = Shader.PropertyToID("_WindStrength");
    public static readonly int HorizonMargin = Shader.PropertyToID("_HorizonMargin");
    public static readonly int ActiveLOD0SliceMap = Shader.PropertyToID("_ActiveLOD0SliceMap");
    public static readonly int ActiveLOD0ResolutionMap = Shader.PropertyToID("_ActiveLOD0ResolutionMap");
    public static readonly int ActiveLOD0HeightmapArray = Shader.PropertyToID("_ActiveLOD0HeightmapArray");
    public static readonly int ProtoLODModeBuffer      = Shader.PropertyToID("_ProtoLODModeBuffer");
    public static readonly int GlobalChunkRingBuffer   = Shader.PropertyToID("_GlobalChunkRingBuffer");
    public static readonly int ProtoLODRings           = Shader.PropertyToID("_ProtoLODRings");

    // Counts
    public static readonly int BucketCount = Shader.PropertyToID("_BucketCount");
    public static readonly int MaxLodsPerBucket = Shader.PropertyToID("_MaxLodsPerBucket");
    public static readonly int MaxVisibleChunks = Shader.PropertyToID("_MaxVisibleChunks");
    public static readonly int ArenaUints = Shader.PropertyToID("_ArenaUints");
    public static readonly int SlabHeaderUints = Shader.PropertyToID("_SlabHeaderUints");
    public static readonly int CellsPerUint = Shader.PropertyToID("_CellsPerUint");
    // New constant IDs
    public static readonly int TimeMS = Shader.PropertyToID("_TimeMS");
    public static readonly int TotalBlotchCount = Shader.PropertyToID("_TotalBlotchCount");
    public static readonly int SlabStride = Shader.PropertyToID("_SlabStride");

    public static readonly int ConflictGridResolution = Shader.PropertyToID("_ConflictGridResolution");
    public static readonly int NumBuckets = Shader.PropertyToID("_NumBuckets");
    public static readonly int HalfChunkLinearSize = Shader.PropertyToID("_HalfChunkLinearSize");
    public static readonly int MinX = Shader.PropertyToID("_MinX");
    public static readonly int NumberOfChunks = Shader.PropertyToID("_NumberOfChunks");
    public static readonly int MapsPerFace = Shader.PropertyToID("_MapsPerFace");
    public static readonly int BlotchOffsetBuffer = Shader.PropertyToID("_BlotchOffsetBuffer");
}
