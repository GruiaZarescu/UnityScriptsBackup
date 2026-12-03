# ─────────────────────────────────────────────────────────────────────────────
#  Pig Island lens warp
#
#  Turns the real Lefkada DEM into a brush heightmap where the named 1:1 areas keep
#  their real size and the rest of the island is scaled down so the whole island hits
#  TARGET_KM2 of planet land. Between them a smooth ring ramps the scale, and the rest
#  of the island is pushed aside to make room, so coastlines, ridges and valleys stay
#  continuous. Each 1:1 area is kept exactly 1:1 (no stretch from the other area's push).
#
#  Run it in QGIS: Plugins → Python Console → (Show Editor) or type:
#      exec(open(r"D:\path\to\pig_island_warp.py", encoding="utf-8").read())
#
#  Outputs (in FOLDER):
#      pig_island_height.png   16-bit heightmap brush (ocean floor = black, peak = white)
#      pig_island_land.png     8-bit land mask brush (land = white) for the texture sketch
#      pig_island_report.txt   brush size, stamp height, areas
# ─────────────────────────────────────────────────────────────────────────────
import os, math
import numpy as np

# ───────── settings ─────────
FOLDER          = r"D:\GIS\Lefkada"       # folder holding the two files below; outputs go here too
DEM_FILE        = "lefkada_utm10.tif"
AREAS_FILE      = "lefkada_areas.gpkg"
AREAS_LAYER     = "areas"
ISLAND_NAME     = "island"                # this polygon = what counts as Lefkada; every other NAMED polygon is a 1:1 area
TARGET_KM2      = 90.0                    # planet land area of the whole island, 1:1 areas included
VERTICAL        = 1.0                     # height multiplier, applied everywhere (1 = real heights)
TRANSITION      = 0.6                     # width of the 1:1 → scaled ramp, as a fraction of each area's radius
TRANSITION_MIN  = 500.0                   # ... but at least this many real metres
SEA_DEPTH       = 1000.0                  # sea level above the ocean floor the stamp starts from (m)
SHELF_WIDTH     = 1500.0                  # planet metres for the seabed to slope from the coast down to the floor
COAST_HEIGHT    = 0.3                     # DEM height (m) treated as the waterline
OUT_SIZE        = 4096                    # output brush resolution (square)
FLAT_PER_PLANET = 1.0 / 0.895             # flat (Unity) metres per planet metre near a face centre at sea level
OUT_PREFIX      = "pig_island"


def log(*a):
    print("[PigWarp]", *a)


# ───────── lens maths (source metres → output/planet metres) ─────────

def smooth(t):
    t = np.clip(t, 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def ismooth(t):
    """Integral of smooth() from 0 to t (t clipped to [0, 1])."""
    t = np.clip(t, 0.0, 1.0)
    return t ** 3 - 0.5 * t ** 4


def radial_g(r, L, s):
    """Output distance from the area's centre for a point r real metres away:
    slope 1 inside r1, easing to slope s across the transition, slope s beyond."""
    r1, w = L["r1"], L["W"]
    x = r - r1
    g_tr = r1 + x - (1.0 - s) * w * ismooth(x / w)
    g_out = r1 + w - 0.5 * (1.0 - s) * w + s * (r - r1 - w)
    return np.where(r <= r1, r, np.where(r <= r1 + w, g_tr, g_out))


def forward(X, Y, s, lenses):
    """Real (source) metres → output metres. Base scale s plus one radial 'push' per 1:1
    area. Near another area the push direction is frozen to a constant, so that area is
    only translated (stays exactly 1:1)."""
    FX = s * X
    FY = s * Y
    for i, L in enumerate(lenses):
        dx = X - L["cx"]
        dy = Y - L["cy"]
        r = np.hypot(dx, dy)
        rs = np.maximum(r, 1e-6)
        ux = dx / rs
        uy = dy / rs
        for j, O in enumerate(lenses):
            if j == i:
                continue
            ox, oy = O["cx"] - L["cx"], O["cy"] - L["cy"]
            on = math.hypot(ox, oy)
            ox, oy = ox / on, oy / on
            rin = O["r1"] + O["W"]
            d = np.hypot(X - O["cx"], Y - O["cy"])
            w = smooth((2.0 * rin - d) / rin)          # 1 inside O's zone, 0 beyond twice that
            ux = ux + (ox - ux) * w
            uy = uy + (oy - uy) * w
            n = np.maximum(np.hypot(ux, uy), 1e-9)
            ux = ux / n
            uy = uy / n
        e = radial_g(r, L, s) - s * r
        FX = FX + e * ux
        FY = FY + e * uy
    return FX, FY


def land_area_km2(s, LX, LY, cell_m2, lenses):
    """Output (planet) area of the land samples: Σ |det J| × cell area."""
    h = 1.0
    fx, fy = forward(LX, LY, s, lenses)
    ax, ay = forward(LX + h, LY, s, lenses)
    bx, by = forward(LX, LY + h, s, lenses)
    det = ((ax - fx) * (by - fy) - (ay - fy) * (bx - fx)) / (h * h)
    return float(np.sum(np.abs(det))) * cell_m2 / 1e6, float(det.min())


def solve_scale(LX, LY, cell_m2, lenses, target):
    lo, hi = 0.05, 1.0
    a_hi, _ = land_area_km2(hi, LX, LY, cell_m2, lenses)
    if a_hi < target:
        log(f"WARNING: even at scale 1.0 the island is only {a_hi:.1f} km² — using 1.0.")
        return 1.0
    for _ in range(40):
        mid = 0.5 * (lo + hi)
        a, _ = land_area_km2(mid, LX, LY, cell_m2, lenses)
        if a < target:
            lo = mid
        else:
            hi = mid
    return 0.5 * (lo + hi)


def inverse(PX, PY, s, lenses, iters=60):
    """Output metres → real metres, by damped Newton on the forward map."""
    X = PX / s
    Y = PY / s
    h = 0.5
    for _ in range(iters):
        fx, fy = forward(X, Y, s, lenses)
        rx = fx - PX
        ry = fy - PY
        ax, ay = forward(X + h, Y, s, lenses)
        bx, by = forward(X, Y + h, s, lenses)
        j11, j21 = (ax - fx) / h, (ay - fy) / h
        j12, j22 = (bx - fx) / h, (by - fy) / h
        det = j11 * j22 - j12 * j21
        det = np.where(np.abs(det) < 1e-9, 1e-9, det)
        dX = (j22 * rx - j12 * ry) / det
        dY = (-j21 * rx + j11 * ry) / det
        step = np.hypot(dX, dY)
        k = np.minimum(1.0, 2000.0 / np.maximum(step, 1e-9))
        X = X - dX * k
        Y = Y - dY * k
    fx, fy = forward(X, Y, s, lenses)
    return X, Y, float(np.max(np.hypot(fx - PX, fy - PY)))


# ───────── raster helpers ─────────

def bilinear(img, row, col, outside=0.0):
    h, w = img.shape
    valid = (row >= 0) & (row <= h - 1) & (col >= 0) & (col <= w - 1)
    r = np.clip(row, 0, h - 1.001)
    c = np.clip(col, 0, w - 1.001)
    r0 = r.astype(np.int64)
    c0 = c.astype(np.int64)
    fr = (r - r0).astype(np.float32)
    fc = (c - c0).astype(np.float32)
    v = (img[r0, c0] * (1 - fr) * (1 - fc) + img[r0, c0 + 1] * (1 - fr) * fc +
         img[r0 + 1, c0] * fr * (1 - fc) + img[r0 + 1, c0 + 1] * fr * fc)
    return np.where(valid, v, outside).astype(np.float32)


def box_blur(a, r, axis):
    if r < 1:
        return a
    pad = [(0, 0), (0, 0)]
    pad[axis] = (r + 1, r)
    c = np.cumsum(np.pad(a, pad), axis=axis, dtype=np.float64)
    n = a.shape[axis]
    if axis == 0:
        out = c[2 * r + 1:2 * r + 1 + n] - c[0:n]
    else:
        out = c[:, 2 * r + 1:2 * r + 1 + n] - c[:, 0:n]
    return (out / (2 * r + 1)).astype(np.float32)


def gaussian_ish(a, sigma_px):
    r = max(1, int(round(sigma_px)))
    for _ in range(3):
        a = box_blur(a, r, 0)
        a = box_blur(a, r, 1)
    return a


def all_points(g):
    if g.GetGeometryCount() == 0:
        return [(g.GetX(i), g.GetY(i)) for i in range(g.GetPointCount())]
    out = []
    for i in range(g.GetGeometryCount()):
        out.extend(all_points(g.GetGeometryRef(i)))
    return out


# ───────── main ─────────

def main():
    from osgeo import gdal, ogr

    ds = gdal.Open(os.path.join(FOLDER, DEM_FILE))
    if ds is None:
        raise RuntimeError(f"Can't open {DEM_FILE} in {FOLDER}")
    gt = ds.GetGeoTransform()
    band = ds.GetRasterBand(1)
    dem = band.ReadAsArray().astype(np.float32)
    nd = band.GetNoDataValue()
    if nd is not None:
        dem[dem == nd] = 0.0
    H, W = dem.shape
    px, py = gt[1], -gt[5]
    log(f"DEM {W}×{H} px at {px:.1f} m, heights {dem.min():.1f}…{dem.max():.1f} m")

    vds = ogr.Open(os.path.join(FOLDER, AREAS_FILE))
    if vds is None:
        raise RuntimeError(f"Can't open {AREAS_FILE} in {FOLDER}")
    lyr = vds.GetLayerByName(AREAS_LAYER) or vds.GetLayer(0)

    mem = gdal.GetDriverByName("MEM").Create("", W, H, 1, gdal.GDT_Byte)
    mem.SetGeoTransform(gt)
    mem.SetProjection(ds.GetProjection())
    lyr.SetAttributeFilter(f"name = '{ISLAND_NAME}'")
    if lyr.GetFeatureCount() == 0:
        raise RuntimeError(f"No polygon named '{ISLAND_NAME}' in {AREAS_FILE}")
    island_geom = None
    for f in lyr:
        island_geom = f.GetGeometryRef().Clone()
    lyr.ResetReading()
    gdal.RasterizeLayer(mem, [1], lyr, burn_values=[1])
    mask = mem.GetRasterBand(1).ReadAsArray().astype(np.float32)
    lyr.SetAttributeFilter(None)
    lyr.ResetReading()

    c = island_geom.Centroid()
    ox, oy = c.GetX(), c.GetY()           # local origin: island centroid

    lenses = []
    for f in lyr:
        name = f.GetField("name")
        if not name or name == ISLAND_NAME:
            continue
        g = f.GetGeometryRef()
        cc = g.Centroid()
        cx, cy = cc.GetX() - ox, cc.GetY() - oy
        r1 = max(math.hypot(x - ox - cx, y - oy - cy) for x, y in all_points(g))
        lenses.append(dict(name=name, cx=cx, cy=cy, r1=r1,
                           W=max(TRANSITION_MIN, TRANSITION * r1),
                           area=g.GetArea() / 1e6))
    for L in lenses:
        log(f"1:1 area '{L['name']}': {L['area']:.2f} km², radius {L['r1']:.0f} m, transition {L['W']:.0f} m")
    for i, L in enumerate(lenses):
        for j, O in enumerate(lenses):
            if i == j:
                continue
            d = math.hypot(L["cx"] - O["cx"], L["cy"] - O["cy"])
            if d - (O["r1"] + O["W"]) < L["r1"] + L["W"]:
                log(f"WARNING: '{L['name']}' and '{O['name']}' are close ({d:.0f} m apart) — "
                    f"'{O['name']}' may not stay exactly 1:1. Lower TRANSITION or shrink the polygons.")

    # Land samples (every 2nd pixel) for the area solve.
    step = 2
    land_src = (mask > 0.5) & (dem > COAST_HEIGHT)
    rr, cc_ = np.nonzero(land_src[::step, ::step])
    LX = gt[0] + (cc_ * step + 0.5) * px - ox
    LY = gt[3] - (rr * step + 0.5) * py - oy
    cell = (px * step) * (py * step)
    real_km2 = LX.size * cell / 1e6
    log(f"Real land area inside '{ISLAND_NAME}': {real_km2:.1f} km²")

    s = solve_scale(LX, LY, cell, lenses, TARGET_KM2)
    area, det_min = land_area_km2(s, LX, LY, cell, lenses)
    log(f"Base scale {s:.4f} (linear) → {area:.1f} km² of planet land")
    if det_min <= 0:
        log("WARNING: the warp folds over somewhere — lower TRANSITION or move the 1:1 areas apart.")

    # Output frame: bounding box of the warped land + shelf margin, square.
    FX, FY = forward(LX, LY, s, lenses)
    margin = SHELF_WIDTH * 1.3
    x0, x1 = FX.min() - margin, FX.max() + margin
    y0, y1 = FY.min() - margin, FY.max() + margin
    ext = max(x1 - x0, y1 - y0)
    cxo, cyo = 0.5 * (x0 + x1), 0.5 * (y0 + y1)
    x0, y1 = cxo - ext / 2, cyo + ext / 2
    pix = ext / OUT_SIZE
    log(f"Output {ext:.0f} m square (planet metres), {pix:.2f} m per pixel")

    # Inverse map on a coarse grid, then bilinear-upsampled per row chunk.
    N = 257
    gx = x0 + (np.arange(N) / (N - 1)) * ext
    gy = y1 - (np.arange(N) / (N - 1)) * ext
    PX, PY = np.meshgrid(gx, gy)
    SX, SY, resid = inverse(PX, PY, s, lenses)
    log(f"Inverse warp residual {resid:.3f} m")

    maskf = mask.astype(np.float32)
    height = np.zeros((OUT_SIZE, OUT_SIZE), np.float32)
    land = np.zeros((OUT_SIZE, OUT_SIZE), bool)
    u = (np.arange(OUT_SIZE) + 0.5) / OUT_SIZE * (N - 1)
    i0 = np.minimum(u.astype(np.int64), N - 2)
    f = (u - i0).astype(np.float64)
    CH = 256
    for r0 in range(0, OUT_SIZE, CH):
        rs = slice(r0, min(r0 + CH, OUT_SIZE))
        ri, rf = i0[rs], f[rs][:, None]
        def up(A):
            a = A[ri][:, i0] * (1 - f) + A[ri][:, i0 + 1] * f
            b = A[ri + 1][:, i0] * (1 - f) + A[ri + 1][:, i0 + 1] * f
            return a * (1 - rf) + b * rf
        sx = up(SX) + ox
        sy = up(SY) + oy
        col = (sx - gt[0]) / px - 0.5
        row = (gt[3] - sy) / py - 0.5
        hgt = bilinear(dem, row, col)
        m = bilinear(maskf, row, col)
        lnd = (m > 0.5) & (hgt > COAST_HEIGHT)
        land[rs] = lnd
        height[rs] = np.where(lnd, np.maximum(hgt, 0.0) * VERTICAL, 0.0)

    # Seabed: slopes from the coast down to the ocean floor over SHELF_WIDTH.
    b = gaussian_ish(land.astype(np.float32), (SHELF_WIDTH / 2.0) / pix)
    coast = smooth(np.clip(2.0 * b, 0.0, 1.0))
    elev = np.where(land, height, -SEA_DEPTH * (1.0 - coast))
    top = float(height.max())
    rng = SEA_DEPTH + top
    v = np.clip((elev + SEA_DEPTH) / rng, 0.0, 1.0)

    def write_png(path, arr, dtype):
        drv = gdal.GetDriverByName("MEM").Create("", OUT_SIZE, OUT_SIZE, 1, dtype)
        drv.GetRasterBand(1).WriteArray(arr)
        gdal.GetDriverByName("PNG").CreateCopy(path, drv)

    hp = os.path.join(FOLDER, OUT_PREFIX + "_height.png")
    lp = os.path.join(FOLDER, OUT_PREFIX + "_land.png")
    write_png(hp, np.round(v * 65535).astype(np.uint16), gdal.GDT_UInt16)
    write_png(lp, np.where(land, 255, 0).astype(np.uint8), gdal.GDT_Byte)

    out_land_km2 = land.sum() * pix * pix / 1e6
    flat_brush = ext * FLAT_PER_PLANET
    lines = [
        "Pig Island warp report",
        "",
        f"Base scale (rest of island, linear):   {s:.4f}",
        f"Real land area:                        {real_km2:.1f} km²",
        f"Planet land area (warped):             {out_land_km2:.1f} km²   (target {TARGET_KM2:.1f})",
    ] + [f"  1:1 area '{L['name']}': {L['area']:.2f} km², radius {L['r1']:.0f} m" for L in lenses] + [
        "",
        f"Brush covers {ext:.0f} planet metres ({pix:.2f} m/pixel)",
        f"BRUSH SIZE (flat Unity metres):        {flat_brush:.0f}   (near a face centre; check with the coverage stat)",
        "",
        "Cross-Edge Stamp (heights):",
        "  Mode:        Max",
        "  Base height: your ocean floor height (the heightmap's black = floor)",
        f"  Height:      {rng:.1f}   (= sea depth {SEA_DEPTH:.0f} + highest point {top:.1f})",
        f"  Sea level ends up at floor + {SEA_DEPTH:.0f}",
        "",
        "Texture sketch: use pig_island_land.png as a brush with Paint Texture, same size/position/rotation.",
    ]
    if flat_brush > 9500:
        lines.append(f"NOTE: {flat_brush:.0f} m is above the 9500 m brush limit — needs a split or a stamp size multiplier.")
    rp = os.path.join(FOLDER, OUT_PREFIX + "_report.txt")
    with open(rp, "w", encoding="utf-8") as fh:
        fh.write("\n".join(lines) + "\n")
    print("\n".join(lines))
    log(f"Wrote {hp}, {lp}, {rp}")

    try:
        iface.addRasterLayer(hp, OUT_PREFIX + "_height")  # noqa: F821 (QGIS console global)
    except Exception:
        pass


if not globals().get("PIG_WARP_NO_RUN"):
    main()
