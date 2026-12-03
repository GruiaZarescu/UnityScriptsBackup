using UnityEngine;
using System.IO;
using System.Collections.Generic;
using CustomTypes;

#if UNITY_EDITOR
using UnityEditor;

/// <summary>
/// Per-terrain change-tracking manifest for incremental baking.
///
/// A terrain (and therefore its whole face) is reused only if ALL of these match the last bake:
///   - contentHash  : AssetDatabase.GetAssetDependencyHash of the TerrainData .asset
///                    (heights, alphamaps — SAVED state only, so save before baking)
///   - treeHash     : FNV1a over live treeInstances (prototype + x/z; catches unsaved tree edits)
///   - overrideHash : this terrain's BlotchOverrideDatabase entries (radius/density/height/width)
///   - configHash   : everything global the bake reads — prototype defaults, the registry fields
///                    the bake uses, bake-relevant TerrainManagementSettings, MeshSaver's own
///                    serialized settings (orientations, splat/normal tiers, downsampling...),
///                    protection cube bounds, and <see cref="BAKE_FORMAT_VERSION"/>.
///
/// Changing anything in configHash rebakes everything (correct: it can affect every cell).
/// Changing one terrain's overrides rebakes only that terrain's face.
///
/// Manifest file: StreamingAssets/MapAssets/BakeManifest.bytes, written after each bake.
/// </summary>
public static class BakeManifest
{
    public const uint MAGIC = 0x424D4645; // "BMFE"
    public const ushort VERSION = 2;      // v2: + overrideHash, configHash. v1 manifests are ignored (one full bake).

    /// <summary>
    /// BUMP THIS whenever baker CODE changes what ends up in the files (format, math, new data).
    /// It's part of configHash, so the next incremental bake rebakes everything once.
    ///   1 = original, 2 = 20-byte blotch records with authored height/width scale,
    ///   3 = blotch overrides looked up by container grid (now apply on rotated faces too).
    /// </summary>
    public const int BAKE_FORMAT_VERSION = 3;

    public const string MANIFEST_PATH = "MapAssets/BakeManifest.bytes";

    public struct Entry
    {
        public FaceId face;
        public byte terrainGridX;
        public byte terrainGridY;
        public ulong contentHashLo;   // AssetDatabase.GetAssetDependencyHash — lower 64 bits
        public ulong contentHashHi;   // upper 64 bits
        public uint treeHash;         // FNV1a over treeInstances (catches unsaved editor edits)
        public ulong overrideHash;    // this terrain's blotch overrides
        public ulong configHash;      // global bake inputs (same for every entry of one bake)
    }

    /// <summary>Loads the manifest, or an empty array if missing / older version.</summary>
    public static Entry[] Load()
    {
        string path = Path.Combine(Application.streamingAssetsPath, MANIFEST_PATH);
        if (!File.Exists(path))
            return System.Array.Empty<Entry>();

        try
        {
            using (var reader = new BinaryReader(File.OpenRead(path)))
            {
                uint magic = reader.ReadUInt32();
                if (magic != MAGIC) return System.Array.Empty<Entry>();

                ushort version = reader.ReadUInt16();
                if (version != VERSION) return System.Array.Empty<Entry>();

                int count = reader.ReadInt32();
                var entries = new Entry[count];
                for (int i = 0; i < count; i++)
                {
                    entries[i] = new Entry
                    {
                        face = (FaceId)reader.ReadByte(),
                        terrainGridX = reader.ReadByte(),
                        terrainGridY = reader.ReadByte(),
                        contentHashLo = reader.ReadUInt64(),
                        contentHashHi = reader.ReadUInt64(),
                        treeHash = reader.ReadUInt32(),
                        overrideHash = reader.ReadUInt64(),
                        configHash = reader.ReadUInt64(),
                    };
                }
                return entries;
            }
        }
        catch
        {
            return System.Array.Empty<Entry>();
        }
    }

    private static readonly object saveLock = new object();

    public static void Save(Entry[] entries)
    {
        lock (saveLock)
        {
            string dir = Path.Combine(Application.streamingAssetsPath, "MapAssets");
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string path = Path.Combine(Application.streamingAssetsPath, MANIFEST_PATH);

            // Write to temp file first for atomicity
            string tempPath = path + ".tmp";
            using (var writer = new BinaryWriter(File.Open(tempPath, FileMode.Create)))
            {
                writer.Write(MAGIC);
                writer.Write(VERSION);
                writer.Write(entries.Length);
                foreach (var e in entries)
                {
                    writer.Write((byte)e.face);
                    writer.Write(e.terrainGridX);
                    writer.Write(e.terrainGridY);
                    writer.Write(e.contentHashLo);
                    writer.Write(e.contentHashHi);
                    writer.Write(e.treeHash);
                    writer.Write(e.overrideHash);
                    writer.Write(e.configHash);
                }
            }

            if (File.Exists(path)) File.Delete(path);
            File.Move(tempPath, path);
        }
    }

    /// <summary>
    /// FNV1a over a TerrainData's tree instances: (prototypeIndex, position.x, position.z).
    /// Catches add/remove/reposition. Height/width scale is deliberately not included — the
    /// bake ignores Unity's tree scale (size comes from the override database instead).
    /// </summary>
    public static uint HashTrees(TerrainData td)
    {
        var trees = td.treeInstances;
        if (trees == null || trees.Length == 0)
            return 0;

        uint hash = 2166136261u; // FNV offset basis
        foreach (var tree in trees)
        {
            hash ^= (uint)tree.prototypeIndex;
            hash *= 16777619u;

            uint x = (uint)System.BitConverter.SingleToInt32Bits(tree.position.x);
            hash ^= x;
            hash *= 16777619u;

            uint z = (uint)System.BitConverter.SingleToInt32Bits(tree.position.z);
            hash ^= z;
            hash *= 16777619u;
        }
        return hash;
    }

    /// <summary>AssetDatabase dependency hash of the TerrainData .asset, as two ulongs.</summary>
    public static void GetContentHashSplit(TerrainData td, out ulong lo, out ulong hi)
    {
        lo = 0; hi = 0;
        if (td == null) return;
        string path = AssetDatabase.GetAssetPath(td);
        if (string.IsNullOrEmpty(path)) return;
        Hash128 h = AssetDatabase.GetAssetDependencyHash(path);
        string hex = h.ToString();
        if (hex.Length == 32)
        {
            lo = System.Convert.ToUInt64(hex.Substring(0, 16), 16);
            hi = System.Convert.ToUInt64(hex.Substring(16, 16), 16);
        }
    }

    /// <summary>
    /// True if the terrain can reuse its last bake: content, trees, its overrides and the
    /// global config all match its manifest entry.
    /// </summary>
    public static bool IsUnchanged(Terrain terrain, TerrainData td, FaceId face, byte gridX, byte gridY,
        ulong overrideHash, ulong configHash, Entry[] entries)
    {
        GetContentHashSplit(td, out ulong nowLo, out ulong nowHi);
        if (nowLo == 0 && nowHi == 0) return false;

        for (int i = 0; i < entries.Length; i++)
        {
            ref Entry e = ref entries[i];
            if (e.face == face && e.terrainGridX == gridX && e.terrainGridY == gridY)
            {
                // Cheap fields first; the tree hash walks every tree.
                if (e.configHash != configHash || e.overrideHash != overrideHash) return false;
                if (e.contentHashLo != nowLo || e.contentHashHi != nowHi) return false;
                return e.treeHash == HashTrees(td);
            }
        }

        return false; // No previous entry → must bake
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Override / config hashing
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// One pass over the whole override table → per-terrain hash, keyed exactly like
    /// BlotchOverrideDatabase.TryGetOverride (face, terrainGridX, terrainGridY). Order-independent
    /// (entries are summed after mixing), so list reordering never forces a rebake.
    /// Terrains with no overrides simply have no key → hash 0.
    /// </summary>
    public static Dictionary<(FaceId, sbyte, sbyte), ulong> ComputeOverrideHashes(BlotchOverrideDatabase db)
    {
        var result = new Dictionary<(FaceId, sbyte, sbyte), ulong>();
        if (db == null) return result;

        foreach (var e in db.AllOverrides)
        {
            ulong h = Mix(e.seedHash);
            h = Mix(h ^ FloatBits(e.radius));
            h = Mix(h ^ FloatBits(e.density));
            h = Mix(h ^ FloatBits(e.HeightScale));
            h = Mix(h ^ FloatBits(e.WidthScale));

            var key = (e.face, e.terrainGridX, e.terrainGridY);
            result.TryGetValue(key, out ulong acc);
            result[key] = acc + h + 0x9E3779B97F4A7C15UL; // + constant so an entry with h==0 still counts
        }
        return result;
    }

    public static ulong GetOverrideHash(Dictionary<(FaceId, sbyte, sbyte), ulong> hashes, FaceId face, sbyte gx, sbyte gy)
        => hashes != null && hashes.TryGetValue((face, gx, gy), out ulong h) ? h : 0UL;

    /// <summary>
    /// Hash of every global input the bake reads. Only bake-relevant fields of the registry and
    /// TerrainManagementSettings are included, so tuning runtime-only values there (LOD
    /// distances, capacities, horizon margins...) doesn't trigger a full rebake.
    /// </summary>
    public static ulong ComputeConfigHash(Object meshSaver, Transform protectionCubesParent,
        TerrainManagementSettings settings, MapObjectPrototypeRegistry registry, BlotchOverrideDatabase db)
    {
        ulong h = Mix((ulong)BAKE_FORMAT_VERSION);

        // MeshSaver's own serialized settings (orientations, splat/normal tiers, downsampling,
        // referenced assets by GUID). The force-rebake checkbox is excluded.
        if (meshSaver != null)
            h = HashSerialized(h, meshSaver, "forceRebake", "protectionCubesParent");

        // Protection cubes: world XZ footprint of each active child (what BuildProtectedCellSet reads).
        if (protectionCubesParent != null)
        {
            for (int i = 0; i < protectionCubesParent.childCount; i++)
            {
                Transform cube = protectionCubesParent.GetChild(i);
                if (cube == null || !cube.gameObject.activeInHierarchy) continue;
                Renderer r = cube.GetComponent<Renderer>();
                Bounds b = r != null ? r.bounds
                    : new Bounds(cube.position, new Vector3(Mathf.Abs(cube.lossyScale.x), Mathf.Abs(cube.lossyScale.y), Mathf.Abs(cube.lossyScale.z)));
                h = Mix(h ^ FloatBits(b.min.x)); h = Mix(h ^ FloatBits(b.max.x));
                h = Mix(h ^ FloatBits(b.min.z)); h = Mix(h ^ FloatBits(b.max.z));
            }
        }

        if (settings != null)
        {
            h = Mix(h ^ (ulong)settings.tilingFactor);
            h = Mix(h ^ (ulong)settings.heightmapSubdivisions);
            h = Mix(h ^ (ulong)settings.numberOfTerrains);
            h = Mix(h ^ (ulong)settings.maxLOD);
            h = Mix(h ^ FloatBits(settings.terrainSize));
            h = Mix(h ^ FloatBits(settings.sphereRadius));
            h = Mix(h ^ FloatBits(settings.maxHeight));
            h = Mix(h ^ FloatBits(settings.sphereCenter.x));
            h = Mix(h ^ FloatBits(settings.sphereCenter.y));
            h = Mix(h ^ FloatBits(settings.sphereCenter.z));
            h = Mix(h ^ (ulong)settings.projection);   // projection changes where everything lands
        }

        // Registry: only what BlotchBaker reads (which Unity prototype maps where, conflict category).
        if (registry != null && registry.entries != null)
        {
            h = Mix(h ^ (ulong)registry.entries.Length);
            for (int i = 0; i < registry.entries.Length; i++)
            {
                var e = registry.entries[i];
                if (e == null) { h = Mix(h ^ 0xDEADUL); continue; }
                h = Mix(h ^ (ulong)(uint)i);
                h = Mix(h ^ (ulong)(long)e.unityTerrainPrototypeIndex);
                h = Mix(h ^ e.conflictCategory);
                h = HashString(h, e.name);
            }
        }

        // Prototype defaults apply to every tree without an override → global.
        if (db != null)
        {
            ulong acc = 0;
            foreach (var d in db.AllPrototypeDefaults)
            {
                ulong dh = Mix((ulong)(uint)d.prototypeIndex);
                dh = Mix(dh ^ FloatBits(d.radius));
                dh = Mix(dh ^ FloatBits(d.density));
                dh = Mix(dh ^ FloatBits(d.HeightScale));
                dh = Mix(dh ^ FloatBits(d.WidthScale));
                acc += dh + 0x9E3779B97F4A7C15UL;
            }
            h = Mix(h ^ acc);
        }

        return h;
    }

    /// <summary>Hashes every serialized property of an object (value types, strings, enums,
    /// arrays; object references by asset GUID + local id, or by name for scene objects).</summary>
    private static ulong HashSerialized(ulong h, Object obj, params string[] skipNames)
    {
        var so = new SerializedObject(obj);
        var it = so.GetIterator();
        bool enterChildren = true;
        while (it.Next(enterChildren))
        {
            enterChildren = true;
            if (System.Array.IndexOf(skipNames, it.name) >= 0) { enterChildren = false; continue; }

            h = HashString(h, it.propertyPath);
            switch (it.propertyType)
            {
                case SerializedPropertyType.Integer:
                    h = Mix(h ^ (ulong)it.longValue); break;
                case SerializedPropertyType.LayerMask:
                case SerializedPropertyType.ArraySize:
                case SerializedPropertyType.Character:
                    h = Mix(h ^ (ulong)(uint)it.intValue); break;
                case SerializedPropertyType.Enum:
                    h = Mix(h ^ (ulong)(uint)it.intValue); break;
                case SerializedPropertyType.Boolean:
                    h = Mix(h ^ (it.boolValue ? 1UL : 2UL)); break;
                case SerializedPropertyType.Float:
                    h = Mix(h ^ (ulong)System.BitConverter.DoubleToInt64Bits(it.doubleValue)); break;
                case SerializedPropertyType.String:
                    h = HashString(h, it.stringValue); break;
                case SerializedPropertyType.Vector2:
                    h = Mix(h ^ FloatBits(it.vector2Value.x)); h = Mix(h ^ FloatBits(it.vector2Value.y)); break;
                case SerializedPropertyType.Vector3:
                    h = Mix(h ^ FloatBits(it.vector3Value.x)); h = Mix(h ^ FloatBits(it.vector3Value.y));
                    h = Mix(h ^ FloatBits(it.vector3Value.z)); break;
                case SerializedPropertyType.ObjectReference:
                {
                    var o = it.objectReferenceValue;
                    if (o == null) { h = Mix(h ^ 0x1UL); break; }
                    if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o, out string guid, out long localId))
                    {
                        h = HashString(h, guid);
                        h = Mix(h ^ (ulong)localId);
                    }
                    else h = HashString(h, o.name);
                    break;
                }
            }
        }
        return h;
    }

    // ── tiny hash primitives (splitmix64 finalizer) ──

    private static ulong Mix(ulong z)
    {
        z += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    private static ulong FloatBits(float f) => (ulong)(uint)System.BitConverter.SingleToInt32Bits(f);

    private static ulong HashString(ulong h, string s)
    {
        if (s == null) return Mix(h ^ 0x2UL);
        for (int i = 0; i < s.Length; i++) h = Mix(h ^ s[i]);
        return Mix(h ^ (ulong)s.Length);
    }
}

#endif
