using UnityEngine;
using System.Collections.Generic;
using CustomTypes;

namespace STPTME.MapObjects
{
    /// <summary>
    /// Handles streaming and pooling of LOD0 GameObjects for map objects.
    /// Used by ChunkObjectLoader when a blob or cell object requires instantiation
    /// (typically LOD0 and non-instanced LOD1+ objects).
    /// 
    /// Separates object spawning logic from orchestration, enabling:
    /// - Object pooling and reuse
    /// - Async prefab loading (SRP)
    /// - Hierarchical organization (parent per chunk)
    /// - Batch activation/deactivation
    /// </summary>
    public class MapPrefabStreamer : MonoBehaviour
    {
        [SerializeField] private MapObjectPrototypeRegistry prototypeRegistry;
        [SerializeField] private bool useObjectPooling = true;
        [SerializeField] private int poolSizePerPrototype = 50;

        [Header("Pool planning (sized from the map's actual blotches at load)")]
        [Tooltip("How many chunks can hold prefabs at once: the 3×3 prefab ring plus the row that loads before " +
                 "the old one despawns when crossing a chunk border.")]
        [SerializeField] private int prefabChunkWindow = 12;
        [Tooltip("Extra headroom on top of the planned size.")]
        [SerializeField] private float poolHeadroom = 1.1f;
        [Tooltip("Upper limit per prototype, so one dense prototype can't allocate an absurd pool.")]
        [SerializeField] private int maxPoolPerPrototype = 8000;
        [Tooltip("Milliseconds per frame spent pre-instantiating planned pool objects after load.")]
        [SerializeField] private float prewarmBudgetMs = 3f;
        [Tooltip("Bubble prototypes: pool = densest chunk's trees/m² × bubble area × this. Covers stands " +
                 "denser than their chunk's average.")]
        [SerializeField] private float bubblePoolHeadroom = 1.5f;
        [Tooltip("Optional; found automatically. Its outer radius sizes the pools of bubble prototypes.")]
        [SerializeField] private PrefabBubble prefabBubble;

        private Coroutine _prewarm;
        private bool _awake;
        private Dictionary<(int packed, FaceId face), List<BlotchData>> _pendingPlan;
        private float _pendingDm = 1f;

        public ulong id;

        // Per-prototype object pools
        private Dictionary<int, Queue<GameObject>> objectPools;

        // Track active instances per chunk for cleanup — key = EncodeKey(packed, face, lod)
        private Dictionary<long, List<GameObject>> activeInstancesByChunk;

        // ===== LIFECYCLE =====

        private void Awake()
        {
            objectPools = new Dictionary<int, Queue<GameObject>>();
            activeInstancesByChunk = new Dictionary<long, List<GameObject>>();
            _awake = true;

            // Pre-populate pools for all prototype entries
            if (useObjectPooling && prototypeRegistry != null)
            {
                for (int i = 0; i < prototypeRegistry.entries.Length; i++)
                {
                    var entry = prototypeRegistry.entries[i];
                    // instanceAlways prototypes never spawn prefabs: no pool for them.
                    if (entry?.sourcePrefab != null && !(entry.shouldInstance && entry.instanceAlways))
                    {
                        InitializePool(i, entry.sourcePrefab, poolSizePerPrototype);
                    }
                }
            }
        }

        private void Start()
        {
            if (_pendingPlan != null) { var p = _pendingPlan; _pendingPlan = null; PlanPools(p, _pendingDm); }
        }

        // ===== POOL MANAGEMENT =====

        private void InitializePool(int prototypeIndex, GameObject prefab, int count)
        {
            //Debug.Log($"[MapPrefabStreamer] Initializing pool for prototypeIndex={prototypeIndex} with {count} instances of prefab '{prefab.name}'");
            var pool = new Queue<GameObject>(count);
            for (int i = 0; i < count; i++)
            {
                GameObject obj = Instantiate(prefab);
                obj.name = $"{prefab.name}_{i}";
                obj.SetActive(false);
                pool.Enqueue(obj);
            }
            objectPools[prototypeIndex] = pool;
        }

        /// <summary>
        /// Sizes each prototype's pool from the map's real content: per chunk, how many prefabs that
        /// prototype will spawn there (cluster blotches counted as their expanded instance count, same
        /// formula as the GPU / ChunkObjectLoader), then the sum of the busiest prefabChunkWindow
        /// chunks — the most the player can ever have around them. Pools only grow; the extra objects
        /// are instantiated a few per frame (prewarmBudgetMs), so loading doesn't hitch.
        /// </summary>
        public void PlanPools(Dictionary<(int packed, FaceId face), List<BlotchData>> blotchesByChunk, float densityMultiplierLOD0)
        {
            if (!useObjectPooling || prototypeRegistry == null || blotchesByChunk == null) return;
            if (!_awake || !isActiveAndEnabled) { _pendingPlan = blotchesByChunk; _pendingDm = densityMultiplierLOD0; return; }   // runs in Start

            // per prototype: list of per-chunk counts
            var perProto = new Dictionary<int, List<int>>();
            var chunkCounts = new Dictionary<int, int>();
            foreach (var kv in blotchesByChunk)
            {
                chunkCounts.Clear();
                foreach (var b in kv.Value)
                {
                    var entry = prototypeRegistry.GetEntry(prototypeRegistry.RepresentativePrototype(b));   // mixes: first member
                    if (entry?.sourcePrefab == null || (entry.shouldInstance && entry.instanceAlways)) continue;
                    // GPU-drawable without a bubble (no prefab is spawned for it at all): no pool.
                    if (entry.shouldInstance && entry.IsValid && !entry.UsesPrefabBubble) continue;
                    float r = b.RadiusMeters;
                    int n = r < 0.001f ? 1 : (int)BlotchData.CountFromExpected(b.DensityPerSqM * densityMultiplierLOD0 * 3.14159f * r * r, b.seedAndDensity);   // GPU rule
                    if (b.IsMix)
                    {   // split exactly as the bubble will: species per instance
                        for (uint i = 0; i < (uint)n; i++)
                        {
                            int pr = prototypeRegistry.ResolvePrototype(b, i);
                            if (pr < 0) continue;
                            chunkCounts.TryGetValue(pr, out int cm);
                            chunkCounts[pr] = cm + 1;
                        }
                        continue;
                    }
                    chunkCounts.TryGetValue(b.PrototypeIndex, out int c);
                    chunkCounts[b.PrototypeIndex] = c + n;
                }
                foreach (var cc in chunkCounts)
                {
                    if (!perProto.TryGetValue(cc.Key, out var list)) perProto[cc.Key] = list = new List<int>();
                    list.Add(cc.Value);
                }
            }

            var plan = new List<(int proto, int target)>();
            long total = 0;
            if (prefabBubble == null) prefabBubble = FindFirstObjectByType<PrefabBubble>();
            var settings = TerrainManagementSettings.Instance;
            float chunkWorld = settings != null ? settings.halfChunkLinearSize * 2f : 75f;
            float bubbleArea = prefabBubble != null ? Mathf.PI * prefabBubble.OuterRadius * prefabBubble.OuterRadius : 0f;
            foreach (var kv in perProto)
            {
                var counts = kv.Value;
                counts.Sort((a, b) => b.CompareTo(a));
                var protoEntry = prototypeRegistry.GetEntry(kv.Key);
                int target;
                if (protoEntry != null && protoEntry.UsesPrefabBubble && bubbleArea > 0f)
                {
                    // Only what's inside the bubble is ever a prefab: densest chunk's density × bubble area.
                    float densest = counts.Count > 0 ? counts[0] / (chunkWorld * chunkWorld) : 0f;
                    target = (int)Mathf.Min(maxPoolPerPrototype, Mathf.Ceil(densest * bubbleArea * bubblePoolHeadroom));
                    target = Mathf.Max(target, Mathf.Min(poolSizePerPrototype, counts.Count > 0 ? counts[0] : 0));
                    plan.Add((kv.Key, target));
                    total += target;
                    continue;
                }
                long busiest = 0;
                for (int i = 0; i < Mathf.Min(prefabChunkWindow, counts.Count); i++) busiest += counts[i];
                target = (int)Mathf.Min(maxPoolPerPrototype, Mathf.Ceil(busiest * poolHeadroom));
                target = Mathf.Max(target, poolSizePerPrototype);
                plan.Add((kv.Key, target));
                total += target;
            }

            if (_prewarm != null) StopCoroutine(_prewarm);
            _prewarm = StartCoroutine(PrewarmPools(plan));
            Debug.Log($"[MapPrefabStreamer] Pool plan: {plan.Count} prefab prototype(s), {total:N0} pooled objects in total " +
                      $"(busiest {prefabChunkWindow} chunks × {poolHeadroom:F2}). Prewarming at {prewarmBudgetMs} ms/frame.");
        }

        private System.Collections.IEnumerator PrewarmPools(List<(int proto, int target)> plan)
        {
            var sw = new System.Diagnostics.Stopwatch();
            foreach (var (proto, target) in plan)
            {
                var entry = prototypeRegistry.GetEntry(proto);
                if (entry?.sourcePrefab == null) continue;
                if (!objectPools.TryGetValue(proto, out var pool)) { pool = new Queue<GameObject>(target); objectPools[proto] = pool; }
                // Objects already out in the world count towards the target too.
                int alreadyOut = CountActive(proto);
                int i = pool.Count + alreadyOut;
                sw.Restart();
                while (i < target)
                {
                    GameObject obj = Instantiate(entry.sourcePrefab);
                    obj.name = $"{entry.sourcePrefab.name}_{i}";
                    obj.SetActive(false);
                    pool.Enqueue(obj);
                    i++;
                    if (sw.Elapsed.TotalMilliseconds >= prewarmBudgetMs) { yield return null; sw.Restart(); }
                }
            }
            _prewarm = null;
        }

        private int CountActive(int prototypeIndex)
        {
            int n = 0;
            foreach (var list in activeInstancesByChunk.Values)
                foreach (var go in list)
                {
                    var meta = go != null ? go.GetComponent<MapObjectMetadata>() : null;
                    if (meta != null && meta.prototypeIndex == prototypeIndex) n++;
                }
            return n;
        }

        private GameObject GetOrCreatePooledObject(int prototypeIndex, GameObject prefab)
        {
            if (!useObjectPooling || prefab == null)
                return Instantiate(prefab);

            if (!objectPools.TryGetValue(prototypeIndex, out var pool))
            {
                InitializePool(prototypeIndex, prefab, poolSizePerPrototype);
                pool = objectPools[prototypeIndex];
            }

            // Returned INACTIVE: callers place it first and activate once (activating, then moving and
            // reparenting, paid every transform-change cost twice). No per-spawn naming: that was a
            // string allocation and a native name write for every object.
            if (pool.Count > 0)
                return pool.Dequeue();

            // Pool exhausted, create new (goes back to the pool later)
            GameObject obj = Instantiate(prefab);
            obj.SetActive(false);
            _overflowCount++;
            return obj;
        }

        private void ReturnToPool(int prototypeIndex, GameObject obj)
        {
            if (!useObjectPooling || !objectPools.TryGetValue(prototypeIndex, out var pool))
            {
                Destroy(obj);
                return;
            }

            obj.SetActive(false);
            if (obj.transform.parent != null) obj.transform.SetParent(null, true);
            pool.Enqueue(obj);
        }

        private int _overflowCount;
        /// <summary>Objects created because a pool was empty (each one a synchronous Instantiate).</summary>
        public int OverflowCount => _overflowCount;

        // ===== BUBBLE SPAWN / DESPAWN (PrefabBubble) =====

        /// <summary>Lightweight spawn for PrefabBubble: no chunk bookkeeping, no parent (scene-root
        /// objects are the cheapest to move and toggle), placed while inactive, activated once.</summary>
        public GameObject SpawnBubbleObject(int prototypeIndex, Vector3 position, Quaternion rotation,
            float heightScale, float widthScale, uint seed)
        {
            var entry = prototypeRegistry != null ? prototypeRegistry.GetEntry(prototypeIndex) : null;
            if (entry?.sourcePrefab == null) return null;

            GameObject obj = GetOrCreatePooledObject(prototypeIndex, entry.sourcePrefab);
            if (obj == null) return null;

            Transform t = obj.transform;
            if (t.parent != null) t.SetParent(null, false);
            t.SetPositionAndRotation(position, rotation);
            Vector3 baseScale = entry.sourcePrefab.transform.localScale;
            t.localScale = new Vector3(baseScale.x * widthScale, baseScale.y * heightScale, baseScale.z * widthScale);

            if (!obj.TryGetComponent<MapObjectMetadata>(out var meta)) meta = obj.AddComponent<MapObjectMetadata>();
            meta.prototypeIndex = prototypeIndex;
            meta.seed = seed;
            meta.id = 0;                 // blotch-derived: no pick collider (EnsurePickCollider returns at id 0)
            meta.sourceDatabase = null;

            obj.SetActive(true);
            return obj;
        }

        public void DespawnBubbleObject(int prototypeIndex, GameObject obj)
        {
            if (obj == null) return;
            if (!useObjectPooling || objectPools == null || !objectPools.TryGetValue(prototypeIndex, out var pool))
            {
                Destroy(obj);
                return;
            }
            obj.SetActive(false);
            pool.Enqueue(obj);
        }

        // ===== SPAWN / DESPAWN =====

        /// <summary>
        /// Spawns or retrieves a pooled object for the given prototype at the world position.
        /// Registers it under the chunk for later cleanup.
        /// </summary>

       public GameObject SpawnObject(
    int prototypeIndex,
    Transform parentTransform,
    int chunkPacked,
    FaceId face,
    byte chunkLOD,
    Vector3 worldPosition,
    float rotationDeg,
    float heightScale,
    uint seed,
    Vector3 sphereCenter,
    float widthScale = 1f,
    ulong mapObjectId = 0,
    MapObjectDatabase sourceDatabase = null,
    Quaternion? explicitRotation = null)
    {
        STPTMEUtils.ReadFourSBytesFromInt(chunkPacked, out var map1, out var map2, out var chunk1, out var chunk2);

        MapObjectPrototypeRegistry.MapObjectPrototypeEntry entry = prototypeRegistry?.GetEntry(prototypeIndex);

        if (entry?.sourcePrefab == null)
        {
            Debug.LogWarning($"[MapPrefabStreamer] No prefab for prototypeIndex={prototypeIndex}");
            return null;
        }

        GameObject obj = GetOrCreatePooledObject(prototypeIndex, entry.sourcePrefab);
        if (obj == null)
        {
            Debug.LogWarning($"[MapPrefabStreamer] Failed to spawn object for prototypeIndex={prototypeIndex}");
            return null;
        }

        Transform t = obj.transform;   // inactive until fully placed (see GetOrCreatePooledObject)
        t.position = worldPosition;

        // Blotch-derived content (trees etc.) has no meaningful authored orientation — it
        // wants "upright along the sphere radial, spun by a per-instance yaw", which is what
        // the rotationDeg path below builds. Map objects are different: they carry a REAL
        // authored quaternion (pitch and roll included — e.g. a fence tilted to follow a
        // slope), and rebuilding that from yaw alone silently discards everything but the
        // yaw. explicitRotation lets those callers pass the true orientation through intact.
        if (explicitRotation.HasValue)
        {
            t.rotation = explicitRotation.Value;
        }
        else
        {
            Vector3 radialUp = (worldPosition - sphereCenter).normalized;
            t.rotation = Quaternion.FromToRotation(Vector3.up, radialUp) * Quaternion.Euler(0f, rotationDeg, 0f);
        }

        Vector3 baseScale = entry.sourcePrefab.transform.localScale;
        t.localScale = new Vector3(baseScale.x * widthScale, baseScale.y * heightScale, baseScale.z * widthScale);
        if (parentTransform != null)
            t.SetParent(parentTransform);
        obj.SetActive(true);

        long chunkKey = EncodeChunkKey(chunkPacked, face, chunkLOD);
        if (!activeInstancesByChunk.TryGetValue(chunkKey, out var instances))
        {
            instances = new List<GameObject>();
            activeInstancesByChunk[chunkKey] = instances;
        }
        instances.Add(obj);

        if (!obj.TryGetComponent<MapObjectMetadata>(out var metaComponent)) metaComponent = obj.AddComponent<MapObjectMetadata>();
        metaComponent.prototypeIndex = prototypeIndex;
        metaComponent.seed = seed;
        metaComponent.id = mapObjectId;
        metaComponent.sourceDatabase = sourceDatabase;
        metaComponent.prefabBaseScale = baseScale;
        metaComponent.spawnedLocalScale = t.localScale;

        // Must run AFTER transform is final and AFTER parenting. Awake() alone is insufficient:
        // pooled reuse finds an existing MapObjectMetadata, so AddComponent (and therefore Awake)
        // never fires again, leaving a stale collider from a previous spawn's position/layer.
        metaComponent.EnsurePickCollider();

        return obj;
    }

        /// <summary>
        /// Despawns all objects for the given chunk, returning them to the pool.
        /// </summary>
        public void DespawnChunkObjects(int chunkPacked, FaceId face, byte chunkLOD)
        {
            long chunkKey = EncodeChunkKey(chunkPacked, face, chunkLOD);

            if (activeInstancesByChunk.TryGetValue(chunkKey, out var instances))
            {
                foreach (var obj in instances)
                {
                    var meta = obj.GetComponent<MapObjectMetadata>();
                    int prototypeIndex = meta?.prototypeIndex ?? -1;
                    ReturnToPool(prototypeIndex, obj);
                }
                activeInstancesByChunk.Remove(chunkKey);
            }
        }

        // ===== HELPERS =====

        private long EncodeChunkKey(int chunkPacked, FaceId face, byte lod)
        {
            return ((long)(uint)chunkPacked << 16) | ((uint)face << 8) | lod;
        }

        public void ClearAll()
        {
            foreach (var instances in activeInstancesByChunk.Values)
                foreach (var obj in instances)
                    Destroy(obj);

            activeInstancesByChunk.Clear();

            foreach (var pool in objectPools.Values)
                foreach (var obj in pool)
                    Destroy(obj);

            objectPools.Clear();
        }
    }

    public class MapObjectMetadata : MonoBehaviour
    {
        public int prototypeIndex;
        public uint seed;
        public ulong id;
        public MapObjectDatabase sourceDatabase;
        /// <summary>The prefab's own localScale, and the localScale this spawn was given (prefab scale x
        /// size). The authoring editor compares against these to tell a real rescale from a move, and to
        /// save the scale as a multiplier of the prefab - the convention the database and renderer use.</summary>
        [System.NonSerialized] public Vector3 prefabBaseScale = Vector3.one;
        [System.NonSerialized] public Vector3 spawnedLocalScale = Vector3.one;

        public static bool ShowAuthoringGizmos = false;
        public static bool SnapToGroundEnabled = false;

        /// <summary>Scales the pick sphere's radius relative to full mesh bounds. 1.0 = old
        /// behavior (exactly bounds.extents.magnitude); lower values shrink it for less visual
        /// clutter in dense clusters, at the cost of a smaller "click through gaps" margin.</summary>
        public static float PickSphereScale = 0.6f;

        /// <summary>When false, pick spheres are neither drawn nor used as a raycast fallback —
        /// picking only ever hits actual visible mesh geometry ("mesh collider only" mode).
        /// The collider itself still exists (so toggling back on works instantly); this only
        /// gates the gizmo draw and the fallback raycast pass in TryPickMapObject.</summary>
        public static bool PickSpheresEnabled = true;

        private const string PickChildName = "__PickCollider";

        private void Awake()
        {
            EnsurePickCollider();
        }

        /// <summary>
        /// Creates or re-syncs the bounding-sphere pick collider. Safe to call repeatedly —
        /// call it on every spawn, not just Awake, since pooled reuse skips Awake entirely.
        /// </summary>
        public void EnsurePickCollider()
        {
            // id == 0 means this object never came from MapObjectDatabase — a blotch-derived
            // tree, not a placed map object. Every spawned prefab gets this component
            // regardless of origin (SpawnObject attaches it unconditionally), so without this
            // check every tree in view would also grow a full-canopy-sized pick sphere the
            // moment the authoring dashboard is open — which is what was actually cluttering
            // the scene, not sphere size itself.
            if (id == 0) return;

            Transform pick = transform.Find(PickChildName);
            if (pick == null)
            {
                var pickObj = new GameObject(PickChildName);
                pickObj.transform.SetParent(transform, false);
                var sc = pickObj.AddComponent<SphereCollider>();
                sc.isTrigger = true;
                pick = pickObj.transform;
            }

            // Bounds computed from renderers only — exclude the pick child itself so it can
            // never feed its own size back into the calculation.
            Renderer[] renderers = GetComponentsInChildren<Renderer>();
            bool any = false;
            Bounds b = default;
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i].transform.IsChildOf(pick)) continue;
                if (!any) { b = renderers[i].bounds; any = true; }
                else b.Encapsulate(renderers[i].bounds);
            }
            if (!any) return;

            pick.position = b.center;

            var sphere = pick.GetComponent<SphereCollider>();
            if (sphere != null)
            {
                // Collider radius is in LOCAL space, so divide out the parent's scale —
                // otherwise a scaled prefab gets a sphere scaled twice over.
                float maxScale = Mathf.Max(Mathf.Abs(transform.lossyScale.x),
                                Mathf.Max(Mathf.Abs(transform.lossyScale.y), Mathf.Abs(transform.lossyScale.z)));
                if (maxScale < 0.0001f) maxScale = 1f;
                sphere.radius = (b.extents.magnitude / maxScale) * PickSphereScale;
            }

            int pickLayer = LayerMask.NameToLayer("MapObjectPicking");
            if (pickLayer < 0)
                Debug.LogWarning("[MapObjectMetadata] Layer 'MapObjectPicking' not found — add it in " +
                    "Project Settings > Tags and Layers. Pick raycasts will not work.");
            else
                pick.gameObject.layer = pickLayer;   // re-asserted every call, fixes colliders made before the layer existed
        }

    #if UNITY_EDITOR
        private void OnDrawGizmos()
        {
            if (!ShowAuthoringGizmos || !PickSpheresEnabled) return;
            if (id == 0) return; // blotch-derived tree, not a placed map object — see EnsurePickCollider

            // Derived live from renderer bounds rather than read off the cached child, so the
            // gizmo is correct even if the collider hasn't been re-synced yet.
            Renderer[] renderers = GetComponentsInChildren<Renderer>();
            Transform pick = transform.Find(PickChildName);
            bool any = false;
            Bounds b = default;
            for (int i = 0; i < renderers.Length; i++)
            {
                if (pick != null && renderers[i].transform.IsChildOf(pick)) continue;
                if (!any) { b = renderers[i].bounds; any = true; }
                else b.Encapsulate(renderers[i].bounds);
            }
            if (!any) return;

            Gizmos.color = new Color(0.2f, 0.8f, 1f, 0.5f);
            Gizmos.DrawWireSphere(b.center, b.extents.magnitude * PickSphereScale);
        }

        private void OnDrawGizmosSelected()
        {
            if (!ShowAuthoringGizmos) return;
            if (id == 0) return; // blotch-derived tree — nothing here to select/edit as a map object
            UnityEditor.Handles.Label(transform.position + Vector3.up * 1.5f,
                $"id={id}  {(sourceDatabase != null ? "live" : "baked")}");
        }
    #endif
    }

}