using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Planet zones: polygons stored as directions on the sphere (unit vectors from the planet
/// centre), so a zone can cross any face seam or cube corner. Each zone has a type; each type is
/// either AuthoringOnly (planning aid for you: forests, lakes, farms to shape by hand) or Runtime
/// (data the game reads: NPC weights, spawn regions…). Runtime code queries with ZonesAt(dir).
/// Zones are expected to be smaller than a hemisphere.
/// </summary>
[CreateAssetMenu(menuName = "STPTME/Zone Database", fileName = "ZoneDatabase")]
public class ZoneDatabase : ScriptableObject
{
    public enum ZoneUsage { AuthoringOnly, Runtime }

    [Serializable]
    public class ZoneType
    {
        public string name = "New type";
        public Color color = new Color(1f, 0.6f, 0.1f, 1f);
        public ZoneUsage usage = ZoneUsage.AuthoringOnly;
    }

    [Serializable]
    public class Zone
    {
        public string name = "Zone";
        public int type;
        public string variant = "";
        [TextArea(2, 6)] public string notes = "";
        public bool hidden;
        /// <summary>Polygon corners as unit directions on the sphere, in drawing order (implicitly closed).</summary>
        public List<Vector3> points = new List<Vector3>();
    }

    public List<ZoneType> types = new List<ZoneType>
    {
        new ZoneType { name = "Forest", color = new Color(0.15f, 0.55f, 0.15f), usage = ZoneUsage.AuthoringOnly },
        new ZoneType { name = "Farm",   color = new Color(0.85f, 0.75f, 0.25f), usage = ZoneUsage.AuthoringOnly },
        new ZoneType { name = "City",   color = new Color(0.75f, 0.2f, 0.2f),   usage = ZoneUsage.AuthoringOnly },
        new ZoneType { name = "Snow",   color = new Color(0.85f, 0.9f, 1f),     usage = ZoneUsage.AuthoringOnly },
        new ZoneType { name = "Lake",   color = new Color(0.2f, 0.45f, 0.9f),   usage = ZoneUsage.AuthoringOnly },
        new ZoneType { name = "NPC weight", color = new Color(0.8f, 0.3f, 0.9f), usage = ZoneUsage.Runtime },
    };

    public List<Zone> zones = new List<Zone>();

    public ZoneType TypeOf(Zone z) => z != null && z.type >= 0 && z.type < types.Count ? types[z.type] : null;

    public bool IsRuntime(Zone z) => TypeOf(z)?.usage == ZoneUsage.Runtime;

    // ─────────────────────────── geometry on the sphere ───────────────────────────

    public static Vector3 Centroid(List<Vector3> pts)
    {
        Vector3 c = Vector3.zero;
        foreach (var p in pts) c += p;
        return c.sqrMagnitude > 1e-12f ? c.normalized : (pts.Count > 0 ? pts[0] : Vector3.up);
    }

    /// <summary>Is the direction inside the zone? Even-odd test on the tangent plane at the zone
    /// centroid (gnomonic projection keeps great-circle edges straight, so it's exact).</summary>
    public static bool Contains(Zone z, Vector3 dir)
    {
        var pts = z.points;
        int n = pts.Count;
        if (n < 3) return false;
        Vector3 c = Centroid(pts);
        float dd = Vector3.Dot(dir, c);
        if (dd <= 0f) return false;
        Vector3 t1 = Vector3.Cross(c, Mathf.Abs(c.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
        Vector3 t2 = Vector3.Cross(c, t1);

        Vector2 P(Vector3 v)
        {
            float d = Vector3.Dot(v, c);
            if (d <= 1e-4f) d = 1e-4f;
            Vector3 q = v / d;
            return new Vector2(Vector3.Dot(q, t1), Vector3.Dot(q, t2));
        }

        Vector2 p = P(dir);
        bool inside = false;
        Vector2 a = P(pts[n - 1]);
        for (int i = 0; i < n; i++)
        {
            Vector2 b = P(pts[i]);
            if ((b.y > p.y) != (a.y > p.y) && p.x < (a.x - b.x) * (p.y - b.y) / (a.y - b.y) + b.x)
                inside = !inside;
            a = b;
        }
        return inside;
    }

    /// <summary>Area on a sphere of the given radius (m², or km² if you pass km).</summary>
    public static float Area(Zone z, float radius)
    {
        var pts = z.points;
        int n = pts.Count;
        if (n < 3) return 0f;
        Vector3 c = Centroid(pts);
        double omega = 0;
        for (int i = 0; i < n; i++)
        {
            Vector3 a = pts[i], b = pts[(i + 1) % n];
            double num = Vector3.Dot(c, Vector3.Cross(a, b));
            double den = 1.0 + Vector3.Dot(c, a) + Vector3.Dot(a, b) + Vector3.Dot(b, c);
            omega += 2.0 * Math.Atan2(num, den);           // signed solid angle of triangle (c, a, b)
        }
        return (float)(Math.Abs(omega) * radius * radius);
    }

    /// <summary>All (visible or not) zones containing the direction; optionally only Runtime ones.</summary>
    public List<Zone> ZonesAt(Vector3 dir, bool runtimeOnly = true, List<Zone> into = null)
    {
        into ??= new List<Zone>();
        into.Clear();
        dir.Normalize();
        foreach (var z in zones)
        {
            if (runtimeOnly && !IsRuntime(z)) continue;
            if (Contains(z, dir)) into.Add(z);
        }
        return into;
    }
}
