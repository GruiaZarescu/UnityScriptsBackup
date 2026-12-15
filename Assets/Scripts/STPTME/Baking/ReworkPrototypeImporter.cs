#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

/// <summary>
/// One-click import of reworked LOD prototypes (FBX files exported from the Blender LOD kit).
///
/// For every *_rework.fbx under the models root that has no prefab yet:
///   1. Import settings: Material Creation Mode None, no lightmap UVs.
///   2. Prefab in the mirrored Prefabs/ subfolder: unpacked, root at origin, LOD transforms checked,
///      prefab material on every LOD, LODGroup with distances converted to screen heights.
///   3. Registry entry: deep copy of a template entry (chunk rings, capacities, ...) with name,
///      LOD meshes, per-LOD impostor material and source prefab filled in.
///   4. Terrain tree prototype appended to every terrain in the open scenes (indexes stay identical),
///      and that index written to the registry entry.
/// Everything is reported to the Console. Instances are NOT placed (done by hand).
/// </summary>
public class ReworkPrototypeImporter : EditorWindow
{
    const string P = "STPTME.ReworkImporter.";

    string modelsRoot = "Assets/HS_LowPoly/ForestEssentialsRework/Models";
    string prefabsRoot = "Assets/HS_LowPoly/ForestEssentialsRework/Prefabs";
    Material prefabMaterial;
    Material registryMaterial;
    string templateEntry = "Tree_Apple_01";
    string distances = "20,180,240,300,400,500";
    float distanceStep = 100f;
    float cullDistance = 1000f;
    float fov = 60f;
    bool addToTerrains = true;
    bool dryRun = false;
    Vector2 scroll;
    List<string> pending = new List<string>();

    [MenuItem("Tools/STPTME/Rework Prototype Importer")]
    public static void Open() => GetWindow<ReworkPrototypeImporter>("Rework Importer");

    [MenuItem("Tools/STPTME/Import New Reworked Prototypes (one click)")]
    public static void OneClick()
    {
        var w = CreateInstance<ReworkPrototypeImporter>();
        w.Load();
        w.ProcessAll();
        DestroyImmediate(w);
    }

    void OnEnable() { Load(); Refresh(); }

    /// <summary>One-off repair for duplicate prefabs (same file name in two Prefabs subfolders), e.g. after a
    /// prefab was moved and the old importer recreated it. Keeps the copy whose terrain prototype index is lowest,
    /// repoints the registry to it, removes the duplicate's tree prototype from every terrain (only if it is
    /// unused by tree instances and at the end of the list) and deletes the duplicate prefab.</summary>
    [MenuItem("Tools/STPTME/Rework Importer - Repair Duplicate Prefabs")]
    public static void RepairDuplicates()
    {
        var w = CreateInstance<ReworkPrototypeImporter>(); w.Load();
        string root = w.prefabsRoot; DestroyImmediate(w);
        var log = new StringBuilder();
        var groups = AssetDatabase.FindAssets("t:Prefab", new[] { root }).Select(AssetDatabase.GUIDToAssetPath)
            .GroupBy(Path.GetFileName).Where(g => g.Count() > 1).ToList();
        if (groups.Count == 0) { Debug.Log("[ReworkImporter] No duplicate prefabs found."); return; }
        var terrains = FindTerrains(out string err);
        if (err != null) { Debug.LogError("[ReworkImporter] " + err); return; }
        var tds = terrains.Select(t => t.terrainData).Distinct().ToList();
        var protos0 = tds[0].treePrototypes;
        var registry = FindRegistry();
        var removeIdx = new List<int>(); var deletePaths = new List<string>();
        foreach (var g in groups)
        {
            var items = g.Select(p => new { path = p, go = AssetDatabase.LoadAssetAtPath<GameObject>(p) })
                .Select(x => new { x.path, x.go, idx = Array.FindIndex(protos0, tp => tp.prefab == x.go) })
                .OrderBy(x => x.idx < 0 ? int.MaxValue : x.idx).ToList();
            var keep = items[0];
            log.AppendLine($"■ {g.Key}: keep {keep.path} (terrain index {keep.idx})");
            foreach (var dup in items.Skip(1))
            {
                if (dup.idx >= 0) removeIdx.Add(dup.idx);
                deletePaths.Add(dup.path);
                foreach (var e in registry.entries)
                    if (e != null && e.sourcePrefab == dup.go)
                    {
                        e.sourcePrefab = keep.go;
                        e.unityTerrainPrototypeIndex = keep.idx;
                        log.AppendLine($"  registry '{e.name}': prefab -> kept copy, index -> {keep.idx}");
                    }
                log.AppendLine($"  duplicate {dup.path} (terrain index {dup.idx}) will be removed");
            }
        }
        removeIdx = removeIdx.Distinct().OrderByDescending(i => i).ToList();
        // safety: only trailing indexes, and no tree instances using them
        int n = protos0.Length;
        for (int k = 0; k < removeIdx.Count; k++)
            if (removeIdx[k] != n - 1 - k) { Debug.LogError($"[ReworkImporter] Duplicate prototype index {removeIdx[k]} is not at the end of the list; not touching terrains.\n{log}"); return; }
        foreach (var td in tds)
            if (td.treeInstances.Any(ti => removeIdx.Contains(ti.prototypeIndex)))
            { Debug.LogError($"[ReworkImporter] Terrain data '{td.name}' has tree instances using a duplicate prototype; remove them first.\n{log}"); return; }
        foreach (var td in tds)
        {
            Undo.RecordObject(td, "Remove duplicate tree prototypes");
            var list = td.treePrototypes.ToList();
            foreach (int i in removeIdx) list.RemoveAt(i);
            td.treePrototypes = list.ToArray();
            EditorUtility.SetDirty(td);
        }
        EditorUtility.SetDirty(registry);
        foreach (var p in deletePaths) AssetDatabase.DeleteAsset(p);
        AssetDatabase.SaveAssets();
        Debug.Log($"[ReworkImporter] {DateTime.Now:HH:mm:ss} Repair done: removed prototype index(es) {string.Join(", ", removeIdx)} from {tds.Count} terrain data assets, deleted {deletePaths.Count} duplicate prefab(s).\n{log}");
    }

    void Load()
    {
        modelsRoot = EditorPrefs.GetString(P + "models", modelsRoot);
        prefabsRoot = EditorPrefs.GetString(P + "prefabs", prefabsRoot);
        templateEntry = EditorPrefs.GetString(P + "template", templateEntry);
        distances = EditorPrefs.GetString(P + "dist", distances);
        distanceStep = EditorPrefs.GetFloat(P + "step", distanceStep);
        cullDistance = EditorPrefs.GetFloat(P + "cull", cullDistance);
        fov = EditorPrefs.GetFloat(P + "fov", fov);
        addToTerrains = EditorPrefs.GetBool(P + "terrains", addToTerrains);
        prefabMaterial = LoadByPath<Material>(EditorPrefs.GetString(P + "pmat",
            "Assets/HS_LowPoly/ForestEssentialsRework/Materials/M_HS_LP_Forest.mat"));
        registryMaterial = LoadByPath<Material>(EditorPrefs.GetString(P + "rmat",
            "Assets/HS_LowPoly/ForestEssentialsRework/Materials/M_HS_LP_Forest_ImpostorInstanced.mat"));
    }

    void Save()
    {
        EditorPrefs.SetString(P + "models", modelsRoot);
        EditorPrefs.SetString(P + "prefabs", prefabsRoot);
        EditorPrefs.SetString(P + "template", templateEntry);
        EditorPrefs.SetString(P + "dist", distances);
        EditorPrefs.SetFloat(P + "step", distanceStep);
        EditorPrefs.SetFloat(P + "cull", cullDistance);
        EditorPrefs.SetFloat(P + "fov", fov);
        EditorPrefs.SetBool(P + "terrains", addToTerrains);
        EditorPrefs.SetString(P + "pmat", prefabMaterial ? AssetDatabase.GetAssetPath(prefabMaterial) : "");
        EditorPrefs.SetString(P + "rmat", registryMaterial ? AssetDatabase.GetAssetPath(registryMaterial) : "");
    }

    static T LoadByPath<T>(string path) where T : UnityEngine.Object =>
        string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<T>(path);

    void OnGUI()
    {
        EditorGUI.BeginChangeCheck();
        EditorGUILayout.LabelField("Folders", EditorStyles.boldLabel);
        modelsRoot = EditorGUILayout.TextField("Models root", modelsRoot);
        prefabsRoot = EditorGUILayout.TextField("Prefabs root", prefabsRoot);
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Materials", EditorStyles.boldLabel);
        prefabMaterial = (Material)EditorGUILayout.ObjectField("Prefab (LOD0) material", prefabMaterial, typeof(Material), false);
        registryMaterial = (Material)EditorGUILayout.ObjectField("Registry (instanced) material", registryMaterial, typeof(Material), false);
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Registry", EditorStyles.boldLabel);
        templateEntry = EditorGUILayout.TextField("Template entry name", templateEntry);
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("LOD Group", EditorStyles.boldLabel);
        distances = EditorGUILayout.TextField(new GUIContent("Transition distances (m)",
            "Distance where LOD k switches to LOD k+1. If a prototype has more LODs than listed, the list continues with the step below."), distances);
        distanceStep = EditorGUILayout.FloatField("Continue with step (m)", distanceStep);
        cullDistance = EditorGUILayout.FloatField("Cull distance (m)", cullDistance);
        fov = EditorGUILayout.FloatField(new GUIContent("Camera FOV for conversion", "Vertical FOV used to turn distances into screen heights."), fov);
        EditorGUILayout.Space();
        addToTerrains = EditorGUILayout.Toggle(new GUIContent("Add to all terrains",
            "Append the prefab as a tree prototype to every terrain in the open scenes (inactive included) and store the index in the registry."), addToTerrains);
        dryRun = EditorGUILayout.Toggle(new GUIContent("Dry run (report only)"), dryRun);
        if (EditorGUI.EndChangeCheck()) Save();

        EditorGUILayout.Space();
        if (GUILayout.Button("Refresh list")) Refresh();
        EditorGUILayout.LabelField($"New FBX files (no prefab yet): {pending.Count}", EditorStyles.boldLabel);
        scroll = EditorGUILayout.BeginScrollView(scroll, GUILayout.MinHeight(80));
        foreach (var p in pending) EditorGUILayout.LabelField(p.Substring(modelsRoot.Length + 1));
        EditorGUILayout.EndScrollView();
        using (new EditorGUI.DisabledScope(pending.Count == 0))
            if (GUILayout.Button(dryRun ? "Dry run" : $"Process {pending.Count} new prototype(s)", GUILayout.Height(32)))
            {
                ProcessAll();
                Refresh();
            }
    }

    // ------------------------------------------------------------------ discovery
    void Refresh() { pending = FindPending(); }

    List<string> FindPending()
    {
        var list = new List<string>();
        if (!AssetDatabase.IsValidFolder(modelsRoot)) return list;
        foreach (var guid in AssetDatabase.FindAssets("t:Model", new[] { modelsRoot }))
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (!path.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase)) continue;
            if (FindExistingPrefab(path) != null) continue;          // prefab exists (wherever it was moved to)
            if (RegistryUsesModel(path)) continue;                   // or the registry already uses this FBX's meshes
            list.Add(path);
        }
        // other packs: FBX files listed in the overrides file ("_fbx") outside the models root
        foreach (var kv in AllOverrides())
        {
            if (!(kv.Value is Dictionary<string, object> f) || !f.TryGetValue("_fbx", out var fo)) continue;
            string path = Convert.ToString(fo);
            if (list.Contains(path) || AssetDatabase.LoadAssetAtPath<GameObject>(path) == null) continue;
            if (AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPathFor(path)) != null) continue;
            if (RegistryUsesModel(path)) continue;
            list.Add(path);
        }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    /// <summary>Prefab with this FBX's file name anywhere under the prefabs root (so moving prefabs
    /// between subfolders does not make the FBX look new again).</summary>
    string FindExistingPrefab(string fbxPath)
    {
        string want = Path.GetFileNameWithoutExtension(fbxPath);
        if (!AssetDatabase.IsValidFolder(prefabsRoot)) return null;
        foreach (var guid in AssetDatabase.FindAssets(want + " t:Prefab", new[] { prefabsRoot }))
        {
            string p = AssetDatabase.GUIDToAssetPath(guid);
            if (Path.GetFileNameWithoutExtension(p) == want) return p;
        }
        return null;
    }

    static bool RegistryUsesModel(string fbxPath)
    {
        var reg = FindRegistry();
        if (reg == null || reg.entries == null) return false;
        foreach (var e in reg.entries)
            if (e?.lodMeshes != null && e.lodMeshes.Any(m => m != null && AssetDatabase.GetAssetPath(m) == fbxPath)) return true;
        return false;
    }

    string PrefabPathFor(string fbxPath)
    {
        var of = OverrideFields(EntryNameFor(fbxPath));
        if (of != null && of.TryGetValue("_prefabDir", out var pd))
            return Convert.ToString(pd).TrimEnd('/') + "/" + Path.GetFileNameWithoutExtension(fbxPath) + ".prefab";
        string rel = fbxPath.Substring(modelsRoot.Length).TrimStart('/');
        return prefabsRoot + "/" + Path.ChangeExtension(rel, ".prefab").Replace('\\', '/');
    }

    static string EntryNameFor(string fbxPath)
    {
        string n = Path.GetFileNameWithoutExtension(fbxPath);
        if (n.StartsWith("HS_LP_")) n = n.Substring(6);
        n = Regex.Replace(n, "_rework(ed)?$", "", RegexOptions.IgnoreCase);
        return n;
    }

    static int LodIndexOf(string name)
    {
        var m = Regex.Match(name, @"_LOD(\d+)$", RegexOptions.IgnoreCase);
        return m.Success ? int.Parse(m.Groups[1].Value) : -1;
    }

    // ------------------------------------------------------------------ main
    void ProcessAll()
    {
        // pick up FBX files Blender wrote while the Editor was in the background
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        Refresh();
        var log = new StringBuilder();
        if (pending.Count == 0) { Debug.Log($"[ReworkImporter] {DateTime.Now:HH:mm:ss} Nothing new to import (every *_rework.fbx under {modelsRoot} already has a prefab)."); return; }
        if (!prefabMaterial || !registryMaterial) { Debug.LogError("[ReworkImporter] Assign both materials first (Tools/STPTME/Rework Prototype Importer)."); return; }

        var registry = FindRegistry();
        if (registry == null) { Debug.LogError("[ReworkImporter] No MapObjectPrototypeRegistry asset found."); return; }

        List<Terrain> terrains = null;
        if (addToTerrains)
        {
            terrains = FindTerrains(out string terrainError);
            if (terrainError != null) { Debug.LogError("[ReworkImporter] " + terrainError); return; }
        }

        int ok = 0;
        foreach (var fbx in pending.ToList())
        {
            try
            {
                if (ProcessOne(fbx, registry, terrains, log)) ok++;
            }
            catch (Exception e)
            {
                log.AppendLine($"  ERROR {fbx}: {e.Message}");
                Debug.LogException(e);
            }
        }
        if (!dryRun)
        {
            EditorUtility.SetDirty(registry);
            AssetDatabase.SaveAssets();
        }
        Debug.Log($"[ReworkImporter] {DateTime.Now:HH:mm:ss} {(dryRun ? "DRY RUN - " : "")}{ok}/{pending.Count} prototype(s) processed.\n{log}");
    }

    bool ProcessOne(string fbx, MapObjectPrototypeRegistry registry, List<Terrain> terrains, StringBuilder log)
    {
        string entryName = EntryNameFor(fbx);
        string prefabPath = PrefabPathFor(fbx);
        log.AppendLine($"■ {entryName}  ({fbx})");

        // ---- 1. import settings
        var imp = (ModelImporter)AssetImporter.GetAtPath(fbx);
        if (imp.materialImportMode != ModelImporterMaterialImportMode.None || imp.generateSecondaryUV)
        {
            log.AppendLine("  import: Material Creation None, lightmap UVs off");
            if (!dryRun)
            {
                imp.materialImportMode = ModelImporterMaterialImportMode.None;
                imp.generateSecondaryUV = false;
                imp.SaveAndReimport();
            }
        }

        var meshes = AssetDatabase.LoadAllAssetsAtPath(fbx).OfType<Mesh>()
            .Where(m => LodIndexOf(m.name) >= 0).OrderBy(m => LodIndexOf(m.name)).ToArray();
        if (meshes.Length == 0) { log.AppendLine("  SKIP: no meshes named *_LOD<n>"); return false; }
        for (int i = 0; i < meshes.Length; i++)
            if (LodIndexOf(meshes[i].name) != i) { log.AppendLine($"  SKIP: LOD numbering has a gap at {i}"); return false; }
        log.AppendLine($"  {meshes.Length} LODs: " + string.Join("/", meshes.Select(m => Enumerable.Range(0, m.subMeshCount).Sum(k => (long)m.GetIndexCount(k)) / 3)));

        if (dryRun)
        {
            log.AppendLine($"  would create {prefabPath}, registry entry '{entryName}'" + (terrains != null ? $", terrain index {terrains[0].terrainData.treePrototypes.Length}" : ""));
            return true;
        }

        // ---- 2. prefab
        var model = AssetDatabase.LoadAssetAtPath<GameObject>(fbx);
        var inst = (GameObject)PrefabUtility.InstantiatePrefab(model);
        GameObject prefab;
        try
        {
            PrefabUtility.UnpackPrefabInstance(inst, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            inst.name = Path.GetFileNameWithoutExtension(prefabPath);
            inst.transform.localPosition = Vector3.zero;
            inst.transform.localRotation = Quaternion.identity;
            inst.transform.localScale = Vector3.one;

            var renderers = new Renderer[meshes.Length];
            foreach (var mf in inst.GetComponentsInChildren<MeshFilter>(true))
            {
                int k = LodIndexOf(mf.sharedMesh ? mf.sharedMesh.name : mf.name);
                if (k < 0 || k >= meshes.Length) continue;
                var t = mf.transform;
                if (t != inst.transform &&
                    (t.localPosition.sqrMagnitude > 1e-8f || Quaternion.Angle(t.localRotation, Quaternion.identity) > 0.01f ||
                     (t.localScale - Vector3.one).sqrMagnitude > 1e-6f))
                    log.AppendLine($"  WARNING: {t.name} transform is not identity (pos {t.localPosition}, rot {t.localEulerAngles}, scale {t.localScale})");
                var mr = mf.GetComponent<MeshRenderer>();
                mr.sharedMaterials = LodMaterials(entryName, k, false, log) ?? new[] { prefabMaterial };
                if (mr.sharedMaterials.Length != meshes[k].subMeshCount)
                    log.AppendLine($"  WARNING: LOD{k} has {meshes[k].subMeshCount} submeshes but {mr.sharedMaterials.Length} materials");
                renderers[k] = mr;
            }
            if (renderers.Any(r => r == null)) throw new Exception("could not find a renderer for every LOD in the model");

            var lg = inst.GetComponent<LODGroup>() ?? inst.AddComponent<LODGroup>();
            lg.fadeMode = LODFadeMode.None;
            lg.animateCrossFading = false;
            lg.RecalculateBounds();
            float size = lg.size;
            float[] d = TransitionDistances(meshes.Length);
            var lods = new LOD[meshes.Length];
            float prev = 1f;
            for (int i = 0; i < meshes.Length; i++)
            {
                float h = ScreenHeight(size, d[i]);
                h = Mathf.Min(h, prev - 1e-4f);  // must strictly decrease
                lods[i] = new LOD(h, new[] { renderers[i] });
                prev = h;
            }
            lg.SetLODs(lods);
            lg.RecalculateBounds();
            log.AppendLine($"  LODGroup size {size:0.00} m, switches at {string.Join(", ", d.Take(d.Length - 1).Select(x => x.ToString("0")))}, cull {d[d.Length - 1]:0}");

            EnsureFolder(Path.GetDirectoryName(prefabPath).Replace('\\', '/'));
            prefab = PrefabUtility.SaveAsPrefabAsset(inst, prefabPath);
            log.AppendLine($"  prefab: {prefabPath}");
        }
        finally
        {
            DestroyImmediate(inst);
        }

        // ---- 3. terrain prototype
        int terrainIndex = -1;
        if (terrains != null)
        {
            var protos0 = terrains[0].terrainData.treePrototypes;
            terrainIndex = Array.FindIndex(protos0, p => p.prefab == prefab);
            if (terrainIndex < 0)
            {
                terrainIndex = protos0.Length;
                foreach (var td in terrains.Select(t => t.terrainData).Distinct())
                {
                    Undo.RecordObject(td, "Add tree prototype");
                    var list = td.treePrototypes.ToList();
                    list.Add(new TreePrototype { prefab = prefab });
                    td.treePrototypes = list.ToArray();
                    EditorUtility.SetDirty(td);
                }
                log.AppendLine($"  terrain tree prototype index {terrainIndex} added to {terrains.Select(t => t.terrainData).Distinct().Count()} terrain data assets");
            }
            else log.AppendLine($"  already a terrain prototype at index {terrainIndex}");
        }

        // ---- 4. registry entry
        AddRegistryEntry(registry, entryName, meshes, prefab, terrainIndex, log);
        return true;
    }

    float[] TransitionDistances(int lodCount)
    {
        var list = distances.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => float.Parse(s, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        while (list.Count < lodCount - 1) list.Add((list.Count > 0 ? list[list.Count - 1] : 0f) + distanceStep);
        list = list.Take(lodCount - 1).ToList();
        list.Add(cullDistance);
        return list.ToArray();
    }

    float ScreenHeight(float size, float distance) =>
        Mathf.Clamp01(size / (2f * distance * Mathf.Tan(fov * 0.5f * Mathf.Deg2Rad)));

    void AddRegistryEntry(MapObjectPrototypeRegistry registry, string entryName, Mesh[] meshes, GameObject prefab, int terrainIndex, StringBuilder log)
    {
        var so = new SerializedObject(registry);
        var entries = so.FindProperty("entries");
        int existing = -1, template = -1;
        string templateName = OverrideFields(entryName) is Dictionary<string, object> of && of.TryGetValue("_template", out var tn)
            ? Convert.ToString(tn) : templateEntry;
        for (int i = 0; i < entries.arraySize; i++)
        {
            string n = entries.GetArrayElementAtIndex(i).FindPropertyRelative("name").stringValue;
            if (n == entryName) existing = i;
            if (n == templateName) template = i;
        }
        int idx;
        if (existing >= 0)
        {
            idx = existing;
            log.AppendLine($"  registry: entry '{entryName}' already existed at [{idx}], meshes/materials/prefab/index updated");
        }
        else
        {
            if (template < 0) throw new Exception($"template entry '{templateName}' not found in the registry");
            entries.InsertArrayElementAtIndex(template);              // duplicates the template at template+1
            entries.MoveArrayElement(template + 1, entries.arraySize - 1);
            idx = entries.arraySize - 1;
            log.AppendLine($"  registry: new entry [{idx}] copied from '{templateName}'");
        }
        var e = entries.GetArrayElementAtIndex(idx);
        e.FindPropertyRelative("name").stringValue = entryName;

        var lm = e.FindPropertyRelative("lodMeshes");
        lm.arraySize = meshes.Length;
        for (int i = 0; i < meshes.Length; i++) lm.GetArrayElementAtIndex(i).objectReferenceValue = meshes[i];

        var sm = e.FindPropertyRelative("submeshMaterialsPerLOD");
        sm.arraySize = meshes.Length;
        for (int i = 0; i < meshes.Length; i++)
        {
            var mats = sm.GetArrayElementAtIndex(i).FindPropertyRelative("submeshMaterials");
            var lodMats = LodMaterials(entryName, i, true, log) ?? new[] { registryMaterial };
            mats.arraySize = lodMats.Length;
            for (int j = 0; j < lodMats.Length; j++) mats.GetArrayElementAtIndex(j).objectReferenceValue = lodMats[j];
        }
        e.FindPropertyRelative("billboardStartLOD").intValue = -1;
        ApplyOverrides(e, entryName, log);
        e.FindPropertyRelative("sourcePrefab").objectReferenceValue = prefab;
        if (terrainIndex >= 0) e.FindPropertyRelative("unityTerrainPrototypeIndex").intValue = terrainIndex;

        // per-LOD arrays must match the LOD count; extend with the template's last value
        foreach (var arr in new[] { "lodKeepFractions", "lodWidthMultipliers" })
            ResizeKeepLast(e.FindPropertyRelative(arr), meshes.Length, true, 0);
        ResizeKeepLast(e.FindPropertyRelative("chunkRingsPerLOD"), meshes.Length, false, 1);          // one more ring per extra LOD
        ResizeKeepLast(e.FindPropertyRelative("lodInstanceCapacityOverride"), meshes.Length, false, 0);
        so.ApplyModifiedProperties();
    }

    // ------------------------------------------------------------------ per-prototype overrides
    // Optional JSON file (written by Claude when a prototype needs non-template settings):
    // { "Tree_X_01": { "useDistanceLOD": true, "lodDistancesVariable": [10, 30, 60], "conflictCategory": 2,
    //                  "sizeVariability.enabled": true, "sizeVariability.minUniformScale": 0.8 } }
    // "_template": "<entry name>" picks a different template entry to copy.
    // Keys are serialized field names of MapObjectPrototypeEntry ('.' for nested fields). Applied after the
    // template copy and the automatic fields, so they win. Arrays replace the whole array.
    public const string OverridesPath = "Assets/Scripts/Claude outputs/ReworkRegistryOverrides.json";

    static Dictionary<string, object> AllOverrides()
    {
        if (!File.Exists(OverridesPath)) return new Dictionary<string, object>();
        return MiniJson.Parse(File.ReadAllText(OverridesPath)) as Dictionary<string, object> ?? new Dictionary<string, object>();
    }

    static Dictionary<string, object> OverrideFields(string entryName)
    {
        var root = AllOverrides();
        return root.TryGetValue(entryName, out var o) ? o as Dictionary<string, object> : null;
    }

    // ------------------------------------------------------------------ multi-material prototypes (other packs)
    // Overrides:  "_materials": { "<slot name>": "Assets/x.mat" | "Assets/model.fbx#MaterialName", ... }
    //             "_lodSlots":  [ ["slotA","slotB"], ..., ["slotA"] ]   (per LOD, in submesh order; written by Claude
    //                                                                   from the Blender build report)
    //             "_impostorDir": folder for generated "<slot>_ImpostorInstanced.mat" (default: the FBX's folder)
    //             "_impostorTemplate": material copied for those (default Flower1Leaves_ImpostorInstanced)
    //             "_impostorMaterials": { "<slot name>": "Assets/x.mat" } use an existing registry material for that slot
    //                                   (e.g. a textured ..._CustomInstancingPipeline material) instead of a colour copy
    // Prefab LODs get the source materials, registry LODs get the ImpostorInstanced copies (colour taken from
    // the source material's _BaseColor/_Color). Without "_materials" the window's two default materials are used.
    const string DefaultImpostorTemplate = "Assets/Nature/GrassAndFlowers/Flowers/Models/Flower1Leaves_ImpostorInstanced.mat";

    static Material[] LodMaterials(string entryName, int lod, bool registry, StringBuilder log)
    {
        var f = OverrideFields(entryName);
        if (f == null || !f.TryGetValue("_materials", out var mo) || !(mo is Dictionary<string, object> map)) return null;
        if (!f.TryGetValue("_lodSlots", out var so) || !(so is List<object> lodSlots) || lod >= lodSlots.Count)
            throw new Exception("'_materials' needs '_lodSlots' with one slot list per LOD");
        var result = new List<Material>();
        foreach (var slotObj in (List<object>)lodSlots[lod])
        {
            string slot = Convert.ToString(slotObj);
            if (!map.TryGetValue(slot, out var spec)) throw new Exception($"no '_materials' entry for slot '{slot}'");
            var src = ResolveMaterial(Convert.ToString(spec));
            if (src == null) throw new Exception($"material '{spec}' not found");
            result.Add(registry ? ImpostorFor(src, slot, f, log) : src);
        }
        return result.ToArray();
    }

    static Material ResolveMaterial(string spec)
    {
        int hash = spec.IndexOf('#');
        if (hash < 0) return AssetDatabase.LoadAssetAtPath<Material>(spec);
        string path = spec.Substring(0, hash), name = spec.Substring(hash + 1);
        return AssetDatabase.LoadAllAssetsAtPath(path).OfType<Material>().FirstOrDefault(m => m.name == name);
    }

    static Material ImpostorFor(Material src, string slot, Dictionary<string, object> f, StringBuilder log)
    {
        if (f.TryGetValue("_impostorMaterials", out var im) && im is Dictionary<string, object> imap && imap.TryGetValue(slot, out var ip))
        {
            var given = ResolveMaterial(Convert.ToString(ip));
            if (given == null) throw new Exception($"'_impostorMaterials' material '{ip}' not found");
            return given;
        }
        string dir = f.TryGetValue("_impostorDir", out var d) ? Convert.ToString(d)
            : Path.GetDirectoryName(Convert.ToString(f.TryGetValue("_fbx", out var fb) ? fb : "")).Replace('\\', '/');
        string path = dir.TrimEnd('/') + "/" + slot + "_ImpostorInstanced.mat";
        var existing = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (existing != null) return existing;
        string tpl = f.TryGetValue("_impostorTemplate", out var t) ? Convert.ToString(t) : DefaultImpostorTemplate;
        if (!AssetDatabase.CopyAsset(tpl, path)) throw new Exception($"could not copy impostor template '{tpl}' to '{path}'");
        var m = AssetDatabase.LoadAssetAtPath<Material>(path);
        Color c = src.HasProperty("_BaseColor") ? src.GetColor("_BaseColor") : src.HasProperty("_Color") ? src.GetColor("_Color") : Color.white;
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        EditorUtility.SetDirty(m);
        log.AppendLine($"  created {path} (colour {c})");
        return m;
    }

    static void ApplyOverrides(SerializedProperty entry, string entryName, StringBuilder log)
    {
        var fields = OverrideFields(entryName);
        if (fields == null) return;
        foreach (var kv in fields)
        {
            if (kv.Key.StartsWith("_")) continue;   // "_template" etc.
            var p = entry.FindPropertyRelative(kv.Key);
            if (p == null) { log.AppendLine($"  override: unknown field '{kv.Key}'"); continue; }
            try { SetValue(p, kv.Value); log.AppendLine($"  override: {kv.Key} = {MiniJson.Show(kv.Value)}"); }
            catch (Exception ex) { log.AppendLine($"  override FAILED {kv.Key}: {ex.Message}"); }
        }
    }

    static void SetValue(SerializedProperty p, object v)
    {
        if (p.isArray && p.propertyType != SerializedPropertyType.String)
        {
            var list = (List<object>)v;
            p.arraySize = list.Count;
            for (int i = 0; i < list.Count; i++) SetValue(p.GetArrayElementAtIndex(i), list[i]);
            return;
        }
        switch (p.propertyType)
        {
            case SerializedPropertyType.Boolean: p.boolValue = Convert.ToBoolean(v); break;
            case SerializedPropertyType.Integer: p.intValue = Convert.ToInt32(v); break;
            case SerializedPropertyType.Float: p.floatValue = Convert.ToSingle(v); break;
            case SerializedPropertyType.String: p.stringValue = Convert.ToString(v); break;
            case SerializedPropertyType.Enum: p.intValue = Convert.ToInt32(v); break;
            case SerializedPropertyType.Vector3:
                var a = (List<object>)v; p.vector3Value = new Vector3(Convert.ToSingle(a[0]), Convert.ToSingle(a[1]), Convert.ToSingle(a[2])); break;
            case SerializedPropertyType.Color:
                var c = (List<object>)v; p.colorValue = new Color(Convert.ToSingle(c[0]), Convert.ToSingle(c[1]), Convert.ToSingle(c[2]), c.Count > 3 ? Convert.ToSingle(c[3]) : 1f); break;
            case SerializedPropertyType.ObjectReference:
                p.objectReferenceValue = v == null ? null : AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(Convert.ToString(v)); break;
            default: throw new Exception($"unsupported field type {p.propertyType}");
        }
    }

    /// <summary>Tiny JSON reader (objects, arrays, numbers as double, strings, bools, null).</summary>
    static class MiniJson
    {
        public static object Parse(string s) { int i = 0; var v = Val(s, ref i); return v; }
        public static string Show(object v) => v is List<object> l ? "[" + string.Join(", ", l.Select(Show)) + "]" : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
        static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }
        static object Val(string s, ref int i)
        {
            Ws(s, ref i);
            char c = s[i];
            if (c == '{')
            {
                var d = new Dictionary<string, object>(); i++;
                Ws(s, ref i); if (s[i] == '}') { i++; return d; }
                while (true)
                {
                    Ws(s, ref i); string k = (string)Val(s, ref i); Ws(s, ref i); i++; // ':'
                    d[k] = Val(s, ref i); Ws(s, ref i);
                    if (s[i++] == '}') return d;
                }
            }
            if (c == '[')
            {
                var l = new List<object>(); i++;
                Ws(s, ref i); if (s[i] == ']') { i++; return l; }
                while (true)
                {
                    l.Add(Val(s, ref i)); Ws(s, ref i);
                    if (s[i++] == ']') return l;
                }
            }
            if (c == '"')
            {
                var sb = new StringBuilder(); i++;
                while (s[i] != '"') { if (s[i] == '\\') { i++; sb.Append(s[i] == 'n' ? '\n' : s[i]); } else sb.Append(s[i]); i++; }
                i++; return sb.ToString();
            }
            if (s.Substring(i).StartsWith("true")) { i += 4; return true; }
            if (s.Substring(i).StartsWith("false")) { i += 5; return false; }
            if (s.Substring(i).StartsWith("null")) { i += 4; return null; }
            int st = i; while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            return double.Parse(s.Substring(st, i - st), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    static void ResizeKeepLast(SerializedProperty arr, int n, bool isFloat, int intIncrement)
    {
        if (arr == null || !arr.isArray || arr.arraySize == n || arr.arraySize == 0) return;
        int old = arr.arraySize;
        arr.arraySize = n;
        for (int i = old; i < n; i++)
        {
            var src = arr.GetArrayElementAtIndex(old - 1);
            var dst = arr.GetArrayElementAtIndex(i);
            if (isFloat) dst.floatValue = src.floatValue; else dst.intValue = src.intValue + intIncrement * (i - old + 1);
        }
    }

    // ------------------------------------------------------------------ helpers
    static List<Terrain> FindTerrains(out string error)
    {
        error = null;
        var terrains = UnityEngine.Object.FindObjectsByType<Terrain>(FindObjectsInactive.Include, FindObjectsSortMode.None)
            .Where(t => t.terrainData != null && !EditorUtility.IsPersistent(t)).ToList();
        if (terrains.Count == 0) { error = "No terrains in the open scenes (open the baking scene, or untick 'Add to all terrains')."; return null; }
        var counts = terrains.Select(t => t.terrainData).Distinct()
            .GroupBy(td => td.treePrototypes.Length).OrderByDescending(g => g.Count()).ToList();
        if (counts.Count > 1)
        {
            error = "Terrains disagree on their tree prototype count, so indexes would not match. Counts: " +
                string.Join(", ", counts.Select(g => $"{g.Key} protos on {g.Count()} terrain(s) (e.g. {g.First().name})")) +
                ". Sync them with Tools/Terrain/Apply Template Tree Prototypes To Children first.";
            return null;
        }
        return terrains;
    }

    static MapObjectPrototypeRegistry FindRegistry()
    {
        foreach (string guid in AssetDatabase.FindAssets("t:MapObjectPrototypeRegistry"))
        {
            var reg = AssetDatabase.LoadAssetAtPath<MapObjectPrototypeRegistry>(AssetDatabase.GUIDToAssetPath(guid));
            if (reg != null) return reg;
        }
        return null;
    }

    static void EnsureFolder(string path)
    {
        if (AssetDatabase.IsValidFolder(path)) return;
        string parent = Path.GetDirectoryName(path).Replace('\\', '/');
        EnsureFolder(parent);
        AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
    }
}
#endif
