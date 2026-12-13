using UnityEngine;
using System;

// ---------------------------------------------------------------------------
// Map Object Prototype Registry
//
// Merges the roles of the old TreePrototypeRegistry and LegacyMapObjectRegistry.
// Every object placed on the map — trees, grass, rocks, buildings, props —
// has a prototype entry here. The entry defines:
//   - LOD meshes for GPU instancing (LOD1+)
//   - GameObjects for LOD0 interactive objects
//   - Blotch parameters for the procedural foliage pipeline
//   - Canopy overlay settings for far-LOD terrain
//
// Index in the entries[] array = the prototypeIndex used in baked cell files.
// ---------------------------------------------------------------------------

/// <summary>
/// Per-entry LOD configuration for the canopy mask system.
/// Controls the per-chunk mask texture that softens tree blobs at far LODs.
/// </summary>
[Serializable]
public class CanopyMaskSettings
{
    [Tooltip("Enable per-chunk canopy mask texture for this LOD. Disabled = uses vertex-only alpha (no mask).")]
    public bool enabled = true;
    [Tooltip("Resolution of the canopy mask texture per chunk (e.g. 16 = 16x16 pixels). "
           + "Higher = smoother edges but more atlas memory. 8-16 is usually sufficient for far LODs.")]
    public int maskSize = 16;
    [Range(0.1f, 1f), Tooltip("Softness of tree footprint edges in the mask. "
           + "0.1 = hard edges, 0.5 = soft, 1.0 = very soft / wide.")]
    public float softRadius = 0.35f;
    [Range(0f, 1f), Tooltip("Opacity of this prototype's canopy overlay at this LOD. "
           + "1.0 = fully opaque, 0.0 = invisible. Scales how much each tree blob contributes.")]
    public float alphaMultiplier = 1f;
}

/// <summary>
/// Size variability mode for procedural instance scaling.
/// Uniform: single scale factor applied to both height and width.
/// HeightWidth: separate height/width factors, but width tracks height proportionally.
/// </summary>
public enum SizeVariabilityMode
{
    Uniform,      // Single scale factor for both dimensions
    HeightWidth   // Separate height/width, width proportional to height
}

/// <summary>
/// Per-prototype size variability settings.
/// Enables deterministic, repeatable size variation for instances.
/// </summary>
[Serializable]
public class SizeVariabilitySettings
{
    [Tooltip("Enable size variability for this prototype. Disabled = all instances at scale 1.0.")]
    public bool enabled = false;

    [Tooltip("Uniform mode: single scale factor. HeightWidth mode: separate height/width factors.")]
    public SizeVariabilityMode mode = SizeVariabilityMode.Uniform;

    // ── Uniform mode settings ─────────────────────────────────────────────
    [Header("Uniform Mode")]
    [Tooltip("Minimum uniform scale factor (e.g. 0.7 = 70% of base size).")]
    [Range(0.1f, 2f)] public float minUniformScale = 0.7f;
    [Tooltip("Maximum uniform scale factor (e.g. 1.3 = 130% of base size).")]
    [Range(0.1f, 3f)] public float maxUniformScale = 1.3f;

    // ── Height/Width mode settings ────────────────────────────────────────
    [Header("Height/Width Mode")]
    [Tooltip("Minimum height scale factor.")]
    [Range(0.1f, 2f)] public float minHeightScale = 0.8f;
    [Tooltip("Maximum height scale factor.")]
    [Range(0.1f, 3f)] public float maxHeightScale = 1.2f;
    [Tooltip("Minimum width-to-height ratio. Final width = height scale x this ratio, so taller instances " +
             "are proportionally wider (1 = authored proportions). Drawn independently of height.")]
    [Range(0.1f, 2f)] public float minWidthScale = 0.8f;
    [Tooltip("Maximum width-to-height ratio. Final width = height scale x this ratio.")]
    [Range(0.1f, 3f)] public float maxWidthScale = 1.2f;

    // ── Distribution curve ────────────────────────────────────────────────
    [Header("Distribution")]
    [Tooltip("Steepness of the distribution curve. "
           + "1.0 = uniform triangular (linear falloff from center). "
           + ">1.0 = tighter clustering around center (fewer extremes). "
           + "<1.0 = more extremes, less center clustering.")]
    [Range(0.2f, 5f)] public float distributionSteepness = 2.0f;

    /// <summary>
    /// Packs settings into a float4 for GPU upload.
    /// x = minScale (uniform) or minHeightScale
    /// y = maxScale (uniform) or maxHeightScale
    /// z = minWidthScale, a width-to-height ratio (0 if uniform mode)
    /// w = maxWidthScale, a width-to-height ratio (0 if uniform mode)
    /// Mode and steepness are packed into separate buffer.
    /// </summary>
    public Vector4 PackForGPU()
    {
        if (mode == SizeVariabilityMode.Uniform)
        {
            return new Vector4(minUniformScale, maxUniformScale, 0f, 0f);
        }
        else
        {
            return new Vector4(minHeightScale, maxHeightScale, minWidthScale, maxWidthScale);
        }
    }

    /// <summary>
    /// Packs mode and steepness for GPU.
    /// x = mode (0 = Uniform, 1 = HeightWidth)
    /// y = distributionSteepness
    /// </summary>
    public Vector2 PackModeAndSteepness()
    {
        return new Vector2((float)mode, distributionSteepness);
    }

    // =====================================================================
    // CPU-SIDE SIZE COMPUTATION (for prefab pipeline)
    // Must match GPU BellCurveDistribution + ComputeSizeScales exactly.
    // =====================================================================

    /// <summary>
    /// PCG hash for deterministic random generation (matches GPU version).
    /// </summary>
    private static uint PCGHash(uint input)
    {
        uint state = input * 747796405u + 2891336453u;
        uint word = ((state >> (int)((state >> 28) + 4u)) ^ state) * 277803737u;
        return (word >> 22) ^ word;
    }

    /// <summary>
    /// Computes deterministic height and width scales for the given seed.
    /// Uses the same bell-curve distribution as the GPU version.
    /// </summary>
    /// <param name="seed">Deterministic seed (e.g., blotchSeed << 16 | instanceID)</param>
    /// <returns>Vector2(heightScale, widthScale)</returns>
    public Vector2 ComputeSizeScalesCPU(uint seed)
    {
        if (!enabled)
            return Vector2.one;

        float t = BellCurve(seed);

        if (mode == SizeVariabilityMode.Uniform)
        {
            float scale = Mathf.Lerp(minUniformScale, maxUniformScale, t);
            return new Vector2(scale, scale);
        }
        else // HeightWidth mode
        {
            // WIDTH IS A RATIO OF HEIGHT (intended; the opposite of SpeedTree's absolute width).
            // Mirrors ImpostorSolver.compute ComputeSizeScales exactly: finalWidth = height x aspect,
            // aspect drawn from an INDEPENDENT seed (seed ^ 0x9E3779B9) so proportions vary per
            // instance. Previously this used an absolute width on the shared t, which made
            // GPU-instanced trees ~40% wider on average than their prefab counterparts.
            float heightScale = Mathf.Lerp(minHeightScale, maxHeightScale, t);
            float widthAspect = Mathf.Lerp(minWidthScale, maxWidthScale, BellCurve(seed ^ 0x9E3779B9u));
            return new Vector2(heightScale, heightScale * widthAspect);
        }
    }

    /// <summary>Same as GPU BellCurveDistribution: shaped triangular distribution in [0,1].</summary>
    private float BellCurve(uint seed)
    {
        // Two independent uniform values; their average is triangular (peaks at 0.5).
        uint h1 = PCGHash(seed);
        uint h2 = PCGHash(h1);
        float u1 = h1 / 4294967296f;
        float u2 = h2 / 4294967296f;
        float bell = (u1 + u2) * 0.5f;

        // Distance from centre, shaped by steepness, mapped back preserving the side.
        float dist = Mathf.Abs(bell - 0.5f) * 2f;
        float shaped = Mathf.Pow(dist, distributionSteepness);
        return bell >= 0.5f ? 0.5f + shaped * 0.5f : 0.5f - shaped * 0.5f;
    }
}

/// <summary>
/// Runtime registry mapping prototypeIndex to all map object data.
/// Every placed object — trees, grass, rocks, buildings, foliage, props —
/// has an entry here. Index in entries[] = prototypeIndex from baked data.
/// </summary>
[CreateAssetMenu(fileName = "MapObjectPrototypeRegistry", menuName = "STPTME/Map Object Prototype Registry")]
public class MapObjectPrototypeRegistry : ScriptableObject
{
    /// <summary>Wraps a plain Material[] so it serializes as a 2D structure in the Inspector —
    /// Unity doesn't support Material[][] directly. One instance per LOD, index-aligned with
    /// lodMeshes, so submesh count can genuinely vary per LOD (see submeshMaterialsPerLOD's
    /// tooltip on MapObjectPrototypeEntry for why that's necessary).</summary>
    [Serializable]
    public class SubmeshMaterialsPerLOD
    {
        public Material[] submeshMaterials;

        public Material ForSubmesh(int submeshIndex)
            => (submeshMaterials != null && submeshIndex >= 0 && submeshIndex < submeshMaterials.Length)
                ? submeshMaterials[submeshIndex] : null;
    }

    public enum LODBandMode
    {
        [Tooltip("Keep/width come from the prototype's auto-thinning formula (see Auto Thinning).")]
        Auto = 0,
        [Tooltip("Auto formula with this band's densityBias applied (blended smoothly between bands).")]
        Bias = 1,
        [Tooltip("Fixed: this band's own lodKeepFractions / lodWidthMultipliers entries, constant across the band.")]
        Manual = 2,
    }

    /// <summary>
    /// Per-distance-band overrides for distance-mode (useDistanceLOD) prototypes. Index-aligned
    /// with lodDistancesVariable: band i covers [lodDistancesVariable[i-1], lodDistancesVariable[i]).
    /// Missing entries = Auto with no transition.
    /// </summary>
    [Serializable]
    public class LODBandSettings
    {
        [Tooltip("Auto = keep/width from the auto-thinning formula. Bias = formula x densityBias. " +
                 "Manual = this band's lodKeepFractions / lodWidthMultipliers entries, constant across the band.\n" +
                 "If Auto Thinning is OFF on the prototype, Auto and Bias also fall back to Manual.")]
        public LODBandMode mode = LODBandMode.Auto;

        [Tooltip("Bias mode only. Multiplies the formula's density in this band (>1 denser, <1 sparser); " +
                 "width compensates automatically, height never changes. Biases are interpolated between " +
                 "band centres, so a nudge never creates a visible step.")]
        [Min(0f)] public float densityBias = 1f;

        [Tooltip("Auto and Bias modes. Added to the falloff inside THIS band only, stacking on top of " +
                 "the prototype's autoFalloff and ImpostorRenderer's global offset " +
                 "(falloff here = global + prototype + this). Positive = thins faster through this band " +
                 "(cheaper), negative = slower (prettier). The density curve stays continuous across " +
                 "band edges: only its steepness changes, so this never creates a step.")]
        [Range(-2f, 2f)] public float falloffOffset = 0f;

        [Tooltip("Width in metres of the dithered transition zone centred on this band's FAR edge " +
                 "(lodDistancesVariable[i]). Inside it each instance picks this band or the next " +
                 "pseudo-randomly — stable per instance, odds linear across the zone (50/50 at the " +
                 "threshold, 100% at either side) — so the boundary becomes a gradient instead of a line. " +
                 "On the LAST band this is a dissolve-out at the cull distance. 0 = hard edge. " +
                 "Clamped so neighbouring zones never overlap.")]
        [Min(0f)] public float transitionWidth = 0f;
    }

    [Serializable]
    public class MapObjectPrototypeEntry
    {
        [Tooltip("Display name for editor reference")]
        public string name;

        [Header("Unity Terrain Tree Mapping")]
        [Tooltip("Which Unity TerrainData tree prototype (TreeInstance.prototypeIndex) this entry " +
                 "represents, if any. -1 = not a tree — a pure object-pathway prototype (fences, " +
                 "buildings, etc.) with no corresponding entry in Unity's terrain tree prototype list.\n\n" +
                 "This exists because the two orderings are independent: Unity's tree prototype array " +
                 "is fixed by what's painted on the terrain, while THIS registry can contain object-only " +
                 "entries anywhere in it. Without this field, inserting an object prototype before any " +
                 "tree entries silently shifts every tree after it out of alignment with Unity's data — " +
                 "BlotchBaker reads Unity's raw prototypeIndex from TreeInstance, so a mismatch here " +
                 "makes baked blotches point at the wrong registry entry (e.g. a fence prefab spawning " +
                 "where a tree should be). See BlotchBaker's translation step, which is the only place " +
                 "this field is actually consulted — every other system keeps using the registry's own " +
                 "array index as it always has.")]
        public int unityTerrainPrototypeIndex = -1;

        // ── LOD meshes ──────────────────────────────────────────────────────
        [Tooltip("Meshes per LOD level. Index 0 = highest detail (LOD0), etc. "
               + "LOD0 meshes are used by GameObjects. "
               + "LOD0+ meshes are used by GPU instancing for LOD1+ chunks.")]
        public Mesh[] lodMeshes;

        [Tooltip("First LOD index rendered as a camera-facing (cylindrical) billboard. Every LOD " +
                 "from this index up is billboarded; everything below it renders as a normal 3D mesh.\n\n" +
                 "-1 (default) = only the LAST LOD is a billboard — the old implicit behaviour, " +
                 "unchanged for every existing prototype.\n" +
                 "0..lodMeshes.Length-1 = explicit start. Use this for multiple billboard tiers, e.g. " +
                 "LOD6/7/8 sharing one billboard mesh with growing lodWidthMultipliers and shrinking " +
                 "lodKeepFractions.\n" +
                 ">= lodMeshes.Length = never billboard (every LOD stays a 3D mesh).\n\n" +
                 "Billboarding is decided per mesh LOD in ImpostorInstanced.shader, so it works the same " +
                 "for 1-triangle cards and multi-triangle billboard meshes.")]
        public int billboardStartLOD = -1;

        /// <summary>Resolved first billboard LOD. Returns int.MaxValue when no LOD is a billboard.
        /// The single place billboardStartLOD's -1 / out-of-range conventions are interpreted —
        /// everything else (GPU buffer upload, IsBillboardLOD) goes through this.</summary>
        public int GetBillboardStartLOD()
        {
            int meshCount = lodMeshes != null ? lodMeshes.Length : 0;
            if (billboardStartLOD < 0) return Mathf.Max(meshCount - 1, 0);   // legacy: last LOD
            if (billboardStartLOD >= meshCount) return int.MaxValue;          // explicit: never
            return billboardStartLOD;
        }

        /// <summary>True if the given mesh LOD renders as a camera-facing billboard.</summary>
        public bool IsBillboardLOD(int lod) => lod >= GetBillboardStartLOD();

        [Tooltip("Materials for each LOD's submeshes, index-aligned with lodMeshes (element i " +
                 "describes lodMeshes[i]'s submeshes, in submesh order).\n\n" +
                 "SUBMESH COUNT VARIES PER LOD — this is why it's per-LOD rather than one shared " +
                 "list. A hand-authored LOD6 (one triangle) genuinely has 1 submesh even if LOD0 " +
                 "has 3; a flat list shared across every LOD cannot represent that, and silently " +
                 "mismatches whichever LOD it doesn't fit — which is exactly what happened before " +
                 "this was made per-LOD.\n\n" +
                 "Use 'Sync Submesh Materials From Meshes' on the registry to resize every LOD's " +
                 "list to match its mesh's real submesh count, then fill in the (correctly sized, " +
                 "now-empty) slots. A single-material mesh just needs 1 slot filled per LOD.")]
        public SubmeshMaterialsPerLOD[] submeshMaterialsPerLOD;

        /// <summary>Material for a specific LOD's specific submesh, or null if out of range /
        /// unassigned. The single place both array dimensions are indexed together.</summary>
        public Material GetSubmeshMaterial(int lod, int submeshIndex)
        {
            if (submeshMaterialsPerLOD == null || lod < 0 || lod >= submeshMaterialsPerLOD.Length)
                return null;
            var entry = submeshMaterialsPerLOD[lod];
            return entry != null ? entry.ForSubmesh(submeshIndex) : null;
        }

        /// <summary>Number of submesh material slots authored for a given LOD (not necessarily
        /// the mesh's real submesh count — see the registry's sync tool to reconcile the two).</summary>
        public int GetSubmeshMaterialCount(int lod)
        {
            if (submeshMaterialsPerLOD == null || lod < 0 || lod >= submeshMaterialsPerLOD.Length)
                return 0;
            var entry = submeshMaterialsPerLOD[lod];
            return (entry?.submeshMaterials != null) ? entry.submeshMaterials.Length : 0;
        }

        [Tooltip("A global offset applied to each instance's height.")]
        public float heightOffset = 0f;

        [Tooltip("An additional height offset applied ONLY to LOD1+ instances to correct for global heightmap (RHalf) precision loss.")]
        public float lod1PlusHeightOffset = 0f;

        // ── Instance / pool behaviour ──────────────────────────────────────
        [Tooltip("If true, LOD1+ uses GPU instancing (blotch-based procedural pipeline). "
               + "If false, LOD1+ spawns GameObjects like LOD0. "
               + "LOD0 always spawns GameObjects regardless of this flag.")]
        public bool shouldInstance = true;

        [Tooltip("If true, this prototype is GPU-instanced at ALL LODs including LOD0. "
               + "Use for dense foliage (grass, algae) that has no colliders. "
               + "LOD0 GameObjects are NOT spawned for these prototypes. "
               + "Ignored when shouldInstance=false.")]
        public bool instanceAlways = false;

        [Header("Connector Points (authoring only — NEVER read at runtime)")]
        [Tooltip("Does this prototype have two connector points for spline/fence-line placement? " +
                 "This is the gate, not a default-zero value: leaving it false means 'not a fence-like " +
                 "prototype' unambiguously, so the spline tool can refuse to offer it rather than silently " +
                 "letting someone chain a hundred skyscrapers 1m apart.")]
        public bool hasConnectors = false;

        [Tooltip("Local-space offset of this prefab's 'start' connector, relative to its own pivot.")]
        public Vector3 connectorStartLocal = new Vector3(-0.5f, 0f, 0f);

        [Tooltip("Local-space offset of this prefab's 'end' connector, relative to its own pivot.")]
        public Vector3 connectorEndLocal = new Vector3(0.5f, 0f, 0f);

        /// <summary>Native segment length along the connector axis — the spacing the spline
        /// tool places instances at when hasConnectors is true.</summary>
        public float ConnectorSpacing => hasConnectors ? Vector3.Distance(connectorStartLocal, connectorEndLocal) : 0f;

        // Blotch radius/density live per-instance in BlotchOverrideDatabase (prototype defaults
        // included) and are baked into BlotchData by BlotchBaker — they are NOT per-prototype here.

        [Header("Blotch Conflict")]
        [Tooltip("Conflict category for the grid competition system. "
               + "1 = Grass, 2 = Canopy, 4 = Trunk. "
               + "Grass allows canopies on top, trunks block everything.")]
        public byte conflictCategory = 4; // Default to Trunk (blocks all)

        // ── Size variability ────────────────────────────────────────────────
        [Header("Size Variability")]
        [Tooltip("Deterministic size variation per instance. Same seed = same size in both prefab and instanced pipelines.")]
        public SizeVariabilitySettings sizeVariability = new SizeVariabilitySettings();

        // ── Material color override ─────────────────────────────────────────
        [Header("Material Color Override")]
        [Tooltip("Override the impostor material color. Leave white (1,1,1,1) to use the material's _Color property.")]
        public Color impostorColorOverride = Color.white;

        // ── Prefab reference ───────────────────────────────────────────────
        [Tooltip("Original prefab reference (for editor/debug LOD0 spawning, not used at runtime)")]
        public GameObject sourcePrefab;

        // ===== Far-LOD canopy vertex overlay =====
        // Written into UV0.x of batched (far-LOD) chunk meshes during ChunkBatcher.Add().
        // In the batched shader path UV0 is free (splatmap UV lives in UV1.xy instead),
        // so UV0.x is repurposed to carry an integer canopy palette index per vertex:
        //   0..4  = palette slot -> MapObjectPrototypeRegistry.canopyPalette[index]
        //
        // All 3 verts of any triangle whose footprint contains >= 1 tree of a canopy-enabled
        // prototype are stamped with canopyPaletteIndex at mesh-build time (ChunkBatcher.Add).
        // nointerpolation in the shader's Varyings keeps the value crisp at triangle edges;
        // since every vert in a canopy triangle shares the same index this is lossless.
        //
        // Non-batched (LOD0) chunks use UV0 for terrain splat UVs and are NEVER affected.
        // Re-entering play mode is required when canopyOverlayEnabled/canopyPaletteIndex changes
        // (UV0.x is written at runtime mesh-build time, not serialized).
        // Colour changes to MapObjectPrototypeRegistry.canopyPalette do NOT require re-baking.

        [Header("Far-LOD Canopy Vertex Overlay")]
        [Tooltip("Mark batched far-LOD chunk triangles containing instances of this prototype with a "
               + "solid canopy colour overlay. No effect on non-batched (close LOD0) chunks.")]
        public bool canopyOverlayEnabled = false;

        [Tooltip("Zero-based palette slot from MapObjectPrototypeRegistry.canopyPalette. "
             + "Valid range is 0..4 for the default 5-color palette.")]
        public int canopyPaletteIndex = 0;

        [Header("Per-LOD Canopy Mask Settings")]
        [Tooltip("Per-LOD canopy mask configuration for this prototype. "
               + "Controls mask resolution, blob soft-radius and opacity per LOD. "
               + "LOD 0 is disabled by default (close chunks show real objects, not blobs).")]
        public CanopyMaskSettings[] canopyMaskByLOD = new CanopyMaskSettings[]
        {
            new CanopyMaskSettings { enabled = false, maskSize = 8  },  // LOD 0 — real objects visible
            new CanopyMaskSettings { enabled = true,  maskSize = 32 },  // LOD 1
            new CanopyMaskSettings { enabled = true,  maskSize = 32 },  // LOD 2
            new CanopyMaskSettings { enabled = true,  maskSize = 32 },  // LOD 3
            new CanopyMaskSettings { enabled = true,  maskSize = 16 },  // LOD 4
            new CanopyMaskSettings { enabled = true,  maskSize = 16 },  // LOD 5
            new CanopyMaskSettings { enabled = true,  maskSize = 16 },  // LOD 6
            new CanopyMaskSettings { enabled = true,  maskSize = 8  },  // LOD 7
        };

        [Header("Use screen space LOD instead of per-chunk LOD")]
        public bool useDistanceLOD = false;

        [Tooltip("Chunk-LOD mode only (useDistanceLOD = false). Per-prototype LOD by CHUNK RING " +
               "distance from the centre chunk (the same Chebyshev BFS depth the terrain uses for " +
               "its own chunk LOD), instead of copying the chunk's LOD 1:1.\n\n" +
               "Index = mesh LOD, value = first ring at which that LOD starts. Element 0 is always " +
               "treated as 0. Example {0, 2, 4, 7}: rings 0-1 -> LOD0, rings 2-3 -> LOD1, " +
               "rings 4-6 -> LOD2, rings 7+ -> LOD3. Values must be non-decreasing. LODs past the " +
               "array's end are never selected; LODs past the mesh count clamp to the last mesh.\n\n" +
               "Leave EMPTY to keep the old behaviour (mesh LOD = chunk LOD). This table does NOT " +
               "follow later changes to the terrain's chunkDistanceByLOD — retune it if you change those.\n\n" +
               "Chunk LOD still governs everything that describes the TERRAIN chunk (height " +
               "sampling, density multiplier, prefab spawning at chunk LOD0, the LOD0 conflict grid). " +
               "If this table puts mesh LOD0 on a chunk whose chunk LOD is >= 1, those instances " +
               "skip conflict-grid deduplication (the grid only exists for chunk-LOD0 chunks).")]
        public int[] chunkRingsPerLOD = new int[0];

        [Tooltip("Variable-length LOD distance thresholds. "
            + "Element i = max screen-space distance for LOD i. The last element is the cull distance. "
            + "Length is unbounded — add as many LODs as the mesh array supports.")]
        public float[] lodDistancesVariable = new float[] { 20f, 40f, 80f, 120f };

        [Tooltip("Per-LOD density keep fraction for distance-mode pruning. 1 = keep all. "
            + "Length should match lodDistancesVariable. e.g. last entry 0.5 = 50% at the furthest LOD. "
            + "Pruning is probabilistic and stable per-instance (no shimmer).")]
        [Range(0f, 1f)] public float[] lodKeepFractions = new float[] { 1f, 1f, 1f, 1f };

        [Tooltip("PER-PROTOTYPE per-LOD horizontal (X/Z) width multiplier, applied on top of size " +
               "variability. Index = LOD; the LAST entry is reused for any higher LOD. Pair a low " +
               "lodKeepFractions value with a >1 width here: fewer but wider instances at far LODs " +
               "keeps coverage looking solid at a fraction of the instance count.\n\n" +
               "This must stay PER-PROTOTYPE (here, inside MapObjectPrototypeEntry) — a class-level " +
               "version has been mistakenly reintroduced more than once, which silently disconnects " +
               "it from the compute shader's per-prototype _ProtoWidthMultipliers buffer.")]
        public float[] lodWidthMultipliers = new float[] { 1f, 1f, 1f, 1f };

        [Tooltip("Distance-mode only. Per-band overrides, index-aligned with lodDistancesVariable: " +
                 "mode (Auto / Bias / Manual) and the width of the dithered transition zone at the band's " +
                 "far edge. Shorter than lodDistancesVariable (or empty) = remaining bands Auto with hard " +
                 "edges. lodKeepFractions / lodWidthMultipliers are only used by Manual bands (and by every " +
                 "band when Auto Thinning is off).")]
        public LODBandSettings[] lodBandSettings = new LODBandSettings[0];

        [Tooltip("PER-PROTOTYPE override for how many GPU instance slots each LOD bucket gets. " +
               "Index = LOD; the LAST entry is reused for any higher LOD, same convention as " +
               "lodWidthMultipliers. Leave EMPTY (default) to fall back to ImpostorRenderer's " +
               "global lodInstanceCapacities table.\n\n" +
               "The global table is sized for worst-case dense ground cover (wheat can genuinely " +
               "have hundreds of thousands of blades in view at LOD6) and every instanced prototype " +
               "pays that same flat cost per LOD whether it needs it or not — a single fully-LOD'd " +
               "prototype at global defaults costs 63.5 MB of the shared 2 GiB instance buffer " +
               "regardless of species. Sparse things (a large tree species that will never have " +
               "anywhere near a million individual trees visible at once) should override this down " +
               "to something realistic instead of silently eating wheat-sized capacity — that's what " +
               "pushed the instance buffer over the 2 GiB single-ComputeBuffer limit. " +
               "0 or a negative value at a given index falls back to the global table for THAT LOD only.")]
        public int[] lodInstanceCapacityOverride = new int[0];

        [Header("Auto Thinning (distance-based density + width, height never changes)")]
        [Tooltip("Beyond a start distance d0, keep = (d0 / d)^falloff (clamped to 1/maxWidth) and " +
                 "width = 1 / keep, so ground coverage stays constant while instance count drops. " +
                 "Works in both distance-LOD and chunk-ring mode. Per-band overrides: lodBandSettings. " +
                 "OFF = the old stepped lodKeepFractions / lodWidthMultipliers everywhere. " +
                 "Always off for prototypes with connectors (fences must not be thinned).")]
        public bool autoThinning = true;

        [Tooltip("d0: full density up to this distance (metres). 0 = automatic: the distance at which " +
                 "LOD0's width shrinks to ImpostorRenderer's Auto Thin Pixel Threshold on screen " +
                 "(follows FOV and resolution live).")]
        [Min(0f)] public float autoStartDistance = 0f;

        [Tooltip("Performance vs quality. 0 = never thin. 1 = each instance keeps the on-screen width it " +
                 "had at d0 (recommended). 2 = maximum thinning. ImpostorRenderer's global Auto Thin " +
                 "Falloff Offset is added on top (quality presets).")]
        [Range(0f, 2f)] public float autoFalloff = 1f;

        [Tooltip("Width cap. Once width reaches this, density stops falling (keep floor = 1 / maxWidth), " +
                 "so far instances never turn into absurd blobs.")]
        [Min(1f)] public float autoMaxWidth = 12f;

        [Tooltip("ON (default): once width hits autoMaxWidth, density KEEPS falling along the same " +
                 "curve while width stays capped — coverage fades out gradually toward the cull distance " +
                 "instead of ending in a hard edge. Fade starts at d0 x autoMaxWidth^(1/falloff) " +
                 "(e.g. falloff 1, maxWidth 12 -> 12 x d0); at twice that distance coverage is about half.\n" +
                 "OFF: density stops falling at 1/autoMaxWidth, so coverage stays full right up to the cull distance.")]
        public bool fadePastMaxWidth = true;

        [Tooltip("How much instances lean with the ground slope instead of standing along the planet's " +
                 "radius. 0 = upright (trees, posts), 1 = perpendicular to the ground. Ground cover " +
                 "(instanceAlways) widened by auto thinning also leans at least (1 - 1/width), because a wide, " +
                 "short instance standing upright on a hill sinks its uphill side underground. Trees and objects don't.")]
        [Range(0f, 1f)] public float slopeAlign = 0f;

        [Header("Instanced shadows")]
        [Tooltip("Mesh LOD used to draw this prototype's instanced shadow casters (near LOD0 instances). " +
                 "0 = the ImpostorRenderer's default; n = LOD n-1 (1 = full-detail LOD0). Clamped below the billboard LOD.")]
        [Min(0)] public int shadowProxyLODOverride = 0;
        [Tooltip("Instanced copies of this prototype cast no shadows at all (prefabs still do).")]
        public bool noInstancedShadows = false;

        /// <summary>
        /// Returns canopy mask settings for this prototype at the given chunk LOD.
        /// The index is clamped to the last valid tree LOD (lodMeshes.Length - 1) so that
        /// extra canopyMaskByLOD entries beyond the prototype's actual LOD count are ignored,
        /// and the last entry is reused for all further-out chunks.
        /// Returns null if the array is empty or lod is negative.
        /// </summary>
        public CanopyMaskSettings GetCanopyMaskSettingsForLOD(int lod)
        {
            if (canopyMaskByLOD == null || canopyMaskByLOD.Length == 0 || lod < 0)
                return null;
            int maxLOD = (lodMeshes != null && lodMeshes.Length > 0) ? lodMeshes.Length - 1 : canopyMaskByLOD.Length - 1;
            int clampedLod = Mathf.Min(lod, maxLOD);
            clampedLod = Mathf.Min(clampedLod, canopyMaskByLOD.Length - 1);
            return canopyMaskByLOD[clampedLod];
        }


        public bool ShouldSpawnAsPrefabAtLOD(int chunkLOD)
        {
            // Case 1: Never instance. Always spawn prefab at all LODs.
            if (!shouldInstance) return true;
            
            // Case 3: Always instance. Never spawn prefab.
            if (instanceAlways) return false;
            
            // Case 2: Instance at LOD1+, but spawn prefab at LOD0.
            return chunkLOD == 0;
        }

        /// <summary>
        /// Returns mesh for given LOD, clamped to available LODs.
        /// </summary>
        public Mesh GetMeshForLOD(int lod)
        {
            if (lodMeshes == null || lodMeshes.Length == 0) return null;
            int clampedLOD = Mathf.Clamp(lod, 0, lodMeshes.Length - 1);
            return lodMeshes[clampedLOD];
        }

        /// <summary>Returns true if this entry has valid render data (LOD0 mesh + LOD0's submesh 0 material).</summary>
        public bool IsValid => lodMeshes != null && lodMeshes.Length > 0 && lodMeshes[0] != null
            && GetSubmeshMaterial(0, 0) != null;

        /// <summary>Returns true if this entry should use GPU instancing for LOD1+.</summary>
        /// LOD0 always uses GameObjects for non-always-instanced prototypes.
        public bool IsInstancedLOD1Plus => shouldInstance && IsValid && !instanceAlways;

        /// <summary>Terrain blotches of this prototype are prefabs only inside the player's
        /// PrefabBubble; the GPU draws them everywhere else, LOD0 chunks included. Needs the
        /// GPU meshes (IsValid) and a prefab. Mirrored on the GPU as _ProtoFlags bit 2 (value 4).</summary>
        public bool UsesPrefabBubble => shouldInstance && !instanceAlways && IsValid && sourcePrefab != null;

        /// <summary>Returns true if this entry should be GPU-instanced at the given chunk LOD.
        /// For LOD0: only if <see cref="instanceAlways"/> is true.
        /// For LOD1+: if <see cref="shouldInstance"/> is true.
        /// </summary>
        public bool IsInstancedAtLOD(int chunkLOD)
        {
            if (!IsValid) return false;
            if (instanceAlways) return true;
            if (chunkLOD == 0) return false;
            return shouldInstance;
        }
    }

    [Tooltip("One entry per prototype index. Index in this array = prototypeIndex from baked data.")]
    public MapObjectPrototypeEntry[] entries;

    [Tooltip("Forest mix palette: blotches with the mix flag pick their species per tree from these mixes. " +
             "Members index into the entries above.")]
    public CustomTypes.ForestMixPalette forestMixPalette;

#if UNITY_EDITOR
    /// <summary>
    /// Resizes every entry's submeshMaterialsPerLOD to match each LOD mesh's REAL subMeshCount,
    /// preserving already-assigned materials at matching slots and only adding/removing empty
    /// slots at the end. Run this after changing any mesh's submesh layout (re-exporting from
    /// Blender, merging/splitting materials, hand-authoring a new LOD, etc.) — it turns "guess
    /// how many slots this LOD needs" into "click sync, then fill in the empty slots it made."
    /// </summary>
    [ContextMenu("Sync Submesh Materials From Meshes")]
    public void SyncSubmeshMaterialsFromMeshes()
    {
        if (entries == null) return;
        int changedEntries = 0, changedSlots = 0, autoFilledSlots = 0;

        for (int ei = 0; ei < entries.Length; ei++)
        {
            var e = entries[ei];
            if (e?.lodMeshes == null) continue;

            if (e.submeshMaterialsPerLOD == null || e.submeshMaterialsPerLOD.Length != e.lodMeshes.Length)
            {
                var resized = new SubmeshMaterialsPerLOD[e.lodMeshes.Length];
                for (int lod = 0; lod < resized.Length; lod++)
                {
                    resized[lod] = (e.submeshMaterialsPerLOD != null && lod < e.submeshMaterialsPerLOD.Length)
                        ? e.submeshMaterialsPerLOD[lod]
                        : new SubmeshMaterialsPerLOD();
                }
                e.submeshMaterialsPerLOD = resized;
                changedEntries++;
            }

            for (int lod = 0; lod < e.lodMeshes.Length; lod++)
            {
                if (e.lodMeshes[lod] == null) continue;

                int realSubmeshCount = Mathf.Max(1, e.lodMeshes[lod].subMeshCount);
                var perLod = e.submeshMaterialsPerLOD[lod] ??= new SubmeshMaterialsPerLOD();
                var oldMats = perLod.submeshMaterials;

                if (oldMats != null && oldMats.Length == realSubmeshCount) continue; // already correct

                var newMats = new Material[realSubmeshCount];
                if (oldMats != null)
                {
                    // Preserve existing assignments at matching indices — resizing shouldn't
                    // discard work already done on the slots that still line up.
                    for (int sm = 0; sm < Mathf.Min(oldMats.Length, realSubmeshCount); sm++)
                        newMats[sm] = oldMats[sm];
                }
                perLod.submeshMaterials = newMats;
                changedSlots++;
            }

            // ── Auto-fill the UNAMBIGUOUS case ──────────────────────────────────
            // A single-submesh LOD has exactly one slot to fill, and sourcePrefab's own
            // renderer is the one remaining source of truth for what that material should be
            // (the old flat `material` field this data used to live in was removed). Only
            // applies when the prefab's renderer itself has exactly one material — with 2+,
            // which one is "the" material is genuinely ambiguous and stays manual rather than
            // guessing (e.g. picking sharedMaterials[0] could silently assign the wrong one).
            if (e.sourcePrefab != null)
            {
                var renderer = e.sourcePrefab.GetComponentInChildren<Renderer>();
                if (renderer != null && renderer.sharedMaterials != null && renderer.sharedMaterials.Length == 1
                    && renderer.sharedMaterials[0] != null)
                {
                    Material singleMat = renderer.sharedMaterials[0];
                    for (int lod = 0; lod < e.lodMeshes.Length; lod++)
                    {
                        if (e.lodMeshes[lod] == null) continue;
                        var perLod = e.submeshMaterialsPerLOD[lod];
                        if (perLod?.submeshMaterials == null || perLod.submeshMaterials.Length != 1) continue;
                        if (perLod.submeshMaterials[0] != null) continue; // don't overwrite an existing assignment

                        perLod.submeshMaterials[0] = singleMat;
                        autoFilledSlots++;
                    }
                }
            }
        }

        UnityEditor.EditorUtility.SetDirty(this);
        Debug.Log($"[MapObjectPrototypeRegistry] Sync complete: resized {changedEntries} entr{(changedEntries == 1 ? "y" : "ies")}, " +
            $"{changedSlots} LOD material list(s) adjusted to match their mesh's real submesh count, " +
            $"{autoFilledSlots} single-submesh slot(s) auto-filled from sourcePrefab. " +
            "Check the Inspector for any remaining empty slots (multi-submesh LODs still need manual assignment).");
    }
#endif


    // ── Far-LOD canopy colour palette ────────────────────────────────────
    [Header("Far-LOD Canopy Palette")]
    [ColorUsage(showAlpha: false),
     Tooltip("Up to 5 canopy colours for the far-LOD batched terrain shader. "
           + "canopyPaletteIndex 0 -> slot [0], index 4 -> slot [4].")]
    public Color[] canopyPalette = new Color[5]
    {
        new Color(0.18f, 0.32f, 0.12f), // slot 0 - dark conifer
        new Color(0.30f, 0.42f, 0.18f), // slot 1 - medium deciduous
        new Color(0.38f, 0.50f, 0.22f), // slot 2 - light birch / poplar
        new Color(0.22f, 0.30f, 0.10f), // slot 3 - dense spruce
        new Color(0.40f, 0.48f, 0.28f), // slot 4 - mixed light forest
    };

    [Header("Canopy Mask Atlas")]
    [Tooltip("Global atlas size for canopy mask tiles. Must be a power of two.")]
    public int canopyMaskAtlasSize = 512;

    // ── Lookup ───────────────────────────────────────────────────────────

    /// <summary>
    /// Gets prototype entry by index, or null if invalid.
    /// </summary>
    public MapObjectPrototypeEntry GetEntry(int prototypeIndex)
    {
        if (entries == null || prototypeIndex < 0 || prototypeIndex >= entries.Length)
            return null;
        return entries[prototypeIndex];
    }

    // ── Validation ───────────────────────────────────────────────────────

    /// <summary>
    /// Validates all entries and logs warnings for invalid ones.
    /// </summary>
    public void ValidateAll()
    {
        if (entries == null)
        {
            Debug.LogWarning($"[MapObjectPrototypeRegistry] {name}: No entries assigned");
            return;
        }

        if (entries.Length > CustomTypes.BlotchData.MaxPrototypes)
            Debug.LogError($"[MapObjectPrototypeRegistry] {name}: {entries.Length} entries, but blotches and the GPU " +
                           $"path support {CustomTypes.BlotchData.MaxPrototypes}.");

        for (int i = 0; i < entries.Length; i++)
        {
            var p = entries[i];
            if (p == null)
            {
                Debug.LogWarning($"[MapObjectPrototypeRegistry] {name}: Entry[{i}] is null");
                continue;
            }

            if (p.shouldInstance)
            {
                if (p.lodMeshes == null || p.lodMeshes.Length == 0)
                    Debug.LogWarning($"[MapObjectPrototypeRegistry] {name}: Entry[{i}] '{p.name}' has no LOD meshes (required for LOD1+ instancing)");
                else if (p.lodMeshes[0] == null)
                    Debug.LogWarning($"[MapObjectPrototypeRegistry] {name}: Entry[{i}] '{p.name}' LOD0 mesh is null");

                var m0 = p.GetSubmeshMaterial(0, 0);
                if (m0 == null)
                    Debug.LogWarning($"[MapObjectPrototypeRegistry] {name}: Entry[{i}] '{p.name}' has no LOD0 submesh-0 material (required for LOD1+ instancing)");
                else if (!m0.enableInstancing)
                    Debug.LogWarning($"[MapObjectPrototypeRegistry] {name}: Entry[{i}] '{p.name}' LOD0 submesh-0 material doesn't have GPU Instancing enabled");

                for (int lod = 0; lod < p.lodMeshes.Length; lod++)
                {
                    if (p.lodMeshes[lod] == null) continue;
                    int meshSubmeshes = p.lodMeshes[lod].subMeshCount;
                    int authoredSlots = p.GetSubmeshMaterialCount(lod);
                    if (meshSubmeshes != authoredSlots)
                        Debug.LogWarning($"[MapObjectPrototypeRegistry] {name}: Entry[{i}] '{p.name}' LOD{lod} mesh " +
                            $"'{p.lodMeshes[lod].name}' has {meshSubmeshes} submesh(es) but {authoredSlots} material " +
                            "slot(s) are authored — run 'Sync Submesh Materials From Meshes' to fix.");
                }
            }
            else
            {
                if (p.sourcePrefab == null)
                    Debug.LogWarning($"[MapObjectPrototypeRegistry] {name}: Entry[{i}] '{p.name}' has no sourcePrefab (required when shouldInstance=false)");
            }

            if (p.canopyMaskByLOD != null && p.lodMeshes != null
                && p.canopyMaskByLOD.Length > p.lodMeshes.Length)
                Debug.LogWarning($"[MapObjectPrototypeRegistry] {name}: Entry[{i}] '{p.name}' "
                    + $"canopyMaskByLOD has {p.canopyMaskByLOD.Length} entries but only "
                    + $"{p.lodMeshes.Length} LOD mesh(es). "
                    + $"Entries [{p.lodMeshes.Length}..{p.canopyMaskByLOD.Length - 1}] will be ignored; "
                    + $"entry [{p.lodMeshes.Length - 1}] is used for all further LODs.");

            if (p.lodMeshes != null && p.billboardStartLOD >= p.lodMeshes.Length)
                Debug.Log($"[MapObjectPrototypeRegistry] {name}: Entry[{i}] '{p.name}' billboardStartLOD="
                    + $"{p.billboardStartLOD} >= lodMeshes.Length ({p.lodMeshes.Length}) — no LOD is billboarded. "
                    + "Intended if this prototype has no billboard; otherwise set it to the first billboard LOD (or -1 for the last LOD).");
        }
    }

    private void OnValidate()
    {
        // Auto-populate names from source prefabs in editor
        if (entries != null)
        {
            for (int i = 0; i < entries.Length; i++)
            {
                var p = entries[i];
                if (p == null) continue;
                if (string.IsNullOrEmpty(p.name) && p.sourcePrefab != null)
                    p.name = p.sourcePrefab.name;
            }
        }
    }
}