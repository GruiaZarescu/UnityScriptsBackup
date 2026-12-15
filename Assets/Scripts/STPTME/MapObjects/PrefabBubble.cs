using System.Collections.Generic;
using UnityEngine;
using CustomTypes;

namespace STPTME.MapObjects
{
    /// <summary>
    /// Prefabs only near the player. Every terrain blotch of a "bubble" prototype
    /// (MapObjectPrototypeEntry.UsesPrefabBubble: instanced, not instanceAlways, has a prefab) is
    /// a GameObject only within <see cref="spawnRadius"/> of the player; the GPU draws it
    /// everywhere else, LOD0 chunks included. Covers single trees and expanded clusters alike.
    ///
    /// How the search stays cheap:
    ///  • Candidates come only from chunk-LOD0 chunks (the ring around the player), registered and
    ///    dropped with the chunk events. A chunk is rejected whole by its bounding circle.
    ///  • Each chunk's instances are expanded once (direction only, no height — a few µs each,
    ///    time-sliced) and binned into a flat 2D grid in the chunk's tangent plane (CSR arrays,
    ///    no per-cell allocations). A query visits only the grid cells under the bubble's square;
    ///    projection never lengthens distances, so no instance inside the radius is missed.
    ///  • A rescan only happens after the player moves rescanDistance (or a chunk arrives/leaves).
    ///  • Hysteresis: spawn inside spawnRadius, despawn beyond spawnRadius + despawnMargin, so
    ///    standing on the edge doesn't thrash.
    ///  • Spawning is nearest-first under a per-frame time budget; height is sampled only for
    ///    trees actually spawned.
    ///
    /// No holes, ever: the radius the GPU hides is shrunk every frame to the nearest instance that
    /// isn't spawned yet (and to any not-yet-expanded chunk), so everything the GPU skips really is
    /// a prefab. Trees between that radius and the despawn radius are briefly drawn twice (same
    /// mesh, same transform — invisible).
    /// </summary>
    [DefaultExecutionOrder(-100)]   // before ChunkManager.LateUpdate prepares the impostor frame
    public class PrefabBubble : MonoBehaviour
    {
        [SerializeField] private MapObjectPrototypeRegistry prototypeRegistry;
        [SerializeField] private MapPrefabStreamer prefabStreamer;

        [Header("Radius")]
        [Tooltip("Instances closer than this to the player are prefabs (and hidden on the GPU).")]
        [SerializeField] private float spawnRadius = 40f;
        [Tooltip("Prefabs are returned to the pool only beyond spawnRadius + this.")]
        [SerializeField] private float despawnMargin = 5f;

        [Header("Budgets")]
        [Tooltip("Milliseconds per frame for spawning, nearest first.")]
        [SerializeField] private float spawnBudgetMs = 2f;
        [Tooltip("Milliseconds per frame for expanding newly arrived chunks into instance lists.")]
        [SerializeField] private float expandBudgetMs = 1f;
        [SerializeField] private int maxDespawnsPerFrame = 300;

        [Header("Search")]
        [Tooltip("Player movement (m) before the candidate set is rebuilt.")]
        [SerializeField] private float rescanDistance = 0.5f;
        [SerializeField] private float gridCellSize = 8f;

        [Header("Debug")]
        [SerializeField] private bool logStats;
        [SerializeField] private bool drawGizmos;

        public float SpawnRadius => spawnRadius;
        public float OuterRadius => spawnRadius + despawnMargin;
        public int LiveCount => _live.Count;
        public int PendingCount => _pending.Count - _pendingCursor;
        public float GpuHiddenRadius { get; private set; }

        // ===== per-chunk data =====
        private sealed class ChunkData
        {
            public int packed;
            public FaceId face;
            public bool alive = true;
            public List<BlotchData> blobs;           // bubble-prototype blotches only

            // Bounding circle on the surface (unit-sphere point × sphereRadius), from blotch centres + radii.
            public Vector3 boundCenter;
            public float boundRadius;

            // Expansion (time-sliced)
            public int nextBlob;
            public bool expanded;
            public List<Vector3> tmpPos = new List<Vector3>();
            public List<Vector2> tmpLocal = new List<Vector2>();
            public List<int> tmpBlob = new List<int>();
            public List<ushort> tmpInst = new List<ushort>();
            public List<int> tmpProto = new List<int>();

            // Instances (SoA)
            public int count;
            public Vector3[] pos;          // surface point: sphereCenter + dir * sphereRadius (no height)
            public Vector2[] local;        // chunk-local metres, for the height sample at spawn
            public int[] blob;
            public ushort[] inst;
            public int[] proto;            // per instance: the blotch's prototype, or the species a forest mix picked
            public GameObject[] live;

            // 2D grid in the tangent plane at boundCenter (CSR)
            public Vector3 e1, e2;
            public float minU, minV;
            public int nx, ny;
            public int[] cellStart;        // nx*ny + 1
            public int[] cellItems;        // instance indices, grouped by cell
        }

        private struct Pending { public float d2; public ChunkData chunk; public int idx; }
        private struct Live { public ChunkData chunk; public int idx; public int proto; }

        private readonly Dictionary<(int, FaceId), ChunkData> _chunks = new Dictionary<(int, FaceId), ChunkData>();
        private readonly List<ChunkData> _unexpanded = new List<ChunkData>();
        private readonly List<Pending> _pending = new List<Pending>();
        private int _pendingCursor;
        private readonly List<Live> _live = new List<Live>();
        private static readonly System.Comparison<Pending> ByDistance = (a, b) => a.d2.CompareTo(b.d2);

        private Vector3 _sphereCenter;
        private float _sphereRadius;
        private float _chunkSize, _chunkWorldSize;
        private Vector3 _scanCenter;
        private bool _dirty = true;
        private bool _initialized;
        private readonly System.Diagnostics.Stopwatch _sw = new System.Diagnostics.Stopwatch();
        private float _nextLog;

        // ===== lifecycle =====

        private void Start()
        {
            var settings = TerrainManagementSettings.Instance;
            var cm = ChunkManager.Instance;
            if (settings == null || cm == null || cm.chunkRegistry == null)
            {
                Debug.LogError("[PrefabBubble] Needs TerrainManagementSettings and a ChunkManager with a ChunkRegistry.", this);
                enabled = false;
                return;
            }
            if (prefabStreamer == null) prefabStreamer = FindFirstObjectByType<MapPrefabStreamer>();
            if (prototypeRegistry == null || prefabStreamer == null)
            {
                Debug.LogError("[PrefabBubble] Assign the prototype registry (and a MapPrefabStreamer must exist).", this);
                enabled = false;
                return;
            }

            _sphereCenter = settings.sphereCenter;
            _sphereRadius = settings.sphereRadius;
            _chunkSize = settings.terrainSize / settings.tilingFactor;
            _chunkWorldSize = settings.halfChunkLinearSize * 2f;

            cm.chunkRegistry.OnChunkCreated += HandleChunkCreated;
            cm.chunkRegistry.OnChunkRemoved += HandleChunkRemoved;
            _initialized = true;

            // Chunks created before this Start (the spawn chunk) fired with nobody listening.
            foreach (var (packed, face, lod) in cm.chunkRegistry.GetAllLoadedChunks())
                HandleChunkCreated(packed, face, lod);
        }

        private void OnDestroy()
        {
            var cr = ChunkManager.Instance != null ? ChunkManager.Instance.chunkRegistry : null;
            if (cr != null)
            {
                cr.OnChunkCreated -= HandleChunkCreated;
                cr.OnChunkRemoved -= HandleChunkRemoved;
            }
        }

        private void OnDisable()
        {
            if (!_initialized) return;
            // Hand everything back to the GPU.
            if (ImpostorRenderer.Instance != null) ImpostorRenderer.Instance.SetPrefabBubble(Vector3.up, 0f);
            if (prefabStreamer != null)
                for (int i = _live.Count - 1; i >= 0; i--) DespawnAt(i);
            else
            {
                foreach (var l in _live) l.chunk.live[l.idx] = null;
                _live.Clear();
            }
            _pending.Clear(); _pendingCursor = 0;
            _dirty = true;
        }

        // ===== chunk events =====

        private void HandleChunkCreated(int packed, FaceId face, byte lod)
        {
            if (lod != 0 || _chunks.ContainsKey((packed, face))) return;
            if (!TerrainBlotchIndex.IsInitialized) return;

            List<BlotchData> eligible = null;
            foreach (var b in TerrainBlotchIndex.GetBlobsForChunk(packed, face))
            {
                if (b.IsMapObject) continue;
                var e = prototypeRegistry.GetEntry(prototypeRegistry.RepresentativePrototype(b));   // mixes: first member
                if (e == null || !e.UsesPrefabBubble) continue;
                if (eligible == null) eligible = new List<BlotchData>();
                eligible.Add(b);
            }
            if (eligible == null) return;

            var cm = ChunkManager.Instance;
            var c = new ChunkData { packed = packed, face = face, blobs = eligible };
            Vector3 centreDir = cm.ComputeExactInstanceDir(packed, face, _chunkSize * 0.5f, _chunkSize * 0.5f);
            c.boundCenter = _sphereCenter + centreDir * _sphereRadius;
            float r = 0f;
            foreach (var b in eligible)
            {
                b.GetLocalPosition(_chunkSize, out float lx, out float lz);
                Vector3 p = _sphereCenter + cm.ComputeExactInstanceDir(packed, face, lx, lz) * _sphereRadius;
                r = Mathf.Max(r, Vector3.Distance(p, c.boundCenter) + b.RadiusMeters);   // instance offsets are world metres
            }
            c.boundRadius = r + 1f;

            _chunks[(packed, face)] = c;
            _unexpanded.Add(c);
        }

        private void HandleChunkRemoved(int packed, FaceId face, byte lod)
        {
            if (lod != 0 || !_chunks.TryGetValue((packed, face), out var c)) return;
            _chunks.Remove((packed, face));
            _unexpanded.Remove(c);
            c.alive = false;   // its live prefabs are returned by the despawn pass (GPU draws this chunk at LOD1+ now)
            _dirty = true;
        }

        // ===== per frame =====

        private void LateUpdate()
        {
            if (!_initialized) return;
            var cm = ChunkManager.Instance;
            if (cm == null) return;

            Vector3 p = cm.PlayerPosition - _sphereCenter;
            if (p.sqrMagnitude < 1e-6f) return;
            Vector3 centreDir = p.normalized;
            Vector3 cp = _sphereCenter + centreDir * _sphereRadius;

            ExpandChunks(cm, cp);

            float moved = Vector3.Distance(cp, _scanCenter);
            if (_dirty || moved >= rescanDistance)
            {
                Rescan(cp);
                moved = 0f;
            }

            DespawnFar(cp);
            SpawnPending(cm);

            // The GPU hides only what is certainly a prefab: nothing past the nearest not-yet-spawned
            // instance (measured at scan time, so minus the movement since) or any unexpanded chunk.
            float rUp = spawnRadius;
            if (_pendingCursor < _pending.Count) rUp = Mathf.Min(rUp, Mathf.Sqrt(_pending[_pendingCursor].d2));
            foreach (var c in _unexpanded)
                rUp = Mathf.Min(rUp, Vector3.Distance(cp, c.boundCenter) - c.boundRadius);
            rUp -= moved + 0.25f;
            GpuHiddenRadius = Mathf.Max(0f, rUp);
            if (ImpostorRenderer.Instance != null) ImpostorRenderer.Instance.SetPrefabBubble(centreDir, GpuHiddenRadius);

            if (logStats && Time.unscaledTime >= _nextLog)
            {
                _nextLog = Time.unscaledTime + 2f;
                Debug.Log($"[PrefabBubble] live {_live.Count}, pending {PendingCount}, chunks {_chunks.Count} " +
                          $"({_unexpanded.Count} expanding), GPU-hidden radius {GpuHiddenRadius:F1} m, " +
                          $"pool overflows so far {prefabStreamer.OverflowCount}");
            }
        }

        // ===== expansion =====

        private void ExpandChunks(ChunkManager cm, Vector3 cp)
        {
            if (_unexpanded.Count == 0) return;
            // Nearest chunk first.
            _unexpanded.Sort((a, b) =>
                (Vector3.Distance(cp, a.boundCenter) - a.boundRadius).CompareTo(Vector3.Distance(cp, b.boundCenter) - b.boundRadius));

            float dm = ImpostorRenderer.Instance != null ? ImpostorRenderer.Instance.DensityMultiplierForLOD(0) : 1f;
            float k = _chunkWorldSize > 0f ? _chunkSize / _chunkWorldSize : 1f;
            const int MaxBlotchInstances = 4096;   // ImpostorSolver MAX_BLOTCH_INST
            _sw.Restart();

            while (_unexpanded.Count > 0 && _sw.Elapsed.TotalMilliseconds < expandBudgetMs)
            {
                var c = _unexpanded[0];
                while (c.nextBlob < c.blobs.Count && _sw.Elapsed.TotalMilliseconds < expandBudgetMs)
                {
                    var b = c.blobs[c.nextBlob];
                    float radius = b.RadiusMeters;
                    int n = radius < 0.001f ? 1
                          : Mathf.Min((int)Mathf.Ceil(b.DensityPerSqM * dm * Mathf.PI * radius * radius), MaxBlotchInstances);
                    b.GetLocalPosition(_chunkSize, out float bx, out float bz);
                    var rend = ImpostorRenderer.Instance;
                    int gi = rend != null ? rend.FindBlotchIndex(b) : -1;   // conflict bits are indexed by GPU blotch order
                    for (uint i = 0; i < (uint)n; i++)
                    {
                        int pr = prototypeRegistry.ResolvePrototype(b, i);   // same species the GPU picks
                        if (pr < 0) continue;
                        if (gi >= 0 && rend.ConflictRejectedCPU(gi, i)) continue;   // baked overlap rejection, same as the GPU
                        float lx = bx, lz = bz;
                        if (radius >= 0.001f)
                        {
                            BlotchHash.GenerateInstanceOffset(b.Seed, i, radius, out float ang, out float dst);
                            lx += Mathf.Cos(ang) * dst * k;
                            lz += Mathf.Sin(ang) * dst * k;
                        }
                        Vector3 dir = cm.ComputeExactInstanceDir(c.packed, c.face, lx, lz);
                        c.tmpPos.Add(_sphereCenter + dir * _sphereRadius);
                        c.tmpLocal.Add(new Vector2(lx, lz));
                        c.tmpBlob.Add(c.nextBlob);
                        c.tmpInst.Add((ushort)i);
                        c.tmpProto.Add(pr);
                    }
                    c.nextBlob++;
                }
                if (c.nextBlob < c.blobs.Count) break;   // out of budget mid-chunk

                FinishChunk(c);
                _unexpanded.RemoveAt(0);
                _dirty = true;
            }
        }

        private void FinishChunk(ChunkData c)
        {
            c.count = c.tmpPos.Count;
            c.pos = c.tmpPos.ToArray();
            c.local = c.tmpLocal.ToArray();
            c.blob = c.tmpBlob.ToArray();
            c.inst = c.tmpInst.ToArray();
            c.proto = c.tmpProto.ToArray();
            c.live = new GameObject[c.count];
            c.tmpPos = null; c.tmpLocal = null; c.tmpBlob = null; c.tmpInst = null; c.tmpProto = null;
            c.expanded = true;

            // Tangent frame at the chunk centre.
            Vector3 n = (c.boundCenter - _sphereCenter).normalized;
            c.e1 = Vector3.Cross(n, Mathf.Abs(n.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
            c.e2 = Vector3.Cross(n, c.e1);

            float minU = float.MaxValue, minV = float.MaxValue, maxU = float.MinValue, maxV = float.MinValue;
            for (int i = 0; i < c.count; i++)
            {
                Vector3 d = c.pos[i] - c.boundCenter;
                float u = Vector3.Dot(d, c.e1), v = Vector3.Dot(d, c.e2);
                if (u < minU) minU = u; if (u > maxU) maxU = u;
                if (v < minV) minV = v; if (v > maxV) maxV = v;
            }
            if (c.count == 0) { minU = minV = maxU = maxV = 0f; }
            float s = Mathf.Max(1f, gridCellSize);
            c.minU = minU; c.minV = minV;
            c.nx = Mathf.Clamp(Mathf.FloorToInt((maxU - minU) / s) + 1, 1, 256);
            c.ny = Mathf.Clamp(Mathf.FloorToInt((maxV - minV) / s) + 1, 1, 256);

            int cells = c.nx * c.ny;
            var cellOf = new int[c.count];
            c.cellStart = new int[cells + 1];
            for (int i = 0; i < c.count; i++)
            {
                Vector3 d = c.pos[i] - c.boundCenter;
                int cx = Mathf.Clamp((int)((Vector3.Dot(d, c.e1) - minU) / s), 0, c.nx - 1);
                int cy = Mathf.Clamp((int)((Vector3.Dot(d, c.e2) - minV) / s), 0, c.ny - 1);
                cellOf[i] = cy * c.nx + cx;
                c.cellStart[cellOf[i] + 1]++;
            }
            for (int i = 0; i < cells; i++) c.cellStart[i + 1] += c.cellStart[i];
            var fill = (int[])c.cellStart.Clone();
            c.cellItems = new int[c.count];
            for (int i = 0; i < c.count; i++) c.cellItems[fill[cellOf[i]]++] = i;
        }

        // ===== search =====

        private void Rescan(Vector3 cp)
        {
            _scanCenter = cp;
            _dirty = false;
            _pending.Clear();
            _pendingCursor = 0;

            float outer = OuterRadius, spawn2 = spawnRadius * spawnRadius;
            float s = Mathf.Max(1f, gridCellSize);
            foreach (var c in _chunks.Values)
            {
                if (!c.expanded) continue;
                if (Vector3.Distance(cp, c.boundCenter) > c.boundRadius + outer) continue;

                Vector3 d = cp - c.boundCenter;
                float uq = Vector3.Dot(d, c.e1) - c.minU, vq = Vector3.Dot(d, c.e2) - c.minV;
                int x0 = Mathf.Max(0, Mathf.FloorToInt((uq - spawnRadius) / s));
                int x1 = Mathf.Min(c.nx - 1, Mathf.FloorToInt((uq + spawnRadius) / s));
                int y0 = Mathf.Max(0, Mathf.FloorToInt((vq - spawnRadius) / s));
                int y1 = Mathf.Min(c.ny - 1, Mathf.FloorToInt((vq + spawnRadius) / s));
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        int cell = y * c.nx + x;
                        for (int k = c.cellStart[cell]; k < c.cellStart[cell + 1]; k++)
                        {
                            int i = c.cellItems[k];
                            if (c.live[i] != null) continue;
                            float d2 = (c.pos[i] - cp).sqrMagnitude;
                            if (d2 < spawn2) _pending.Add(new Pending { d2 = d2, chunk = c, idx = i });
                        }
                    }
            }
            _pending.Sort(ByDistance);
        }

        // ===== spawn / despawn =====

        private void SpawnPending(ChunkManager cm)
        {
            if (_pendingCursor >= _pending.Count) return;
            _sw.Restart();
            while (_pendingCursor < _pending.Count && _sw.Elapsed.TotalMilliseconds < spawnBudgetMs)
            {
                var it = _pending[_pendingCursor++];
                var c = it.chunk;
                if (!c.alive || c.live[it.idx] != null) continue;
                var go = SpawnInstance(cm, c, it.idx);
                if (go == null) continue;
                c.live[it.idx] = go;
                _live.Add(new Live { chunk = c, idx = it.idx, proto = c.proto[it.idx] });
            }
        }

        /// <summary>Same position, yaw and size the GPU gives this instance (see ChunkObjectLoader's
        /// former SpawnClusterPrefabs, which this replaces for bubble prototypes).</summary>
        private GameObject SpawnInstance(ChunkManager cm, ChunkData c, int i)
        {
            var b = c.blobs[c.blob[i]];
            int proto = c.proto[i];
            var entry = prototypeRegistry.GetEntry(proto);
            if (entry == null) return null;
            uint inst = c.inst[i];
            bool cluster = b.RadiusMeters >= 0.001f;

            Vector3 dir = (c.pos[i] - _sphereCenter) / _sphereRadius;
            float h = cm.SampleTerrainHeight(c.packed, c.face, c.local[i].x, c.local[i].y);
            Vector3 worldPos = _sphereCenter + dir * (_sphereRadius + h + entry.heightOffset);

            uint sizeSeed = cluster ? BlotchHash.SizeSeed(b.Seed, inst) : BlotchHash.SizeSeed(b.Seed);
            Vector2 scales = Vector2.Scale(entry.sizeVariability.ComputeSizeScalesCPU(sizeSeed), b.AuthoredScale);
            if (b.IsMix) { prototypeRegistry.ResolvePrototype(b, inst, out Vector2 ms); scales = Vector2.Scale(scales, ms); }   // member size override
            uint rotQ = cluster ? BlotchHash.InstanceRotQ(b, inst) : BlotchHash.InstanceRotQ(b);
            Quaternion rot = MapObjectToBlotchConversion.InstanceWorldRotation(worldPos, _sphereCenter, rotQ);

            return prefabStreamer.SpawnBubbleObject(proto, worldPos, rot, scales.x, scales.y,
                cluster ? sizeSeed : b.Seed);
        }

        private void DespawnFar(Vector3 cp)
        {
            if (_live.Count == 0) return;
            float outer2 = OuterRadius * OuterRadius;
            int budget = maxDespawnsPerFrame;
            for (int i = _live.Count - 1; i >= 0 && budget > 0; i--)
            {
                var l = _live[i];
                if (l.chunk.alive && (l.chunk.pos[l.idx] - cp).sqrMagnitude <= outer2) continue;
                DespawnAt(i);
                budget--;
            }
        }

        private void DespawnAt(int liveIndex)
        {
            var l = _live[liveIndex];
            var go = l.chunk.live[l.idx];
            l.chunk.live[l.idx] = null;
            prefabStreamer.DespawnBubbleObject(l.proto, go);
            int last = _live.Count - 1;
            _live[liveIndex] = _live[last];
            _live.RemoveAt(last);
        }

        private void OnDrawGizmos()
        {
            if (!drawGizmos || !_initialized || ChunkManager.Instance == null) return;
            Vector3 p = ChunkManager.Instance.PlayerPosition;
            Gizmos.color = new Color(0.3f, 1f, 0.4f, 0.8f);
            Gizmos.DrawWireSphere(p, spawnRadius);
            Gizmos.color = new Color(1f, 0.6f, 0.2f, 0.8f);
            Gizmos.DrawWireSphere(p, GpuHiddenRadius);
        }
    }
}
