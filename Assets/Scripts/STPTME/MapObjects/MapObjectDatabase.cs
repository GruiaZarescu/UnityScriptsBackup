using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>
/// Single, persistent source of truth for all standalone map objects (buildings, fences,
/// props — anything that isn't a terrain-tree-authored blotch). Replaces the old
/// "place prefabs under a container, bake, delete container" workflow.
///
/// One shared asset covers the whole 6-face map, mirroring BlotchOverrideDatabase's pattern.
/// Identity is a stable ulong assigned once at Add() time — never derived from list index
/// or from position/rotation (which are expected to change via Update()).
///
/// Runtime (shipped builds) NEVER reads this asset — it only exists for editor-time
/// authoring and as the export source for MapObjectBaker. Shipped builds read the baked
/// CellObjectGroup_*.bytes files via CellObjectReader, same as before.
/// </summary>
[CreateAssetMenu(fileName = "MapObjectDatabase", menuName = "STPTME/Map Object Database")]
public class MapObjectDatabase : ScriptableObject, IBinarySidecarAsset, ISerializationCallbackReceiver
{
    /// <summary>
    /// How this entry's position/orientation should be treated at bake/load time. Reserved for
    /// future extension (e.g. ParentRelative for props mounted on other placed objects) —
    /// only the two below are implemented. TerrainSurface MUST be 0: every entry created
    /// before this field existed deserializes with the enum's default value, and terrain-
    /// anchored is what ~100% of current content actually is.
    /// </summary>
    public enum AnchorMode
    {
        /// <summary>Position/orientation reconstructed from chunk context at load time — never
        /// stores raw world position on disk, so it can't drift when terrain is re-baked.
        /// "Up" is always the sphere's radial direction here; heading and tilt are the only
        /// free orientation parameters (matches every terrain-anchored object this system has
        /// ever spawned — no independent roll is ever used).</summary>
        TerrainSurface = 0,

        /// <summary>Full raw world position + unrestricted 3D rotation, stored and loaded
        /// exactly as authored. Never derived from or affected by terrain/chunk data.</summary>
        WorldFixed = 1,
    }

    [Serializable]
    public struct MapObjectEntry
    {
        public ulong id;
        public int prototypeIndex;
        public Vector3 worldPosition;
        public Quaternion worldRotation;
        public Vector3 localScale;
        public AnchorMode anchorMode;
    }

    [SerializeField] private List<MapObjectEntry> entries = new List<MapObjectEntry>();

    // In memory this is the full list (Undo / inspector work as before). On disk the .asset stores it
    // EMPTY and the entries live in entriesData (see BinarySidecar). Always access via Entries.
    [Tooltip("Binary file holding the entries, written on every save of this asset. " +
             "Created automatically - don't edit, move or reassign by hand.")]
    [SerializeField] private TextAsset entriesData;

    private const uint DataMagic = 0x4244424D;   // "MDBD"
    private const uint DataVersion = 1;
    private const int BytesPerEntry = 53;

    [NonSerialized] private bool _entriesLoaded;
    [NonSerialized] private bool _loadFailed;
    [NonSerialized] private List<MapObjectEntry> _stash;
    [NonSerialized] private string _pendingImport;

    private List<MapObjectEntry> Entries { get { EnsureLoaded(); return entries; } }

    private void Unstash()
    {
        if (_stash != null) { entries = _stash; _stash = null; }
    }

    private void EnsureLoaded()
    {
        Unstash();
        if (_entriesLoaded) return;
        _entriesLoaded = true;
        if (entries.Count > 0 || entriesData == null) return;
        try
        {
#if UNITY_EDITOR
            byte[] data = BinarySidecar.ReadData(entriesData);
#else
            byte[] data = entriesData.bytes;
#endif
            using var r = BinarySidecar.Open(data, DataMagic, out uint version, out int count, out string error);
            if (r == null) throw new InvalidDataException(error);
            if (version != DataVersion) throw new InvalidDataException($"unknown format version {version}");
            var list = new List<MapObjectEntry>(count);
            for (int i = 0; i < count; i++)
                list.Add(new MapObjectEntry
                {
                    id = r.ReadUInt64(),
                    prototypeIndex = r.ReadInt32(),
                    worldPosition = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                    worldRotation = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                    localScale = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                    anchorMode = (AnchorMode)r.ReadByte(),
                });
            entries = list;
            _lookupDirty = true;
        }
        catch (Exception ex)
        {
            _loadFailed = true;
            Debug.LogError($"[MapObjectDatabase] Could not read the entries data file '{entriesData.name}': {ex.Message}. " +
                           "Map objects are EMPTY until this is fixed (restore the file from git). Saving this asset " +
                           "will not overwrite the data file while this error stands.", this);
        }
    }

    public void OnBeforeSerialize()
    {
        Unstash();
        if (BinarySidecar.ConsumeSaving(this) && _entriesLoaded)
        {
            _stash = entries;
            entries = new List<MapObjectEntry>();
        }
    }

    public void OnAfterDeserialize()
    {
        _stash = null;
        _lookupDirty = true;
        if (entries.Count == 0 && entriesData != null) { _entriesLoaded = false; _loadFailed = false; }
    }

#if UNITY_EDITOR
    bool IBinarySidecarAsset.WriteSidecarForSave()
    {
        if (_loadFailed)
            throw new InvalidOperationException("the data file failed to load earlier; refusing to overwrite it");
        var list = Entries;
        byte[] bytes = BinarySidecar.Pack(DataMagic, DataVersion, list.Count, BytesPerEntry, w =>
        {
            foreach (var e in list)
            {
                w.Write(e.id); w.Write(e.prototypeIndex);
                w.Write(e.worldPosition.x); w.Write(e.worldPosition.y); w.Write(e.worldPosition.z);
                w.Write(e.worldRotation.x); w.Write(e.worldRotation.y); w.Write(e.worldRotation.z); w.Write(e.worldRotation.w);
                w.Write(e.localScale.x); w.Write(e.localScale.y); w.Write(e.localScale.z);
                w.Write((byte)e.anchorMode);
            }
        });
        string path = entriesData != null ? AssetDatabase.GetAssetPath(entriesData)
                                          : BinarySidecar.DefaultPath(this, "Entries");
        BinarySidecar.WriteFileAtomic(path, bytes);
        _pendingImport = path;
        return entriesData != null;
    }

    void IBinarySidecarAsset.AfterSidecarSave()
    {
        Unstash();
        if (_pendingImport == null) return;
        string p = _pendingImport; _pendingImport = null;
        AssetDatabase.ImportAsset(p, ImportAssetOptions.ForceUpdate);
        if (entriesData == null)
        {
            entriesData = AssetDatabase.LoadAssetAtPath<TextAsset>(p);
            EditorUtility.SetDirty(this);
            Debug.Log($"[MapObjectDatabase] Entries now stored in {p}. Save once more to shrink the .asset.", this);
        }
    }
#endif
    [SerializeField] private ulong nextId = 1; // 0 reserved as "invalid / not from this database"

    MapObjectDatabase SourceDatabaseOrNull => null;

    public IReadOnlyList<MapObjectEntry> All => Entries;
    public int Count => Entries.Count;

    [Tooltip("Projection the world positions in this database were authored under. Set by the " +
             "projection migration tool — don't edit by hand. Everything authored before the option " +
             "existed is Gnomonic (= 0).")]
    [SerializeField] private CubeSphereProjection positionsProjection = CubeSphereProjection.Gnomonic;
    public CubeSphereProjection PositionsProjection => positionsProjection;

    [Tooltip("Face rotations/mirrors (MeshSaver) the world positions were authored under, index = FaceId. " +
             "Set by the migration tool — don't edit by hand. Empty = the original defaults.")]
    [SerializeField] private FaceContainerOrientation[] positionsOrientations;

    public FaceContainerOrientation GetPositionsOrientation(FaceId face)
        => positionsOrientations != null && (int)face < positionsOrientations.Length
            ? positionsOrientations[(int)face]
            : FaceContainerOrientations.Get(face);

#if UNITY_EDITOR
    /// <summary>Bulk position/rotation rewrite used by the projection migration. One Version bump.</summary>
    public void RemapAllPositions(System.Func<MapObjectEntry, (Vector3 pos, Quaternion rot)> remap,
        CubeSphereProjection newProjection, FaceContainerOrientation[] newOrientations)
    {
        for (int i = 0; i < Entries.Count; i++)
        {
            var e = Entries[i];
            var (p, r) = remap(e);
            e.worldPosition = p;
            e.worldRotation = r;
            Entries[i] = e;
        }
        positionsProjection = newProjection;
        positionsOrientations = (FaceContainerOrientation[])newOrientations.Clone();
        Version++;
        MarkDirty();
    }
#endif

    /// <summary>
    /// Bumped on every Add/Remove/Update. Consumers (e.g. LiveDatabaseObjectSource) compare
    /// this against a cached value to know when their per-chunk index needs rebuilding,
    /// instead of rebuilding every frame.
    /// </summary>
    public int Version { get; private set; }

    private Dictionary<ulong, int> _idToIndex;
    private bool _lookupDirty = true;

    private void OnValidate() => _lookupDirty = true;

    private Dictionary<ulong, int> IdToIndex
    {
        get
        {
            if (_lookupDirty || _idToIndex == null)
            {
                _idToIndex = new Dictionary<ulong, int>(Entries.Count);
                for (int i = 0; i < Entries.Count; i++)
                    _idToIndex[Entries[i].id] = i;
                _lookupDirty = false;
            }
            return _idToIndex;
        }
    }

    public ulong Add(int prototypeIndex, Vector3 worldPos, Quaternion worldRot, Vector3 scale,
        AnchorMode anchorMode = AnchorMode.TerrainSurface)
    {
        ulong id = nextId++;
        Entries.Add(new MapObjectEntry
        {
            id = id,
            prototypeIndex = prototypeIndex,
            worldPosition = worldPos,
            worldRotation = worldRot,
            localScale = scale,
            anchorMode = anchorMode
        });
        _lookupDirty = true;
        Version++;
        MarkDirty();
        return id;
    }

    public bool Remove(ulong id)
    {
        if (!IdToIndex.TryGetValue(id, out int idx)) return false;
        Entries.RemoveAt(idx);
        _lookupDirty = true;
        Version++;
        MarkDirty();
        return true;
    }

    public bool TryGet(ulong id, out MapObjectEntry entry)
    {
        if (IdToIndex.TryGetValue(id, out int idx))
        {
            entry = Entries[idx];
            return true;
        }
        entry = default;
        return false;
    }

    /// <summary>Moves/rotates/rescales an existing entry without changing its identity.</summary>
    public bool UpdateDatabase(ulong id, Vector3 worldPos, Quaternion worldRot, Vector3 scale, AnchorMode? anchorMode = null)
    {
        if (!IdToIndex.TryGetValue(id, out int idx)) return false;
        var e = Entries[idx];
        e.worldPosition = worldPos;
        e.worldRotation = worldRot;
        e.localScale = scale;
        if (anchorMode.HasValue) e.anchorMode = anchorMode.Value;
        Entries[idx] = e;
        Version++;
        MarkDirty();
        return true;
    }

    private void MarkDirty()
    {
#if UNITY_EDITOR
        EditorUtility.SetDirty(this);
#endif
    }
}