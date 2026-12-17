using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CustomTypes;
using UnityEngine;

/// <summary>
/// Baked ground-cover conflicts (replaces the runtime conflict grid).
///
/// Every map object is static and deterministic (blotch + instance index -> same position every
/// time), so which ground-cover instances must be rejected never changes: it is decided once here
/// and stored as one bit per candidate instance ("rejected"). The GPU reads that bit instead of
/// competing for cells in a per-frame grid with atomics.
///
/// Candidates: instances of CLUSTER blotches (radius > 0) whose prototype is ground cover
/// (instanceAlways) or an object with a footprint (groundCoverClearRadius > 0); mix blotches count
/// when any member is either, species resolved per instance. Counted at chunk-LOD0 density. Rules:
///  A. Spacing: at most one ground-cover instance per cell (chunk / 225, ~0.33 m), on a face-global
///     grid (crosses chunk borders). Winner: higher conflict category, then lower blotch index,
///     then lower instance index - deterministic, unlike the old first-come grid.
///  B. Footprints: every instance of a prototype with groundCoverClearRadius > 0 (single trees,
///     clusters, map objects, mix species resolved per instance) clears ground cover from the cells
///     whose centre lies within that radius (x the blotch's authored width scale).
///  C. Objects (v3): an object instance (not instanceAlways, footprint r > 0, x its full width scale:
///     authored x size variation) is rejected when a STRONGER object instance lies closer than
///     (r_a + r_b) x ObjectOverlap. Stronger = not a candidate (single trees, map objects: they have
///     no bit), then the RARER prototype (smallest share it has in any mix; v5: keeps the authored
///     shares of rare members like lemons, rocks, dead wood), then lower blotch index, then instance. Not
///     greedy: a rejected instance still counts as an obstacle, so the result is order-independent
///     (deterministic and parallel) at the cost of a few extra rejections in dense clumps.
///     Canopy skirt (v4/v5): a prototype with canopySkirtRadius > 0 (canopy close to the ground:
///     conifers, fruit trees) keeps other objects out of that radius (x its width scale) whenever the
///     two clearly differ in height (the lower one < SkirtHeightRatio x the taller one), whichever is
///     taller: a rock under a spruce, or a birch trunk through a low lemon canopy. Similar heights
///     (dense forest of one kind) still only use the trunk footprints.
/// Instances pruned at LOD0 by lodKeepFractions[0] (only when auto thinning is off) take no cell.
/// Cube-face edges are not crossed.
///
/// Staleness: the file stores a fingerprint of everything the result depends on (all blotch data,
/// the relevant registry fields, the mix palette, the LOD0 density multiplier, the constants
/// below). Play start recomputes it; any difference disables the bits and logs an error.
/// </summary>
public static class ConflictBake
{
    public const uint FileMagic = 0x54494243u;   // "CBIT"
    public const uint Version = 9;               // bump when the rules or instance math change (2: index-based pruning, 3: objects + mixes, 4: canopy skirt)
    public const float SkirtHeightRatio = 0.6f;  // rule C: the skirt applies to objects lower than 60% of the tree
    public const float ObjectOverlap = 0.9f;     // rule C: footprints may overlap by 10% before one goes
    public const int GridRes = 225;              // cells per chunk side (was ConflictGridDefines.resolution)
    public const int MaxBlotchInst = 4096;       // ImpostorSolver MAX_BLOTCH_INST
    public const uint NoRange = 0xFFFFFFFFu;

    public static string FilePath => Path.Combine(Application.streamingAssetsPath, "MapAssets", "ConflictBits.bytes");

    private static bool _rewriteWarned;
    /// <summary>Called by the cell-file writers: blotch data changed, so the bake is stale. Warns once per session.</summary>
    public static void NotifyBlotchDataRewritten()
    {
        if (_rewriteWarned) return;
        _rewriteWarned = true;
        Debug.LogWarning("[ConflictBits] Cell files (blotch data) are being rewritten: the baked ground-cover conflicts are now STALE. " +
                         "When baking is done, enter play mode and run ImpostorRenderer > 'Bake Conflict Bits'. " +
                         "(Play start reports an error until you do.)");
    }

    // ===== Candidate ranges (shared by bake and runtime) =====

    /// <summary>LOD0 instance count of a cluster blotch, same float math as CSExpandBlotches.</summary>
    public static uint InstanceCount(in BlotchData b, float dm)
    {
        float radius = b.RadiusMeters;
        if (radius < 0.001f) return 1;
        float density = BlotchData.DecodeDensity(b.seedAndDensity, b.packedMeta);
        float area = 3.14159f * radius * radius;
        return BlotchData.CountFromExpected(density * dm * area, b.seedAndDensity);   // sparse stands: 0/1 by seed (GPU mirror)
    }

    /// <summary>Per prototype: takes part in the bits (ground cover, or an object with a footprint).</summary>
    private static bool ProtoTakesPart(MapObjectPrototypeRegistry.MapObjectPrototypeEntry e)
        => e != null && (e.instanceAlways || e.groundCoverClearRadius > 0f);

    /// <summary>Per mix: any member takes part.</summary>
    private static bool[] MixCandidates(MapObjectPrototypeRegistry reg)
    {
        var pal = reg != null ? reg.forestMixPalette : null;
        int n = pal != null && pal.mixes != null ? pal.mixes.Count : 0;
        var r = new bool[n];
        for (int m = 0; m < n; m++)
        {
            var mix = pal.mixes[m];
            if (mix?.members == null) continue;
            foreach (var mb in mix.members)
                if (mb.weight > 0f && ProtoTakesPart(reg.GetEntry(mb.prototypeIndex))) { r[m] = true; break; }
        }
        return r;
    }

    private static bool IsCandidate(in BlotchData b, MapObjectPrototypeRegistry reg, bool[] mixCand)
    {
        if (b.RadiusMeters < 0.001f || reg == null) return false;
        if (b.IsMix) { int m = b.MixIndex; return m >= 0 && m < mixCand.Length && mixCand[m]; }
        int p = b.PrototypeIndex;
        return ProtoTakesPart(p >= 0 && p < reg.entries.Length ? reg.entries[p] : null);
    }

    /// <summary>Per-blotch (bitStart, bitCount) into the flat bit array; NoRange for non-candidates.</summary>
    public static uint[] BuildRanges(BlotchData[] blotches, MapObjectPrototypeRegistry reg, float dm0, out ulong totalBits)
    {
        var ranges = new uint[blotches.Length * 2];
        var mixCand = MixCandidates(reg);
        ulong acc = 0;
        for (int i = 0; i < blotches.Length; i++)
        {
            if (!IsCandidate(blotches[i], reg, mixCand)) { ranges[i * 2] = NoRange; ranges[i * 2 + 1] = 0; continue; }
            uint n = InstanceCount(blotches[i], dm0);
            ranges[i * 2] = (uint)acc;
            ranges[i * 2 + 1] = n;
            acc += n;
        }
        totalBits = acc;
        return ranges;
    }

    // ===== Fingerprint =====

    private const ulong FnvOffset = 14695981039346656037UL, FnvPrime = 1099511628211UL;
    private static ulong Mix(ulong h, uint v)
    {
        for (int k = 0; k < 4; k++) { h ^= (v >> (k * 8)) & 0xFFu; h *= FnvPrime; }
        return h;
    }
    private static ulong MixF(ulong h, float f) => Mix(h, (uint)BitConverter.SingleToInt32Bits(f));

    public static ulong Fingerprint(BlotchData[] blotches, MapObjectPrototypeRegistry reg, float dm0, float chunkSize)
    {
        ulong h = FnvOffset;
        h = Mix(h, Version); h = Mix(h, (uint)GridRes); h = Mix(h, (uint)MaxBlotchInst);
        h = MixF(h, dm0); h = MixF(h, chunkSize);
        h = Mix(h, (uint)blotches.Length);
        for (int i = 0; i < blotches.Length; i++)
        {
            ref readonly BlotchData b = ref blotches[i];
            h = Mix(h, (uint)b.chunkPacked); h = Mix(h, b.packedMeta); h = Mix(h, b.seedAndDensity);
            h = Mix(h, b.packedPos); h = Mix(h, b.packedRotation);
        }
        int n = reg != null ? reg.entries.Length : 0;
        h = Mix(h, (uint)n);
        for (int p = 0; p < n; p++)
        {
            var e = reg.entries[p];
            if (e == null) { h = Mix(h, 0xDEADu); continue; }
            h = Mix(h, e.instanceAlways ? 1u : 0u);
            h = Mix(h, e.conflictCategory);
            h = MixF(h, e.groundCoverClearRadius);
            h = MixF(h, e.objectRadius);
            h = MixF(h, e.canopySkirtRadius);
            h = MixF(h, ProtoHeight(e));
            h = Mix(h, e.autoThinning ? 1u : 0u);
            h = MixF(h, e.lodKeepFractions != null && e.lodKeepFractions.Length > 0 ? e.lodKeepFractions[0] : 1f);
            var sv = e.sizeVariability;   // rule C uses each object's real width
            if (sv != null && sv.enabled)
            {
                h = Mix(h, (uint)sv.mode); h = MixF(h, sv.distributionSteepness);
                h = MixF(h, sv.minUniformScale); h = MixF(h, sv.maxUniformScale);
                h = MixF(h, sv.minHeightScale); h = MixF(h, sv.maxHeightScale);
                h = MixF(h, sv.minWidthScale); h = MixF(h, sv.maxWidthScale);
            }
            else h = Mix(h, 0x5E5Eu);
        }
        var pal = reg != null ? reg.forestMixPalette : null;
        if (pal != null && pal.mixes != null)
        {
            h = Mix(h, (uint)pal.mixes.Count);
            foreach (var m in pal.mixes)
            {
                if (m == null) { h = Mix(h, 0xDEADu); continue; }
                h = MixF(h, m.patchiness);
                if (m.members != null)
                    foreach (var mb in m.members) { h = Mix(h, (uint)mb.prototypeIndex); h = MixF(h, mb.weight); h = MixF(h, mb.HeightScale); h = MixF(h, mb.WidthScale); }
            }
        }
        return h;
    }

    // ===== File I/O =====

    public static void Write(string path, ulong fingerprint, ulong totalBits, uint[] words)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var w = new BinaryWriter(fs);
        w.Write(FileMagic); w.Write(Version); w.Write(fingerprint); w.Write(totalBits); w.Write(words.Length);
        var bytes = new byte[words.Length * 4];
        Buffer.BlockCopy(words, 0, bytes, 0, bytes.Length);
        w.Write(bytes);
    }

    /// <summary>Reads the file; returns null (and a reason) if missing or malformed.</summary>
    public static uint[] Read(string path, out ulong fingerprint, out ulong totalBits, out string error)
    {
        fingerprint = 0; totalBits = 0; error = null;
        if (!File.Exists(path)) { error = "file not found"; return null; }
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read);
            using var r = new BinaryReader(fs);
            if (r.ReadUInt32() != FileMagic) { error = "not a conflict-bits file"; return null; }
            uint ver = r.ReadUInt32();
            if (ver != Version) { error = $"baked with rules version {ver}, code is version {Version}"; return null; }
            fingerprint = r.ReadUInt64();
            totalBits = r.ReadUInt64();
            int wordCount = r.ReadInt32();
            var bytes = r.ReadBytes(wordCount * 4);
            if (bytes.Length != wordCount * 4) { error = "file truncated"; return null; }
            var words = new uint[wordCount];
            Buffer.BlockCopy(bytes, 0, words, 0, bytes.Length);
            return words;
        }
        catch (Exception ex) { error = ex.Message; return null; }
    }

    // ===== Bake =====

    public struct Layout
    {
        public float chunkSize;   // metres
        public int minX;          // map coordinate offset
        public int numChunks;     // chunks per map (cell) side
        public int mapsPerRow;    // maps per face side
        public int ChunksPerFaceSide => mapsPerRow * numChunks;
    }

    private static void DecodeChunk(int chunkPacked, in Layout L, out int gcx, out int gcy)
    {
        uint raw = (uint)chunkPacked;
        int mapX = (sbyte)((raw >> 24) & 0xFF), mapY = (sbyte)((raw >> 16) & 0xFF);
        int chunkX = (sbyte)((raw >> 8) & 0xFF), chunkY = (sbyte)(raw & 0xFF);
        gcx = (mapX - L.minX) * L.numChunks + chunkX;
        gcy = (mapY - L.minX) * L.numChunks + chunkY;
    }

    private static long ChunkKey(int face, int gcx, int gcy) => ((long)face << 40) | ((long)(gcx & 0xFFFFF) << 20) | (long)(gcy & 0xFFFFF);

    /// <summary>Instance position in face-global CHUNK units (same hash/offset math as the GPU).</summary>
    private static void InstancePos(in BlotchData b, int gcx, int gcy, uint inst, float chunkSize, out float px, out float pz)
    {
        float baseLx = (b.packedPos & 0xFFFFu) / 65535f;
        float baseLz = ((b.packedPos >> 16) & 0xFFFFu) / 65535f;
        float radius = b.RadiusMeters;
        float dx = 0f, dz = 0f;
        if (radius >= 0.001f)
        {
            uint hi = (b.Seed << 16) | (inst & 0xFFFFu);
            uint h1 = BlotchHash.PCGHash(hi);
            uint h2 = BlotchHash.PCGHash(h1 + 1);
            float ang = (h1 / 4294967296f) * 6.283185f;
            float dst = (float)Math.Sqrt(h2 / 4294967296.0) * radius;
            dx = (float)Math.Cos(ang) * dst / chunkSize;
            dz = (float)Math.Sin(ang) * dst / chunkSize;
        }
        px = gcx + baseLx + dx;
        pz = gcy + baseLz + dz;
    }

    /// <summary>Mirror of ImpostorSolver KeepInstanceByIndex: instance i survives keep k iff
    /// i &lt; count*k, the fractional last slot decided by a stable hash.</summary>
    private static bool PrunedAtLOD0(in BlotchData b, uint inst, uint count, float keep0)
    {
        if (keep0 >= 0.999f) return false;
        float target = count * keep0;
        uint whole = (uint)target;
        if (inst < whole) return false;
        if (inst > whole) return true;
        uint hi = (b.Seed << 16) | (inst & 0xFFFFu);
        return !(BlotchHash.PCGHash(hi + 0xBEEFu) / 4294967296.0 < (target - whole));
    }

    private struct Obj { public float x, z, r, s, h; public ulong key, bit; }

    /// <summary>LOD0 mesh top (m at scale 1): what "lower than the tree" is measured with.</summary>
    private static float ProtoHeight(MapObjectPrototypeRegistry.MapObjectPrototypeEntry e)
        => e != null && e.lodMeshes != null && e.lodMeshes.Length > 0 && e.lodMeshes[0] != null ? Mathf.Max(0.01f, e.lodMeshes[0].bounds.max.y) : 1f;

    private sealed class BakeState
    {
        public ulong[] best = new ulong[GridRes * GridRes];
        public bool[] blocked = new bool[GridRes * GridRes];
        public List<int> near = new List<int>(256);
        public List<Obj> objs = new List<Obj>(1024);
        public int[] gridHead = new int[0];
        public int[] gridNext = new int[1024];
        public long rs, rf, rc;
    }

    /// <summary>Bakes the rejection bits. Heavy (hundreds of millions of instances): runs on worker
    /// threads; call from Task.Run. progress (0..1) is updated as chunks finish.</summary>
    /// <summary>Per-prototype mesh heights for Bake. MAIN THREAD ONLY (Mesh.bounds); Bake runs on workers.</summary>
    public static float[] ProtoHeights(MapObjectPrototypeRegistry reg)
    {
        int n = reg != null && reg.entries != null ? reg.entries.Length : 0;
        var h = new float[n];
        for (int p = 0; p < n; p++) h[p] = ProtoHeight(reg.entries[p]);
        return h;
    }

    public static uint[] Bake(BlotchData[] blotches, MapObjectPrototypeRegistry reg, float dm0, Layout L,
                              uint[] ranges, ulong totalBits, float[] protoHeights, Action<float> progress, out string report)
    {
        int nProto = reg.entries.Length;
        var clearR = new float[nProto];
        var keep0 = new float[nProto];
        var category = new byte[nProto];
        for (int p = 0; p < nProto; p++)
        {
            var e = reg.entries[p];
            clearR[p] = e != null ? Mathf.Max(0f, e.groundCoverClearRadius) : 0f;
            keep0[p] = (e != null && !e.autoThinning && e.lodKeepFractions != null && e.lodKeepFractions.Length > 0)
                ? Mathf.Clamp01(e.lodKeepFractions[0]) : 1f;
            category[p] = e != null ? e.conflictCategory : (byte)0;
        }
        // Rule C: objects with a footprint. The radius is objectRadius where set (v8: rocks use their real outline,
        // their grass-clearing footprint is much smaller than the rock), else the footprint.
        var objR = new float[nProto];
        for (int p = 0; p < nProto; p++)
        {
            var e = reg.entries[p];
            objR[p] = e != null && e.objectRadius > 0f ? e.objectRadius : clearR[p];
        }
        var isObj = new bool[nProto];
        // Rarity: the largest share a prototype has in any mix (1 = not in a mix, i.e. as common as it gets).
        var share = new float[nProto];
        for (int p = 0; p < nProto; p++) share[p] = 1f;
        {
            var palR = reg.forestMixPalette;
            if (palR != null && palR.mixes != null)
            {
                var seen = new bool[nProto];
                foreach (var m in palR.mixes)
                {
                    if (m?.members == null) continue;
                    float tot = 0f; foreach (var mb in m.members) if (mb.weight > 0f) tot += mb.weight;
                    if (tot <= 0f) continue;
                    foreach (var mb in m.members)
                    {
                        int q = mb.prototypeIndex;
                        if (q < 0 || q >= nProto || mb.weight <= 0f) continue;
                        float sh = mb.weight / tot;
                        share[q] = seen[q] ? Mathf.Max(share[q], sh) : sh;
                        seen[q] = true;
                    }
                }
            }
        }
        var skirt = new float[nProto];
        var protoH = new float[nProto];
        float maxObjR = 0f;
        for (int p = 0; p < nProto; p++)
        {
            var e = reg.entries[p];
            isObj[p] = e != null && !e.instanceAlways && objR[p] > 0f;
            if (isObj[p])
            {
                var sv = e.sizeVariability;
                float wMax = sv != null && sv.enabled
                    ? (sv.mode == SizeVariabilityMode.Uniform ? sv.maxUniformScale : sv.maxHeightScale * sv.maxWidthScale) : 1f;
                skirt[p] = Mathf.Max(0f, e.canopySkirtRadius);
                protoH[p] = protoHeights != null && p < protoHeights.Length ? protoHeights[p] : 1f;
                maxObjR = Mathf.Max(maxObjR, Mathf.Max(objR[p], skirt[p]) * wMax);
            }
        }
        var pal = reg.forestMixPalette;
        float maxMixClear = 0f;
        if (pal != null)
        {
            pal.Pick(0, 0u, 0u);   // compile the palette tables on this thread (Pick is read-only afterwards)
            if (pal.mixes != null)
                foreach (var m in pal.mixes)
                    if (m?.members != null)
                        foreach (var mb in m.members)
                            if (mb.prototypeIndex >= 0 && mb.prototypeIndex < nProto) maxMixClear = Mathf.Max(maxMixClear, clearR[mb.prototypeIndex]);
        }

        // Bucket candidate and footprint blotches by their own chunk.
        var byChunk = new Dictionary<long, List<int>>();
        var targets = new HashSet<long>();
        int footprintBlotches = 0;
        for (int i = 0; i < blotches.Length; i++)
        {
            ref readonly BlotchData b = ref blotches[i];
            bool cand = ranges[i * 2] != NoRange;
            bool foot = !cand && (b.IsMix ? maxMixClear > 0f : (b.PrototypeIndex >= 0 && b.PrototypeIndex < nProto && clearR[b.PrototypeIndex] > 0f));
            if (!cand && !foot) continue;
            if (foot) footprintBlotches++;
            DecodeChunk(b.chunkPacked, L, out int gcx, out int gcy);
            long key = ChunkKey((int)b.Face, gcx, gcy);
            if (!byChunk.TryGetValue(key, out var list)) byChunk[key] = list = new List<int>();
            list.Add(i);
            if (cand)
                for (int oy = -1; oy <= 1; oy++)
                for (int ox = -1; ox <= 1; ox++)
                    targets.Add(ChunkKey((int)b.Face, gcx + ox, gcy + oy));
        }

        var words = new int[(totalBits + 31) / 32];   // int for Interlocked; same bits as the uint file words
        var targetList = new List<long>(targets);
        long done = 0, rejectedSpacing = 0, rejectedFootprint = 0, rejectedObjects = 0;
        int faceSide = L.ChunksPerFaceSide;
        float cellsPerMeter = GridRes / L.chunkSize;

        Parallel.ForEach(targetList,
            () => new BakeState(),
            (key, _, st) =>
            {
                int face = (int)(key >> 40);
                int tx = (int)((key >> 20) & 0xFFFFF); if (tx >= 0x80000) tx -= 0x100000;
                int tz = (int)(key & 0xFFFFF);         if (tz >= 0x80000) tz -= 0x100000;
                if (tx < 0 || tz < 0 || tx >= faceSide || tz >= faceSide) { Interlocked.Increment(ref done); return st; }

                st.near.Clear();
                for (int oy = -1; oy <= 1; oy++)
                for (int ox = -1; ox <= 1; ox++)
                    if (byChunk.TryGetValue(ChunkKey(face, tx + ox, tz + oy), out var l)) st.near.AddRange(l);
                if (st.near.Count == 0) { Interlocked.Increment(ref done); return st; }

                Array.Fill(st.best, ulong.MaxValue);
                Array.Clear(st.blocked, 0, st.blocked.Length);
                bool anyBlocked = false;

                // Rule B: footprints mark blocked cells in this chunk.
                foreach (int bi in st.near)
                {
                    ref readonly BlotchData b = ref blotches[bi];
                    // Pure ground-cover blotches have no footprint; everything else (objects, mixes) may.
                    if (!b.IsMix && b.PrototypeIndex >= 0 && b.PrototypeIndex < nProto && clearR[b.PrototypeIndex] <= 0f) continue;
                    DecodeChunk(b.chunkPacked, L, out int gcx, out int gcy);
                    uint count = InstanceCount(b, dm0);
                    float wScale = Mathf.Max(0.01f, b.AuthoredScale.y);
                    for (uint inst = 0; inst < count; inst++)
                    {
                        Vector2 msB; int p = reg.ResolvePrototype(b, inst, out msB);
                        if (p < 0 || p >= nProto || clearR[p] <= 0f) continue;
                        InstancePos(b, gcx, gcy, inst, L.chunkSize, out float px, out float pz);
                        float rCells = clearR[p] * wScale * msB.y * cellsPerMeter;
                        float cx = (px - tx) * GridRes, cz = (pz - tz) * GridRes;   // cell space of this chunk
                        int x0 = Math.Max(0, (int)Math.Floor(cx - rCells)), x1 = Math.Min(GridRes - 1, (int)Math.Floor(cx + rCells));
                        int z0 = Math.Max(0, (int)Math.Floor(cz - rCells)), z1 = Math.Min(GridRes - 1, (int)Math.Floor(cz + rCells));
                        float r2 = rCells * rCells;
                        for (int z = z0; z <= z1; z++)
                        {
                            float ddz = z + 0.5f - cz;
                            for (int x = x0; x <= x1; x++)
                            {
                                float ddx = x + 0.5f - cx;
                                if (ddx * ddx + ddz * ddz <= r2) { st.blocked[z * GridRes + x] = true; anyBlocked = true; }
                            }
                        }
                    }
                }

                // Rule A, pass 1: best (lowest key) candidate per cell.
                for (int pass = 0; pass < 2; pass++)
                {
                    foreach (int bi in st.near)
                    {
                        uint start = ranges[bi * 2];
                        if (start == NoRange) continue;
                        ref readonly BlotchData b = ref blotches[bi];
                        DecodeChunk(b.chunkPacked, L, out int gcx, out int gcy);
                        // Quick reject: the blotch disc doesn't reach this chunk.
                        float rChunks = b.RadiusMeters / L.chunkSize;
                        float bx = gcx + (b.packedPos & 0xFFFFu) / 65535f, bz = gcy + ((b.packedPos >> 16) & 0xFFFFu) / 65535f;
                        if (bx + rChunks < tx || bx - rChunks > tx + 1 || bz + rChunks < tz || bz - rChunks > tz + 1) continue;

                        uint count = ranges[bi * 2 + 1];
                        int p0 = b.PrototypeIndex;
                        for (uint inst = 0; inst < count; inst++)
                        {
                            int p = b.IsMix ? reg.ResolvePrototype(b, inst) : p0;
                            if (p < 0 || p >= nProto || isObj[p] || !reg.entries[p].instanceAlways) continue;   // objects: rule C
                            ulong catKey = (ulong)(15 - Math.Min(15, b.IsMix ? (int)category[p] : (int)b.ConflictCategory)) << 45;
                            if (PrunedAtLOD0(b, inst, count, keep0[p])) continue;
                            InstancePos(b, gcx, gcy, inst, L.chunkSize, out float px, out float pz);
                            if ((int)Math.Floor(px) != tx || (int)Math.Floor(pz) != tz) continue;   // lands in another chunk
                            int cxI = Math.Min(GridRes - 1, (int)((px - tx) * GridRes));
                            int czI = Math.Min(GridRes - 1, (int)((pz - tz) * GridRes));
                            int cell = czI * GridRes + cxI;
                            ulong keyI = catKey | ((ulong)bi << 12) | inst;
                            if (pass == 0)
                            {
                                if (!(anyBlocked && st.blocked[cell]) && keyI < st.best[cell]) st.best[cell] = keyI;
                            }
                            else
                            {
                                bool rejected;
                                if (anyBlocked && st.blocked[cell]) { rejected = true; st.rf++; }
                                else if (st.best[cell] != keyI) { rejected = true; st.rs++; }
                                else rejected = false;
                                if (rejected)
                                {
                                    ulong bit = start + inst;
                                    int w = (int)(bit >> 5);
                                    int mask = 1 << (int)(bit & 31);
                                    int cur;
                                    do { cur = Volatile.Read(ref words[w]); }
                                    while (Interlocked.CompareExchange(ref words[w], cur | mask, cur) != cur);
                                }
                            }
                        }
                    }
                }
                // Rule C: object vs object. Gather every object instance of the 3x3 chunks (any blotch:
                // candidates, single trees, mixes), then test this chunk's candidate objects.
                if (maxObjR > 0f)
                {
                    st.objs.Clear();
                    foreach (int bi in st.near)
                    {
                        ref readonly BlotchData b = ref blotches[bi];
                        bool candB = ranges[bi * 2] != NoRange;
                        if (!b.IsMix && (b.PrototypeIndex < 0 || b.PrototypeIndex >= nProto || !isObj[b.PrototypeIndex])) continue;
                        DecodeChunk(b.chunkPacked, L, out int gcx, out int gcy);
                        bool cluster = b.RadiusMeters >= 0.001f;
                        uint count = cluster ? InstanceCount(b, dm0) : 1u;
                        float rChunks = b.RadiusMeters / L.chunkSize;
                        float bx = gcx + (b.packedPos & 0xFFFFu) / 65535f, bz = gcy + ((b.packedPos >> 16) & 0xFFFFu) / 65535f;
                        float reach = rChunks + 4f * maxObjR * Mathf.Max(1f, b.AuthoredScale.y) / L.chunkSize;
                        if (bx + reach < tx - 1 || bx - reach > tx + 2 || bz + reach < tz - 1 || bz - reach > tz + 2) continue;
                        float wAuth = Mathf.Max(0.01f, b.AuthoredScale.y);
                        for (uint inst = 0; inst < count; inst++)
                        {
                            int p = reg.ResolvePrototype(b, inst, out Vector2 msC);
                            if (p < 0 || p >= nProto || !isObj[p]) continue;
                            if (PrunedAtLOD0(b, inst, count, keep0[p])) continue;
                            InstancePos(b, gcx, gcy, inst, L.chunkSize, out float px, out float pz);
                            uint sizeSeed = cluster ? BlotchHash.SizeSeed(b.Seed, inst) : BlotchHash.SizeSeed(b.Seed);
                            Vector2 hw = reg.entries[p].sizeVariability.ComputeSizeScalesCPU(sizeSeed);
                            float w = hw.y * wAuth * msC.y;
                            float r = objR[p] * w / L.chunkSize;   // chunk units
                            float sk = skirt[p] * w / L.chunkSize;
                            float ht = protoH[p] * hw.x * Mathf.Max(0.01f, b.AuthoredScale.x) * msC.x;
                            uint rq = (uint)Mathf.Clamp(share[p] * 4194303f, 0f, 4194303f);   // rarer = smaller = stronger
                            ulong oKey = ((candB ? 1UL : 0UL) << 62) | ((ulong)rq << 40)
                                       | ((ulong)(uint)bi & 0xFFFFFFFUL) << 12 | (inst & 0xFFFu);
                            st.objs.Add(new Obj { x = px, z = pz, r = r, s = sk, h = ht, key = oKey, bit = candB ? ranges[bi * 2] + inst : ulong.MaxValue });
                        }
                    }
                    if (st.objs.Count > 1)
                    {
                        // Uniform grid over the 3x3 chunk window, cell >= the largest pair distance.
                        float rMax = 0f, sMax = 0f; foreach (var o in st.objs) { rMax = Mathf.Max(rMax, o.r); sMax = Mathf.Max(sMax, o.s); }
                        float cellC = Mathf.Max(Mathf.Max(2f * rMax * ObjectOverlap, sMax), 1f / 64f);
                        int gn = Mathf.Clamp((int)Math.Ceiling(3f / cellC), 1, 512);
                        float cs = 3f / gn;
                        var head = st.gridHead.Length >= gn * gn ? st.gridHead : (st.gridHead = new int[gn * gn]);
                        Array.Fill(head, -1, 0, gn * gn);
                        if (st.gridNext.Length < st.objs.Count) st.gridNext = new int[st.objs.Count * 2];
                        for (int i = 0; i < st.objs.Count; i++)
                        {
                            var o = st.objs[i];
                            int gx = Math.Clamp((int)((o.x - (tx - 1)) / cs), 0, gn - 1), gz = Math.Clamp((int)((o.z - (tz - 1)) / cs), 0, gn - 1);
                            int c = gz * gn + gx;
                            st.gridNext[i] = head[c]; head[c] = i;
                        }
                        for (int i = 0; i < st.objs.Count; i++)
                        {
                            var o = st.objs[i];
                            if (o.bit == ulong.MaxValue) continue;                                         // no bit to set
                            if ((int)Math.Floor(o.x) != tx || (int)Math.Floor(o.z) != tz) continue;       // decided by its own chunk
                            int gx = Math.Clamp((int)((o.x - (tx - 1)) / cs), 0, gn - 1), gz = Math.Clamp((int)((o.z - (tz - 1)) / cs), 0, gn - 1);
                            bool rejected = false;
                            for (int oz = -1; oz <= 1 && !rejected; oz++)
                            for (int ox = -1; ox <= 1 && !rejected; ox++)
                            {
                                int cx2 = gx + ox, cz2 = gz + oz;
                                if (cx2 < 0 || cz2 < 0 || cx2 >= gn || cz2 >= gn) continue;
                                for (int j = head[cz2 * gn + cx2]; j >= 0; j = st.gridNext[j])
                                {
                                    if (j == i) continue;
                                    var q = st.objs[j];
                                    if (q.key >= o.key) continue;                                         // only stronger ones
                                    float lim = (o.r + q.r) * ObjectOverlap;
                                    // Canopy skirt: the clearly taller one keeps the lower one out from under it.
                                    bool differ = Mathf.Min(o.h, q.h) < Mathf.Max(o.h, q.h) * SkirtHeightRatio;
                                    if (differ && q.s > 0f) lim = Mathf.Max(lim, q.s + o.r * ObjectOverlap);
                                    if (differ && o.s > 0f) lim = Mathf.Max(lim, o.s + q.r * ObjectOverlap);
                                    float ddx = q.x - o.x, ddz = q.z - o.z;
                                    if (ddx * ddx + ddz * ddz < lim * lim) { rejected = true; break; }
                                }
                            }
                            if (!rejected) continue;
                            st.rc++;
                            ulong bit = o.bit;
                            int w = (int)(bit >> 5);
                            int mask = 1 << (int)(bit & 31);
                            int cur;
                            do { cur = Volatile.Read(ref words[w]); }
                            while (Interlocked.CompareExchange(ref words[w], cur | mask, cur) != cur);
                        }
                    }
                }

                long d = Interlocked.Increment(ref done);
                if ((d & 255) == 0) progress?.Invoke((float)d / targetList.Count);
                return st;
            },
            st => { Interlocked.Add(ref rejectedSpacing, st.rs); Interlocked.Add(ref rejectedFootprint, st.rf); Interlocked.Add(ref rejectedObjects, st.rc); });

        report = $"{totalBits:N0} candidate instances in {targetList.Count:N0} chunks; rejected by spacing {rejectedSpacing:N0} " +
                 $"({100.0 * rejectedSpacing / Math.Max(1UL, totalBits):F1}%), by footprints {rejectedFootprint:N0} " +
                 $"({100.0 * rejectedFootprint / Math.Max(1UL, totalBits):F1}%), objects by object spacing {rejectedObjects:N0}; " +
                 $"{footprintBlotches:N0} footprint blotches; " +
                 $"{words.Length * 4 / 1048576.0:F1} MB";
        var result = new uint[words.Length];
        Buffer.BlockCopy(words, 0, result, 0, words.Length * 4);
        return result;
    }
}
