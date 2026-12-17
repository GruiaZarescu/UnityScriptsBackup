using System;
using System.Collections.Generic;
using UnityEngine;
using CustomTypes;
using STPTME.MapObjects;

namespace STPTME.MapObjects
{
    /// <summary>
    /// The single decision point ("black box") for whether a piece of authored content —
    /// terrain-authored blotch or placed map object — belongs in the GPU-instanced buffer,
    /// the CPU prefab-streaming path, or both. Runs ONCE, at scene load, before
    /// ImpostorRenderer.Initialize builds its (fixed-size, upload-once) buffer.
    ///
    /// Rules, driven entirely by MapObjectPrototypeRegistry per-prototype flags:
    ///   !shouldInstance                    -> prefab only, every LOD, forever. Never GPU.
    ///   shouldInstance && !instanceAlways   -> prefab at LOD0, GPU at LOD1+ (the tree case).
    ///   shouldInstance && instanceAlways    -> GPU only, every LOD. Never a prefab.
    ///
    /// Terrain blotches keep whatever radius/density they were authored with. Map objects
    /// are ALWAYS forced to single-instance (radius=0, density=1) when converted — there is
    /// no such thing as "a cluster of one placed fence" — this is by design, not a
    /// misconfiguration, so it is never warned about.
    ///
    /// Cluster blotches (radius>0) of prefab prototypes are expanded on the CPU too
    /// (ChunkObjectLoader.SpawnClusterPrefabs, same hash/count/offsets as the GPU), so they're
    /// kept on both paths. The one remaining warning: a prefab cluster that would expand into a
    /// very large number of prefabs (likely a grass/flower prototype missing instanceAlways).
    /// </summary>
    public static class MapContentOrchestrator
    {
        public readonly struct Result
        {
            /// <summary>Final, pre-pruned contents for the single GPU blotch buffer —
            /// GPU-eligible terrain blotches, unchanged, plus GPU-eligible map objects,
            /// converted to single-instance blotches.</summary>
            public readonly BlotchData[] GpuBlotches;

            /// <summary>Every VALID terrain blotch (misconfigured ones already dropped,
            /// with a warning), keyed by (chunkPacked, face) — NOT chunkPacked alone, since
            /// chunkPacked does not encode face and different faces can reuse the same
            /// (mapX,mapY,chunkX,chunkY) coordinates. Replaces CellBlotchQuery's separate,
            /// redundant full reload; ProcessBlobs queries this instead.</summary>
            public readonly Dictionary<(int packed, FaceId face), List<BlotchData>> TerrainBlotchesByChunk;

            public Result(BlotchData[] gpuBlotches, Dictionary<(int, FaceId), List<BlotchData>> byChunk)
            {
                GpuBlotches = gpuBlotches;
                TerrainBlotchesByChunk = byChunk;
            }
        }

        public static Result Build(
            BlotchData[] terrainBlotches,
            List<(int chunkPacked, FaceId face, CellObjectReader.CellObjectInstance instance)> mapObjects,
            MapObjectPrototypeRegistry registry,
            Vector3 sphereCenter,
            float chunkSizeMeters,
            float faceWorldSize,
            int numberOfChunks,
            sbyte minX, sbyte maxX)
        {
            var gpuList = new List<BlotchData>((terrainBlotches?.Length ?? 0) + (mapObjects?.Count ?? 0));
            var byChunk = new Dictionary<(int, FaceId), List<BlotchData>>();

            float sphereRadius = TerrainManagementSettings.Instance != null ? TerrainManagementSettings.Instance.sphereRadius : 0f;
            var warnedMissingEntry = new HashSet<int>();
            var warnedClusterMisconfig = new HashSet<int>();
            int droppedMisconfigured = 0;
            int droppedNoEntry = 0;
            int convertedObjects = 0;
            int prefabOnlyObjects = 0;
            int unresolvedObjects = 0;

            // ── Terrain blotches ──────────────────────────────────────────────
            if (terrainBlotches != null)
            {
                foreach (var blotch in terrainBlotches)
                {
                    // Mix blotches: checked through the mix's first member (members agree on the
                    // per-blotch settings; the GPU / prefab bubble pick the species per instance).
                    int repProto = registry.RepresentativePrototype(blotch);
                    var entry = registry.GetEntry(repProto);
                    if (entry == null)
                    {
                        int warnKey = blotch.IsMix ? -1 - blotch.MixIndex : blotch.PrototypeIndex;
                        if (warnedMissingEntry.Add(warnKey))
                            Debug.LogWarning(blotch.IsMix
                                ? $"[MapContentOrchestrator] Terrain blotch uses forest mix {blotch.MixIndex}, which the " +
                                  $"registry's palette doesn't have (or it has no members / no palette is assigned). Dropped."
                                : $"[MapContentOrchestrator] Terrain blotch references " +
                                  $"prototypeIndex={blotch.PrototypeIndex}, which has no registry entry. Dropped.");
                        droppedNoEntry++;
                        continue;
                    }

                    if (BlobConverter.IsCluster(blotch) && !entry.instanceAlways)
                    {
                        float expected = blotch.DensityPerSqM * Mathf.PI * blotch.RadiusMeters * blotch.RadiusMeters;
                        if (expected > 200f && warnedClusterMisconfig.Add(repProto))
                            Debug.LogWarning(
                                $"[MapContentOrchestrator] Prototype '{entry.name}' (index {repProto}) is a prefab " +
                                $"prototype (instanceAlways=false) with cluster blotches of ~{expected:F0} instances each " +
                                $"(radius={blotch.RadiusMeters:F2}m, density={blotch.DensityPerSqM:F3}/m²). Each instance becomes a " +
                                $"prefab near the player — if this is grass/flowers, set instanceAlways=true. " +
                                $"(example at chunk=0x{blotch.chunkPacked:X8}, face={blotch.Face})");
                    }

                    var key = (blotch.chunkPacked, blotch.Face);
                    if (!byChunk.TryGetValue(key, out var list))
                    {
                        list = new List<BlotchData>();
                        byChunk[key] = list;
                    }
                    list.Add(blotch);

                    if (entry.shouldInstance)
                        gpuList.Add(blotch);
                }
            }

            // ── Map objects ───────────────────────────────────────────────────
            if (mapObjects != null)
            {
                foreach (var (_, _, instance) in mapObjects)
                {
                    var entry = registry.GetEntry(instance.prototypeIndex);
                    if (entry == null)
                    {
                        if (warnedMissingEntry.Add(instance.prototypeIndex))
                            Debug.LogWarning($"[MapContentOrchestrator] Map object references " +
                                $"prototypeIndex={instance.prototypeIndex}, which has no registry entry. Skipped.");
                        droppedNoEntry++;
                        continue;
                    }

                    if (!entry.shouldInstance)
                    {
                        // Prefab-only. ProcessCellObjects already handles this via its own
                        // lazy per-chunk read (IMapObjectSource) — nothing to do here.
                        prefabOnlyObjects++;
                        continue;
                    }

                    if (!MapObjectChunkMath.TryResolve(instance.position, sphereCenter, chunkSizeMeters,
                            faceWorldSize, numberOfChunks, minX, maxX, out var addr))
                    {
                        Debug.LogWarning($"[MapContentOrchestrator] Could not resolve chunk address for a " +
                            $"GPU-eligible map object (prototype {instance.prototypeIndex}, pos={instance.position}). Skipped.");
                        unresolvedObjects++;
                        continue;
                    }

                    // Deterministic-enough seed for GPU wind/variation hashing. Doesn't need
                    // to survive across sessions with bit-exact stability, only to be stable
                    // for the lifetime of this loaded buffer.
                    // Shared with ChunkObjectLoader's prefab path so both destinations size it identically.
                    uint seed = BlotchHash.MapObjectSeed(instance.position, instance.prototypeIndex);

                    // World-fixed objects keep their authored altitude (e.g. a cliff piece sunk into a slope):
                    // store their height above the terrain here, the GPU re-adds it at every LOD. Terrain-
                    // anchored objects sit on the terrain by construction, so they don't need it.
                    float? altitude = null;
                    if (instance.worldFixed && ChunkManager.Instance != null)
                    {
                        float terrainH = ChunkManager.Instance.SampleTerrainHeight(addr.packed, addr.face, addr.localXMeters, addr.localZMeters);
                        altitude = (instance.position - sphereCenter).magnitude - (sphereRadius + terrainH);
                    }

                    BlotchData converted = MapObjectToBlotchConversion.ConvertToBlotch(
                        addr.packed, addr.face, instance.prototypeIndex, entry.conflictCategory,
                        instance.position, instance.rotation, sphereCenter,
                        addr.localXMeters, addr.localZMeters, chunkSizeMeters, seed,
                        instance.scale, instance.worldFixed, altitude);
                    // Map objects stay per-chunk GameObjects at LOD0 (ProcessCellObjects): the flag
                    // keeps the GPU from also drawing them on LOD0 chunks.
                    converted.packedMeta |= BlotchData.MapObjectFlag;

                    gpuList.Add(converted);
                    convertedObjects++;
                }
            }

            /*Debug.Log($"[MapContentOrchestrator] Built GPU buffer: {gpuList.Count} blotches total " +
                $"({gpuList.Count - convertedObjects} from terrain, {convertedObjects} converted from objects). " +
                $"Terrain prefab-index: {byChunk.Count} chunk buckets. " +
                $"Dropped: {droppedMisconfigured} misconfigured cluster(s), {droppedNoEntry} missing-registry-entry, " +
                $"{unresolvedObjects} unresolved object(s). Prefab-only objects (unaffected, handled elsewhere): {prefabOnlyObjects}.");*/

            return new Result(gpuList.ToArray(), byChunk);
        }
    }
}