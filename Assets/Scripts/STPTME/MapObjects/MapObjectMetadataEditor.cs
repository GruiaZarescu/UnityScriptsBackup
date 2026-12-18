#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;

[CustomEditor(typeof(STPTME.MapObjects.MapObjectMetadata))]
[CanEditMultipleObjects]
public class MapObjectMetadataEditor : Editor
{
    private bool _dragDirty;

    private void OnSceneGUI()
    {
        var meta = (STPTME.MapObjects.MapObjectMetadata)target;
        if (meta.id == 0 || meta.sourceDatabase == null) return;

        Event e = Event.current;

        // Accumulate movement during the drag, but don't act on it yet — snapping mid-drag
        // yanks the object out from under the cursor and makes the handle feel broken.
        if (meta.transform.hasChanged)
        {
            _dragDirty = true;
            meta.transform.hasChanged = false;
        }

        // Commit once the user releases: snap, re-sync the pick collider, write to database.
        bool released = e.type == EventType.MouseUp && e.button == 0;
        if (_dragDirty && released)
        {
            _dragDirty = false;

            if (STPTME.MapObjects.MapObjectMetadata.SnapToGroundEnabled)
            {
                bool snapped = SnapToGround(meta.transform);
                Debug.Log($"[MapObjectMetadataEditor] Snap on release: {(snapped ? "hit terrain" : "NO HIT — object left where dropped")}");
            }

            meta.EnsurePickCollider();

            // Scale: the database stores a multiplier of the prefab's own scale. A move or rotate keeps the
            // stored value (the spawned size includes the random size variation, which must not be baked in);
            // a real rescale stores what you see, relative to the prefab.
            meta.sourceDatabase.TryGet(meta.id, out var entry);
            Vector3 ls = meta.transform.localScale;
            Vector3 scale = entry.localScale;
            if ((ls - meta.spawnedLocalScale).sqrMagnitude > 1e-8f)
            {
                Vector3 b = meta.prefabBaseScale;
                scale = new Vector3(ls.x / NonZero(b.x), ls.y / NonZero(b.y), ls.z / NonZero(b.z));
                meta.spawnedLocalScale = ls;
            }

            // Anchor: terrain-anchored entries keep only heading + one tilt and sit on the ground. If the
            // object is now tilted off the vertical or lifted/sunk, save it world-fixed so the bake keeps
            // the rotation and height exactly.
            var anchor = entry.anchorMode;
            if (anchor != MapObjectDatabase.AnchorMode.WorldFixed && NeedsWorldFixed(meta.transform))
            {
                anchor = MapObjectDatabase.AnchorMode.WorldFixed;
                Debug.Log($"[MapObjectMetadataEditor] id={meta.id} is tilted or off the ground: saved as World-fixed.");
            }

            meta.sourceDatabase.UpdateDatabase(meta.id, meta.transform.position,
                meta.transform.rotation, scale, anchor);

            SceneView.RepaintAll();
        }
    }

    private static float NonZero(float v) => Mathf.Abs(v) < 1e-6f ? 1f : v;

    /// <summary>True when the object's up is more than 1 degree off the radial, or it is more than
    /// 5 cm above or below the terrain under it.</summary>
    public static bool NeedsWorldFixed(Transform t)
    {
        var settings = TerrainManagementSettings.Instance;
        Vector3 radial = (t.position - settings.sphereCenter).normalized;
        if (Vector3.Angle(t.up, radial) > 1f) return true;
        return TerrainGap(t.position, out float gap) && Mathf.Abs(gap) > 0.05f;
    }

    /// <summary>Signed distance from the terrain under p to p, along the radial (positive = above).</summary>
    public static bool TerrainGap(Vector3 p, out float gap)
    {
        gap = 0f;
        var settings = TerrainManagementSettings.Instance;
        Vector3 radial = (p - settings.sphereCenter).normalized;
        Vector3 origin = p + radial * 200f;
        if (!STPTME.MapObjects.AuthoringRaycast.TryRaycastTerrain(new Ray(origin, -radial), 400f, out RaycastHit hit))
            return false;
        gap = Vector3.Dot(p - hit.point, radial);
        return true;
    }

    /// <summary>
    /// Casts along the radial line the object already sits on — from above all possible
    /// terrain, inward toward the sphere center — and places the object at the first hit.
    /// Rotation is rebuilt from the surface normal, preserving the object's existing facing
    /// flattened onto the new slope.
    /// </summary>
    private static bool SnapToGround(Transform t)
    {
        var settings = TerrainManagementSettings.Instance;
        Vector3 sphereCenter = settings.sphereCenter;

        Vector3 dirFromCenter = t.position - sphereCenter;
        float distFromCenter = dirFromCenter.magnitude;
        if (distFromCenter < 0.01f) return false;
        dirFromCenter /= distFromCenter;

        float castStartRadius = settings.sphereRadius + 2000f;
        Vector3 castOrigin = sphereCenter + dirFromCenter * castStartRadius;
        Vector3 castDir = -dirFromCenter;

        int pickLayer = LayerMask.NameToLayer("MapObjectPicking");
        int mask = pickLayer >= 0 ? ~(1 << pickLayer) : ~0;

        if (!Physics.Raycast(castOrigin, castDir, out RaycastHit hit, castStartRadius + 2000f, mask))
            return false;

        Vector3 oldForward = t.forward;
        t.position = hit.point;

        Vector3 flatForward = Vector3.ProjectOnPlane(oldForward, hit.normal);
        if (flatForward.sqrMagnitude > 0.0001f)
            t.rotation = Quaternion.LookRotation(flatForward.normalized, hit.normal);

        return true;
    }
}
#endif