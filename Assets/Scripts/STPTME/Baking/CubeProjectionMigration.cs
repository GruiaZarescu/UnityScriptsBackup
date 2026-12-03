#if UNITY_EDITOR
using UnityEngine;
using UnityEditor;

/// <summary>
/// Keeps placed map objects (MapObjectDatabase, sphere-space positions) on the same spot of the
/// FLAT terrain when either of these changes:
///   • TerrainManagementSettings.projection (gnomonic / equi-angular), or
///   • a face's rotation/mirror in MeshSaver ("Face Heightmap Orientation").
///
/// Terrain, terrain trees and blotch overrides live in flat container space, so they follow such
/// a change automatically; map objects store raw sphere positions, so without this the terrain
/// would turn/slide underneath them.
///
/// Per object: sphere dir → face → plane (OLD projection) → container (OLD orientation)
///   → plane (NEW orientation) → sphere dir (NEW projection). Height is kept; heading turns with
/// the terrain (its forward vector is carried through the same mapping). The database records
/// which projection + orientations its positions are in, so it never applies twice and running it
/// again after switching back restores the originals.
/// </summary>
public static class CubeProjectionMigration
{
    [MenuItem("Tools/STPTME/Migrate Map Objects To Current Projection & Orientation")]
    private static void Migrate()
    {
        var settings = TerrainManagementSettings.Instance;
        if (settings == null) return;
        CubeProjection.Refresh();
        CubeSphereProjection targetProj = settings.projection;

        var meshSaver = Object.FindFirstObjectByType<MeshSaver>();
        if (meshSaver == null &&
            !EditorUtility.DisplayDialog("Migrate map objects", "No MeshSaver in the open scene — face orientations will be taken as the built-in defaults. Continue?", "Continue", "Cancel"))
            return;

        var targetOrient = new FaceContainerOrientation[6];
        for (int f = 0; f < 6; f++) targetOrient[f] = CubeSphereAtlas.ReadOrientation(meshSaver, (FaceId)f);

        string[] guids = AssetDatabase.FindAssets("t:MapObjectDatabase");
        if (guids.Length == 0)
        {
            Debug.LogWarning("[MapObjectMigration] No MapObjectDatabase asset found.");
            return;
        }

        foreach (string guid in guids)
        {
            var db = AssetDatabase.LoadAssetAtPath<MapObjectDatabase>(AssetDatabase.GUIDToAssetPath(guid));
            if (db == null) continue;

            CubeSphereProjection srcProj = db.PositionsProjection;
            var srcOrient = new FaceContainerOrientation[6];
            var changes = new System.Text.StringBuilder();
            if (srcProj != targetProj) changes.Append($"\n• projection: {srcProj} → {targetProj}");
            for (int f = 0; f < 6; f++)
            {
                srcOrient[f] = db.GetPositionsOrientation((FaceId)f);
                if (srcOrient[f] != targetOrient[f]) changes.Append($"\n• {(FaceId)f} face: {srcOrient[f]} → {targetOrient[f]}");
            }

            if (changes.Length == 0)
            {
                Debug.Log($"[MapObjectMigration] '{db.name}' already matches the current projection and face orientations — nothing to do.");
                continue;
            }

            if (!EditorUtility.DisplayDialog("Migrate map objects",
                    $"Move {db.Count} map objects in '{db.name}' so they stay on the same spot of the flat terrain:{changes}\n\n" +
                    "Undo is recorded. Running this again after switching the settings back restores them.",
                    "Migrate", "Cancel"))
                continue;

            Undo.RegisterCompleteObjectUndo(db, "Migrate Map Objects");

            bool srcEq = srcProj == CubeSphereProjection.EquiAngular;
            bool dstEq = targetProj == CubeSphereProjection.EquiAngular;
            Vector3 c = settings.sphereCenter;
            int moved = 0;

            // One direction through the full chain. Returns false for degenerate input.
            bool MapDir(Vector3 dir, out Vector3 newDir)
            {
                newDir = dir;
                FaceId face = FaceIdUtility.GetClosestFace(c + dir, c);
                FaceIdUtility.GetFaceAxes(face, out Vector3 up, out Vector3 axisA, out Vector3 axisB);
                float upDot = Vector3.Dot(dir, up);
                if (upDot <= 1e-5f) return false;

                Vector3 offset = dir / upDot - up;
                float u = 0.5f + 0.5f * CubeProjection.CubeToFactor(Vector3.Dot(offset, axisA), srcEq);
                float v = 0.5f + 0.5f * CubeProjection.CubeToFactor(Vector3.Dot(offset, axisB), srcEq);
                CubeSphereAtlas.PlaneToContainerNormalized(srcOrient[(int)face], u, v, out float wx, out float wz);
                FaceContainerOrientations.NormalizedWorldToPlane(targetOrient[(int)face], wx, wz, out float u2, out float v2);
                Vector3 cube = up + CubeProjection.FactorToCube(u2 * 2f - 1f, dstEq) * axisA
                                  + CubeProjection.FactorToCube(v2 * 2f - 1f, dstEq) * axisB;
                newDir = cube.normalized;
                return true;
            }

            db.RemapAllPositions(e =>
            {
                Vector3 d = e.worldPosition - c;
                float r = d.magnitude;
                if (r < 1e-3f) return (e.worldPosition, e.worldRotation);
                Vector3 dir = d / r;
                if (!MapDir(dir, out Vector3 newDir)) return (e.worldPosition, e.worldRotation);

                // Heading: push a point 1 m along the object's forward through the same mapping.
                Vector3 newUp = Quaternion.FromToRotation(dir, newDir) * (e.worldRotation * Vector3.up);
                Vector3 fwdPoint = e.worldPosition + e.worldRotation * Vector3.forward;
                Quaternion newRot = Quaternion.FromToRotation(dir, newDir) * e.worldRotation;
                if (MapDir((fwdPoint - c).normalized, out Vector3 fwdDir))
                {
                    Vector3 newFwd = Vector3.ProjectOnPlane(fwdDir - newDir, newUp);
                    if (newFwd.sqrMagnitude > 1e-12f) newRot = Quaternion.LookRotation(newFwd.normalized, newUp);
                }

                moved++;
                return (c + newDir * r, newRot);
            }, targetProj, targetOrient);

            EditorUtility.SetDirty(db);
            Debug.Log($"[MapObjectMigration] '{db.name}': moved {moved} map objects ({changes.ToString().Replace("\n", " ")}). " +
                      "Rebake map objects and the terrain.");
        }

        AssetDatabase.SaveAssets();
    }
}
#endif
