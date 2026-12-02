#if UNITY_EDITOR
using UnityEngine;
using UnityEditor;

/// <summary>
/// Moves placed map objects (MapObjectDatabase, sphere-space positions) so they stay on the
/// same spot of the FLAT terrain when TerrainManagementSettings.projection changes.
///
/// Terrain, terrain trees and blotch overrides live in flat face-plane space, so they follow a
/// projection switch automatically. Map objects store raw sphere positions, so without this the
/// terrain would slide underneath them (by up to hundreds of metres near face edges).
///
/// Per object: sphere dir → face → plane factor under the OLD projection → sphere dir under the
/// NEW one. Radial distance (height) is kept; rotation gets the same delta rotation as the
/// direction. Running it again with the setting switched back restores the original positions.
/// The database remembers which projection its positions are in, so it never applies twice.
/// </summary>
public static class CubeProjectionMigration
{
    [MenuItem("Tools/STPTME/Migrate Map Objects To Current Projection")]
    private static void Migrate()
    {
        var settings = TerrainManagementSettings.Instance;
        if (settings == null) return;
        CubeProjection.Refresh();
        CubeSphereProjection target = settings.projection;

        string[] guids = AssetDatabase.FindAssets("t:MapObjectDatabase");
        if (guids.Length == 0)
        {
            Debug.LogWarning("[ProjectionMigration] No MapObjectDatabase asset found.");
            return;
        }

        foreach (string guid in guids)
        {
            var db = AssetDatabase.LoadAssetAtPath<MapObjectDatabase>(AssetDatabase.GUIDToAssetPath(guid));
            if (db == null) continue;

            CubeSphereProjection source = db.PositionsProjection;
            if (source == target)
            {
                Debug.Log($"[ProjectionMigration] '{db.name}' is already in {target} — nothing to do.");
                continue;
            }

            if (!EditorUtility.DisplayDialog("Migrate map objects",
                    $"Move {db.Count} map objects in '{db.name}' from {source} to {target}, so they stay on the same spot of the flat terrain?\n\n" +
                    "Undo is recorded. Running this again after switching the setting back restores them.",
                    "Migrate", "Cancel"))
                continue;

            Undo.RegisterCompleteObjectUndo(db, "Migrate Map Objects Projection");

            bool srcEq = source == CubeSphereProjection.EquiAngular;
            bool dstEq = target == CubeSphereProjection.EquiAngular;
            Vector3 c = settings.sphereCenter;
            int moved = 0;

            db.RemapAllPositions(e =>
            {
                Vector3 d = e.worldPosition - c;
                float r = d.magnitude;
                if (r < 1e-3f) return (e.worldPosition, e.worldRotation);
                Vector3 dir = d / r;

                FaceId face = FaceIdUtility.GetClosestFace(e.worldPosition, c);
                FaceIdUtility.GetFaceAxes(face, out Vector3 up, out Vector3 axisA, out Vector3 axisB);
                float upDot = Vector3.Dot(dir, up);
                if (upDot <= 1e-5f) return (e.worldPosition, e.worldRotation);

                Vector3 offset = dir / upDot - up;
                float fa = CubeProjection.CubeToFactor(Vector3.Dot(offset, axisA), srcEq);
                float fb = CubeProjection.CubeToFactor(Vector3.Dot(offset, axisB), srcEq);
                Vector3 cube = up + CubeProjection.FactorToCube(fa, dstEq) * axisA
                                  + CubeProjection.FactorToCube(fb, dstEq) * axisB;
                Vector3 newDir = cube.normalized;

                moved++;
                return (c + newDir * r, Quaternion.FromToRotation(dir, newDir) * e.worldRotation);
            }, target);

            EditorUtility.SetDirty(db);
            Debug.Log($"[ProjectionMigration] '{db.name}': moved {moved} map objects from {source} to {target}. " +
                      "Rebake map objects (and the terrain, if not done yet).");
        }

        AssetDatabase.SaveAssets();
    }
}
#endif
