#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// "Corridor from line": the area within width/2 of one or more polylines on the sphere (a river and
/// its tributaries), as clean polygons. Built as a distance field (true great-circle distance, so it
/// stays exact on this small planet) sampled on a grid in an azimuthal-equidistant frame, then
/// outlined with marching squares: tight meanders, overlaps and joining tributaries just merge, and
/// the outline never folds over itself. Enclosed holes (a meander loop fully ringed) are filled.
/// </summary>
public static class ZoneCorridor
{
    /// <param name="lines">Polylines as unit directions.</param>
    /// <param name="width">Total corridor width in metres (width/2 each side of the line).</param>
    /// <param name="radius">Sphere radius the metres are measured at (sea level).</param>
    /// <param name="taper">Per line: narrow toward its LAST point (a river mouth). Null = no taper.</param>
    /// <param name="taperWidth">Total width at the last point (m).</param>
    /// <param name="taperLength">Length (m, along the line) over which it narrows from width to taperWidth.</param>
    /// <param name="clip">Optional area polygons (unit directions): the corridor is cut to their union, its outline
    /// following their borders.</param>
    /// <param name="maxCells">Grid budget; the cell grows past width/12 if needed.</param>
    public static List<List<Vector3>> Build(List<List<Vector3>> lines, float width, float radius, out string info,
                                            List<bool> taper = null, float taperWidth = 0f, float taperLength = 0f,
                                            List<List<Vector3>> clip = null, int maxCells = 4_000_000)
    {
        var result = new List<List<Vector3>>();
        info = "";
        double half = width * 0.5, R = radius;

        // Frame: centroid of every point.
        var cv = new double[3];
        int count = 0;
        foreach (var l in lines) foreach (var p in l) { cv[0] += p.x; cv[1] += p.y; cv[2] += p.z; count++; }
        if (count < 2) { info = "No line points."; return result; }
        double cl = Math.Sqrt(cv[0] * cv[0] + cv[1] * cv[1] + cv[2] * cv[2]);
        var C = new D3(cv[0] / cl, cv[1] / cl, cv[2] / cl);
        var T1 = D3.Cross(C, Math.Abs(C.y) < 0.9 ? new D3(0, 1, 0) : new D3(1, 0, 0)).Norm();
        var T2 = D3.Cross(C, T1);

        // Project the lines; bounding box.
        var L = new List<D3[]>();
        var LT = new List<bool>();
        int lineIdx = -1;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var l in lines)
        {
            lineIdx++;
            if (l.Count < 1) continue;
            LT.Add(taper != null && lineIdx < taper.Count && taper[lineIdx] && taperLength > 0f);
            var arr = new D3[l.Count];
            for (int i = 0; i < l.Count; i++)
            {
                arr[i] = new D3(l[i].x, l[i].y, l[i].z).Norm();
                Fwd(arr[i], C, T1, T2, R, out double x, out double y);
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
            L.Add(arr);
        }
        double maxAng = Math.Max(Math.Max(Math.Abs(minX), Math.Abs(maxX)), Math.Max(Math.Abs(minY), Math.Abs(maxY))) / R + half / R;
        if (maxAng > 2.5) { info = "The lines span too much of the planet for one corridor."; return result; }
        double stretch = maxAng > 1e-6 ? maxAng / Math.Sin(Math.Min(maxAng, 3.0)) : 1.0;   // tangential stretch of the projection
        double margin = half * stretch * 1.1;

        double cell = Math.Max(0.5, width / 12.0);
        double spanX = maxX - minX + 2 * margin, spanY = maxY - minY + 2 * margin;
        while ((spanX / cell + 3) * (spanY / cell + 3) > maxCells) cell *= 1.25;
        double x0 = minX - margin - cell, y0 = minY - margin - cell;
        int nx = (int)Math.Ceiling(spanX / cell) + 3, ny = (int)Math.Ceiling(spanY / cell) + 3;

        // Distance field (metres to the nearest line) minus half the width: < 0 inside.
        // Tapered lines: half-width eases from 'half' down to taperWidth/2 over the last taperLength metres.
        double tHalf = Math.Max(0.5, taperWidth * 0.5);
        Func<double, double> halfAt = rem =>
        {
            if (rem >= taperLength) return half;
            double u = Math.Max(0, rem / taperLength);
            u = u * u * (3 - 2 * u);
            return tHalf + (half - tHalf) * u;
        };
        var f = new float[nx * ny];
        for (int i = 0; i < f.Length; i++) f[i] = (float)margin;
        for (int li = 0; li < L.Count; li++)
        {
            var arr = L[li];
            bool tp = LT[li];
            // Remaining length to the last point, per vertex.
            var rem = new double[arr.Length];
            for (int v = arr.Length - 2; v >= 0; v--)
                rem[v] = rem[v + 1] + Math.Acos(Math.Max(-1, Math.Min(1, D3.Dot(arr[v], arr[v + 1])))) * R;
            int segs = Math.Max(1, arr.Length - 1);
            for (int s = 0; s < segs; s++)
            {
                D3 a = arr[s], b = arr[Math.Min(s + 1, arr.Length - 1)];
                double ra = rem[s], rb = rem[Math.Min(s + 1, arr.Length - 1)];
                Fwd(a, C, T1, T2, R, out double ax, out double ay);
                Fwd(b, C, T1, T2, R, out double bx, out double by);
                int i0 = Math.Max(0, (int)Math.Floor((Math.Min(ax, bx) - margin - x0) / cell));
                int i1 = Math.Min(nx - 1, (int)Math.Ceiling((Math.Max(ax, bx) + margin - x0) / cell));
                int j0 = Math.Max(0, (int)Math.Floor((Math.Min(ay, by) - margin - y0) / cell));
                int j1 = Math.Min(ny - 1, (int)Math.Ceiling((Math.Max(ay, by) + margin - y0) / cell));
                for (int j = j0; j <= j1; j++)
                    for (int i = i0; i <= i1; i++)
                    {
                        D3 d = Inv(x0 + i * cell, y0 + j * cell, C, T1, T2, R);
                        double ang = SegAngle(d, a, b, out double t);
                        double h = tp ? halfAt(ra + (rb - ra) * t) : half;
                        float v = (float)(ang * R - h);
                        int k = j * nx + i;
                        if (v < f[k]) f[k] = v;
                    }
            }
        }
        // Clip to the areas: intersection of two signed distance fields (max), so the cut follows their borders smoothly.
        bool clipped = clip != null && clip.Count > 0;
        if (clipped)
        {
            var polys2 = new List<double[][]>();
            foreach (var poly in clip)
            {
                if (poly == null || poly.Count < 3) continue;
                var pp = new double[poly.Count][];
                for (int v = 0; v < poly.Count; v++)
                {
                    Fwd(new D3(poly[v].x, poly[v].y, poly[v].z).Norm(), C, T1, T2, R, out double px, out double py);
                    pp[v] = new[] { px, py };
                }
                polys2.Add(pp);
            }
            for (int j = 0; j < ny; j++)
                for (int i = 0; i < nx; i++)
                {
                    int k = j * nx + i;
                    if (f[k] >= 0f) continue;
                    double x = x0 + i * cell, y = y0 + j * cell;
                    bool inside = false; double best = double.MaxValue;
                    foreach (var pp in polys2)
                    {
                        bool inThis = false;
                        for (int a = 0, b = pp.Length - 1; a < pp.Length; b = a++)
                        {
                            double xa = pp[a][0], ya = pp[a][1], xb = pp[b][0], yb = pp[b][1];
                            if ((ya > y) != (yb > y) && x < (xb - xa) * (y - ya) / (yb - ya) + xa) inThis = !inThis;
                            double vx = xb - xa, vy = yb - ya, wx = x - xa, wy = y - ya, l2 = vx * vx + vy * vy;
                            double tt = l2 > 0 ? Math.Max(0, Math.Min(1, (wx * vx + wy * vy) / l2)) : 0;
                            double dx = wx - tt * vx, dy = wy - tt * vy, dd = dx * dx + dy * dy;
                            if (dd < best) best = dd;
                        }
                        inside |= inThis;
                    }
                    double sd = Math.Sqrt(best);
                    float outside = (float)(inside ? -sd : sd);     // < 0 inside the areas
                    if (outside > f[k]) f[k] = outside;
                }
        }

        // Border samples stay outside so every outline closes.
        for (int i = 0; i < nx; i++) { f[i] = Math.Max(f[i], 1f); f[(ny - 1) * nx + i] = Math.Max(f[(ny - 1) * nx + i], 1f); }
        for (int j = 0; j < ny; j++) { f[j * nx] = Math.Max(f[j * nx], 1f); f[j * nx + nx - 1] = Math.Max(f[j * nx + nx - 1], 1f); }

        var loops = MarchingSquares(f, nx, ny);

        // Grid → metres; keep outer loops only (nesting depth 0).
        var polys = new List<List<double[]>>();
        foreach (var lp in loops)
        {
            var pts = new List<double[]>(lp.Count);
            foreach (var g in lp) pts.Add(new[] { x0 + g[0] * cell, y0 + g[1] * cell });
            polys.Add(pts);
        }
        var keep = new List<List<double[]>>();
        int holes = 0;
        for (int a = 0; a < polys.Count; a++)
        {
            int depth = 0;
            for (int b = 0; b < polys.Count; b++)
                if (a != b && Inside(polys[b], polys[a][0][0], polys[a][0][1])) depth++;
            if (depth % 2 == 0) keep.Add(polys[a]); else holes++;
        }
        keep.Sort((p, q) => Math.Abs(Area(q)).CompareTo(Math.Abs(Area(p))));

        // Clipped outlines run along other zones' borders: keep them within ~1.5 m so the edges count as stitched.
        double tol = clipped ? Math.Max(0.5, Math.Min(1.5, cell * 0.35)) : Math.Max(0.5, cell * 0.35);
        foreach (var poly in keep)
        {
            var s = SimplifyPath(poly, tol, true);
            if (s.Count < 3 || Math.Abs(Area(s)) < width * width * 0.05) continue;
            if (Area(s) < 0) s.Reverse();     // counter-clockwise seen from outside the planet
            var dirs = new List<Vector3>(s.Count);
            foreach (var p in s) { var d = Inv(p[0], p[1], C, T1, T2, R); dirs.Add(new Vector3((float)d.x, (float)d.y, (float)d.z)); }
            result.Add(dirs);
        }
        info = $"{result.Count} polygon(s), grid {nx}×{ny} at {cell:F1} m" + (holes > 0 ? $", {holes} enclosed hole(s) filled" : "");
        return result;
    }

    // ─────────────────────────── geometry ───────────────────────────

    private struct D3
    {
        public double x, y, z;
        public D3(double x, double y, double z) { this.x = x; this.y = y; this.z = z; }
        public static double Dot(D3 a, D3 b) => a.x * b.x + a.y * b.y + a.z * b.z;
        public static D3 Cross(D3 a, D3 b) => new D3(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x);
        public double Len => Math.Sqrt(x * x + y * y + z * z);
        public D3 Norm() { double l = Len; return l > 1e-15 ? new D3(x / l, y / l, z / l) : this; }
        public static D3 operator *(D3 a, double s) => new D3(a.x * s, a.y * s, a.z * s);
        public static D3 operator +(D3 a, D3 b) => new D3(a.x + b.x, a.y + b.y, a.z + b.z);
        public static D3 operator -(D3 a, D3 b) => new D3(a.x - b.x, a.y - b.y, a.z - b.z);
    }

    /// <summary>Azimuthal equidistant: direction → metres around C.</summary>
    private static void Fwd(D3 v, D3 C, D3 T1, D3 T2, double R, out double x, out double y)
    {
        double c = Math.Max(-1, Math.Min(1, D3.Dot(v, C)));
        double ang = Math.Acos(c);
        double px = D3.Dot(v, T1), py = D3.Dot(v, T2), pl = Math.Sqrt(px * px + py * py);
        if (pl < 1e-15) { x = y = 0; return; }
        x = px / pl * ang * R; y = py / pl * ang * R;
    }

    private static D3 Inv(double x, double y, D3 C, D3 T1, D3 T2, double R)
    {
        double rho = Math.Sqrt(x * x + y * y);
        if (rho < 1e-9) return C;
        double ang = rho / R, s = Math.Sin(ang) / rho;
        return (C * Math.Cos(ang) + T1 * (x * s) + T2 * (y * s)).Norm();
    }

    /// <summary>Angle (radians) from d to the great-circle segment a–b; t = where along it (0 = a, 1 = b) the closest point is.</summary>
    private static double SegAngle(D3 d, D3 a, D3 b, out double t)
    {
        t = 0;
        D3 n = D3.Cross(a, b);
        double nl = n.Len;
        double da = Math.Acos(Math.Max(-1, Math.Min(1, D3.Dot(d, a))));
        if (nl < 1e-12) return da;
        n = n * (1.0 / nl);
        D3 p = d - n * D3.Dot(d, n);
        if (p.Len > 1e-12 && D3.Dot(D3.Cross(a, p), n) >= 0 && D3.Dot(D3.Cross(p, b), n) >= 0)
        {
            double ab = Math.Acos(Math.Max(-1, Math.Min(1, D3.Dot(a, b))));
            D3 pn = p.Norm();
            double ap = Math.Acos(Math.Max(-1, Math.Min(1, D3.Dot(a, pn))));
            t = ab > 1e-15 ? Math.Min(1, ap / ab) : 0;
            return Math.Asin(Math.Min(1, Math.Abs(D3.Dot(d, n))));
        }
        double db = Math.Acos(Math.Max(-1, Math.Min(1, D3.Dot(d, b))));
        if (db < da) { t = 1; return db; }
        return da;
    }

    private static double Area(List<double[]> p)
    {
        double s = 0;
        for (int i = 0, j = p.Count - 1; i < p.Count; j = i++) s += p[j][0] * p[i][1] - p[i][0] * p[j][1];
        return 0.5 * s;
    }

    private static bool Inside(List<double[]> poly, double x, double y)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            double xi = poly[i][0], yi = poly[i][1], xj = poly[j][0], yj = poly[j][1];
            if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
        }
        return inside;
    }

    // ─────────────────────────── simplification ───────────────────────────

    /// <summary>Douglas-Peucker. Closed rings are split at the point farthest from the first one.</summary>
    public static List<double[]> SimplifyPath(List<double[]> pts, double tol, bool closed)
    {
        if (tol <= 0 || pts.Count < 3) return pts;
        if (closed)
        {
            int far = 0; double fd = -1;
            for (int i = 1; i < pts.Count; i++) { double d = Dist(pts[0], pts[i]); if (d > fd) { fd = d; far = i; } }
            var a = pts.GetRange(0, far + 1);
            var b = pts.GetRange(far, pts.Count - far); b.Add(pts[0]);
            var sa = SimplifyPath(a, tol, false); var sb = SimplifyPath(b, tol, false);
            var o = new List<double[]>(sa); o.AddRange(sb.GetRange(1, sb.Count - 2));
            return o;
        }
        var keep = new bool[pts.Count];
        keep[0] = keep[pts.Count - 1] = true;
        var stack = new Stack<(int, int)>();
        stack.Push((0, pts.Count - 1));
        while (stack.Count > 0)
        {
            var (s, e) = stack.Pop();
            double best = -1; int bi = -1;
            for (int i = s + 1; i < e; i++)
            {
                double d = SegDist(pts[i], pts[s], pts[e]);
                if (d > best) { best = d; bi = i; }
            }
            if (bi >= 0 && best > tol) { keep[bi] = true; stack.Push((s, bi)); stack.Push((bi, e)); }
        }
        var res = new List<double[]>();
        for (int i = 0; i < pts.Count; i++) if (keep[i]) res.Add(pts[i]);
        return res;
    }

    private static double SegDist(double[] p, double[] a, double[] b)
    {
        double vx = b[0] - a[0], vy = b[1] - a[1], wx = p[0] - a[0], wy = p[1] - a[1];
        double l2 = vx * vx + vy * vy;
        double t = l2 > 0 ? Math.Max(0, Math.Min(1, (wx * vx + wy * vy) / l2)) : 0;
        double dx = wx - t * vx, dy = wy - t * vy;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double Dist(double[] a, double[] b) { double dx = a[0] - b[0], dy = a[1] - b[1]; return Math.Sqrt(dx * dx + dy * dy); }

    // ─────────────────────────── marching squares ───────────────────────────

    /// <summary>Closed iso-0 outlines of f (inside = negative), in grid coordinates.</summary>

    private sealed class MS
    {
        public float[] f; public int nx;
        public readonly Dictionary<long, double[]> pos = new Dictionary<long, double[]>();
        public readonly Dictionary<long, List<long>> adj = new Dictionary<long, List<long>>();

        public long H(int i, int j) => ((long)j * nx + i) * 2;          // edge (i,j)–(i+1,j)
        public long V(int i, int j) => ((long)j * nx + i) * 2 + 1;      // edge (i,j)–(i,j+1)

        private void Cross(long id)
        {
            if (pos.ContainsKey(id)) return;
            long cellIdx = id >> 1;
            int i = (int)(cellIdx % nx), j = (int)(cellIdx / nx);
            bool vert = (id & 1) != 0;
            float a = f[j * nx + i], b = vert ? f[(j + 1) * nx + i] : f[j * nx + i + 1];
            double t = Math.Abs(a - b) > 1e-12 ? a / (double)(a - b) : 0.5;
            t = Math.Max(0, Math.Min(1, t));
            pos[id] = vert ? new[] { (double)i, j + t } : new[] { i + t, (double)j };
        }

        public void Link(long a, long b)
        {
            Cross(a); Cross(b);
            if (!adj.TryGetValue(a, out var la)) adj[a] = la = new List<long>(2);
            if (!adj.TryGetValue(b, out var lb)) adj[b] = lb = new List<long>(2);
            la.Add(b); lb.Add(a);
        }
    }

    /// <summary>Closed iso-0 outlines of f (inside = negative), in grid coordinates.</summary>
    public static List<List<double[]>> MarchingSquares(float[] f, int nx, int ny)
    {
        var ms = new MS { f = f, nx = nx };
        var pos = ms.pos; var adj = ms.adj;

        for (int j = 0; j + 1 < ny; j++)
            for (int i = 0; i + 1 < nx; i++)
            {
                float fa = f[j * nx + i], fb = f[j * nx + i + 1], fc = f[(j + 1) * nx + i + 1], fd = f[(j + 1) * nx + i];
                int cs = (fa < 0 ? 1 : 0) | (fb < 0 ? 2 : 0) | (fc < 0 ? 4 : 0) | (fd < 0 ? 8 : 0);
                if (cs == 0 || cs == 15) continue;
                long bot = ms.H(i, j), right = ms.V(i + 1, j), top = ms.H(i, j + 1), left = ms.V(i, j);
                bool centreIn = (fa + fb + fc + fd) * 0.25f < 0;
                switch (cs)
                {
                    case 1: case 14: ms.Link(left, bot); break;
                    case 2: case 13: ms.Link(bot, right); break;
                    case 3: case 12: ms.Link(left, right); break;
                    case 4: case 11: ms.Link(right, top); break;
                    case 6: case 9: ms.Link(bot, top); break;
                    case 7: case 8: ms.Link(left, top); break;
                    case 5:
                        if (centreIn) { ms.Link(bot, right); ms.Link(top, left); } else { ms.Link(left, bot); ms.Link(right, top); }
                        break;
                    case 10:
                        if (centreIn) { ms.Link(left, bot); ms.Link(right, top); } else { ms.Link(bot, right); ms.Link(top, left); }
                        break;
                }
            }

        var loops = new List<List<double[]>>();
        var used = new HashSet<long>();
        foreach (var start in adj.Keys)
        {
            if (used.Contains(start)) continue;
            var loop = new List<double[]>();
            long prev = -1, cur = start;
            while (true)
            {
                used.Add(cur);
                loop.Add(pos[cur]);
                long next = -1;
                foreach (var nb in adj[cur]) if (nb != prev && !used.Contains(nb)) { next = nb; break; }
                if (next < 0) break;
                prev = cur; cur = next;
            }
            if (loop.Count >= 3) loops.Add(loop);
        }
        return loops;
    }
}
#endif
