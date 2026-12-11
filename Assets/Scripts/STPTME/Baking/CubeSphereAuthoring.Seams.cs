#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Cross-edge smoothing and seam repair, in sphere space (so they work over face seams and
/// cube corners exactly like the cross-edge stamp):
///
///   SmoothAtDir   one smoothing dab: heights around the brush are resampled on the planet
///                 surface (from whichever faces they're on), blurred, and written back to every
///                 terrain under the brush — both sides of a seam get the same blurred value.
///   CheckSeam     height difference between the two sides of a seam (max / mean, metres).
///   MatchSeam     makes the two sides equal (average, or copy one onto the other) and fades
///                 the correction over a band so no step appears next to the seam.
///
/// Heights are metres above each terrain's base (height01 × Terrain Height), the same
/// convention as the stamp.
/// </summary>
public partial class CubeSphereAuthoring
{
    public enum SeamMatchMode { Average, KeepSideA, KeepSideB }

    public struct SeamReport
    {
        public float maxDiff, meanDiff;
        public float worstT;          // where along side A the worst difference is (0..1)
        public int samples;
    }

    public IReadOnlyList<CubeSphereAtlas.Seam> Seams => EnsureAtlas() ? _seams : null;
    public static string SeamName(int index) => SeamLetter(index);
    public static string SideLabel(int side) => SideName(side);

    // ─────────────────────────── shared helpers ───────────────────────────

    /// <summary>Height (m above terrain base) at a flat point on face f; NaN if no terrain there.</summary>
    private float HeightAtFlat(int f, float x, float z)
    {
        var t = _atlas.TerrainAt(f, x, z);
        if (t == null) return float.NaN;
        Vector3 p = t.GetPosition(), s = t.terrainData.size;
        return t.terrainData.GetInterpolatedHeight(Mathf.Clamp01((x - p.x) / s.x), Mathf.Clamp01((z - p.z) / s.z));
    }

    /// <summary>Height at a sphere direction, read from the face the direction belongs to.</summary>
    private float HeightAtDir(Vector3 d)
    {
        if (!_atlas.DirToFlat(d, out int f, out Vector2 xz)) return float.NaN;
        return HeightAtFlat(f, xz.x, xz.y);
    }

    private float MinPixelSpacing()
    {
        float best = float.MaxValue;
        for (int f = 0; f < 6; f++)
        {
            ref var fc = ref _atlas.faces[f];
            if (!fc.valid) continue;
            var td = fc.terrains[0].terrainData;
            best = Mathf.Min(best, td.size.x / (td.heightmapResolution - 1));
        }
        return best < float.MaxValue ? best : 1f;
    }

    // ─────────────────────────── cross-edge smoothing ───────────────────────────

    /// <summary>One smoothing dab centred on direction n. radius = brush radius (m), blur = smoothing
    /// distance (m), strength 0..1. strokeTerrains collects the terrains changed during the current
    /// stroke (for undo and the final SyncHeightmap). Returns false if nothing was touched.</summary>
    public bool SmoothAtDir(Vector3 n, float radius, float blur, float strength, HashSet<Terrain> strokeTerrains)
    {
        if (!EnsureAtlas() || radius <= 0f || strength <= 0f) return false;
        StampFrame(n, 0f, out Vector3 t1, out Vector3 t2);

        // 1. Resample heights on a regular grid in the brush's local (planet) metres.
        float g = Mathf.Max(MinPixelSpacing(), radius / 120f);         // grid step
        blur = Mathf.Max(blur, g);
        float half = radius + 2f * blur;
        g = Mathf.Max(g, 2f * half / 400f);                             // never more than ~400² samples
        int N = Mathf.CeilToInt(2f * half / g) + 1;
        var H = new float[N, N];
        var W = new float[N, N];
        for (int j = 0; j < N; j++)
            for (int i = 0; i < N; i++)
            {
                float x = -half + i * g, y = -half + j * g;
                float h = HeightAtDir(StampLocalToDir(n, t1, t2, x, y));
                bool ok = !float.IsNaN(h);
                H[j, i] = ok ? h : 0f;
                W[j, i] = ok ? 1f : 0f;
            }

        // 2. Blur (3 box passes ≈ gaussian), weighted so missing samples don't drag heights down.
        int r = Mathf.Max(1, Mathf.RoundToInt(blur / g * 0.6f));
        for (int pass = 0; pass < 3; pass++)
        {
            BoxBlur(H, r, true); BoxBlur(W, r, true);
            BoxBlur(H, r, false); BoxBlur(W, r, false);
        }

        // 3. Write back to every terrain pixel inside the brush.
        bool any = false;
        foreach (var c in StampCandidates(n, 2f * radius / 1.4143f))
        {
            var terrain = c.t;
            var td = terrain.terrainData;
            int res = td.heightmapResolution;
            CoarseToPixels(c.gx0, c.gz0, c.gx1, c.gz1, res, res - 1, out int x0, out int y0, out int w, out int h);
            if (w <= 0 || h <= 0) continue;

            if (!strokeTerrains.Contains(terrain))
            {
                Undo.RegisterCompleteObjectUndo(td, "Cross-Edge Smooth");
                strokeTerrains.Add(terrain);
            }

            Vector3 tp = terrain.GetPosition();
            float sizeY = td.size.y;
            float pxX = td.size.x / (res - 1), pxZ = td.size.z / (res - 1);
            float[,] heights = td.GetHeights(x0, y0, w, h);
            bool changed = false;
            for (int y = 0; y < h; y++)
            {
                float wz = tp.z + (y0 + y) * pxZ;
                for (int x = 0; x < w; x++)
                {
                    float wx = tp.x + (x0 + x) * pxX;
                    Vector2 local = DirToStampLocal(_atlas.FlatToDir(c.face, wx, wz), n, t1, t2);
                    float dist = local.magnitude;
                    if (dist >= radius) continue;
                    float q = 1f - (dist / radius) * (dist / radius);
                    float wgt = q * q * strength;                      // smooth falloff to the rim
                    float fi = (local.x + half) / g, fj = (local.y + half) / g;
                    float hb = Bilinear(H, fi, fj), wb = Bilinear(W, fi, fj);
                    if (wb < 1e-3f) continue;
                    float target = hb / wb;
                    float cur = heights[y, x] * sizeY;
                    heights[y, x] = Mathf.Clamp01(Mathf.Lerp(cur, target, wgt) / sizeY);
                    changed = true;
                }
            }
            if (!changed) continue;
            td.SetHeightsDelayLOD(x0, y0, heights);
            EditorUtility.SetDirty(td);
            any = true;
        }
        return any;
    }

    private static void BoxBlur(float[,] a, int r, bool horizontal)
    {
        int ny = a.GetLength(0), nx = a.GetLength(1);
        int n = horizontal ? nx : ny, lines = horizontal ? ny : nx;
        var line = new float[n];
        var prefix = new double[n + 1];
        for (int l = 0; l < lines; l++)
        {
            for (int k = 0; k < n; k++) line[k] = horizontal ? a[l, k] : a[k, l];
            prefix[0] = 0;
            for (int k = 0; k < n; k++) prefix[k + 1] = prefix[k] + line[k];
            for (int k = 0; k < n; k++)
            {
                int lo = Mathf.Max(0, k - r), hi = Mathf.Min(n - 1, k + r);
                float v = (float)((prefix[hi + 1] - prefix[lo]) / (2 * r + 1));   // edges fade (W fades too)
                if (horizontal) a[l, k] = v; else a[k, l] = v;
            }
        }
    }

    private static float Bilinear(float[,] a, float fx, float fy)
    {
        int ny = a.GetLength(0), nx = a.GetLength(1);
        fx = Mathf.Clamp(fx, 0f, nx - 1.001f);
        fy = Mathf.Clamp(fy, 0f, ny - 1.001f);
        int x0 = (int)fx, y0 = (int)fy;
        float tx = fx - x0, ty = fy - y0;
        float p = Mathf.Lerp(a[y0, x0], a[y0, x0 + 1], tx);
        float q = Mathf.Lerp(a[y0 + 1, x0], a[y0 + 1, x0 + 1], tx);
        return Mathf.Lerp(p, q, ty);
    }

    /// <summary>Finishes a stroke: rebuilds LOD / collision of the changed terrains.</summary>
    public static void FinishStroke(HashSet<Terrain> strokeTerrains)
    {
        foreach (var t in strokeTerrains)
            if (t != null) t.terrainData.SyncHeightmap();
        strokeTerrains.Clear();
    }

    // ─────────────────────────── seam check / match ───────────────────────────

    private int SideSamples(int f) => Mathf.Clamp(Mathf.CeilToInt(_atlas.faces[f].span / MinPixelSpacing()) + 1, 16, 20000);

    /// <summary>Height difference across a seam, sampled at every heightmap pixel along it.</summary>
    public bool CheckSeam(int index, out SeamReport report)
    {
        report = default;
        if (!EnsureAtlas() || index < 0 || index >= _seams.Count) return false;
        var s = _seams[index];
        int n = SideSamples(s.faceA);
        double sum = 0; int k = 0;
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)(n - 1);
            Vector2 a = _atlas.SidePoint(s.faceA, s.sideA, t);
            Vector2 b = _atlas.SidePoint(s.faceB, s.sideB, s.reversed ? 1f - t : t);
            float ha = HeightAtFlat(s.faceA, a.x, a.y), hb = HeightAtFlat(s.faceB, b.x, b.y);
            if (float.IsNaN(ha) || float.IsNaN(hb)) continue;
            float d = Mathf.Abs(ha - hb);
            if (d > report.maxDiff) { report.maxDiff = d; report.worstT = t; }
            sum += d; k++;
        }
        report.samples = k;
        report.meanDiff = k > 0 ? (float)(sum / k) : 0f;
        return k > 0;
    }

    /// <summary>Flat point on face A's side for a seam parameter t (for framing the worst spot).</summary>
    public Vector3 SeamPointFlat(int index, float t)
    {
        if (!EnsureAtlas() || index < 0 || index >= _seams.Count) return Vector3.zero;
        var s = _seams[index];
        Vector2 a = _atlas.SidePoint(s.faceA, s.sideA, t);
        return new Vector3(a.x, _atlas.SurfaceY(s.faceA, a.x, a.y), a.y);
    }

    /// <summary>Makes both sides of a seam equal. The correction is full at the seam and fades to
    /// nothing 'band' metres in on each side (0 = only the seam pixels). Returns terrains changed,
    /// or -1 if cancelled.</summary>
    public int MatchSeam(int index, SeamMatchMode mode, float band)
    {
        if (!EnsureAtlas() || index < 0 || index >= _seams.Count) return 0;
        var s = _seams[index];
        int n = SideSamples(s.faceA);

        // Corrections along side A's parameter t.
        var dA = new float[n];
        var dB = new float[n];
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)(n - 1);
            Vector2 a = _atlas.SidePoint(s.faceA, s.sideA, t);
            Vector2 b = _atlas.SidePoint(s.faceB, s.sideB, s.reversed ? 1f - t : t);
            float ha = HeightAtFlat(s.faceA, a.x, a.y), hb = HeightAtFlat(s.faceB, b.x, b.y);
            if (float.IsNaN(ha) || float.IsNaN(hb)) continue;
            float target = mode == SeamMatchMode.KeepSideA ? ha : mode == SeamMatchMode.KeepSideB ? hb : 0.5f * (ha + hb);
            dA[i] = target - ha;
            dB[i] = target - hb;
        }

        var jobs = new List<(Terrain t, int face, int side, bool flip, float[] d)>();
        CollectBandTerrains(s.faceA, s.sideA, band, false, dA, jobs);
        CollectBandTerrains(s.faceB, s.sideB, band, s.reversed, dB, jobs);
        if (jobs.Count == 0) return 0;

        var tds = new List<Object>();
        foreach (var j in jobs) if (!tds.Contains(j.t.terrainData)) tds.Add(j.t.terrainData);
        if (!ConfirmBigStamp(tds.Count, "seam match")) return -1;
        if (tds.Count <= MaxUndoTerrains) Undo.RegisterCompleteObjectUndo(tds.ToArray(), "Match seam " + SeamLetter(index));

        var changed = new HashSet<Terrain>();
        foreach (var j in jobs)
            if (ApplySideCorrection(j.t, j.face, j.side, j.flip, j.d, band)) changed.Add(j.t);
        foreach (var t in changed) { t.terrainData.SyncHeightmap(); EditorUtility.SetDirty(t.terrainData); }
        return changed.Count;
    }

    /// <summary>Terrains of face f within 'band' metres (at least one pixel) of side 'side'.</summary>
    private void CollectBandTerrains(int f, int side, float band, bool flip, float[] d, List<(Terrain, int, int, bool, float[])> jobs)
    {
        ref var fc = ref _atlas.faces[f];
        float reach = Mathf.Max(band, MinPixelSpacing() * 1.5f);
        foreach (var t in fc.terrains)
        {
            Vector3 p = t.GetPosition(), sz = t.terrainData.size;
            float dist = side switch
            {
                0 => p.z - fc.minZ,                              // south: distance of the tile's near edge
                1 => (fc.minX + fc.span) - (p.x + sz.x),         // east
                2 => (fc.minZ + fc.span) - (p.z + sz.z),         // north
                _ => p.x - fc.minX,                              // west
            };
            if (dist <= reach) jobs.Add((t, f, side, flip, d));
        }
    }

    /// <summary>Adds the side's correction to one terrain, fading over 'band' metres inward.
    /// d is indexed by side A's t; flip = this side runs against A (t_here = 1 - t_A).</summary>
    private bool ApplySideCorrection(Terrain terrain, int f, int side, bool flip, float[] d, float band)
    {
        ref var fc = ref _atlas.faces[f];
        var td = terrain.terrainData;
        int res = td.heightmapResolution;
        Vector3 p = terrain.GetPosition(), sz = td.size;
        float px = sz.x / (res - 1), pz = sz.z / (res - 1);
        float reach = Mathf.Max(band, 0.5f * Mathf.Min(px, pz));
        float x1 = fc.minX + fc.span, z1 = fc.minZ + fc.span;

        // Pixel rectangle inside the band.
        int ix0 = 0, ix1 = res - 1, iz0 = 0, iz1 = res - 1;
        switch (side)
        {
            case 0: iz1 = Mathf.Min(res - 1, Mathf.CeilToInt((fc.minZ + reach - p.z) / pz)); break;
            case 1: ix0 = Mathf.Max(0, Mathf.FloorToInt((x1 - reach - p.x) / px)); break;
            case 2: iz0 = Mathf.Max(0, Mathf.FloorToInt((z1 - reach - p.z) / pz)); break;
            default: ix1 = Mathf.Min(res - 1, Mathf.CeilToInt((fc.minX + reach - p.x) / px)); break;
        }
        if (ix1 < ix0 || iz1 < iz0) return false;
        int w = ix1 - ix0 + 1, h = iz1 - iz0 + 1;
        float[,] heights = td.GetHeights(ix0, iz0, w, h);
        float sizeY = sz.y;
        int n = d.Length;
        bool changed = false;
        for (int y = 0; y < h; y++)
        {
            float wz = p.z + (iz0 + y) * pz;
            for (int x = 0; x < w; x++)
            {
                float wx = p.x + (ix0 + x) * px;
                float t, dist;
                switch (side)
                {
                    case 0: t = (wx - fc.minX) / fc.span; dist = wz - fc.minZ; break;
                    case 1: t = (wz - fc.minZ) / fc.span; dist = x1 - wx; break;
                    case 2: t = (x1 - wx) / fc.span; dist = z1 - wz; break;
                    default: t = (z1 - wz) / fc.span; dist = wx - fc.minX; break;
                }
                if (dist > reach || dist < -0.01f) continue;
                float fade = band > 0f ? 1f - Mathf.SmoothStep(0f, 1f, dist / band) : 1f;
                if (fade <= 0f) continue;
                float tA = Mathf.Clamp01(flip ? 1f - t : t) * (n - 1);
                int i0 = Mathf.Min((int)tA, n - 2);
                float corr = Mathf.Lerp(d[i0], d[i0 + 1], tA - i0) * fade;
                if (Mathf.Abs(corr) < 1e-5f) continue;
                heights[y, x] = Mathf.Clamp01(heights[y, x] + corr / sizeY);
                changed = true;
            }
        }
        if (changed) td.SetHeightsDelayLOD(ix0, iz0, heights);
        return changed;
    }
}
#endif
