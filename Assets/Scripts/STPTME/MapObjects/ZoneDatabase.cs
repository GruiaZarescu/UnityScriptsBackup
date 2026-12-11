using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Planet zones: shapes stored as directions on the sphere (unit vectors from the planet
/// centre), so a zone can cross any face seam or cube corner. Each zone has a type; each type is
/// either AuthoringOnly (planning aid for you: forests, lakes, farms to shape by hand) or Runtime
/// (data the game reads: NPC weights, spawn regions, states…), and either an Area (closed polygon)
/// or a Line (open polyline: roads, rivers). Runtime code queries areas with ZonesAt(dir) and
/// lines with LinesNear(dir, metres, radius). Zones are expected to be smaller than a hemisphere.
/// </summary>
[CreateAssetMenu(menuName = "STPTME/Zone Database", fileName = "ZoneDatabase")]
public class ZoneDatabase : ScriptableObject
{
    public enum ZoneUsage { AuthoringOnly, Runtime }
    public enum ZoneShape { Area, Line }

    [Serializable]
    public class ZoneType
    {
        public string name = "New type";
        public Color color = new Color(1f, 0.6f, 0.1f, 1f);
        public ZoneUsage usage = ZoneUsage.AuthoringOnly;
        [Tooltip("Area = closed polygon (forest, state…). Line = open polyline (road, river…).")]
        public ZoneShape shape = ZoneShape.Area;
        [Tooltip("Outline / line thickness in the Scene view, in pixels.")]
        public float lineWidth = 3f;
        [Tooltip("Line types: default real width in metres for new zones of this type.")]
        public float defaultWidth = 10f;

        public float DrawWidth => lineWidth > 0f ? lineWidth : 3f;
    }

    [Serializable]
    public class Zone
    {
        public string name = "Zone";
        public int type;
        public string variant = "";
        [TextArea(2, 6)] public string notes = "";
        public bool hidden;
        [Tooltip("Line zones: real width in metres (road surface, river bed). 0 = type default.")]
        public float width;
        /// <summary>Corners as unit directions on the sphere, in drawing order. Areas are implicitly
        /// closed; lines run from the first point to the last (for rivers: source → mouth).</summary>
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
        StandardRoad(), StandardRiver(), StandardState(),
    };

    public List<Zone> zones = new List<Zone>();

    // Standard types appended to older databases (by name, so indices of existing types never move).
    private static ZoneType StandardRoad()  => new ZoneType { name = "Road",  color = new Color(0.55f, 0.42f, 0.3f), usage = ZoneUsage.AuthoringOnly, shape = ZoneShape.Line, lineWidth = 4f, defaultWidth = 8f };
    private static ZoneType StandardRiver() => new ZoneType { name = "River", color = new Color(0.25f, 0.75f, 1f),  usage = ZoneUsage.AuthoringOnly, shape = ZoneShape.Line, lineWidth = 5f, defaultWidth = 20f };
    private static ZoneType StandardState() => new ZoneType { name = "State", color = new Color(1f, 1f, 1f),        usage = ZoneUsage.Runtime,       shape = ZoneShape.Area, lineWidth = 6f };

    /// <summary>Adds Road / River / State if no type of that name exists. Returns true if anything was added.</summary>
    public bool EnsureStandardTypes()
    {
        bool added = false;
        foreach (var std in new[] { StandardRoad(), StandardRiver(), StandardState() })
        {
            bool found = false;
            foreach (var t in types) if (string.Equals(t.name, std.name, StringComparison.OrdinalIgnoreCase)) { found = true; break; }
            if (!found) { types.Add(std); added = true; }
        }
        return added;
    }

    public ZoneType TypeOf(Zone z) => z != null && z.type >= 0 && z.type < types.Count ? types[z.type] : null;

    public bool IsRuntime(Zone z) => TypeOf(z)?.usage == ZoneUsage.Runtime;

    public bool IsLine(Zone z) => TypeOf(z)?.shape == ZoneShape.Line;

    public bool IsLineType(int type) => type >= 0 && type < types.Count && types[type].shape == ZoneShape.Line;

    /// <summary>Real width of a line zone in metres (its own, else its type's default).</summary>
    public float WidthOf(Zone z) => z.width > 0f ? z.width : (TypeOf(z)?.defaultWidth ?? 0f);

    // ─────────────────────────── geometry on the sphere ───────────────────────────

    public static Vector3 Centroid(List<Vector3> pts)
    {
        Vector3 c = Vector3.zero;
        foreach (var p in pts) c += p;
        return c.sqrMagnitude > 1e-12f ? c.normalized : (pts.Count > 0 ? pts[0] : Vector3.up);
    }

    /// <summary>Point halfway along a polyline (by arc length). Used for line labels and framing.</summary>
    public static Vector3 Midpoint(List<Vector3> pts)
    {
        if (pts.Count == 0) return Vector3.up;
        if (pts.Count == 1) return pts[0];
        float total = 0f;
        for (int i = 0; i + 1 < pts.Count; i++) total += Vector3.Angle(pts[i], pts[i + 1]);
        float half = total * 0.5f, run = 0f;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            float seg = Vector3.Angle(pts[i], pts[i + 1]);
            if (run + seg >= half) return Vector3.Slerp(pts[i], pts[i + 1], seg > 0f ? (half - run) / seg : 0f).normalized;
            run += seg;
        }
        return pts[pts.Count - 1];
    }

    /// <summary>Is the direction inside the (area) zone? Even-odd test on the tangent plane at the
    /// zone centroid (gnomonic projection keeps great-circle edges straight, so it's exact).
    /// Lines never contain anything: callers holding the database should skip them (IsLine).</summary>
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

    /// <summary>Area on a sphere of the given radius (m², or km² if you pass km). 0 for &lt;3 points.</summary>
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

    /// <summary>Length along the points on a sphere of the given radius. closed = also the last→first edge
    /// (perimeter of an area).</summary>
    public static float Length(Zone z, float radius, bool closed = false)
    {
        var pts = z.points;
        int n = pts.Count;
        if (n < 2) return 0f;
        double sum = 0;
        int edges = closed ? n : n - 1;
        for (int i = 0; i < edges; i++) sum += Vector3.Angle(pts[i], pts[(i + 1) % n]) * Mathf.Deg2Rad;
        return (float)(sum * radius);
    }

    /// <summary>Angular distance (radians) from a direction to an open polyline of great-circle segments.</summary>
    public static float AngleToLine(Zone z, Vector3 dir)
    {
        var pts = z.points;
        if (pts.Count == 0) return Mathf.PI;
        if (pts.Count == 1) return Vector3.Angle(dir, pts[0]) * Mathf.Deg2Rad;
        float best = float.MaxValue;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            Vector3 a = pts[i], b = pts[i + 1];
            Vector3 n = Vector3.Cross(a, b);
            float d;
            if (n.sqrMagnitude < 1e-14f) d = Vector3.Angle(dir, a) * Mathf.Deg2Rad;
            else
            {
                n.Normalize();
                Vector3 p = dir - n * Vector3.Dot(dir, n);       // projection onto the segment's great circle
                if (p.sqrMagnitude > 1e-12f && Vector3.Dot(Vector3.Cross(a, p), n) >= 0f && Vector3.Dot(Vector3.Cross(p, b), n) >= 0f)
                    d = Mathf.Asin(Mathf.Clamp(Mathf.Abs(Vector3.Dot(dir, n)), 0f, 1f));
                else
                    d = Mathf.Min(Vector3.Angle(dir, a), Vector3.Angle(dir, b)) * Mathf.Deg2Rad;
            }
            if (d < best) best = d;
        }
        return best;
    }

    /// <summary>All area zones containing the direction (lines skipped); optionally only Runtime ones.</summary>
    public List<Zone> ZonesAt(Vector3 dir, bool runtimeOnly = true, List<Zone> into = null)
    {
        into ??= new List<Zone>();
        into.Clear();
        dir.Normalize();
        foreach (var z in zones)
        {
            if (runtimeOnly && !IsRuntime(z)) continue;
            if (IsLine(z)) continue;
            if (Contains(z, dir)) into.Add(z);
        }
        return into;
    }

    /// <summary>Line zones (roads, rivers) whose centre line passes within extraMetres + half their width
    /// of the direction. radius = sphere radius in metres. Pass extraMetres 0 for "on the road / in the river".</summary>
    public List<Zone> LinesNear(Vector3 dir, float extraMetres, float radius, bool runtimeOnly = false, List<Zone> into = null)
    {
        into ??= new List<Zone>();
        into.Clear();
        dir.Normalize();
        foreach (var z in zones)
        {
            if (!IsLine(z) || (runtimeOnly && !IsRuntime(z))) continue;
            float reach = (extraMetres + WidthOf(z) * 0.5f) / radius;
            if (AngleToLine(z, dir) <= reach) into.Add(z);
        }
        return into;
    }
}
