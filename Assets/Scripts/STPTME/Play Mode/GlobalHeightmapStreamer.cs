using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Streams the two finest global heightmap levels (LOD1, LOD2) through small GPU slot pools
/// instead of keeping the whole planet resident (LOD1 alone was 432 MB: 1024² x 216 slices, R16).
/// Only chunks near the player are at chunk LOD 0-2, so a handful of slices is enough; LOD3-7
/// stay fully resident in ChunkManager (small).
///
/// Residency comes from two sources:
///  - Prediction: ImpostorRenderer.SetChunkLOD reports every chunk-LOD change; each chunk at LOD 0-1
///    holds a reference on its LOD1 slice, at LOD 2 on its LOD2 slice (plus the neighbouring slice
///    when the chunk is within 2 chunks of a slice border, since instances spill a little).
///  - GPU feedback: when the solver samples a level whose slice isn't resident it falls back to the
///    next coarser level and flags the slice in a request region of _CullStats; ImpostorRenderer
///    reads those back and forwards them here. That covers anything prediction misses.
/// The GPU looks slices up through _GlobalHMSlotMap[level * totalSlices + slice] (0xFFFFFFFF = absent).
/// Slice data is rebuilt from the cell files on demand by ChunkManager (never kept on the CPU).
/// </summary>
public class GlobalHeightmapStreamer
{
    public const int Levels = 2;                 // LOD1, LOD2
    public const uint NoSlot = 0xFFFFFFFFu;
    private const float RequestKeepSeconds = 3f; // a GPU request keeps a slice wanted this long

    public readonly int TotalSlices;
    public readonly int[] Resolution = new int[Levels];
    public readonly Texture2DArray[] Pools = new Texture2DArray[Levels];
    public ComputeBuffer SlotMap { get; private set; }

    // Layout (for slot -> slice mapping)
    private readonly int gridSize, slicesPerFace, subPow2, numChunks, mapsPerRow, chunksPerMap;

    private readonly int[][] sliceToSlot = new int[Levels][];
    private readonly int[][] slotToSlice = new int[Levels][];
    private readonly int[][] refCount = new int[Levels][];
    private readonly float[][] lastWanted = new float[Levels][];
    private readonly float[][] lastRequested = new float[Levels][];
    private readonly Texture2D[] staging = new Texture2D[Levels];
    private readonly uint[] slotMapCpu;
    private readonly bool useCopyTexture;
    private bool slotMapDirty = true;

    // Stats
    public int Loads { get; private set; }
    public int Evictions { get; private set; }
    public int GpuRequests { get; private set; }
    public int UnpredictedRequests { get; private set; }
    public int[] PeakResident = new int[Levels];
    private float lastPoolFullLog = -999f;

    private readonly List<int> tmpSlices = new List<int>(4);

    public GlobalHeightmapStreamer(int totalSlices, int gridSize, int subPow2, int numChunks, int mapsPerRow,
                                   int lod1Res, int lod2Res, int poolLOD1, int poolLOD2)
    {
        TotalSlices = totalSlices;
        this.gridSize = gridSize;
        slicesPerFace = gridSize * gridSize;
        this.subPow2 = subPow2;
        this.numChunks = numChunks;
        this.mapsPerRow = mapsPerRow;
        chunksPerMap = numChunks * numChunks;
        Resolution[0] = lod1Res;
        Resolution[1] = lod2Res;
        useCopyTexture = SystemInfo.copyTextureSupport != UnityEngine.Rendering.CopyTextureSupport.None;

        int[] poolSize = { Mathf.Clamp(poolLOD1, 1, totalSlices), Mathf.Clamp(poolLOD2, 1, totalSlices) };
        for (int l = 0; l < Levels; l++)
        {
            int res = Resolution[l];
            var pool = new Texture2DArray(res, res, poolSize[l], TextureFormat.R16, false, true)
            {
                name = $"GlobalHeightmapPool_LOD{l + 1}",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };
            // CopyTexture fills slots from a staging texture, so the pool needs no CPU copy.
            pool.Apply(false, useCopyTexture);
            Pools[l] = pool;
            staging[l] = new Texture2D(res, res, TextureFormat.R16, false, true) { name = $"GlobalHeightmapStaging_LOD{l + 1}" };

            sliceToSlot[l] = new int[totalSlices];
            for (int i = 0; i < totalSlices; i++) sliceToSlot[l][i] = -1;
            slotToSlice[l] = new int[poolSize[l]];
            for (int i = 0; i < poolSize[l]; i++) slotToSlice[l][i] = -1;
            refCount[l] = new int[totalSlices];
            lastWanted[l] = new float[totalSlices];
            lastRequested[l] = new float[totalSlices];
            for (int i = 0; i < totalSlices; i++) { lastWanted[l][i] = -999f; lastRequested[l][i] = -999f; }
        }

        slotMapCpu = new uint[Levels * totalSlices];
        for (int i = 0; i < slotMapCpu.Length; i++) slotMapCpu[i] = NoSlot;
        SlotMap = new ComputeBuffer(slotMapCpu.Length, sizeof(uint)) { name = "GlobalHMSlotMap" };
        SlotMap.SetData(slotMapCpu);
        slotMapDirty = false;
    }

    public void Release()
    {
        SlotMap?.Release(); SlotMap = null;
        for (int l = 0; l < Levels; l++)
        {
            if (Pools[l] != null) Object.Destroy(Pools[l]);
            if (staging[l] != null) Object.Destroy(staging[l]);
            Pools[l] = null; staging[l] = null;
        }
    }

    public int PoolSize(int level) => slotToSlice[level].Length;

    // ===== Prediction from chunk LODs =====

    private static int LevelForChunkLOD(int lod) => lod <= 1 ? 0 : (lod == 2 ? 1 : -1);

    /// <summary>Called on every chunk LOD change (255 = no LOD / not loaded).</summary>
    public void OnChunkLODChanged(int storageSlot, int oldLod, int newLod)
    {
        int oldLevel = oldLod == 255 ? -1 : LevelForChunkLOD(oldLod);
        int newLevel = newLod == 255 ? -1 : LevelForChunkLOD(newLod);
        if (oldLevel == newLevel) return;
        SlicesForStorageSlot(storageSlot, tmpSlices);
        float now = Time.unscaledTime;
        if (oldLevel >= 0)
            foreach (int s in tmpSlices) { refCount[oldLevel][s]--; lastWanted[oldLevel][s] = now; }
        if (newLevel >= 0)
            foreach (int s in tmpSlices) { refCount[newLevel][s]++; lastWanted[newLevel][s] = now; }
    }

    /// <summary>The slice holding a chunk, plus same-face neighbours when it is within 2 chunks of a
    /// slice border. Mirrors ComputeStorageSlot / the heightmap build: map X pairs with slice X.</summary>
    private void SlicesForStorageSlot(int slot, List<int> outSlices)
    {
        outSlices.Clear();
        int face = slot % 6;
        int g = slot / 6;
        int mapFlat = g / chunksPerMap;
        int flat = g % chunksPerMap;
        int cy = flat / numChunks, cx = flat % numChunks;
        int mxRel = mapFlat / mapsPerRow, myRel = mapFlat % mapsPerRow;
        int tgX = mxRel / subPow2, tgY = myRel / subPow2;
        if (tgX >= gridSize || tgY >= gridSize) return;

        int span = subPow2 * numChunks;             // chunks per slice axis
        int px = (mxRel % subPow2) * numChunks + cx;
        int py = (myRel % subPow2) * numChunks + cy;
        int dx = px < 2 ? -1 : (px >= span - 2 ? 1 : 0);
        int dy = py < 2 ? -1 : (py >= span - 2 ? 1 : 0);

        for (int oy = 0; oy <= (dy != 0 ? 1 : 0); oy++)
        for (int ox = 0; ox <= (dx != 0 ? 1 : 0); ox++)
        {
            int sx = tgX + ox * dx, sy = tgY + oy * dy;
            if (sx < 0 || sy < 0 || sx >= gridSize || sy >= gridSize) continue;
            outSlices.Add(face * slicesPerFace + sy * gridSize + sx);
        }
    }

    // ===== GPU feedback =====

    /// <summary>Request flags read back from the GPU: [level * TotalSlices + slice] != 0.</summary>
    public void OnGpuRequests(Unity.Collections.NativeArray<uint> flags)
    {
        float now = Time.unscaledTime;
        int n = Mathf.Min(flags.Length, Levels * TotalSlices);
        for (int i = 0; i < n; i++)
        {
            if (flags[i] == 0) continue;
            int level = i / TotalSlices, slice = i % TotalSlices;
            lastRequested[level][slice] = now;
            GpuRequests++;
            if (refCount[level][slice] <= 0) UnpredictedRequests++;
        }
    }

    private bool Wanted(int level, int slice, float now)
        => refCount[level][slice] > 0 || now - lastRequested[level][slice] < RequestKeepSeconds;

    public bool IsResident(int level, int slice) => sliceToSlot[level][slice] >= 0;

    /// <summary>Next slice to build: wanted at some level but not resident there. Returns false when
    /// nothing is missing. wantLevel[l] says which levels the build should upload.</summary>
    public bool TryGetNextJob(out int slice, bool[] wantLevel)
    {
        float now = Time.unscaledTime;
        slice = -1;
        int bestScore = int.MinValue;
        for (int s = 0; s < TotalSlices; s++)
        {
            int score = 0;
            for (int l = 0; l < Levels; l++)
            {
                if (!Wanted(l, s, now) || IsResident(l, s)) continue;
                // LOD1 first (closest to the player), GPU-requested before merely predicted.
                score += (l == 0 ? 1000 : 500) + Mathf.Max(refCount[l][s], 0) + (now - lastRequested[l][s] < RequestKeepSeconds ? 2000 : 0);
            }
            if (score > bestScore && score > 0) { bestScore = score; slice = s; }
        }
        if (slice < 0) return false;
        for (int l = 0; l < Levels; l++) wantLevel[l] = Wanted(l, slice, now) && !IsResident(l, slice);
        return true;
    }

    /// <summary>Uploads one level of a built slice into a pool slot (evicting an unwanted one if
    /// needed). Returns false if every slot is still wanted.</summary>
    public bool Upload(int level, int slice, ushort[] data)
    {
        float now = Time.unscaledTime;
        if (IsResident(level, slice)) return true;
        int slot = -1;
        var s2s = slotToSlice[level];
        for (int i = 0; i < s2s.Length; i++) if (s2s[i] < 0) { slot = i; break; }
        if (slot < 0)
        {
            float oldest = float.MaxValue;
            for (int i = 0; i < s2s.Length; i++)
            {
                int s = s2s[i];
                if (Wanted(level, s, now)) continue;
                float t = Mathf.Max(lastWanted[level][s], lastRequested[level][s]);
                if (t < oldest) { oldest = t; slot = i; }
            }
            if (slot < 0)
            {
                if (now - lastPoolFullLog > 10f)
                {
                    lastPoolFullLog = now;
                    Debug.LogWarning($"[GlobalHeightmapStreamer] LOD{level + 1} pool full ({s2s.Length} slots all in use); " +
                                     "objects there use the next coarser heightmap. Raise the pool size on ChunkManager.");
                }
                return false;
            }
            int evicted = s2s[slot];
            sliceToSlot[level][evicted] = -1;
            slotMapCpu[level * TotalSlices + evicted] = NoSlot;
            Evictions++;
        }

        var tex = staging[level];
        tex.SetPixelData(data, 0);
        tex.Apply(false, false);
        if (useCopyTexture)
            Graphics.CopyTexture(tex, 0, 0, Pools[level], slot, 0);
        else
        {
            Pools[level].SetPixelData(data, 0, slot);
            Pools[level].Apply(false, false);
        }

        s2s[slot] = slice;
        sliceToSlot[level][slice] = slot;
        slotMapCpu[level * TotalSlices + slice] = (uint)slot;
        slotMapDirty = true;
        Loads++;

        int resident = 0;
        for (int i = 0; i < s2s.Length; i++) if (s2s[i] >= 0) resident++;
        if (resident > PeakResident[level]) PeakResident[level] = resident;
        return true;
    }

    /// <summary>Pushes slot-map changes to the GPU (call once per frame before the solve).</summary>
    /// <returns>true if the map changed.</returns>
    public bool FlushSlotMap()
    {
        if (!slotMapDirty || SlotMap == null) return false;
        SlotMap.SetData(slotMapCpu);
        slotMapDirty = false;
        return true;
    }

    public string Summary()
    {
        float now = Time.unscaledTime;
        var sb = new System.Text.StringBuilder("[GlobalHeightmapStreamer]");
        for (int l = 0; l < Levels; l++)
        {
            int resident = 0, wanted = 0;
            foreach (int s in slotToSlice[l]) if (s >= 0) resident++;
            for (int s = 0; s < TotalSlices; s++) if (Wanted(l, s, now)) wanted++;
            long mb = (long)Resolution[l] * Resolution[l] * 2 * PoolSize(l) / (1024 * 1024);
            sb.Append($" LOD{l + 1}: {resident}/{PoolSize(l)} resident (peak {PeakResident[l]}), {wanted} wanted, pool {mb} MB;");
        }
        sb.Append($" loads {Loads}, evictions {Evictions}, GPU requests {GpuRequests} ({UnpredictedRequests} unpredicted)");
        return sb.ToString();
    }
}
