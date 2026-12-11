using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Links real-world coordinates to stamped 1:1 terrain pieces (Stockholm). Each piece is a
/// heightmap brush cut from SWEREF99 TM (EPSG:3006) data, stamped with the Cross-Edge Stamp
/// tool: brush pixel → stamp-local metres → Lambert azimuthal equal-area around the stamp
/// centre → sphere direction. The only unknowns are the stamp centre and rotation; they are
/// stored as one rotation ('frame') fitted from control points (real lat/lon ↔ picked spot).
///
///   RealToDir(piece, E, N)        SWEREF metres → sphere direction
///   LatLonToSweref(lat, lon)      WGS84 (Google Maps / OSM) → SWEREF99 TM
///   TryLatLonToDir(name, lat, lon, out dir)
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

        public List<ControlPoint> points = new List<ControlPoint>();
        public bool solved;
        [Tooltip("Placement recorded by the stamp tool itself (exact). Control points then only verify it.")]
        public bool exact;
        [Tooltip("Rotation taking stamp-local axes (X east, Y north, −Z up) to the planet.")]
        public Quaternion frame = Quaternion.identity;
        public float rms;
    }

    [Serializable] private class JsonFile { public string crs; public List<Piece> pieces; }

    public float sphereRadius = 7162f;
    public List<Piece> pieces = new List<Piece>();

    /// <summary>How far a SWEREF point is from a piece's brush centre, as a fraction of the half-width
    /// (&lt; 1 = inside its square).</summary>
    public static double BrushFraction(Piece p, double e, double n) =>
        Math.Max(Math.Abs(e - p.centreE), Math.Abs(n - p.centreN)) / (p.brushExtent * 0.5);

    /// <summary>The placed piece whose brush contains the point most centrally (null if none does).</summary>
    public Piece BestPieceFor(double e, double n)
    {
        Piece best = null; double bestF = 1.0;
        foreach (var p in pieces)
        {
            if (!p.solved) continue;
            double f = BrushFraction(p, e, n);
            if (f < bestF) { bestF = f; best = p; }
        }
        return best;
    }

    /// <summary>Lat/lon → planet direction using the right piece automatically.</summary>
    public bool TryLatLonToDir(double lat, double lon, out Vector3 dir, out Piece piece)
    {
        dir = default;
        LatLonToSweref(lat, lon, out double e, out double n);
        piece = BestPieceFor(e, n);
        if (piece == null) return false;
        dir = RealToDir(piece, e, n);
        return true;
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
        LatLonToSweref(lat, lon, out double e, out double n);
        dir = RealToDir(p, e, n);
        return true;
    }

    // ─────────────────────────── fit from control points ───────────────────────────

    /// <summary>Fits the piece's frame (one 3D rotation) to its control points. Needs ≥ 2.</summary>
    public bool Solve(Piece p)
    {
        if (p.exact && p.solved) { UpdateResiduals(p); return true; }
        var A = new List<Vector3>();
        var D = new List<Vector3>();
        foreach (var c in p.points)
        {
            if (c.dir.sqrMagnitude < 0.5f) continue;
            LatLonToSweref(c.lat, c.lon, out double e, out double n);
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
            LatLonToSweref(c.lat, c.lon, out double e, out double n);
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

    // ─────────────────────────── WGS84 → SWEREF99 TM ───────────────────────────

    /// <summary>Gauss-Krüger (Lantmäteriet's formulas), GRS80, central meridian 15°E, k0 0.9996,
    /// false easting 500 000. Matches GDAL/PROJ to the millimetre.</summary>
    public static void LatLonToSweref(double latDeg, double lonDeg, out double easting, out double northing)
    {
        const double a = 6378137.0, f = 1.0 / 298.257222101, lon0 = 15.0, k0 = 0.9996, FE = 500000.0;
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
                              + b3 * Math.Sin(6 * xi) * Math.Cosh(6 * eta) + b4 * Math.Sin(8 * xi) * Math.Cosh(8 * eta));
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
