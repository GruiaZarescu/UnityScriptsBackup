using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>
/// Single centralized override table for blotch radius/density, replacing per-terrain
/// authoring components. One asset covers every terrain across all 6 faces.
///
/// Keyed by (face, terrain tile grid X/Y, position-seed hash) — NOT by seed hash alone,
/// since two different terrain tiles can produce identical position-seed hashes for trees
/// sitting at the same relative [0,1] spot on each tile. Terrain identity must be part
/// of the key to avoid silently cross-applying one tile's override to another's tree.
/// </summary>
[CreateAssetMenu(fileName = "BlotchOverrideDatabase", menuName = "STPTME/Blotch Override Database")]
public class BlotchOverrideDatabase : ScriptableObject, IBinarySidecarAsset, ISerializationCallbackReceiver
{
    [Serializable]
    public struct Entry
    {
        public FaceId face;
        public sbyte terrainGridX;
        public sbyte terrainGridY;
        public uint seedHash;
        public float radius;
        public float density;
        /// <summary>Authored height/width scale, multiplied on top of sizeVariability. Stored
        /// raw; &lt;= 0 means 1 (entries saved before these fields existed deserialize as 0).
        /// Read through HeightScale/WidthScale.</summary>
        public float height;
        public float width;
        /// <summary>Forest mix: palette index + 1 (0 = none, the tree's own prototype). With a mix the
        /// tree's blotch picks its species per instance from the registry's ForestMixPalette.</summary>
        public short mix;
        public float HeightScale => height > 0f ? height : 1f;
        public float WidthScale => width > 0f ? width : 1f;
        public int MixIndex => mix - 1;
    }

    [Serializable]
    public struct PrototypeDefault
    {
        public int prototypeIndex;
        public float radius;
        public float density;
        [Tooltip("Height scale for this prototype's trees without an override. 0 = 1.")]
        public float height;
        [Tooltip("Width scale for this prototype's trees without an override. 0 = 1.")]
        public float width;
        public float HeightScale => height > 0f ? height : 1f;
        public float WidthScale => width > 0f ? width : 1f;
    }

    [SerializeField] private List<PrototypeDefault> prototypeDefaults = new List<PrototypeDefault>();
    private Dictionary<int, PrototypeDefault> _protoDefaultLookup;
    private bool _protoDefaultDirty = true;

    private Dictionary<int, PrototypeDefault> ProtoDefaultLookup
    {
        get
        {
            if (_protoDefaultDirty || _protoDefaultLookup == null)
            {
                _protoDefaultLookup = new Dictionary<int, PrototypeDefault>(prototypeDefaults.Count);
                foreach (var d in prototypeDefaults) _protoDefaultLookup[d.prototypeIndex] = d;
                _protoDefaultDirty = false;
            }
            return _protoDefaultLookup;
        }
    }

    public bool TryGetPrototypeDefault(int prototypeIndex, out PrototypeDefault entry)
        => ProtoDefaultLookup.TryGetValue(prototypeIndex, out entry);

    public void SetPrototypeDefault(int prototypeIndex, float radius, float density)
    {
        for (int i = 0; i < prototypeDefaults.Count; i++)
        {
            if (prototypeDefaults[i].prototypeIndex == prototypeIndex)
            {
                var e = prototypeDefaults[i]; e.radius = radius; e.density = density;
                prototypeDefaults[i] = e;
                _protoDefaultDirty = true;
                return;
            }
        }
        prototypeDefaults.Add(new PrototypeDefault { prototypeIndex = prototypeIndex, radius = radius, density = density });
        _protoDefaultDirty = true;
    }

    [Header("Migration (one-time, editor only)")]
    [SerializeField] private MapObjectPrototypeRegistry migrationSourceRegistry;

    // MigrateFromRegistry() was removed along with the registry's per-prototype
    // blotchRadius/blotchDensity fields it copied from. Prototype defaults are now authored
    // directly in this database (SetPrototypeDefault) rather than seeded from the registry.

    // In memory this is the full list (Undo / inspector work as before). On disk the .asset stores it
    // EMPTY and the entries live in overridesData (see BinarySidecar). Always access via Overrides.
    [SerializeField] private List<Entry> overrides = new List<Entry>();

    [Tooltip("Binary file holding the overrides, written on every save of this asset. " +
             "Created automatically - don't edit, move or reassign by hand.")]
    [SerializeField] private TextAsset overridesData;

    private const uint DataMagic = 0x44524F42;   // "BORD"
    private const uint DataVersion = 1;
    private const int BytesPerEntry = 25;

    [NonSerialized] private bool _overridesLoaded;
    [NonSerialized] private bool _loadFailed;
    [NonSerialized] private List<Entry> _stash;          // the real list while the .asset is written empty
    [NonSerialized] private string _pendingImport;

    private List<Entry> Overrides { get { EnsureLoaded(); return overrides; } }

    private void Unstash()
    {
        if (_stash != null) { overrides = _stash; _stash = null; }
    }

    private void EnsureLoaded()
    {
        Unstash();
        if (_overridesLoaded) return;
        _overridesLoaded = true;
        // A non-empty serialized list = an asset from before the data file existed (or not yet stripped).
        if (overrides.Count > 0 || overridesData == null) return;
        try
        {
#if UNITY_EDITOR
            byte[] data = BinarySidecar.ReadData(overridesData);
#else
            byte[] data = overridesData.bytes;
#endif
            using var r = BinarySidecar.Open(data, DataMagic, out uint version, out int count, out string error);
            if (r == null) throw new InvalidDataException(error);
            if (version != DataVersion) throw new InvalidDataException($"unknown format version {version}");
            var list = new List<Entry>(count);
            for (int i = 0; i < count; i++)
                list.Add(new Entry
                {
                    face = (FaceId)r.ReadByte(),
                    terrainGridX = r.ReadSByte(),
                    terrainGridY = r.ReadSByte(),
                    seedHash = r.ReadUInt32(),
                    radius = r.ReadSingle(),
                    density = r.ReadSingle(),
                    height = r.ReadSingle(),
                    width = r.ReadSingle(),
                    mix = r.ReadInt16(),
                });
            overrides = list;
            _dirty = true;
        }
        catch (Exception ex)
        {
            _loadFailed = true;
            Debug.LogError($"[BlotchOverrideDatabase] Could not read the overrides data file '{overridesData.name}': {ex.Message}. " +
                           "Blotch overrides are EMPTY until this is fixed (restore the file from git). Saving this asset " +
                           "will not overwrite the data file while this error stands.", this);
        }
    }

    public void OnBeforeSerialize()
    {
        Unstash();
        // Saving to disk: write the asset without the list (the data file was just written by the save hook).
        if (BinarySidecar.ConsumeSaving(this) && _overridesLoaded)
        {
            _stash = overrides;
            overrides = new List<Entry>();
        }
    }

    public void OnAfterDeserialize()
    {
        _stash = null;
        _dirty = true;
        // Fresh from disk (the stripped .asset, e.g. reimported after a git pull): re-read the data file.
        // Never keep an empty list as "loaded" here - a save would then overwrite the file with nothing.
        if (overrides.Count == 0 && overridesData != null) { _overridesLoaded = false; _loadFailed = false; }
    }

#if UNITY_EDITOR
    bool IBinarySidecarAsset.WriteSidecarForSave()
    {
        if (_loadFailed)
            throw new InvalidOperationException("the data file failed to load earlier; refusing to overwrite it");
        var list = Overrides;
        byte[] bytes = BinarySidecar.Pack(DataMagic, DataVersion, list.Count, BytesPerEntry, w =>
        {
            foreach (var e in list)
            {
                w.Write((byte)e.face); w.Write(e.terrainGridX); w.Write(e.terrainGridY);
                w.Write(e.seedHash);
                w.Write(e.radius); w.Write(e.density); w.Write(e.height); w.Write(e.width);
                w.Write(e.mix);
            }
        });
        string path = overridesData != null ? AssetDatabase.GetAssetPath(overridesData)
                                            : BinarySidecar.DefaultPath(this, "Overrides");
        BinarySidecar.WriteFileAtomic(path, bytes);
        _pendingImport = path;
        return overridesData != null;   // first save only links the file; the list is stripped from the next save on
    }

    void IBinarySidecarAsset.AfterSidecarSave()
    {
        Unstash();
        if (_pendingImport == null) return;
        string p = _pendingImport; _pendingImport = null;
        AssetDatabase.ImportAsset(p, ImportAssetOptions.ForceUpdate);
        if (overridesData == null)
        {
            overridesData = AssetDatabase.LoadAssetAtPath<TextAsset>(p);
            EditorUtility.SetDirty(this);   // the next save writes the .asset without the list
            Debug.Log($"[BlotchOverrideDatabase] Overrides now stored in {p}. Save once more to shrink the .asset.", this);
        }
    }
#endif

    private Dictionary<(FaceId, sbyte, sbyte, uint), Entry> _lookup;
    private bool _dirty = true;

    private void OnValidate() {_dirty = true; _protoDefaultDirty = true;}

    private Dictionary<(FaceId, sbyte, sbyte, uint), Entry> Lookup
    {
        get
        {
            if (_dirty || _lookup == null)
            {
                var list = Overrides;
                _lookup = new Dictionary<(FaceId, sbyte, sbyte, uint), Entry>(list.Count);
                foreach (var o in list)
                    _lookup[(o.face, o.terrainGridX, o.terrainGridY, o.seedHash)] = o;
                _dirty = false;
            }
            return _lookup;
        }
    }

    public bool TryGetOverride(FaceId face, sbyte terrainGridX, sbyte terrainGridY, uint seedHash, out Entry entry)
        => Lookup.TryGetValue((face, terrainGridX, terrainGridY, seedHash), out entry);

    public void SetOverride(FaceId face, sbyte terrainGridX, sbyte terrainGridY, uint seedHash,
        float radius, float density, float height, float width)
    {
        var overrides = Overrides;
        for (int i = 0; i < overrides.Count; i++)
        {
            var e = overrides[i];
            if (e.face == face && e.terrainGridX == terrainGridX && e.terrainGridY == terrainGridY && e.seedHash == seedHash)
            {
                e.radius = radius;
                e.density = density;
                e.height = height;
                e.width = width;
                overrides[i] = e;
                _dirty = true;
                return;
            }
        }
        overrides.Add(new Entry { face = face, terrainGridX = terrainGridX, terrainGridY = terrainGridY,
            seedHash = seedHash, radius = radius, density = density, height = height, width = width });
        _dirty = true;
    }

    /// <summary>Adds / updates many overrides at once (one dictionary pass instead of a list scan per
    /// entry — SetOverride is O(n) each, far too slow for tens of thousands of filled trees).</summary>
    public void SetOverridesBatch(IList<Entry> entries)
    {
        if (entries == null || entries.Count == 0) return;
        var overrides = Overrides;
        var index = new Dictionary<(FaceId, sbyte, sbyte, uint), int>(overrides.Count + entries.Count);
        for (int i = 0; i < overrides.Count; i++)
        {
            var o = overrides[i];
            index[(o.face, o.terrainGridX, o.terrainGridY, o.seedHash)] = i;
        }
        foreach (var e in entries)
        {
            var key = (e.face, e.terrainGridX, e.terrainGridY, e.seedHash);
            if (index.TryGetValue(key, out int i)) overrides[i] = e;
            else { index[key] = overrides.Count; overrides.Add(e); }
        }
        _dirty = true;
    }

    public void RemoveOverride(FaceId face, sbyte terrainGridX, sbyte terrainGridY, uint seedHash)
    {
        Overrides.RemoveAll(e => e.face == face && e.terrainGridX == terrainGridX
            && e.terrainGridY == terrainGridY && e.seedHash == seedHash);
        _dirty = true;
    }

    /// <summary>Removes every override matching <paramref name="match"/>; returns how many went.</summary>
    public int RemoveWhere(Predicate<Entry> match)
    {
        int removed = Overrides.RemoveAll(match);
        if (removed > 0) _dirty = true;
        return removed;
    }

#if UNITY_EDITOR
    /// <summary>Project path of the binary overrides file, or null before the first save.</summary>
    public string DataFilePath => overridesData != null ? AssetDatabase.GetAssetPath(overridesData) : null;
#endif

    public IReadOnlyList<Entry> AllOverrides => Overrides;
    public IReadOnlyList<PrototypeDefault> AllPrototypeDefaults => prototypeDefaults;
}