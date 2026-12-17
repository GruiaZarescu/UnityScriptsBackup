using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using UnityEngine;

namespace CustomTypes
{
    // =========================================================================
    // BLOTCH DATA — compact 16-byte instruction for procedural instance generation.
    //
    // A "blotch" describes a group of instances clustered around a center point.
    // The GPU expands each blotch into individual instances at runtime using a
    // deterministic hash, so we never store per-instance data on disk or in VRAM.
    //
    // Blotches are authored by placing Unity terrain trees. The prototype entry
    // (in MapObjectPrototypeRegistry or legacy TreePrototypeRegistry) defines
    // the blotch parameters (radius, density, conflictCategory). MeshSaver serializes
    // each such tree as a BlotchData instead of an STPTMETreeInstance.
    //
    // Layout (20 bytes, GPU-aligned):
    //   chunkPacked     4B  — (mapX<<24)|(mapY<<16)|(chunkX<<8)|chunkY  [matches STPTMEUtils]
    //   packedMeta      4B  — face|densityShift|conflict|mix flag|prototype-or-mix index|mapObject (layout v2, see below)
    //   seedAndDensity  4B  — seed|densityQuantized|radiusQuantized
    //   packedPos       4B  — localX|localZ (quantized position within chunk)
    //   packedRotation  4B  — bit0: hasExplicitRotation; bits8-15: quantized yaw (0-255→0..360°);
    //                         bits16-23: authored HEIGHT scale; bits24-31: authored WIDTH scale
    //
    // Explicit yaw is only ever set in-memory, by MapContentOrchestrator, when converting a
    // placed map object (which has a real authored rotation) into a single-instance blotch.
    // Terrain trees keep their hash-derived yaw, unchanged.
    //
    // Authored scale = the Unity terrain tree's own heightScale/widthScale at bake time
    // (opt-in per prototype: MapObjectPrototypeEntry.applyTerrainTreeScale). It multiplies the
    // runtime sizeVariability result for EVERY instance the blotch expands into (single and
    // multi-instance alike). Each is a signed byte s, scale = 2^(s/32): 0 decodes to exactly
    // 1.0, so old 16-byte files, map objects and opted-out prototypes are all unchanged.
    // Range 1/16 .. ~15.7, ~2.2% steps.
    //
    // On disk: group files written with CellFileBaking.GROUP_FLAG_BLOTCH_EXT set store this
    // 5th uint (20-byte records). Files without the flag (older bakes) still load as 16-byte
    // records with packedRotation = 0.
    // =========================================================================

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct BlotchData
    {
        // (mapX<<24)|(mapY<<16)|(chunkX<<8)|chunkY — identical to STPTMEUtils.WriteFourSBytesInInt
        // Identifies which chunk this blotch belongs to. The GPU uses this to filter
        // blotches during the per-chunk expansion pass.
        public int chunkPacked;

        // Bit layout (v2, Dec 2026 — cell files carry CellFileBaking.GROUP_FLAG_META_V2; files without it
        // are converted on load by ConvertLegacyMeta, so old bakes keep working without a rebake):
        //   bits  0-2:  face            (FaceId: 0=Up, 1=Down, 2=Left, 3=Right, 4=Forward, 5=Back)
        //   bits  3-5:  densityShift    fine density scale: density = densityQuantized * 0.5 / 2^shift.
        //   bits  6-9:  conflictCategory (see ConflictCategory constants below, values 0-7)
        //   bit  10:    mix             1 = the index field is a ForestMix palette index, not a prototype
        //   bits 11-22: index           prototype index (registry, < MaxPrototypes = 512) or mix index (< 4096)
        //   bits 23-30: reserved in baked data. Map objects (runtime only) with ExplicitUpFlag: up.x, octahedral 8 bits
        //   bit  31:    mapObject       converted from a MapObjectDatabase object (runtime only, never baked):
        //                               spawned per chunk at LOD0 by ChunkObjectLoader, so the GPU skips it
        //                               on LOD0 chunks and the PrefabBubble ignores it.
        // Mirrored by ImpostorSolver.compute (BLOTCH_* defines). Change both together.
        //
        // Legacy v1 (files without GROUP_FLAG_META_V2): face 0-7, proto 8-15, conflict 16-23,
        // densityShift 24-26, mapObject 31.
        public uint packedMeta;

        public const uint MapObjectFlag = 1u << 31;
        public bool IsMapObject => (packedMeta & MapObjectFlag) != 0;

        public const int  FaceMask          = 0x7;
        public const int  DensityShiftShift = 3;
        public const int  ConflictShift     = 6;
        public const uint ConflictMask      = 0xF;
        public const uint MixFlag           = 1u << 10;
        public const int  IndexShift        = 11;
        public const uint IndexMask         = 0xFFF;
        /// <summary>Registry size limit: the GPU bucket map and atomic counters are sized for this many.</summary>
        public const int  MaxPrototypes     = 512;
        /// <summary>Palette size limit for forest mixes (12-bit index).</summary>
        public const int  MaxMixes          = 4096;

        /// <summary>Builds a v2 packedMeta. index = prototype index, or mix index when isMix.</summary>
        public static uint PackMeta(FaceId face, int index, bool isMix, byte conflictCategory, uint densityShift)
        {
            if (index < 0 || index > (int)IndexMask)
                Debug.LogError($"[BlotchData] index {index} does not fit the 12-bit packedMeta field.");
            return ((uint)face & FaceMask)
                 | ((densityShift & 7u) << DensityShiftShift)
                 | (((uint)conflictCategory & ConflictMask) << ConflictShift)
                 | (isMix ? MixFlag : 0u)
                 | (((uint)index & IndexMask) << IndexShift);
        }

        /// <summary>v1 packedMeta (old cell files) -> v2. Keeps the map-object flag.</summary>
        public static uint ConvertLegacyMeta(uint v1)
        {
            uint m = PackMeta((FaceId)(v1 & 0xFFu), (int)((v1 >> 8) & 0xFFu), false,
                              (byte)((v1 >> 16) & 0xFFu), (v1 >> 24) & 7u);
            return m | (v1 & MapObjectFlag);
        }

        /// <summary>Turns this blotch into a forest-mix blotch: index field = mix, mix flag set (the
        /// prototype it had is dropped; the mix's members decide the species per instance).</summary>
        public void SetMixIndex(int mixIndex)
        {
            if (mixIndex < 0 || mixIndex >= MaxMixes)
            {
                Debug.LogError($"[BlotchData] mix index {mixIndex} outside 0..{MaxMixes - 1}.");
                return;
            }
            packedMeta = (packedMeta & ~((IndexMask << IndexShift) | MixFlag))
                       | MixFlag | (((uint)mixIndex & IndexMask) << IndexShift);
        }

        /// <summary>Raw constructor: fields as stored on disk (packedMeta already v2). No re-quantization.</summary>
        public static BlotchData FromRaw(int chunkPacked, uint packedMeta, uint seedAndDensity, uint packedPos, uint packedRotation)
        {
            return new BlotchData
            {
                chunkPacked = chunkPacked, packedMeta = packedMeta, seedAndDensity = seedAndDensity,
                packedPos = packedPos, packedRotation = packedRotation
            };
        }

        // Bit layout:
        //   bits  0-15: seed            (deterministic seed for instance placement hash)
        //   bits 16-23: densityQuantized(0-255 → 0..127.5 instances/m² via *0.5, divided by 2^densityShift
        //                                (packedMeta bits 3-5) — steps down to 0.0039/m² for forest clusters)
        //   bits 24-31: radiusQuantized (0-255 → 0..63.75 meters via *0.25)
        public uint seedAndDensity;

        // Bit layout:
        //   bits  0-15: localXQuantized (0-65535 → 0..chunkSize meters, ~1.1mm precision at 75m)
        //   bits 16-31: localZQuantized (0-65535 → 0..chunkSize meters)
        // Position of the blotch center relative to the chunk's plane-space origin.
        // The GPU converts this to a world position via FaceIdUtility.ProjectFacePlanePoint.
        public uint packedPos;

        // bit0: hasExplicitRotation. bits8-15: quantized yaw (0-255 -> 0..360 degrees,
        // SAME convention as InstanceData's rotationQuantized so the two agree bit-for-bit).
        public uint packedRotation;

        // ===== Pack/Unpack helpers =====

        public BlotchData(
            int chunkPacked,
            FaceId face,
            int prototypeIndex,
            byte conflictCategory,
            uint seed,
            float densityPerSqM,
            float radiusMeters,
            float localXMeters,
            float localZMeters,
            float chunkSizeMeters,
            float? explicitYawDegrees = null,
            Vector2? authoredScale = null)
        {
            this.chunkPacked = chunkPacked;

            if (prototypeIndex >= MaxPrototypes)
                Debug.LogError($"[BlotchData] prototypeIndex {prototypeIndex} >= MaxPrototypes ({MaxPrototypes}).");

            uint s = seed & 0xFFFF;
            EncodeDensity(densityPerSqM, out uint d, out uint dShift);
            this.packedMeta = PackMeta(face, prototypeIndex, false, conflictCategory, dShift);
            uint r = QuantizeRadius(radiusMeters);
            this.seedAndDensity = s | (d << 16) | (r << 24);

            this.packedPos = PackLocalPos(localXMeters, localZMeters, chunkSizeMeters);

            if (explicitYawDegrees.HasValue)
            {
                uint yawQ = QuantizeYaw(explicitYawDegrees.Value);
                this.packedRotation = 1u | (yawQ << 8);
            }
            else
            {
                this.packedRotation = 0u;
            }

            if (authoredScale.HasValue)
            {
                this.packedRotation |= QuantizeAuthoredScale(authoredScale.Value.x) << 16;
                this.packedRotation |= QuantizeAuthoredScale(authoredScale.Value.y) << 24;
            }
        }

        public FaceId Face => (FaceId)(packedMeta & FaceMask);
        /// <summary>True when the index field names a ForestMix palette entry instead of a prototype.</summary>
        public bool IsMix => (packedMeta & MixFlag) != 0;
        /// <summary>Raw 12-bit index field: prototype index, or mix index when IsMix.</summary>
        public int IndexField => (int)((packedMeta >> IndexShift) & IndexMask);
        /// <summary>Prototype index, or -1 for a mix blotch (its species is picked per instance;
        /// GetEntry(-1) returns null, so code that isn't mix-aware yet skips it instead of misreading it).</summary>
        public int PrototypeIndex => IsMix ? -1 : IndexField;
        public int MixIndex => IsMix ? IndexField : -1;
        public byte ConflictCategory => (byte)((packedMeta >> ConflictShift) & ConflictMask);
        public uint DensityShift => (packedMeta >> DensityShiftShift) & 7u;

        public uint Seed => seedAndDensity & 0xFFFF;
        public float DensityPerSqM => DecodeDensity(seedAndDensity, packedMeta);
        public float RadiusMeters => ((seedAndDensity >> 24) & 0xFF) * 0.25f;

        public bool HasExplicitRotation => (packedRotation & 1u) != 0;

        // ── Explicit orientation / absolute scale (map objects only, runtime only, never baked) ──
        // packedRotation bit1: the instance's up is stored (octahedral 8:8: x in packedMeta bits 23-30, y in the
        //   density byte, seedAndDensity bits 16-23 - a map object's density is never read, its radius is 0).
        //   The GPU uses it instead of the radial / slope-align up, and the explicit yaw is measured around it.
        // packedRotation bit2: the authored scale is the whole scale (no prototype size variation on top).
        // Mirrored by ImpostorSolver.compute BlotchHasExplicitUp / BlotchExplicitUp / BlotchHasAbsoluteScale.
        public const uint ExplicitUpFlag = 1u << 1;
        public const uint AbsoluteScaleFlag = 1u << 2;
        // packedRotation bit3: the seed bits (seedAndDensity 0-15) hold a signed height above the terrain
        //   in 1/64 m (+-512 m) instead of a seed. World-fixed objects (cliff pieces sunk into a slope) keep
        //   their authored altitude; the GPU adds it to the terrain height of the LOD it draws at.
        //   Mirrored by ImpostorSolver.compute MapObjectAltitude.
        public const uint ExplicitAltitudeFlag = 1u << 3;
        public bool HasExplicitAltitude => (packedRotation & ExplicitAltitudeFlag) != 0;
        public float AltitudeOffsetMeters => (short)(seedAndDensity & 0xFFFFu) / 64f;

        public void SetAltitudeOffset(float meters)
        {
            int q = Mathf.Clamp(Mathf.RoundToInt(meters * 64f), short.MinValue, short.MaxValue);
            seedAndDensity = (seedAndDensity & 0xFFFF0000u) | ((uint)q & 0xFFFFu);
            packedRotation |= ExplicitAltitudeFlag;
        }
        public bool HasExplicitUp => (packedRotation & ExplicitUpFlag) != 0;
        public bool HasAbsoluteScale => (packedRotation & AbsoluteScaleFlag) != 0;

        /// <summary>Octahedral 8:8 quantisation of a unit vector; returns the decoded (quantised) vector too,
        /// so callers can measure yaw around exactly the up the GPU will use.</summary>
        public static Vector3 QuantizeUp(Vector3 n, out uint qx, out uint qy)
        {
            n /= Mathf.Abs(n.x) + Mathf.Abs(n.y) + Mathf.Abs(n.z);
            Vector2 e = n.z >= 0f ? new Vector2(n.x, n.y)
                : new Vector2((1f - Mathf.Abs(n.y)) * (n.x >= 0f ? 1f : -1f), (1f - Mathf.Abs(n.x)) * (n.y >= 0f ? 1f : -1f));
            qx = (uint)Mathf.RoundToInt(Mathf.Clamp01(e.x * 0.5f + 0.5f) * 255f);
            qy = (uint)Mathf.RoundToInt(Mathf.Clamp01(e.y * 0.5f + 0.5f) * 255f);
            return DecodeUp(qx, qy);
        }

        public static Vector3 DecodeUp(uint qx, uint qy)
        {
            float ex = qx / 255f * 2f - 1f, ey = qy / 255f * 2f - 1f;
            var v = new Vector3(ex, ey, 1f - Mathf.Abs(ex) - Mathf.Abs(ey));
            if (v.z < 0f) { float x = v.x; v.x = (1f - Mathf.Abs(v.y)) * (x >= 0f ? 1f : -1f); v.y = (1f - Mathf.Abs(x)) * (v.y >= 0f ? 1f : -1f); }
            return v.normalized;
        }

        public void SetExplicitUp(uint qx, uint qy)
        {
            packedMeta = (packedMeta & ~(0xFFu << 23)) | ((qx & 0xFFu) << 23);
            seedAndDensity = (seedAndDensity & ~(0xFFu << 16)) | ((qy & 0xFFu) << 16);
            packedRotation |= ExplicitUpFlag;
        }

        public Vector3 ExplicitUp => DecodeUp((packedMeta >> 23) & 0xFFu, (seedAndDensity >> 16) & 0xFFu);

        /// <summary>The value an authored scale comes back as after quantisation (2^(n/32) steps), so the
        /// LOD0 prefab can use exactly the size the GPU draws.</summary>
        public static float RoundTripAuthoredScale(float s) => DecodeAuthoredScale(QuantizeAuthoredScale(s));
        public float ExplicitYawDegrees => ((packedRotation >> 8) & 0xFF) / 255f * 360f;

        /// <summary>Authored (height, width) scale multiplier. (1,1) when none was stored.
        /// Mirrors ImpostorSolver.compute BlotchAuthoredScales exactly.</summary>
        public Vector2 AuthoredScale => new Vector2(
            DecodeAuthoredScale((packedRotation >> 16) & 0xFFu),
            DecodeAuthoredScale((packedRotation >> 24) & 0xFFu));

        public void GetLocalPosition(float chunkSizeMeters, out float localX, out float localZ)
        {
            float maxVal = 65535f;
            localX = (packedPos & 0xFFFF) / maxVal * chunkSizeMeters;
            localZ = ((packedPos >> 16) & 0xFFFF) / maxVal * chunkSizeMeters;
        }

        // ===== Static quantization helpers =====

        /// <summary>Density → (8-bit value, shift). Picks the largest shift (finest step) that still
        /// fits. Step = 0.5 / 4^shift (Dec 17; was 2^shift): finest 0.00003/m², so sparse fills (desert 0.002/m²)
        /// no longer round to 0; every density >= 0.004/m² keeps >= 8 bits. 127.5/m² still fits. Mirrors DecodeDensity and
        /// ImpostorSolver.compute UnpackBlotchDensity.</summary>
        public static void EncodeDensity(float densityPerSqM, out uint quantized, out uint shift)
        {
            float d = Mathf.Clamp(densityPerSqM, 0f, 127.5f);
            for (int sh = 7; sh >= 0; sh--)
            {
                int q = Mathf.RoundToInt(d * 2f * (1 << (2 * sh)));   // step 0.5 / 4^shift
                if (q <= 255) { quantized = (uint)q; shift = (uint)sh; return; }
            }
            quantized = 255; shift = 0;
        }

        /// <summary>Instance count from the expected count x = density·dm·πr² (radius > 0). x >= 1: ceil, as always.
        /// x &lt; 1 (sparse stands, e.g. desert at 0.0007/m²): 0 or 1, decided by the blotch's 16-bit seed, so the mean
        /// matches the density (plain ceil gave every stand at least one instance). Mirrors ImpostorSolver
        /// BlotchCountFromExpected bit for bit; every CPU count (conflict bake, prefab bubble, streamer) uses it.</summary>
        public static uint CountFromExpected(float x, uint seedAndDensity)
        {
            if (x >= 1f) return (uint)Mathf.Min(Mathf.Ceil(x), 4096f);
            float u = (BlotchHash.PCGHash((seedAndDensity & 0xFFFFu) ^ 0x5bd1e995u) >> 8) * (1f / 16777216f);
            return u < x ? 1u : 0u;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float DecodeDensity(uint seedAndDensity, uint packedMeta) =>
            ((seedAndDensity >> 16) & 0xFF) * 0.5f / (1 << (2 * (int)((packedMeta >> DensityShiftShift) & 7u)));   // 0.5 / 4^shift

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint QuantizeDensity(float densityPerSqM)
        {
            // 0..127.5 instances/m² → 0..255
            float clamped = Mathf.Clamp(densityPerSqM, 0f, 127.5f);
            return (uint)Mathf.RoundToInt(clamped / 0.5f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint QuantizeRadius(float radiusMeters)
        {
            // 0..63.75 meters → 0..255
            float clamped = Mathf.Clamp(radiusMeters, 0f, 63.75f);
            return (uint)Mathf.RoundToInt(clamped / 0.25f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint QuantizeYaw(float degrees)
        {
            // Same 0-255 -> 0..360 convention as InstanceData's rotationQuantized bits,
            // so a stored explicit yaw and a hash-derived one are directly comparable.
            float wrapped = degrees % 360f;
            if (wrapped < 0f) wrapped += 360f;
            return (uint)Mathf.Clamp(Mathf.RoundToInt(wrapped / 360f * 255f), 0, 255);
        }

        /// <summary>scale → signed byte s with scale ≈ 2^(s/32). 1.0 → 0. Non-positive → 0 (= 1.0).</summary>
        public static uint QuantizeAuthoredScale(float scale)
        {
            if (!(scale > 0f)) return 0u;
            int s = Mathf.Clamp(Mathf.RoundToInt(Mathf.Log(scale, 2f) * 32f), -128, 127);
            return (uint)(s & 0xFF);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float DecodeAuthoredScale(uint b)
        {
            int s = (sbyte)(byte)(b & 0xFFu);
            return s == 0 ? 1f : Mathf.Pow(2f, s / 32f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint PackLocalPos(float localXMeters, float localZMeters, float chunkSizeMeters)
        {
            float maxVal = 65535f;
            uint xQ = (uint)Mathf.Clamp(Mathf.RoundToInt(localXMeters / chunkSizeMeters * maxVal), 0, 65535);
            uint zQ = (uint)Mathf.Clamp(Mathf.RoundToInt(localZMeters / chunkSizeMeters * maxVal), 0, 65535);
            return xQ | (zQ << 16);
        }

        //Consider looser packing on the GPU if we find that
        //the total vram used by all blotches is small, but the GPU compute for bit ops is more significant.
    }

    // =========================================================================
    // INSTANCE DATA — output of the GPU blotch expansion pass.
    //
    // One per solved instance that won a conflict-grid cell. Written by the
    // CSExpandBlotches kernel into a StructuredBuffer, then consumed by
    // DrawMeshInstancedIndirect via the vertex shader.
    //
    // Layout (24 bytes, must match ImpostorSolver.compute / ImpostorInstanced.shader):
    //   worldPosition  12B  - float3 world position on sphere surface
    //   packedMeta      4B  - prototypeIndex(12)|meshLOD(4)|rotationQ|scaleQ
    //   packedScales    4B  - f16 heightScale (low 16) | f16 widthScale (high 16)
    //   packedUp        4B  - instance up, 16:16 octahedral (0 = planet radial)
    // (Was 32 B with a per-instance seed nothing read and two full floats for the scales.)
    // =========================================================================

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct InstanceData
    {
        public float worldX;
        public float worldY;
        public float worldZ;

        // Bit layout (Dec 2026: proto widened for the 512-prototype registry):
        //   bits  0-11: prototypeIndex
        //   bits 12-15: mesh LOD (selected LOD, < MAX_BUCKET_LODS = 16; width compensation in the vertex shader)
        //   bits 16-23: rotationQuantized (0-255 -> 0..360 deg)
        //   bits 24-31: scaleQuantized    (0-255 -> 0.5..2.0 scale)
        public uint packedMeta;

        public uint packedScales;   // f16 heightScale | f16 widthScale << 16
        public uint packedUp;       // 0 = planet radial

        // ===== Helpers =====

        public InstanceData(Vector3 worldPos, int prototypeIndex, byte chunkLOD, float rotationDeg, float scale, float heightScale = 1f, float widthScale = 1f)
        {
            worldX = worldPos.x;
            worldY = worldPos.y;
            worldZ = worldPos.z;

            uint r = (uint)Mathf.Clamp(Mathf.RoundToInt(rotationDeg / 360f * 255f), 0, 255);
            uint s = (uint)Mathf.Clamp(Mathf.RoundToInt(Mathf.InverseLerp(0.5f, 2.0f, scale) * 255f), 0, 255);
            packedMeta = ((uint)prototypeIndex & 0xFFFu) | (((uint)chunkLOD & 0xFu) << 12) | (r << 16) | (s << 24);

            packedScales = Mathf.FloatToHalf(heightScale) | ((uint)Mathf.FloatToHalf(widthScale) << 16);
            packedUp = 0;
        }

        public Vector3 WorldPosition => new Vector3(worldX, worldY, worldZ);
        public int PrototypeIndex => (int)(packedMeta & 0xFFFu);
        public byte ChunkLOD => (byte)((packedMeta >> 12) & 0xFu);
        public float RotationDeg => ((packedMeta >> 16) & 0xFF) / 255f * 360f;
        public float Scale => Mathf.Lerp(0.5f, 2.0f, ((packedMeta >> 24) & 0xFF) / 255f);
        public float HeightScale => Mathf.HalfToFloat((ushort)(packedScales & 0xFFFFu));
        public float WidthScale => Mathf.HalfToFloat((ushort)(packedScales >> 16));
    }

    // =========================================================================
    // CONFLICT CATEGORY CONSTANTS
    //
    // Cell values are a bitmask of categories present in that cell.
    // Multiple categories can coexist (e.g. grass + canopy = 0b011 = 3).
    //
    // The "forbidden mask" for a category is the set of bits that, if already
    // present in the cell, prevent this category from spawning.
    //
    // Rules (from design conversation):
    //   - Grass can spawn on: empty, canopy.     Cannot spawn on: grass, trunk, offlimits.
    //   - Canopy can spawn on: empty, grass.     Cannot spawn on: canopy, trunk, offlimits.
    //   - Trunk can spawn on: empty only.        Cannot spawn on: anything.
    //   - Offlimits: pre-baked from splatmap, blocks everything.
    //
    // Claim order (deterministic): Trunk → Canopy → Grass
    // =========================================================================

    public static class ConflictCategory
    {
        // Cell value bits (what gets OR'd into the grid when an instance spawns)
        public const byte Empty     = 0b000;  // 0 — no instances
        public const byte Grass     = 0b001;  // 1 — grass present
        public const byte Canopy    = 0b010;  // 2 — tree canopy present
        public const byte Trunk     = 0b100;  // 4 — tree trunk present (highest priority)
        public const byte OffLimits = 0b111;  // 7 — road/building/water (pre-baked from splatmap)

        // Forbidden masks: (grid[cell] & myForbiddenMask) != 0  →  cannot spawn
        // Grass is blocked by: grass (001) or trunk (100) → mask = 101
        public const byte GrassForbiddenMask     = Grass | Trunk;        // 0b101 = 5
        // Canopy is blocked by: canopy (010) or trunk (100) → mask = 110
        public const byte CanopyForbiddenMask    = Canopy | Trunk;       // 0b110 = 6
        // Trunk is blocked by: anything non-empty → mask = 111
        public const byte TrunkForbiddenMask     = Grass | Canopy | Trunk; // 0b111 = 7

        /// <summary>
        /// Returns the forbidden mask for the given category.
        /// Used by the GPU to check if an instance can spawn in a cell.
        /// </summary>
        public static byte GetForbiddenMask(byte category)
        {
            switch (category)
            {
                case Grass:  return GrassForbiddenMask;
                case Canopy: return CanopyForbiddenMask;
                case Trunk:  return TrunkForbiddenMask;
                default:     return 0b111; // Unknown category: block everything (safe default)
            }
        }

        /// <summary>
        /// Returns the solve priority for the given category. Lower = solved first.
        /// Trunks are solved before canopies, canopies before grass, so that
        /// higher-priority instances claim their cells before lower-priority ones try.
        /// </summary>
        public static int GetSolvePriority(byte category)
        {
            switch (category)
            {
                case Trunk:  return 0;
                case Canopy: return 1;
                case Grass:  return 2;
                default:     return 3;
            }
        }
    }

    // =========================================================================
    // CONFLICT GRID DEFINES
    //
    // The conflict grid is a per-chunk 2D bit array stored in a flat uint buffer.
    // Each cell uses 4 bits (values 0-7 from ConflictCategory), so 8 cells per uint32.
    //
    // Grid resolution scales down with chunk LOD to save memory and compute:
    //   LOD0: 300×300 (25cm cells for a 75m chunk)
    //   LOD1: 150×150 (50cm cells)
    //   LOD2:  75×75  (1m cells)
    //   LOD3:  38×38  (2m cells)
    //   LOD4:  19×19  (4m cells)
    //
    // All visible chunks' grids are stored in a single large "slab arena" buffer.
    // Each slab has a 4-uint header followed by packed cell data.
    // =========================================================================

    public static class ConflictGridDefines
    {
        // ----- Cell format -----
        public const int BitsPerCell = 4;
        public const int CellsPerUint = 32 / BitsPerCell;  // 8
        public const uint CellMask = (1u << BitsPerCell) - 1u;  // 0xF

        // ----- Grid resolution per LOD -----
        // Index = chunk LOD. LOD0 = highest resolution.
        // 75m chunk / resolution = cell size in meters.
        public static readonly int resolution = 225;

        /// <summary>
        /// Returns the cell size in meters for the given chunk LOD.
        /// Based on a 75m chunk (settings may vary; this is the default).
        /// </summary>
        public static float GetCellSizeMeters(int chunkLOD, float chunkSizeMeters = 75f)
        {
            return chunkSizeMeters / resolution;
        }

        // ----- Slab layout -----
        // Each slab in the arena buffer:
        //   [uint 0] header:   (frameID << 16) | resolution
        //   [uint 1] chunkPacked: which chunk owns this slab
        //   [uint 2] stride:    uint32s per grid row
        //   [uint 3] reserved:  padding for 16-byte alignment
        //   [uint 4..] cells:   packed 4-bit cell data
        public const int SlabHeaderUints = 4;

        /// <summary>
        /// Returns the total number of uint32s needed for a slab at the given resolution,
        /// including the 4-uint header.
        /// </summary>
        public static int GetSlabUints(int resolution)
        {
            int cells = resolution * resolution;
            int cellUints = (cells + CellsPerUint - 1) / CellsPerUint;
            // Round up to multiple of 4 for 16-byte alignment
            int total = SlabHeaderUints + cellUints;
            total = (total + 3) & ~3;
            return total;
        }

        /// <summary>
        /// Maximum slab size (at LOD0 resolution = 300×300).
        /// 300×300 = 90,000 cells / 8 = 11,250 uints + 4 header = 11,254 → rounded to 11,256.
        /// </summary>
        public static int MaxSlabUints => GetSlabUints(resolution);

        /// <summary>
        /// Maximum slab size in bytes.
        /// </summary>
        public static int MaxSlabBytes => MaxSlabUints * 4;

        // ----- Arena sizing -----
        /// <summary>
        /// Maximum number of chunks visible at once. Conservative estimate for the
        /// spherical planet with 8 LOD rings.
        /// </summary>
        public static int MaxVisibleChunks {get; private set;} = 4096;

        public static void CalculateMaxVisibleChunks(float cullDistance, float chunkSize)
        {
            // Radius in chunks
            float radiusChunks = cullDistance / chunkSize;
            // Bounding box square + a 2 chunk safety margin
            float sideLength = (radiusChunks * 2.0f) + 4.0f;
            int maxChunks = Mathf.CeilToInt(sideLength * sideLength);
            
            MaxVisibleChunks = Mathf.Max(maxChunks, 64); // Never go below 64
        }

        /// <summary>
        /// Total arena buffer size in uint32s. Enough for MaxVisibleChunks slabs at
        /// max resolution.
        /// </summary>
        public static int ArenaUints => MaxSlabUints * MaxVisibleChunks;

        /// <summary>
        /// Total arena buffer size in bytes (~45 MB).
        /// </summary>
        public static int ArenaBytes => ArenaUints * 4;

        // ----- Bucket counts -----
        /// <summary>
        /// Maximum number of LOD buckets per prototype (one per LOD level).
        /// </summary>
        public const int MaxLODsPerBucket = 8;

        /// <summary>
        /// Maximum number of prototypes (buckets = prototypes × MaxLODsPerBucket).
        /// </summary>
        public const int MaxBuckets = BlotchData.MaxPrototypes;

        // ----- Cell addressing helpers -----
        // These mirror the HLSL bit math in GrassSolver.compute.

        /// <summary>
        /// Converts a grid (x, y) coordinate to a flat cell index.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int CellIndex(int x, int y, int resolution)
        {
            return y * resolution + x;
        }

        /// <summary>
        /// Converts a flat cell index to the uint32 offset within the slab's cell data
        /// (excluding the header).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int CellUintOffset(int cellIndex)
        {
            return cellIndex / CellsPerUint;
        }

        /// <summary>
        /// Returns the bit shift amount to access the cell within its uint32.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int CellBitShift(int cellIndex)
        {
            return (cellIndex % CellsPerUint) * BitsPerCell;
        }

        /// <summary>
        /// Returns the absolute uint32 index within the slab (including header)
        /// for the given cell index.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int SlabUintIndex(int cellIndex)
        {
            return SlabHeaderUints + CellUintOffset(cellIndex);
        }
    }

    // =========================================================================
    // BLOTCH EXPANSION CONSTANTS
    //
    // Parameters that control how the GPU expands a blotch into instances.
    // These are uploaded as shader constants each frame.
    // =========================================================================

    public static class BlotchExpansionDefines
    {
        /// <summary>
        /// Maximum instances a single blotch can produce before LOD pruning.
        /// Caps the inner loop in the compute shader. Based on max density (127.5/m²)
        /// and max radius (63.75m): area = π * r² ≈ 12,748 m², instances = 127.5 * 12,748
        /// ≈ 1.6M. That's way too high for a single thread group.
        ///
        /// In practice, blotches are small (radius 1-5m, density 5-20/m²).
        /// A 5m radius blotch at 20/m² = π * 25 * 20 ≈ 1,570 instances.
        /// We cap at 4096 to be safe; larger blotches should be split at authoring time.
        /// </summary>
        public const int MaxInstancesPerBlotch = 4096;

        /// <summary>
        /// Thread group size for the blotch expansion kernel.
        /// Each thread group processes one blotch.
        /// </summary>
        public const int ExpandThreadGroupSize = 64;

        /// <summary>
        /// Default density multipliers per chunk LOD. Index = chunk LOD.
        /// LOD0 = full density (but LOD0 uses GameObjects, so this is for overlap only —
        /// the solver still needs to know what would be there so it can skip those cells).
        /// Higher LODs reduce density; the vertex shader compensates visually via width multiplication.
        /// </summary>
        public static readonly float[] DefaultDensityMultiplierPerLOD =
        {
            1.00f,  // LOD 0 — full density (used for conflict-grid occupancy only; rendered as GameObjects)
            0.75f,  // LOD 1
            0.50f,  // LOD 2
            0.35f,  // LOD 3
            0.20f,  // LOD 4
            0.10f,  // LOD 5
            0.05f,  // LOD 6
            0.025f, // LOD 7
        };

        /// <summary>
        /// Default width multipliers per chunk LOD. Index = chunk LOD.
        /// As density decreases, instances are widened to fill gaps.
        /// Applied in the vertex shader: localPos.xz *= widthMult.
        /// </summary>
        public static readonly float[] DefaultWidthMultiplierPerLOD =
        {
            1.00f,  // LOD 0
            1.15f,  // LOD 1
            1.35f,  // LOD 2
            1.60f,  // LOD 3
            2.00f,  // LOD 4
            2.50f,  // LOD 5
            3.00f,  // LOD 6
            4.00f,  // LOD 7
        };

        /// <summary>
        /// Returns the density multiplier for the given chunk LOD.
        /// Clamped to the array; LODs beyond the table use the last entry.
        /// </summary>
        public static float GetDensityMultiplier(int chunkLOD)
        {
            if (chunkLOD < 0) chunkLOD = 0;
            if (chunkLOD >= DefaultDensityMultiplierPerLOD.Length)
                chunkLOD = DefaultDensityMultiplierPerLOD.Length - 1;
            return DefaultDensityMultiplierPerLOD[chunkLOD];
        }

        /// <summary>
        /// Returns the width multiplier for the given chunk LOD.
        /// Clamped to the array; LODs beyond the table use the last entry.
        /// </summary>
        public static float GetWidthMultiplier(int chunkLOD)
        {
            if (chunkLOD < 0) chunkLOD = 0;
            if (chunkLOD >= DefaultWidthMultiplierPerLOD.Length)
                chunkLOD = DefaultWidthMultiplierPerLOD.Length - 1;
            return DefaultWidthMultiplierPerLOD[chunkLOD];
        }
    }

    // =========================================================================
    // DETERMINISTIC HASH — PCG hash for reproducible instance placement.
    //
    // The GPU uses this to generate per-instance positions within a blotch.
    // Same seed + instance index → same position, every frame, no flickering.
    //
    // This must match the HLSL implementation in GrassSolver.compute exactly.
    // =========================================================================

    public static class BlotchHash
    {
        /// <summary>
        /// PCG (Permuted Congruential Generator) hash. Returns a uint32 in [0, 2^32).
        /// High quality, GPU-friendly, deterministic.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint PCGHash(uint input)
        {
            uint state = input * 747796405u + 2891336453u;
            uint word = ((state >> (int)((state >> 28) + 4u)) ^ state) * 277803737u;
            return (word >> 22) ^ word;
        }

        /// <summary>
        /// Returns a float in [0, 1) from a hash input.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Random01(uint input)
        {
            return PCGHash(input) / 4294967296.0f; // 2^32
        }

        /// <summary>
        /// Generates a deterministic position within a blotch.
        /// Uses polar coordinates for uniform disk distribution.
        /// </summary>
        /// <param name="blotchSeed">The blotch's 16-bit seed.</param>
        /// <param name="instanceIndex">The instance index within the blotch (0, 1, 2, ...).</param>
        /// <param name="radius">Blotch radius in meters.</param>
        /// <param name="outAngle">Output: angle in radians [0, 2π).</param>
        /// <param name="outDistance">Output: distance from center [0, radius].</param>
        public static void GenerateInstanceOffset(
            uint blotchSeed, uint instanceIndex, float radius,
            out float outAngle, out float outDistance)
        {
            // Combine seed and instance index into a single hash input
            uint hashInput = (blotchSeed << 16) | (instanceIndex & 0xFFFF);
            uint h1 = PCGHash(hashInput);
            uint h2 = PCGHash(h1 + 1);

            // Uniform disk sampling: angle = 2π * rand1, distance = radius * sqrt(rand2)
            outAngle = (h1 / 4294967296.0f) * Mathf.PI * 2f;
            float rand2 = h2 / 4294967296.0f;
            outDistance = radius * Mathf.Sqrt(rand2);
        }

        /// <summary>
        /// Deterministic per-tree seed derived purely from local terrain-space position and
        /// prototype index. Stable regardless of tree array ordering/compaction, terrain tile,
        /// or orientation — Unity's TreeInstance array indices are NOT stable across edits, so
        /// nothing may be keyed by index. This is the single source of truth for that hash:
        /// BlotchBaker (bake-time) and BlotchOverrideAuthoring (authoring-time lookup/gizmos)
        /// MUST both call this exact method so their hashes always agree.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint PositionSeed(Vector3 treePosition, int prototypeIndex)
        {
            return (uint)(treePosition.x * 73856093f + treePosition.z * 19349663f + prototypeIndex * 83492791f);
        }

        /// <summary>
        /// Seed for a scene-placed map object (the cells path). Single source of truth for BOTH
        /// destinations: MapContentOrchestrator uses it when converting the object to a GPU blotch,
        /// ChunkObjectLoader when spawning it as a prefab. Session-stable only (Vector3.GetHashCode),
        /// which is all either side needs.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint MapObjectSeed(Vector3 position, int prototypeIndex)
        {
            return (uint)(position.GetHashCode() ^ (prototypeIndex * 2654435761u));
        }

        /// <summary>
        /// Per-instance size-variability seed, exactly as the GPU builds it in ImpostorSolver.compute:
        /// (blotchSeed16 &lt;&lt; 16) | instanceIndex. Only the low 16 bits of the blotch seed survive
        /// BlotchData packing, so they're all that's used here too. Every prefab spawn path must call
        /// this (instance 0 for single objects) so a prefab and its instanced copy get the same size.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint SizeSeed(uint blotchSeed, uint instanceIndex = 0u)
        {
            return ((blotchSeed & 0xFFFFu) << 16) | (instanceIndex & 0xFFFFu);
        }

        /// <summary>
        /// Quantized yaw (0-255 -> 0..360 deg) the GPU gives this instance: ImpostorSolver.compute
        /// ResolveRotQ(bl, (pcg_hash(hi) >> 24) &amp; 0xFF) with hi = SizeSeed(seed, inst), or the
        /// blotch's explicit yaw when it has one. Prefab spawns must use this (via
        /// MapObjectToBlotchConversion.InstanceWorldRotation) so LOD0 prefabs face exactly like
        /// their instanced LOD1+ copies.
        /// </summary>
        public static uint InstanceRotQ(in BlotchData blotch, uint instanceIndex = 0u)
        {
            if (blotch.HasExplicitRotation) return (blotch.packedRotation >> 8) & 0xFFu;
            return (PCGHash(SizeSeed(blotch.Seed, instanceIndex)) >> 24) & 0xFFu;
        }

    }
}