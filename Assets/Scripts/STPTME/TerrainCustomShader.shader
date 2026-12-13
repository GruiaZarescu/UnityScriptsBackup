Shader "Custom/TerrainCustomShader"
{
    Properties
    {
        [NoScaleOffset] _LayerDiffuseArray("Layer Diffuse Array", 2DArray) = "white" {}

        [NoScaleOffset] _SplatmapArray_T0("Splatmap Group0 Tier0", 2DArray) = "white" {}
        [NoScaleOffset] _SplatmapArray_T1("Splatmap Group0 Tier1", 2DArray) = "white" {}
        [NoScaleOffset] _SplatmapArray_T2("Splatmap Group0 Tier2", 2DArray) = "white" {}
        [NoScaleOffset] _SplatmapArray_T3("Splatmap Group0 Tier3", 2DArray) = "white" {}

        [NoScaleOffset] _SplatmapArray1_T0("Splatmap Group1 Tier0", 2DArray) = "black" {}
        [NoScaleOffset] _SplatmapArray1_T1("Splatmap Group1 Tier1", 2DArray) = "black" {}
        [NoScaleOffset] _SplatmapArray1_T2("Splatmap Group1 Tier2", 2DArray) = "black" {}
        [NoScaleOffset] _SplatmapArray1_T3("Splatmap Group1 Tier3", 2DArray) = "black" {}

        // Group 2 extends the layer budget from 8 to 12 (4 weights per RGBA texture).
        [NoScaleOffset] _SplatmapArray2_T0("Splatmap Group2 Tier0", 2DArray) = "black" {}
        [NoScaleOffset] _SplatmapArray2_T1("Splatmap Group2 Tier1", 2DArray) = "black" {}
        [NoScaleOffset] _SplatmapArray2_T2("Splatmap Group2 Tier2", 2DArray) = "black" {}
        [NoScaleOffset] _SplatmapArray2_T3("Splatmap Group2 Tier3", 2DArray) = "black" {}

        // Heightmap-derived world-space normal maps (Phase 2 NdotL system).
        // Independent tier mapping from splatmaps (per-LOD configurable in the bake settings).
        // Encoded as RGB8 = (worldNormal * 0.5 + 0.5) * 255.
        [NoScaleOffset] _NormalmapArray_T0("Normalmap Tier0", 2DArray) = "white" {}
        [NoScaleOffset] _NormalmapArray_T1("Normalmap Tier1", 2DArray) = "white" {}
        [NoScaleOffset] _NormalmapArray_T2("Normalmap Tier2", 2DArray) = "white" {}
        [NoScaleOffset] _NormalmapArray_T3("Normalmap Tier3", 2DArray) = "white" {}

        _SplatSliceIndex("Splat Slice Index", Float) = 0
        _SplatTier("Splat Tier", Float) = 0
        _NormalSliceIndex("Normal Slice Index", Float) = -1
        _NormalTier("Normal Tier", Float) = 0
        _UVOffsetScale("UV OffsetScale", Vector) = (0, 0, 1, 1)
        _NormalUVOffsetScale("Normal UV OffsetScale", Vector) = (0, 0, 1, 1)

        _LayerCount("Layer Count", Float) = 1
        _SplatGroupCount("Splat Group Count", Float) = 1

        [Header(Lighting)]
        // Hemisphere ambient: sky-facing surfaces get SkyAmbient, ground-facing get GroundAmbient.
        // Blended by how much the surface normal points away from the sphere center.
        // Update both from script during day-night cycle to match sun/sky colors.
        [HDR] _SkyAmbientColor("Sky Ambient", Color) = (0.05, 0.06, 0.08, 1)
        [HDR] _GroundAmbientColor("Ground Ambient", Color) = (0.02, 0.015, 0.01, 1)
        // Positive = blurrier (reduces sandpaper from afar). Start at 0, increase if distant terrain looks noisy.
        _TexLODBias("Texture LOD Bias", Range(0, 4)) = 1
        // 0 = smooth sphere normals (no terrain detail), 1 = full mesh normals (maximum terrain detail).
        _NormalStrength("Normal Strength", Range(0, 1)) = 0.5

        [Header(Albedo Noise)]
        // Noise cells per metre (one cell ~ 1/scale m). Breaks up texture tiling on bare ground.
        _AlbedoNoiseScale("Noise Scale", Float) = 0.3
        [Range(0, 1)] _AlbedoNoiseStrength("Noise Strength", Range(0, 1)) = 0.2
        // Tileable value noise, R = base octave (32 cells per tile), G = double-frequency octave.
        // Generated at runtime by ChunkMaterialManager; "gray" fallback = no tint.
        [NoScaleOffset] _TerrainNoiseTex("Noise Texture (runtime-generated)", 2D) = "gray" {}

        // Uniform cell path: when USE_SINGLE_LAYER is active, this float selects
        // which layer index from _LayerDiffuseArray to sample (no splatmap needed).
        _UniformDominantLayer("Uniform Dominant Layer", Float) = 0

        [Header(Debug)]
        [KeywordEnum(Off, Albedo, NdotL, Normals)] _DEBUGMODE("Debug Mode", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Geometry"
        }

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            Cull Back
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile _ BATCHED_CHUNKS
            #pragma multi_compile _ _DEBUGMODE_ALBEDO _DEBUGMODE_NDOTL _DEBUGMODE_NORMALS
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile _ _CLUSTER_LIGHT_LOOP
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #pragma multi_compile _ _LIGHT_LAYERS
            #pragma multi_compile _ LIGHTMAP_SHADOW_MIXING
            #pragma multi_compile _ SHADOWS_SHADOWMASK
            #pragma multi_compile_fragment _ _LIGHT_COOKIES
            #pragma multi_compile _ EVALUATE_SH_MIXED EVALUATE_SH_VERTEX
            #pragma multi_compile_fog

            // GpuCostProbe measurement switches. Uniform (dynamic) branches: no extra variants,
            // all off in normal play. Enabled one at a time via Shader.EnableKeyword by the probe.
            #pragma dynamic_branch _ TERRAIN_PROBE_NO_NOISE
            #pragma dynamic_branch _ TERRAIN_PROBE_ONE_PLANE
            #pragma dynamic_branch _ TERRAIN_PROBE_NO_TEX
            #pragma dynamic_branch _ TERRAIN_PROBE_UNLIT

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float2 uv : TEXCOORD0;
            #ifdef BATCHED_CHUNKS
                float4 uv1 : TEXCOORD1;
                float2 uv2 : TEXCOORD2; // (normalSliceIndex, normalTier) per vertex
                float2 uv3 : TEXCOORD3; // precomputed normal UV with normal-tile border compensation
            #endif
            };

            struct Varyings
            {
                float4 positionHCS : SV_POSITION;
                float2 splatUV : TEXCOORD0;
                float3 positionWS : TEXCOORD1;
                nointerpolation float sliceIndex : TEXCOORD2;
                nointerpolation float tier : TEXCOORD3;
                float3 normalWS : TEXCOORD4;
                half3 vertexSH : TEXCOORD5;
            #ifdef USE_APV_PROBE_OCCLUSION
                float4 probeOcclusion : TEXCOORD6;
            #endif
            #if defined(REQUIRES_VERTEX_SHADOW_COORD_INTERPOLATOR)
                float4 shadowCoord : TEXCOORD7;
            #endif
                half fogFactor : TEXCOORD8;
                nointerpolation float normalSliceIndex : TEXCOORD9;
                nointerpolation float normalTier : TEXCOORD10;
                float2 normalUV : TEXCOORD11;
            };

            TEXTURE2D_ARRAY(_LayerDiffuseArray);
            SAMPLER(sampler_linear_repeat); // wrap sampler for triplanar diffuse tiling

            TEXTURE2D_ARRAY(_SplatmapArray_T0);
            SAMPLER(sampler_linear_clamp); // shared sampler for all splat/normal/diffuse arrays
            TEXTURE2D_ARRAY(_SplatmapArray_T1);
            TEXTURE2D_ARRAY(_SplatmapArray_T2);
            TEXTURE2D_ARRAY(_SplatmapArray_T3);

            TEXTURE2D_ARRAY(_SplatmapArray1_T0);
            TEXTURE2D_ARRAY(_SplatmapArray1_T1);
            TEXTURE2D_ARRAY(_SplatmapArray1_T2);
            TEXTURE2D_ARRAY(_SplatmapArray1_T3);

            TEXTURE2D_ARRAY(_SplatmapArray2_T0);
            TEXTURE2D_ARRAY(_SplatmapArray2_T1);
            TEXTURE2D_ARRAY(_SplatmapArray2_T2);
            TEXTURE2D_ARRAY(_SplatmapArray2_T3);

            TEXTURE2D_ARRAY(_NormalmapArray_T0);
            TEXTURE2D_ARRAY(_NormalmapArray_T1);
            TEXTURE2D_ARRAY(_NormalmapArray_T2);
            TEXTURE2D_ARRAY(_NormalmapArray_T3);

            TEXTURE2D(_TerrainNoiseTex);

            CBUFFER_START(UnityPerMaterial)
                float _SplatSliceIndex;
                float _SplatTier;
                float _NormalSliceIndex;
                float _NormalTier;
                float4 _UVOffsetScale;
                float4 _NormalUVOffsetScale;
                float _LayerCount;
                float _SplatGroupCount;
                float4 _LayerTiling[12];   // 12 layers (3 splat groups x 4 weights)
                half4 _SkyAmbientColor;
                half4 _GroundAmbientColor;
                float _TexLODBias;
                float _NormalStrength;
                float _AlbedoNoiseScale;
                float _AlbedoNoiseStrength;
                float _UniformDominantLayer;
            CBUFFER_END

            Varyings vert(Attributes IN)
            {
                Varyings OUT;

                VertexPositionInputs vertexInput = GetVertexPositionInputs(IN.positionOS.xyz);
                OUT.positionHCS = vertexInput.positionCS;
                OUT.positionWS = vertexInput.positionWS;
                OUT.normalWS = TransformObjectToWorldNormal(IN.normalOS);
                
            #ifdef BATCHED_CHUNKS
                OUT.splatUV = IN.uv1.xy;
                OUT.sliceIndex = IN.uv1.z;
                OUT.tier = IN.uv1.w;
                OUT.normalSliceIndex = IN.uv2.x;
                OUT.normalTier = IN.uv2.y;
                OUT.normalUV = IN.uv3;
            #else
                float2 uv = IN.uv * _UVOffsetScale.zw + _UVOffsetScale.xy;
                OUT.splatUV = clamp(uv, float2(1e-5, 1e-5), float2(1.0 - 1e-5, 1.0 - 1e-5));
                float2 normalUV = IN.uv * _NormalUVOffsetScale.zw + _NormalUVOffsetScale.xy;
                OUT.normalUV = clamp(normalUV, float2(1e-5, 1e-5), float2(1.0 - 1e-5, 1.0 - 1e-5));
                OUT.sliceIndex = _SplatSliceIndex;
                OUT.tier = _SplatTier;
                OUT.normalSliceIndex = _NormalSliceIndex;
                OUT.normalTier = _NormalTier;
            #endif

            #if defined(REQUIRES_VERTEX_SHADOW_COORD_INTERPOLATOR)
                OUT.shadowCoord = GetShadowCoord(vertexInput);
            #endif

                OUT.fogFactor = ComputeFogFactor(vertexInput.positionCS.z);

                OUTPUT_SH4(OUT.positionWS, OUT.normalWS.xyz, GetWorldSpaceNormalizeViewDir(OUT.positionWS), OUT.vertexSH, OUT.probeOcclusion);

                return OUT;
            }

            float4 SampleSplatGroup0(float2 splatUV, float slice, int tier)
            {
                if (tier <= 0) return SAMPLE_TEXTURE2D_ARRAY(_SplatmapArray_T0, sampler_linear_clamp, splatUV, slice);
                if (tier == 1) return SAMPLE_TEXTURE2D_ARRAY(_SplatmapArray_T1, sampler_linear_clamp, splatUV, slice);
                if (tier == 2) return SAMPLE_TEXTURE2D_ARRAY(_SplatmapArray_T2, sampler_linear_clamp, splatUV, slice);
                return SAMPLE_TEXTURE2D_ARRAY(_SplatmapArray_T3, sampler_linear_clamp, splatUV, slice);
            }

            float4 SampleSplatGroup1(float2 splatUV, float slice, int tier)
            {
                if (tier <= 0) return SAMPLE_TEXTURE2D_ARRAY(_SplatmapArray1_T0, sampler_linear_clamp, splatUV, slice);
                if (tier == 1) return SAMPLE_TEXTURE2D_ARRAY(_SplatmapArray1_T1, sampler_linear_clamp, splatUV, slice);
                if (tier == 2) return SAMPLE_TEXTURE2D_ARRAY(_SplatmapArray1_T2, sampler_linear_clamp, splatUV, slice);
                return SAMPLE_TEXTURE2D_ARRAY(_SplatmapArray1_T3, sampler_linear_clamp, splatUV, slice);
            }

            float4 SampleSplatGroup2(float2 splatUV, float slice, int tier)
            {
                if (tier <= 0) return SAMPLE_TEXTURE2D_ARRAY(_SplatmapArray2_T0, sampler_linear_clamp, splatUV, slice);
                if (tier == 1) return SAMPLE_TEXTURE2D_ARRAY(_SplatmapArray2_T1, sampler_linear_clamp, splatUV, slice);
                if (tier == 2) return SAMPLE_TEXTURE2D_ARRAY(_SplatmapArray2_T2, sampler_linear_clamp, splatUV, slice);
                return SAMPLE_TEXTURE2D_ARRAY(_SplatmapArray2_T3, sampler_linear_clamp, splatUV, slice);
            }

            // Returns a unit world-space surface normal sampled from the per-tier heightmap normal map.
            float3 SampleHeightmapNormal(float2 splatUV, float slice, int tier)
            {
                float4 packed;
                if (tier <= 0)      packed = SAMPLE_TEXTURE2D_ARRAY(_NormalmapArray_T0, sampler_linear_clamp, splatUV, slice);
                else if (tier == 1) packed = SAMPLE_TEXTURE2D_ARRAY(_NormalmapArray_T1, sampler_linear_clamp, splatUV, slice);
                else if (tier == 2) packed = SAMPLE_TEXTURE2D_ARRAY(_NormalmapArray_T2, sampler_linear_clamp, splatUV, slice);
                else                packed = SAMPLE_TEXTURE2D_ARRAY(_NormalmapArray_T3, sampler_linear_clamp, splatUV, slice);
                // (n*0.5 + 0.5) → n * 2 - 1
                return normalize(packed.rgb * 2.0 - 1.0);
            }

            // Per-pixel triplanar setup, computed ONCE per pixel instead of once per layer.
            // Both the blend weights and the position derivatives are layer-independent —
            // previously they were recomputed inside SampleLayerDiffuse for every active layer,
            // which for a 3-layer blend meant doing identical work three times over.
            struct TriplanarCtx
            {
                float3 blend;                 // normalized per-plane weights (x=YZ, y=XZ, z=XY)
                float2 dYZ_dx, dYZ_dy;        // d(positionWS.yz) — divide by tileSize per layer
                float2 dXZ_dx, dXZ_dy;
                float2 dXY_dx, dXY_dy;
            };

            TriplanarCtx BuildTriplanarCtx(float3 positionWS, float3 normalWS)
            {
                TriplanarCtx ctx;

                ctx.blend = pow(abs(normalWS), 3.0);
                ctx.blend /= (ctx.blend.x + ctx.blend.y + ctx.blend.z + 1e-6);

                // ddx/ddy are linear, so ddx(p/tileSize) == ddx(p)/tileSize and tileSize is
                // uniform across pixels — the division can be deferred to the per-layer sample.
                float gradScale = exp2(_TexLODBias);
                ctx.dYZ_dx = ddx(positionWS.yz) * gradScale;
                ctx.dYZ_dy = ddy(positionWS.yz) * gradScale;
                ctx.dXZ_dx = ddx(positionWS.xz) * gradScale;
                ctx.dXZ_dy = ddy(positionWS.xz) * gradScale;
                ctx.dXY_dx = ddx(positionWS.xy) * gradScale;
                ctx.dXY_dy = ddy(positionWS.xy) * gradScale;

                return ctx;
            }

            // Planes contributing less than this are skipped. Because blend uses pow(...,3),
            // a plane below this threshold contributes well under 1% of the final colour —
            // visually indistinguishable, but it saves a full texture fetch per layer.
            // On a sphere the surface normal is essentially the radial direction, so the set of
            // significant planes is near-constant across any given view: the branch is highly
            // COHERENT across neighbouring pixels, which is what makes skipping actually pay off
            // (unlike a per-layer weight branch, which diverges at every biome boundary).
            #define TRIPLANAR_PLANE_EPSILON 0.05

            // Triplanar sampling: blend texture from up to 3 projection planes weighted by
            // surface normal. Uses explicit gradients (ddx/ddy) for correct mip selection at
            // glancing angles — and, critically, because implicit derivatives are undefined
            // inside the divergent branches used here and by the caller's layer selection.
            float3 SampleLayerDiffuse(int layerIndex, float3 positionWS, TriplanarCtx ctx)
            {
                float4 layerParams = _LayerTiling[layerIndex];
                float2 tileSize = max(layerParams.xy, float2(1e-5, 1e-5));
                float2 tileOffset = layerParams.zw;
                float2 invTile = 1.0 / tileSize;

                // Probe: only the dominant projection plane (measures what triplanar blending costs).
                if (TERRAIN_PROBE_ONE_PLANE)
                {
                    float2 uv1p; float2 g1x; float2 g1y;
                    if (ctx.blend.x >= ctx.blend.y && ctx.blend.x >= ctx.blend.z) { uv1p = positionWS.yz; g1x = ctx.dYZ_dx; g1y = ctx.dYZ_dy; }
                    else if (ctx.blend.y >= ctx.blend.z)                          { uv1p = positionWS.xz; g1x = ctx.dXZ_dx; g1y = ctx.dXZ_dy; }
                    else                                                          { uv1p = positionWS.xy; g1x = ctx.dXY_dx; g1y = ctx.dXY_dy; }
                    return SAMPLE_TEXTURE2D_ARRAY_GRAD(_LayerDiffuseArray, sampler_linear_repeat, uv1p * invTile + tileOffset, layerIndex,
                               g1x * invTile, g1y * invTile).rgb;
                }

                float3 result = float3(0, 0, 0);

                UNITY_BRANCH
                if (ctx.blend.x > TRIPLANAR_PLANE_EPSILON)
                {
                    float2 uvYZ = positionWS.yz * invTile + tileOffset;
                    result += SAMPLE_TEXTURE2D_ARRAY_GRAD(_LayerDiffuseArray, sampler_linear_repeat, uvYZ, layerIndex,
                                  ctx.dYZ_dx * invTile, ctx.dYZ_dy * invTile).rgb * ctx.blend.x;
                }

                UNITY_BRANCH
                if (ctx.blend.y > TRIPLANAR_PLANE_EPSILON)
                {
                    float2 uvXZ = positionWS.xz * invTile + tileOffset;
                    result += SAMPLE_TEXTURE2D_ARRAY_GRAD(_LayerDiffuseArray, sampler_linear_repeat, uvXZ, layerIndex,
                                  ctx.dXZ_dx * invTile, ctx.dXZ_dy * invTile).rgb * ctx.blend.y;
                }

                UNITY_BRANCH
                if (ctx.blend.z > TRIPLANAR_PLANE_EPSILON)
                {
                    float2 uvXY = positionWS.xy * invTile + tileOffset;
                    result += SAMPLE_TEXTURE2D_ARRAY_GRAD(_LayerDiffuseArray, sampler_linear_repeat, uvXY, layerIndex,
                                  ctx.dXY_dx * invTile, ctx.dXY_dy * invTile).rgb * ctx.blend.z;
                }

                // Skipped planes drop a little total weight; renormalising keeps brightness
                // identical to sampling all three.
                float kept = (ctx.blend.x > TRIPLANAR_PLANE_EPSILON ? ctx.blend.x : 0.0)
                           + (ctx.blend.y > TRIPLANAR_PLANE_EPSILON ? ctx.blend.y : 0.0)
                           + (ctx.blend.z > TRIPLANAR_PLANE_EPSILON ? ctx.blend.z : 0.0);
                return result / max(kept, 1e-5);
            }

            half4 frag(Varyings IN) : SV_Target
            {
                float uniformDL = _UniformDominantLayer;

            #ifdef BATCHED_CHUNKS
                // Batched geometry shares ONE material, so _UniformDominantLayer can't be set
                // per chunk — it's fixed at -1 for the whole batch. The per-chunk uniform layer
                // therefore travels through the vertex stream, encoded by ChunkBatcher.Add into
                // sliceIndex as -(layer + 2). Without this decode, uniform cells fell through to
                // the multi-layer path and sampled the splat array at a negative index, which
                // clamps to slice 0 — making entire cells render whichever cell owned slice 0.
                // -1 (no splatmap, not uniform — a genuine missing-file case) decodes to layer 0
                // here rather than sampling slice 0 garbage.
                if (IN.sliceIndex < -0.5)
                    uniformDL = max(0.0, -IN.sliceIndex - 2.0);
            #endif
                float3 blended;
                float3 normalWS;
                float3 terrainNormal;

                if (IN.normalSliceIndex >= 0.0)
                {
                    int nTier = clamp((int)round(IN.normalTier), 0, 3);
                    terrainNormal = SampleHeightmapNormal(IN.normalUV, IN.normalSliceIndex, nTier);
                }
                else
                {
                    terrainNormal = normalize(IN.normalWS);
                }
                float3 sphereNormal = normalize(IN.positionWS);
                normalWS = normalize(lerp(sphereNormal, terrainNormal, _NormalStrength));

                // Layer-independent triplanar setup: computed once here rather than repeated
                // inside every SampleLayerDiffuse call.
                TriplanarCtx triCtx = BuildTriplanarCtx(IN.positionWS, normalWS);

                if (TERRAIN_PROBE_NO_TEX)
                {
                    // Probe: constant albedo, no splat or diffuse fetches.
                    blended = float3(0.35, 0.40, 0.30);
                }
                else if (uniformDL >= 0.0)
                {
                    // Single-layer path: skip splatmap entirely, sample the dominant layer's diffuse.
                    // _UniformDominantLayer is set per-chunk by ChunkMaterialManager on the material;
                    // values < 0 mean "use the standard multi-layer path" (non-uniform cell).
                    int dl = clamp((int)round(uniformDL), 0, (int)round(_LayerCount) - 1);
                    blended = SampleLayerDiffuse(dl, IN.positionWS, triCtx);
                }
                else
                {
                    // Multi-layer (standard) path: sample splatmaps, blend the strongest layers.
                    int tier = clamp((int)round(IN.tier), 0, 3);
                    float slice = IN.sliceIndex;
                    float2 splatUV = IN.splatUV;

                    int groupCount = clamp((int)round(_SplatGroupCount), 1, 3);

                    float4 weights0 = SampleSplatGroup0(splatUV, slice, tier);
                    float4 weights1 = (groupCount > 1) ? SampleSplatGroup1(splatUV, slice, tier) : float4(0, 0, 0, 0);
                    float4 weights2 = (groupCount > 2) ? SampleSplatGroup2(splatUV, slice, tier) : float4(0, 0, 0, 0);

                    float weights[12];
                    weights[0]  = max(weights0.r, 0.0);
                    weights[1]  = max(weights0.g, 0.0);
                    weights[2]  = max(weights0.b, 0.0);
                    weights[3]  = max(weights0.a, 0.0);
                    weights[4]  = max(weights1.r, 0.0);
                    weights[5]  = max(weights1.g, 0.0);
                    weights[6]  = max(weights1.b, 0.0);
                    weights[7]  = max(weights1.a, 0.0);
                    weights[8]  = max(weights2.r, 0.0);
                    weights[9]  = max(weights2.g, 0.0);
                    weights[10] = max(weights2.b, 0.0);
                    weights[11] = max(weights2.a, 0.0);

                    int maxLayers = clamp((int)round(_LayerCount), 1, 12);

                    // TOP-N SELECTION.
                    // Previously this looped over every layer and relied on `if (w < eps) continue`
                    // to skip. That branch diverges at biome boundaries (GPUs run pixels in
                    // lockstep groups, so if ANY pixel needs layer j, the whole group pays for it),
                    // and its cost grew with the layer count — making 12 layers strictly more
                    // expensive than 8. Selecting the N strongest weights up front makes the shader
                    // cost FIXED regardless of how many layers exist, so 12 layers costs exactly
                    // what 3 does. In practice only 2-3 layers overlap (biome edges), and a 4th
                    // layer at a few percent weight is not perceptible, so nothing visible is lost.
                    // All 12 layers stay paintable; only the 3 strongest per pixel are sampled.
                    #define BLEND_LAYER_COUNT 3
                    int   bestIdx[BLEND_LAYER_COUNT];
                    float bestW[BLEND_LAYER_COUNT];

                    [unroll]
                    for (int k = 0; k < BLEND_LAYER_COUNT; k++) { bestIdx[k] = 0; bestW[k] = 0.0; }

                    for (int i = 0; i < 12; i++)
                    {
                        if (i >= maxLayers) break;
                        float w = weights[i];

                        // Insertion into a tiny descending-sorted list. Pure ALU on a 4-element
                        // array — far cheaper than the texture fetch it may avoid.
                        [unroll]
                        for (int k = 0; k < BLEND_LAYER_COUNT; k++)
                        {
                            if (w > bestW[k])
                            {
                                [unroll]
                                for (int m = BLEND_LAYER_COUNT - 1; m > k; m--)
                                {
                                    bestW[m]   = bestW[m - 1];
                                    bestIdx[m] = bestIdx[m - 1];
                                }
                                bestW[k]   = w;
                                bestIdx[k] = i;
                                break;
                            }
                        }
                    }

                    float totalWeight = 0.0;
                    [unroll]
                    for (int t = 0; t < BLEND_LAYER_COUNT; t++)
                        totalWeight += bestW[t];
                    totalWeight = max(totalWeight, 1e-5);

                    blended = float3(0, 0, 0);
                    [unroll]
                    for (int b = 0; b < BLEND_LAYER_COUNT; b++)
                    {
                        float w = bestW[b] / totalWeight;
                        if (w <= 0.0001) continue;
                        blended += SampleLayerDiffuse(bestIdx[b], IN.positionWS, triCtx) * w;
                    }
                }

                // Cheap albedo noise: modulate the final blended color in world space to break up
                // repeated triplanar texture patterns. One fetch from a small tileable noise
                // texture (R = base octave, G = double-frequency octave) replaces the old
                // sine-hash Perlin math. 32 noise cells per texture tile, so 1/32 maps one cell
                // to 1/_AlbedoNoiseScale metres, same scale as before.
                // The noise amount is scaled by surface brightness: bright surfaces (snow)
                // get almost no noise so they don't look dirty; dark surfaces get full noise.
                if (_AlbedoNoiseStrength > 0.0001 && !TERRAIN_PROBE_NO_NOISE)
                {
                    float brightness = dot(blended, float3(0.299, 0.587, 0.114));
                    float noiseAmount = lerp(_AlbedoNoiseStrength * 1.4, _AlbedoNoiseStrength * 0.15, brightness);

                    float2 noiseUV = IN.positionWS.xz * (_AlbedoNoiseScale * (1.0 / 32.0));
                    half2 nn = SAMPLE_TEXTURE2D(_TerrainNoiseTex, sampler_linear_repeat, noiseUV).rg;
                    float n1 = nn.r;
                    float n2 = nn.g;

                    float tint = lerp(1.0 - noiseAmount, 1.0 + noiseAmount, n1);
                    float tint2 = lerp(1.0 - noiseAmount * 0.35, 1.0 + noiseAmount * 0.35, n2);

                    blended *= lerp(tint, tint2, 0.35);
                }

                // Probe: plain N.L, skips shadows, SH, light loop and fog (measures lighting cost).
                if (TERRAIN_PROBE_UNLIT)
                {
                    half nlp = saturate(dot(normalWS, _MainLightPosition.xyz));
                    return half4(blended * (nlp * 0.8h + 0.2h), 1);
                }

                // Simple diffuse lighting (cartoon look): sun N.L with shadows, hemisphere + SH
                // ambient, additional lights as Lambert. No PBR BRDF, no specular, no reflection
                // probe sampling.
                InputData inputData = (InputData)0;
                inputData.positionWS = IN.positionWS;
                inputData.normalWS = normalWS; // already normalized
                inputData.viewDirectionWS = GetWorldSpaceNormalizeViewDir(IN.positionWS);

                #if defined(REQUIRES_VERTEX_SHADOW_COORD_INTERPOLATOR)
                    inputData.shadowCoord = IN.shadowCoord;
                #elif defined(MAIN_LIGHT_CALCULATE_SHADOWS)
                    inputData.shadowCoord = TransformWorldToShadowCoord(IN.positionWS);
                #else
                    inputData.shadowCoord = float4(0, 0, 0, 0);
                #endif

                inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(IN.positionHCS);
                inputData.fogCoord = InitializeInputDataFog(float4(IN.positionWS, 1.0), IN.fogFactor);
                inputData.shadowMask = half4(1, 1, 1, 1);

                // Hemisphere ambient: blend sky vs ground color by how much the normal
                // points away from the sphere center (works correctly on all 6 cube faces).
                // Combined with the SH probe for any remaining directional information.
                half3 sh;
                #if !defined(LIGHTMAP_ON) && (defined(PROBE_VOLUMES_L1) || defined(PROBE_VOLUMES_L2))
                    sh = SAMPLE_GI(IN.vertexSH,
                        GetAbsolutePositionWS(IN.positionWS),
                        normalWS,
                        inputData.viewDirectionWS,
                        IN.positionHCS.xy,
                        IN.probeOcclusion,
                        inputData.shadowMask);
                #else
                    sh = SampleSHPixel(IN.vertexSH, normalWS);
                #endif
                // skyFactor: 1 = surface faces open sky, 0 = vertical, -1 = overhang/cave
                half skyFactor = dot(normalWS, normalize(IN.positionWS)) * 0.5h + 0.5h;
                inputData.bakedGI = sh + lerp(_GroundAmbientColor.rgb, _SkyAmbientColor.rgb, skyFactor);

                SurfaceData surfaceData = (SurfaceData)0;
                surfaceData.albedo = blended;
                surfaceData.alpha = 1.0;
                surfaceData.metallic = 0.0;
                surfaceData.specular = half3(0, 0, 0);
                surfaceData.smoothness = 0.0; // diffuse only (no _SPECULAR_COLOR -> no specular term)
                surfaceData.normalTS = half3(0, 0, 1);
                surfaceData.emission = half3(0, 0, 0);
                surfaceData.occlusion = 1.0;

                // Debug visualization modes
                #if defined(_DEBUGMODE_ALBEDO)
                    return half4(blended, 1);
                #elif defined(_DEBUGMODE_NDOTL)
                    Light dbgLight2 = GetMainLight();
                    half ndotl = saturate(dot(normalWS, dbgLight2.direction));
                    return half4(ndotl, ndotl, ndotl, 1);
                #elif defined(_DEBUGMODE_NORMALS)
                    return half4(normalWS * 0.5 + 0.5, 1);
                #endif

                half4 finalColor = UniversalFragmentBlinnPhong(inputData, surfaceData);
                finalColor.rgb = MixFog(finalColor.rgb, inputData.fogCoord);

                return finalColor;
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }

            ZWrite On
            ZTest LEqual
            ColorMask R
            Cull Back

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex DepthVert
            #pragma fragment DepthFrag
            #pragma multi_compile _ BATCHED_CHUNKS

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct DepthAttributes
            {
                float4 positionOS : POSITION;
            };

            struct DepthVaryings
            {
                float4 positionHCS : SV_POSITION;
            };

            DepthVaryings DepthVert(DepthAttributes IN)
            {
                DepthVaryings OUT;
                OUT.positionHCS = TransformObjectToHClip(IN.positionOS.xyz);
                return OUT;
            }

            half4 DepthFrag(DepthVaryings IN) : SV_Target
            {
                return 0;
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }

            ZWrite On
            ZTest LEqual
            Cull Back

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex DepthNormalsVert
            #pragma fragment DepthNormalsFrag
            #pragma multi_compile _ BATCHED_CHUNKS

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct DepthNormalsAttributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
            };

            struct DepthNormalsVaryings
            {
                float4 positionHCS : SV_POSITION;
                float3 normalWS : TEXCOORD0;
            };

            DepthNormalsVaryings DepthNormalsVert(DepthNormalsAttributes IN)
            {
                DepthNormalsVaryings OUT;
                OUT.positionHCS = TransformObjectToHClip(IN.positionOS.xyz);
                OUT.normalWS = TransformObjectToWorldNormal(IN.normalOS);
                return OUT;
            }

            half4 DepthNormalsFrag(DepthNormalsVaryings IN) : SV_Target
            {
                float3 normal = normalize(IN.normalWS);
                return half4(normal, 0);
            }
            ENDHLSL
        }
    }
}
