#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Restores ONLY the texture paint (splat / alphamaps) from a backup copy of this project, and
/// only inside one Zone Planner area. Heights, holes, trees, details and everything outside the
/// zone stay as they are now.
///
/// Each terrain's TerrainData is found in the backup at the same relative path
/// (backup\Assets\Terrain\...asset), copied into a temporary folder, read, and deleted again.
/// Layers are matched by asset, so a different layer order in the backup doesn't matter; a
/// layer the terrain no longer has is added back. Undoable (one step per run).
/// </summary>
public class RestoreTexturesFromBackupWindow : EditorWindow
{
    [MenuItem("Tools/STPTME/Restore Textures From Backup (in zone)")]
    private static void Open() => GetWindow<RestoreTexturesFromBackupWindow>("Restore Textures");

    private const string TempFolder = "Assets/__RestoreTemp";
    private const string PBackup = "STPTME.RestoreTex.backup";
    private const string PZone = "STPTME.RestoreTex.zone";
    private const string PFeather = "STPTME.RestoreTex.feather";

    private string _report = "";
    private Vector2 _scroll;

    private static string BackupRoot { get => EditorPrefs.GetString(PBackup, @"F:\STP BACKUP\STP,281126"); set => EditorPrefs.SetString(PBackup, value); }
    private static string ZoneName { get => EditorPrefs.GetString(PZone, "Mt.Bacon snowy top"); set => EditorPrefs.SetString(PZone, value); }
    private static float Feather { get => EditorPrefs.GetFloat(PFeather, 0f); set => EditorPrefs.SetFloat(PFeather, Mathf.Max(0f, value)); }

    private void OnGUI()
    {
        var db = ZoneOverlay.Database;
        if (db == null) { EditorGUILayout.HelpBox("No zone database (open the Zone Planner once).", MessageType.Warning); return; }

        BackupRoot = EditorGUILayout.TextField(new GUIContent("Backup project folder", "The folder that contains the backup's Assets folder."), BackupRoot);
        var names = new List<string>();
        foreach (var z in db.zones) if (!db.IsLine(z) && z.points.Count >= 3) names.Add(z.name);
        if (names.Count == 0) { EditorGUILayout.HelpBox("No area zones.", MessageType.Info); return; }
        int cur = Mathf.Max(0, names.IndexOf(ZoneName));
        ZoneName = names[EditorGUILayout.Popup("Zone", cur, names.ToArray())];
        Feather = EditorGUILayout.FloatField(new GUIContent("Edge blend (m)",
            "0 = hard edge exactly on the zone border. Above 0, the restored paint fades in over this distance inside the border."), Feather);

        bool backupOk = Directory.Exists(Path.Combine(BackupRoot, "Assets"));
        if (!backupOk) EditorGUILayout.HelpBox("No Assets folder inside that backup folder.", MessageType.Warning);

        using (new EditorGUI.DisabledScope(!backupOk))
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("Check (no changes)", GUILayout.Height(26))) Run(db, false);
            if (GUILayout.Button("Restore textures in zone", GUILayout.Height(26))) Run(db, true);
        }

        _scroll = EditorGUILayout.BeginScrollView(_scroll);
        if (!string.IsNullOrEmpty(_report)) EditorGUILayout.HelpBox(_report, MessageType.None);
        EditorGUILayout.EndScrollView();
    }

    // ═══════════════════════════════ work ═══════════════════════════════

    private void Run(ZoneDatabase db, bool apply)
    {
        var zone = db.zones.Find(z => z.name == ZoneName && !db.IsLine(z));
        var authoring = FindFirstObjectByType<CubeSphereAuthoring>();
        var atlas = authoring != null ? authoring.GetAtlas(true) : null;
        if (zone == null || atlas == null) { _report = zone == null ? "Zone not found." : "No CubeSphereAuthoring in the open scene."; return; }

        var mask = new Mask(zone.points, atlas.sphereRadius + 1000f, Feather);
        var jobs = new List<(Terrain t, int face)>();
        for (int f = 0; f < 6; f++)
        {
            if (!atlas.faces[f].valid) continue;
            foreach (var t in atlas.faces[f].terrains)
                if (mask.Touches(atlas, f, t)) jobs.Add((t, f));
        }
        if (jobs.Count == 0) { _report = $"No terrain touches '{zone.name}'."; return; }

        var log = new System.Text.StringBuilder();
        log.AppendLine($"Zone '{zone.name}' touches {jobs.Count} terrain(s). Backup: {BackupRoot}");
        var tds = new List<Object>();
        var found = new List<(Terrain t, int face, string backupFile)>();
        foreach (var (t, f) in jobs)
        {
            string path = AssetDatabase.GetAssetPath(t.terrainData);
            string bf = string.IsNullOrEmpty(path) ? null : Path.Combine(BackupRoot, path.Replace('/', Path.DirectorySeparatorChar));
            if (bf == null || !File.Exists(bf)) { log.AppendLine($"  ✗ {t.name}: not in the backup ({path}) — skipped"); continue; }
            log.AppendLine($"  ✓ {t.name}: backup from {File.GetLastWriteTime(bf):yyyy-MM-dd HH:mm}");
            found.Add((t, f, bf));
            tds.Add(t.terrainData);
        }
        if (!apply || found.Count == 0) { _report = log.ToString() + (apply ? "" : "\nNothing changed (check only)."); return; }

        Undo.IncrementCurrentGroup();
        Undo.SetCurrentGroupName("Restore textures from backup");
        Undo.RegisterCompleteObjectUndo(tds.ToArray(), "Restore textures from backup");

        if (!AssetDatabase.IsValidFolder(TempFolder)) AssetDatabase.CreateFolder("Assets", "__RestoreTemp");
        int texels = 0;
        try
        {
            for (int i = 0; i < found.Count; i++)
            {
                var (t, f, bf) = found[i];
                if (EditorUtility.DisplayCancelableProgressBar("Restore textures", t.name, i / (float)found.Count)) break;
                string tmp = $"{TempFolder}/{i}_{Path.GetFileName(bf)}";
                File.Copy(bf, tmp, true);                      // no .meta: gets a fresh GUID, never clashes
                AssetDatabase.ImportAsset(tmp, ImportAssetOptions.ForceSynchronousImport);
                var bk = AssetDatabase.LoadAssetAtPath<TerrainData>(tmp);
                if (bk == null) { log.AppendLine($"  ✗ {t.name}: backup file couldn't be read"); continue; }
                int n = RestoreOne(atlas, t, f, bk, mask, log);
                texels += n;
                AssetDatabase.DeleteAsset(tmp);
            }
        }
        finally
        {
            EditorUtility.ClearProgressBar();
            AssetDatabase.DeleteAsset(TempFolder);
        }
        log.AppendLine($"\nRestored {texels:N0} texels. Ctrl+Z undoes it. Save the scene / project to keep it.");
        _report = log.ToString();
        SceneView.RepaintAll();
    }

    private static int RestoreOne(CubeSphereAtlas atlas, Terrain terrain, int face, TerrainData bk, Mask mask, System.Text.StringBuilder log)
    {
        var td = terrain.terrainData;

        // Layers: the current list, plus any backup layer it no longer has.
        var layers = new List<TerrainLayer>(td.terrainLayers);
        var bkLayers = bk.terrainLayers;
        var map = new int[bkLayers.Length];
        bool added = false;
        for (int k = 0; k < bkLayers.Length; k++)
        {
            int idx = bkLayers[k] != null ? layers.IndexOf(bkLayers[k]) : -1;
            if (idx < 0 && bkLayers[k] != null) { layers.Add(bkLayers[k]); idx = layers.Count - 1; added = true; }
            map[k] = idx;
        }
        if (added) td.terrainLayers = layers.ToArray();

        int res = td.alphamapResolution, bres = bk.alphamapResolution, L = layers.Count;
        float[,,] cur = td.GetAlphamaps(0, 0, res, res);
        float[,,] old = bk.GetAlphamaps(0, 0, bres, bres);

        Vector3 tp = terrain.GetPosition(), size = td.size;
        var w = new float[L];
        int changed = 0;
        for (int z = 0; z < res; z++)
        {
            float v = (z + 0.5f) / res;
            for (int x = 0; x < res; x++)
            {
                float u = (x + 0.5f) / res;
                float wz = mask.Weight(atlas.FlatToDir(face, tp.x + u * size.x, tp.z + v * size.z));
                if (wz <= 0f) continue;
                int bx = Mathf.Min(bres - 1, (int)(u * bres)), bz = Mathf.Min(bres - 1, (int)(v * bres));
                System.Array.Clear(w, 0, L);
                for (int k = 0; k < bkLayers.Length; k++) if (map[k] >= 0) w[map[k]] += old[bz, bx, k];
                for (int k = 0; k < L; k++) cur[z, x, k] = cur[z, x, k] * (1f - wz) + w[k] * wz;
                changed++;
            }
        }
        if (changed > 0)
        {
            td.SetAlphamaps(0, 0, cur);
            EditorUtility.SetDirty(td);
        }
        log.AppendLine($"    {terrain.name}: {changed:N0} texels restored" + (added ? " (re-added a layer from the backup)" : "") +
                       (bres != res ? $" (backup paint {bres}², current {res}²)" : ""));
        return changed;
    }

    // ═══════════════════════════════ zone mask ═══════════════════════════════

    /// <summary>Area zone on the sphere: gnomonic projection at its centroid, even-odd inside test,
    /// optional fade-in over 'feather' metres inside the border.</summary>
    private sealed class Mask
    {
        private readonly Vector3 _c, _t1, _t2;
        private readonly Vector2[] _poly;
        private readonly float _cosReach, _radius, _feather;

        public Mask(List<Vector3> pts, float radius, float feather)
        {
            _c = ZoneDatabase.Centroid(pts);
            _t1 = Vector3.Cross(_c, Mathf.Abs(_c.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
            _t2 = Vector3.Cross(_c, _t1);
            _poly = new Vector2[pts.Count];
            float maxAng = 0f;
            for (int i = 0; i < pts.Count; i++) { _poly[i] = P(pts[i]); maxAng = Mathf.Max(maxAng, Vector3.Angle(_c, pts[i])); }
            _cosReach = Mathf.Cos(Mathf.Min(89f, maxAng + 0.01f) * Mathf.Deg2Rad);
            _radius = radius; _feather = feather;
        }

        private Vector2 P(Vector3 v)
        {
            float d = Mathf.Max(Vector3.Dot(v, _c), 1e-4f);
            Vector3 q = v / d;
            return new Vector2(Vector3.Dot(q, _t1), Vector3.Dot(q, _t2));
        }

        public float Weight(Vector3 dir)
        {
            if (Vector3.Dot(dir, _c) < _cosReach) return 0f;
            Vector2 p = P(dir);
            int n = _poly.Length;
            bool inside = false;
            float minD2 = float.MaxValue;
            Vector2 a = _poly[n - 1];
            for (int i = 0; i < n; i++)
            {
                Vector2 b = _poly[i];
                if ((b.y > p.y) != (a.y > p.y) && p.x < (a.x - b.x) * (p.y - b.y) / (a.y - b.y) + b.x) inside = !inside;
                if (_feather > 0f)
                {
                    Vector2 ab = b - a;
                    float t = ab.sqrMagnitude > 0f ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
                    minD2 = Mathf.Min(minD2, (a + ab * t - p).sqrMagnitude);
                }
                a = b;
            }
            if (!inside) return 0f;
            if (_feather <= 0f) return 1f;
            float d = Mathf.Sqrt(minD2) * _radius;
            float s = Mathf.Clamp01(d / _feather);
            return s * s * (3f - 2f * s);
        }

        public bool Touches(CubeSphereAtlas atlas, int face, Terrain t)
        {
            Vector3 tp = t.GetPosition(), size = t.terrainData.size;
            const int G = 16;
            float cellAng = Mathf.Max(size.x, size.z) / G / atlas.sphereRadius;
            float cosLoose = Mathf.Cos(Mathf.Min(Mathf.PI * 0.49f, Mathf.Acos(Mathf.Clamp(_cosReach, -1f, 1f)) + 2f * cellAng));
            for (int gz = 0; gz <= G; gz++)
                for (int gx = 0; gx <= G; gx++)
                    if (Vector3.Dot(atlas.FlatToDir(face, tp.x + gx / (float)G * size.x, tp.z + gz / (float)G * size.z), _c) >= cosLoose)
                        return true;
            return false;
        }
    }
}
#endif
