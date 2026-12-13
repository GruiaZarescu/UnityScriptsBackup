using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>
/// Large ScriptableObject lists stored in a binary ".bytes" file (a TextAsset the
/// asset references, so it also ships in builds) instead of YAML inside the .asset.
///
/// How it works (BlotchOverrideDatabase, MapObjectDatabase):
///  - In memory the list stays a normal serialized field, so Undo, inspectors and all code
///    keep working unchanged.
///  - When the asset is saved, BinarySidecarSaveHook first writes the list to the data file,
///    then the asset serializes with an EMPTY list (OnBeforeSerialize + ConsumeSaving) - the
///    .asset on disk stays tiny. The list is put back in memory on the next access / serialize.
///  - On load, an empty list + a data file means: read the data file (lazily, on first access).
///  - The very first save only writes the data file and links it; the list is stripped from
///    the .asset from the second save on, so nothing can be lost in between.
/// Files store fields explicitly with a format version (not raw struct memory), so a future
/// field change must bump the version and add a reader - old files never silently misread.
/// Uncompressed on purpose: git delta-compresses raw binaries between commits, so an edit
/// adds little to history (a gzip'd file would be stored whole every commit).
/// </summary>
public interface IBinarySidecarAsset
{
#if UNITY_EDITOR
    /// <summary>Writes the data file. Returns true if the .asset may now be saved without the list.</summary>
    bool WriteSidecarForSave();
    /// <summary>After the save: import the data file, link it on the first save.</summary>
    void AfterSidecarSave();
#endif
}

public static class BinarySidecar
{
    // Plain reference compare (no UnityEngine.Object equality): OnBeforeSerialize may run off the main thread.
    private static readonly List<object> s_saving = new List<object>();
    /// <summary>True once for the serialize that writes the asset to disk (one-shot, so the mark can't
    /// linger and strip a later Undo snapshot if the editor doesn't tick, e.g. while unfocused).</summary>
    public static bool ConsumeSaving(object o)
    {
        lock (s_saving)
            for (int i = 0; i < s_saving.Count; i++)
                if (ReferenceEquals(s_saving[i], o)) { s_saving.RemoveAt(i); return true; }
        return false;
    }
    internal static void MarkSaving(object o) { lock (s_saving) s_saving.Add(o); }
    internal static void ClearSaving() { lock (s_saving) s_saving.Clear(); }

    /// <summary>header (magic, version, count) + body.</summary>
    public static byte[] Pack(uint magic, uint version, int count, int bytesPerRecord, Action<BinaryWriter> body)
    {
        using var ms = new MemoryStream(12 + count * bytesPerRecord);
        using (var w = new BinaryWriter(ms))
        {
            w.Write(magic); w.Write(version); w.Write(count);
            body(w);
            w.Flush();
            return ms.ToArray();
        }
    }

    /// <summary>Opens a packed file; the caller reads `count` records from the returned reader
    /// (and disposes it). Returns null + error on a bad file.</summary>
    public static BinaryReader Open(byte[] data, uint magic, out uint version, out int count, out string error)
    {
        version = 0; count = 0; error = null;
        if (data == null || data.Length < 4) { error = "empty data file"; return null; }
        try
        {
            var r = new BinaryReader(new MemoryStream(data));
            if (r.ReadUInt32() != magic) { r.Dispose(); error = "wrong file type"; return null; }
            version = r.ReadUInt32();
            count = r.ReadInt32();
            if (count < 0) { r.Dispose(); error = "corrupt header"; return null; }
            return r;
        }
        catch (Exception ex) { error = ex.Message; return null; }
    }

#if UNITY_EDITOR
    /// <summary>"Assets/.../BlotchOverrideDatabase.asset" -> "Assets/.../BlotchOverrideDatabase.Overrides.bytes"</summary>
    public static string DefaultPath(UnityEngine.Object asset, string label)
    {
        string p = AssetDatabase.GetAssetPath(asset);
        return Path.Combine(Path.GetDirectoryName(p) ?? "Assets", Path.GetFileNameWithoutExtension(p) + "." + label + ".bytes")
                   .Replace('\\', '/');
    }

    /// <summary>Editor: read the file itself (an imported TextAsset can lag behind a fresh write).</summary>
    public static byte[] ReadData(TextAsset file)
    {
        string p = AssetDatabase.GetAssetPath(file);
        return !string.IsNullOrEmpty(p) && File.Exists(p) ? File.ReadAllBytes(p) : file.bytes;
    }

    public static void WriteFileAtomic(string path, byte[] bytes)
    {
        string tmp = path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        if (File.Exists(path)) File.Delete(path);
        File.Move(tmp, path);
    }
#endif
}

#if UNITY_EDITOR
/// <summary>Writes the data files of dirty sidecar assets right before Unity saves them.</summary>
public class BinarySidecarSaveHook : AssetModificationProcessor
{
    private static string[] OnWillSaveAssets(string[] paths)
    {
        List<IBinarySidecarAsset> handled = null;
        foreach (string p in paths)
        {
            if (!p.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)) continue;
            Type t = AssetDatabase.GetMainAssetTypeAtPath(p);
            if (t == null || !typeof(IBinarySidecarAsset).IsAssignableFrom(t)) continue;
            var asset = AssetDatabase.LoadMainAssetAtPath(p);
            if (!(asset is IBinarySidecarAsset sidecar) || !EditorUtility.IsDirty(asset)) continue;
            bool strip = false;
            try { strip = sidecar.WriteSidecarForSave(); }
            catch (Exception ex)
            {
                // Keep the full list in the .asset this time: nothing is lost.
                Debug.LogError($"[BinarySidecar] Writing the data file for {p} failed, saving the list in the asset instead: {ex}");
            }
            if (strip) BinarySidecar.MarkSaving(asset);
            (handled ??= new List<IBinarySidecarAsset>()).Add(sidecar);
        }
        if (handled != null)
            EditorApplication.delayCall += () =>
            {
                BinarySidecar.ClearSaving();
                foreach (var s in handled) s.AfterSidecarSave();
            };
        return paths;
    }
}
#endif
