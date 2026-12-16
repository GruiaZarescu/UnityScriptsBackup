using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Links real-world coordinates to stamped terrain pieces. Each piece is a heightmap brush,
/// stamped with the Cross-Edge Stamp tool: brush pixel → stamp-local metres → Lambert azimuthal
/// equal-area around the stamp centre → sphere direction. The only unknowns are the stamp centre
/// and rotation (plus its size, optionally); they are stored as one rotation ('frame') fitted from
/// control points (real lat/lon ↔ picked spot).
///
/// Two kinds of piece ('projection'):
///   0  SWEREF99 TM 1:1 (Stockholm): brush coordinates = SWEREF metres.
///   1  UTM + lens warp (Pig Island = Lefkada, Pigus Islandus = Kauai): lat/lon → UTM → minus the
///      island centroid → the warp script's forward() (base scale + 1:1 lenses) → brush coordinates
///      (planet metres). Exactly the mapping the heightmap was made with.
///
///   RealXY(piece, lat, lon)       WGS84 → the piece's brush coordinates
///   RealToDir(piece, E, N)        brush coordinates → sphere direction
///   TryLatLonToDir(lat, lon, out dir, out piece)
/// </summary>
[CreateAssetMenu(menuName = "STPTME/Real World Georef", fileName = "RealWorldGeoref")]
public class RealWorldGeoref : ScriptableObject
{
    [Serializable]
    public class ControlPoint
    {
        public string label = "";
        public double lat, lon;          // WGS84 degrees
        public Vector3 dir;              // picked spot on the planet (unit direction)
        public float residual;           // metres, after the last fit
    }

    [Serializable]
    public class Piece
    {
        public string name = "piece";
        [Tooltip("Brush centre, SWEREF99 TM metres.")] public double centreE, centreN;
        [Tooltip("Real metres the brush square covers (exact, from the script's frame).")] public double brushExtent;
        public int brushPixels = 4096;
        [Tooltip("The value typed into Custom Size when stamping.")] public float customSize;
        [Tooltip("The Sea Level typed into the stamp tool.")] public float seaLevel = 1000f;

        [Tooltip("0 = SWEREF99 TM 1:1 (Stockholm). 1 = UTM + lens warp (scaled islands, from the warp script).")]
        public int projection;
        public int utmZone;
        public bool utmSouth;
        [Tooltip("Warp origin: the island polygon's centroid, UTM metres.")] public double originX, originY;
        [Tooltip("Base (linear) scale of the warp.")] public double warpScale = 1.0;
        public List<Lens> lenses = new List<Lens>();
        [Tooltip("Warp only: the island polygon in brush coordinates. Imports drop anything outside it (mainland, cropped-away land).")]
        public List<Vector2> clip = new List<Vector2>();
        [Tooltip("Also fit the stamp's size from the control points (needs ≥ 3). For pieces whose Custom Size isn't known for sure.")]
        public bool fitSize;
        [Tooltip("The stamp's Height (m) — the warp report's value (sea depth + highest point). Used by Refine against terrain.")]
        public float stampHeight;
        [Tooltip("Placement refined by matching the brush's coast to the terrain (Georeference window).")]
        public bool terrainFitted;
        public float terrainMismatch;

        public List<ControlPoint> points = new List<ControlPoint>();
        public bool solved;
        [Tooltip("Placement recorded by the stamp tool itself (exact). Control points then only verify it.")]
        public bool exact;
        [Tooltip("Rotation taking stamp-local axes (X east, Y north, −Z up) to the planet.")]
        public Quaternion frame = Quaternion.identity;
        public float rms;
    }

    /// <summary>A 1:1 area of the warp: real size inside r1, ramping to the base scale over W (metres, relative to the origin).</summary>
    [Serializable]
    public class Lens { public string name; public double cx, cy, r1, W; }

    [Serializable] private class JsonFile { public string crs; public List<Piece> pieces; }

    public float sphereRadius = 7162f;
    public List<Piece> pieces = new List<Piece>();

    /// <summary>How far a SWEREF point is from a piece's brush centre, as a fraction of the half-width
    /// (&lt; 1 = inside its square).</summary>
    public static double BrushFraction(Piece p, double e, double n) =>
        Math.Max(Math.Abs(e - p.centreE), Math.Abs(n - p.centreN)) / (p.brushExtent * 0.5);

    /// <summary>Lat/lon → planet direction using the placed piece whose brush holds it most centrally.</summary>
    public bool TryLatLonToDir(double lat, double lon, out Vector3 dir, out Piece piece)
    {
        dir = default; piece = null;
        double bestF = 1.0, be = 0, bn = 0;
        foreach (var p in pieces)
        {
            if (!p.solved) continue;
            RealXY(p, lat, lon, out double e, out double n);
            double f = BrushFraction(p, e, n);
            if (f < bestF) { bestF = f; piece = p; be = e; bn = n; }
        }
        if (piece == null) return false;
        dir = RealToDir(piece, be, bn);
        return true;
    }

    /// <summary>WGS84 lat/lon → the piece's brush coordinates (SWEREF metres, or warped planet metres).</summary>
    public static void RealXY(Piece p, double lat, double lon, out double e, out double n)
    {
        if (p.projection == 1)
        {
            LatLonToUtm(lat, lon, p.utmZone, p.utmSouth, out double x, out double y);
            Warp(p, x - p.originX, y - p.originY, out e, out n);
        }
        else LatLonToSweref(lat, lon, out e, out n);
    }

    /// <summary>Is a brush coordinate inside the piece's clip outline (always true without one)?</summary>
    public static bool InsideClip(Piece p, double e, double n)
    {
        var c = p.clip;
        if (c == null || c.Count < 3) return true;
        bool inside = false;
        for (int i = 0, j = c.Count - 1; i < c.Count; j = i++)
        {
            double xi = c[i].x, yi = c[i].y, xj = c[j].x, yj = c[j].y;
            if ((yi > n) != (yj > n) && e < (xj - xi) * (n - yi) / (yj - yi) + xi) inside = !inside;
        }
        return inside;
    }

    // ─────────────────────────── lens warp (port of the warp script's forward()) ───────────────────────────

    private static double Smooth(double t) { t = Math.Max(0, Math.Min(1, t)); return t * t * (3 - 2 * t); }
    private static double ISmooth(double t) { t = Math.Max(0, Math.Min(1, t)); return t * t * t - 0.5 * t * t * t * t; }

    private static double RadialG(double r, Lens L, double s)
    {
        double r1 = L.r1, w = L.W;
        if (r <= r1) return r;
        if (r <= r1 + w) { double x = r - r1; return r1 + x - (1 - s) * w * ISmooth(x / w); }
        return r1 + w - 0.5 * (1 - s) * w + s * (r - r1 - w);
    }

    /// <summary>Real metres (relative to the warp origin) → brush/planet metres.</summary>
    public static void Warp(Piece p, double X, double Y, out double FX, out double FY)
    {
        double s = p.warpScale;
        FX = s * X; FY = s * Y;
        var ls = p.lenses;
        if (ls == null) return;
        for (int i = 0; i < ls.Count; i++)
        {
            var L = ls[i];
            double dx = X - L.cx, dy = Y - L.cy;
            double r = Math.Sqrt(dx * dx + dy * dy), rs = Math.Max(r, 1e-6);
            double ux = dx / rs, uy = dy / rs;
            for (int j = 0; j < ls.Count; j++)
            {
                if (j == i) continue;
                var O = ls[j];
                double ox = O.cx - L.cx, oy = O.cy - L.cy, on = Math.Sqrt(ox * ox + oy * oy);
                ox /= on; oy /= on;
                double rin = O.r1 + O.W;
                double d = Math.Sqrt((X - O.cx) * (X - O.cx) + (Y - O.cy) * (Y - O.cy));
                double w = Smooth((2.0 * rin - d) / rin);
                ux += (ox - ux) * w; uy += (oy - uy) * w;
                double nn = Math.Max(Math.Sqrt(ux * ux + uy * uy), 1e-9);
                ux /= nn; uy /= nn;
            }
            double e = RadialG(r, L, s) - s * r;
            FX += e * ux; FY += e * uy;
        }
    }

    public Piece Find(string name) => pieces.Find(p => string.Equals(p.name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Adds / updates pieces from the script's stockholm_georef.json (keeps control points and fits).</summary>
    public int ImportJson(string json)
    {
        var f = JsonUtility.FromJson<JsonFile>(json);
        if (f?.pieces == null) return 0;
        foreach (var src in f.pieces)
        {
            var p = Find(src.name);
            if (p == null) { p = new Piece { name = src.name }; pieces.Add(p); }
            p.centreE = src.centreE; p.centreN = src.centreN; p.brushExtent = src.brushExtent;
            p.brushPixels = src.brushPixels > 1 ? src.brushPixels : 4096;
            p.customSize = src.customSize; p.seaLevel = src.seaLevel;
            p.projection = src.projection; p.utmZone = src.utmZone; p.utmSouth = src.utmSouth;
            p.originX = src.originX; p.originY = src.originY;
            p.warpScale = src.warpScale > 0 ? src.warpScale : 1.0;
            p.lenses = src.lenses ?? new List<Lens>();
            p.clip = src.clip ?? new List<Vector2>();
            if (src.fitSize) p.fitSize = true;
            if (src.stampHeight > 0) p.stampHeight = src.stampHeight;
        }
        return f.pieces.Count;
    }

    // ─────────────────────────── stamp-local geometry ───────────────────────────

    /// <summary>Stamp-local metres (at the sphere's base radius, as the stamp tool works) of a SWEREF point.</summary>
    public Vector2 LocalMetres(Piece p, double e, double n)
    {
        double size = p.customSize * sphereRadius / (sphereRadius + p.seaLevel);    // the tool's StampSize()
        // The tool maps u=0..1 onto pixel centres 0..W-1, which the script placed at (i+0.5)·pix.
        double span = p.brushExtent * (p.brushPixels - 1) / p.brushPixels;
        double k = size / span;
        return new Vector2((float)((e - p.centreE) * k), (float)((n - p.centreN) * k));
    }

    /// <summary>Lambert azimuthal equal-area, same as CubeSphereAuthoring. Canonical frame: X = image
    /// right (east), Y = image up (north), centre = −Z — the stamp tool's frame has right × up = −normal
    /// (seen from outside the planet), so the centre must be −Z for a proper rotation to map it.</summary>
    public Vector3 Lambert(Vector2 local)
    {
        float rho = local.magnitude;
        if (rho < 1e-4f) return Vector3.back;
        float theta = 2f * Mathf.Asin(Mathf.Min(1f, rho / (2f * sphereRadius)));
        float s = Mathf.Sin(theta) / rho;
        return new Vector3(local.x * s, local.y * s, -Mathf.Cos(theta));
    }

    public Vector3 CanonicalDir(Piece p, double e, double n) => Lambert(LocalMetres(p, e, n));

    public Vector3 RealToDir(Piece p, double e, double n) => (p.frame * CanonicalDir(p, e, n)).normalized;

    public bool TryLatLonToDir(string pieceName, double lat, double lon, out Vector3 dir)
    {
        dir = default;
        var p = Find(pieceName);
        if (p == null || !p.solved) return false;
        RealXY(p, lat, lon, out double e, out double n);
        dir = RealToDir(p, e, n);
        return true;
    }

    // ─────────────────────────── fit from control points ───────────────────────────

    /// <summary>Fits the piece's frame (one 3D rotation) to its control points. Needs ≥ 2. With fitSize
    /// and ≥ 3 points, the stamp's size (Custom Size) is fitted too.</summary>
    public bool Solve(Piece p)
    {
        if (p.exact && p.solved) { UpdateResiduals(p); return true; }
        int picked = p.points.FindAll(c => c.dir.sqrMagnitude > 0.5f).Count;
        if (p.fitSize && picked >= 3)
        {
            // Golden-section search on the size; each step refits the rotation.
            double start = p.customSize > 0 ? p.customSize : p.brushExtent;
            double lo = start * 0.6, hi = start * 1.6, g = (Math.Sqrt(5) - 1) / 2;
            double x1 = hi - g * (hi - lo), x2 = lo + g * (hi - lo);
            double f1 = RmsAtSize(p, x1), f2 = RmsAtSize(p, x2);
            for (int it = 0; it < 60 && hi - lo > 0.01; it++)
            {
                if (f1 < f2) { hi = x2; x2 = x1; f2 = f1; x1 = hi - g * (hi - lo); f1 = RmsAtSize(p, x1); }
                else { lo = x1; x1 = x2; f1 = f2; x2 = lo + g * (hi - lo); f2 = RmsAtSize(p, x2); }
            }
            p.customSize = (float)(0.5 * (lo + hi));
        }
        return FitRotation(p);
    }

    private double RmsAtSize(Piece p, double size)
    {
        p.customSize = (float)size;
        FitRotation(p);
        return p.rms;
    }

    private bool FitRotation(Piece p)
    {
        var A = new List<Vector3>();
        var D = new List<Vector3>();
        foreach (var c in p.points)
        {
            if (c.dir.sqrMagnitude < 0.5f) continue;
            RealXY(p, c.lat, c.lon, out double e, out double n);
            A.Add(CanonicalDir(p, e, n));
            D.Add(c.dir.normalized);
        }
        if (A.Count < 2) { p.solved = false; return false; }

        // Initial guess (triad): first point exact, second point's bearing exact.
        Quaternion q = Quaternion.FromToRotation(A[0], D[0]);
        Vector3 d1 = D[0], a2 = q * A[1];
        Vector3 pa = a2 - d1 * Vector3.Dot(a2, d1), pd = D[1] - d1 * Vector3.Dot(D[1], d1);
        q = Quaternion.AngleAxis(Vector3.SignedAngle(pa, pd, d1), d1) * q;

        // Gauss-Newton on a small left rotation ω: minimise Σ|d - Q a|².
        for (int it = 0; it < 20; it++)
        {
            double m00 = 0, m01 = 0, m02 = 0, m11 = 0, m12 = 0, m22 = 0, g0 = 0, g1 = 0, g2 = 0;
            for (int i = 0; i < A.Count; i++)
            {
                Vector3 b = q * A[i], r = D[i] - b, br = Vector3.Cross(b, r);
                m00 += 1 - b.x * b.x; m01 -= b.x * b.y; m02 -= b.x * b.z;
                m11 += 1 - b.y * b.y; m12 -= b.y * b.z; m22 += 1 - b.z * b.z;
                g0 += br.x; g1 += br.y; g2 += br.z;
            }
            if (!Solve3(m00, m01, m02, m11, m12, m22, g0, g1, g2, out Vector3 w)) break;
            float ang = w.magnitude;
            if (ang < 1e-10f) break;
            q = Quaternion.AngleAxis(ang * Mathf.Rad2Deg, w / ang) * q;
        }
        p.frame = q;
        p.solved = true;
        UpdateResiduals(p);
        return true;
    }

    /// <summary>Distance (m at sea level) between each picked spot and where the frame puts its lat/lon.</summary>
    public void UpdateResiduals(Piece p)
    {
        double sum = 0; int k = 0;
        foreach (var c in p.points)
        {
            if (c.dir.sqrMagnitude < 0.5f) { c.residual = 0f; continue; }
            RealXY(p, c.lat, c.lon, out double e, out double n);
            c.residual = Vector3.Angle(RealToDir(p, e, n), c.dir.normalized) * Mathf.Deg2Rad * (sphereRadius + p.seaLevel);
            sum += c.residual * c.residual; k++;
        }
        p.rms = (float)Math.Sqrt(sum / Math.Max(1, k));
    }

    private static bool Solve3(double a, double b, double c, double d, double e, double f,
                               double g0, double g1, double g2, out Vector3 x)
    {
        // symmetric [[a b c][b d e][c e f]]
        double det = a * (d * f - e * e) - b * (b * f - e * c) + c * (b * e - d * c);
        x = default;
        if (Math.Abs(det) < 1e-18) return false;
        double i00 = (d * f - e * e) / det, i01 = (c * e - b * f) / det, i02 = (b * e - c * d) / det;
        double i11 = (a * f - c * c) / det, i12 = (b * c - a * e) / det, i22 = (a * d - b * b) / det;
        x = new Vector3((float)(i00 * g0 + i01 * g1 + i02 * g2),
                        (float)(i01 * g0 + i11 * g1 + i12 * g2),
                        (float)(i02 * g0 + i12 * g1 + i22 * g2));
        return true;
    }

    // ─────────────────────────── WGS84 → SWEREF99 TM / UTM ───────────────────────────

    /// <summary>SWEREF99 TM: GRS80, central meridian 15°E, k0 0.9996, false easting 500 000.</summary>
    public static void LatLonToSweref(double latDeg, double lonDeg, out double easting, out double northing) =>
        TransverseMercator(latDeg, lonDeg, 6378137.0, 1.0 / 298.257222101, 15.0, 0.9996, 500000.0, 0.0, out easting, out northing);

    /// <summary>WGS84 / UTM zone (EPSG 326zz north, 327zz south).</summary>
    public static void LatLonToUtm(double latDeg, double lonDeg, int zone, bool south, out double easting, out double northing) =>
        TransverseMercator(latDeg, lonDeg, 6378137.0, 1.0 / 298.257223563, zone * 6.0 - 183.0, 0.9996, 500000.0, south ? 10000000.0 : 0.0, out easting, out northing);

    /// <summary>Gauss-Krüger (Lantmäteriet's formulas). Matches GDAL/PROJ to the millimetre.</summary>
    public static void TransverseMercator(double latDeg, double lonDeg, double a, double f, double lon0, double k0, double FE, double FN,
                                          out double easting, out double northing)
    {
        double e2 = f * (2 - f), n = f / (2 - f);
        double ar = a / (1 + n) * (1 + n * n / 4 + n * n * n * n / 64);
        double A = e2, B = (5 * e2 * e2 - e2 * e2 * e2) / 6, C = (104 * Math.Pow(e2, 3) - 45 * Math.Pow(e2, 4)) / 120, D = 1237 * Math.Pow(e2, 4) / 1260;
        double b1 = n / 2 - 2 * n * n / 3 + 5 * Math.Pow(n, 3) / 16 + 41 * Math.Pow(n, 4) / 180;
        double b2 = 13 * n * n / 48 - 3 * Math.Pow(n, 3) / 5 + 557 * Math.Pow(n, 4) / 1440;
        double b3 = 61 * Math.Pow(n, 3) / 240 - 103 * Math.Pow(n, 4) / 140;
        double b4 = 49561 * Math.Pow(n, 4) / 161280;
        double phi = latDeg * Math.PI / 180, dl = (lonDeg - lon0) * Math.PI / 180, s = Math.Sin(phi);
        double ps = phi - s * Math.Cos(phi) * (A + B * s * s + C * Math.Pow(s, 4) + D * Math.Pow(s, 6));
        double xi = Math.Atan(Math.Tan(ps) / Math.Cos(dl));
        double eta = Atanh(Math.Cos(ps) * Math.Sin(dl));
        northing = k0 * ar * (xi + b1 * Math.Sin(2 * xi) * Math.Cosh(2 * eta) + b2 * Math.Sin(4 * xi) * Math.Cosh(4 * eta)
                              + b3 * Math.Sin(6 * xi) * Math.Cosh(6 * eta) + b4 * Math.Sin(8 * xi) * Math.Cosh(8 * eta)) + FN;
        easting = k0 * ar * (eta + b1 * Math.Cos(2 * xi) * Math.Sinh(2 * eta) + b2 * Math.Cos(4 * xi) * Math.Sinh(4 * eta)
                             + b3 * Math.Cos(6 * xi) * Math.Sinh(6 * eta) + b4 * Math.Cos(8 * xi) * Math.Sinh(8 * eta)) + FE;
    }

    private static double Atanh(double x) => 0.5 * Math.Log((1 + x) / (1 - x));

    /// <summary>Parses "59.3247, 18.0706" (Google Maps right-click copy) or "59.3247 18.0706".</summary>
    public static bool TryParseLatLon(string s, out double lat, out double lon)
    {
        lat = lon = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var parts = s.Replace(';', ',').Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        return double.TryParse(parts[0], System.Globalization.NumberStyles.Float, ci, out lat)
            && double.TryParse(parts[1], System.Globalization.NumberStyles.Float, ci, out lon)
            && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180;
    }
}
