# ─────────────────────────────────────────────────────────────────────────────
#  Shasta → Sunland mountain stamp
#
#  Crops a circle of the real Mount Shasta around its summit, shrinks it to the Sunland circle
#  (TARGET_RADIUS), stretches it so the summit lands TARGET_PEAK above sea level, and brings the
#  edge down to ground level in every direction (the crop's rim is lowered gradually from the
#  summit outwards, so there's no cliff ring). Optional concave curve for a Fuji-like sweep.
#  One brush per crop radius × curve, so you can compare and pick.
#
#  Run it in QGIS: Plugins → Python Console → (Show Editor) or type:
#      exec(open(r"D:\Carry over\Elevation\rasters_EUDTM\Shasta work\shasta_stamp.py", encoding="utf-8").read())
#
#  Outputs (in FOLDER), per crop radius R (metres) and curve C:
#      shasta_r<R>_c<C>_mountain.png   16-bit brush for Cross-Edge Stamp (Texture Override)
#      shasta_preview.png         shaded previews of every option side by side
#      shasta_report.txt          stretch, steepness and the stamp settings for each option
# ─────────────────────────────────────────────────────────────────────────────
import os, math
import numpy as np

# ───────── settings ─────────
FOLDER          = r"D:\Carry over\Elevation\rasters_EUDTM\Shasta work"
DEM_FILE        = "USGS_13_n42w123.tif"       # USGS 1/3 arc-second tile (≈10 m), lat/lon, metres
SUMMIT_LAT      = 41.409196                  # Mount Shasta summit (refined to the highest pixel nearby)
SUMMIT_LON      = -122.194888
CROP_RADII_KM   = [1.2, 1.6, 2.0]            # real-world circles to try (Shastina's summit is 2.4 km west)
CONCAVE         = [1.0, 1.3]                 # height curve: 1 = as is; >1 = Fuji-like sweep (gentle base, steeper top)
TARGET_RADIUS   = 925.0                      # planet metres at sea level (Sunland biggest circle)
GROUND          = 25.7                       # ground at the circle centre, metres above sea
TARGET_PEAK     = 888.0                      # summit, metres above sea (world Y 1888)
FADE            = 0.10                       # outer fraction of the radius that fades to the ground
RIM_SMOOTH_DEG  = 20.0                       # rim lowering follows the rim's broad tilt only (no streaks)
OUT_SIZE        = 2048                       # brush resolution (≈0.9 m per pixel)
SEA_LEVEL       = 1000.0                     # world Y of the sea (Cross-Edge Stamp "Sea Level")
WORK_RES        = 5.0                        # metres per pixel for the reprojected source


def log(*a):
    print("[Shasta]", *a)


def smoothstep(e0, e1, x):
    t = np.clip((x - e0) / (e1 - e0), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def bilinear(img, row, col):
    h, w = img.shape
    r = np.clip(row, 0, h - 1.001)
    c = np.clip(col, 0, w - 1.001)
    r0 = r.astype(np.int64); c0 = c.astype(np.int64)
    fr = (r - r0).astype(np.float32); fc = (c - c0).astype(np.float32)
    return (img[r0, c0] * (1 - fr) * (1 - fc) + img[r0, c0 + 1] * (1 - fr) * fc +
            img[r0 + 1, c0] * fr * (1 - fc) + img[r0 + 1, c0 + 1] * fr * fc).astype(np.float32)


def main():
    from osgeo import gdal, osr
    gdal.UseExceptions()

    src = os.path.join(FOLDER, DEM_FILE)
    if not os.path.exists(src):
        raise RuntimeError(f"Put {DEM_FILE} in {FOLDER}")

    # ── reproject a box around the summit to UTM 10N (metres), at WORK_RES ──
    utm = osr.SpatialReference(); utm.ImportFromEPSG(32610)
    wgs = osr.SpatialReference(); wgs.ImportFromEPSG(4326)
    wgs.SetAxisMappingStrategy(osr.OAMS_TRADITIONAL_GIS_ORDER)
    utm.SetAxisMappingStrategy(osr.OAMS_TRADITIONAL_GIS_ORDER)
    sx, sy, _ = osr.CoordinateTransformation(wgs, utm).TransformPoint(SUMMIT_LON, SUMMIT_LAT)
    half = max(CROP_RADII_KM) * 1000.0 + 500.0
    ds = gdal.Warp("", src, format="MEM", dstSRS="EPSG:32610",
                   outputBounds=(sx - half, sy - half, sx + half, sy + half),
                   xRes=WORK_RES, yRes=WORK_RES, resampleAlg="cubic")
    dem = ds.GetRasterBand(1).ReadAsArray().astype(np.float32)
    nd = ds.GetRasterBand(1).GetNoDataValue()
    if nd is not None and np.any(dem == nd):
        raise RuntimeError("The tile has no data around the summit — wrong tile?")
    gt = ds.GetGeoTransform()
    log(f"Source {dem.shape[1]}×{dem.shape[0]} px at {WORK_RES} m, {dem.min():.0f}…{dem.max():.0f} m")

    # ── refine the summit: highest pixel within 300 m ──
    r0 = int((gt[3] - sy) / WORK_RES); c0 = int((sx - gt[0]) / WORK_RES)
    k = int(300 / WORK_RES)
    win = dem[r0 - k:r0 + k + 1, c0 - k:c0 + k + 1]
    rr, cc = np.unravel_index(np.argmax(win), win.shape)
    srow, scol = r0 - k + rr, c0 - k + cc
    peak = float(dem[srow, scol])
    log(f"Summit {peak:.0f} m at pixel ({scol}, {srow})")

    # Brush grid: planet metres around the centre, north up.
    u = (np.arange(OUT_SIZE) + 0.5) / OUT_SIZE * 2.0 - 1.0           # -1..1
    X, Y = np.meshgrid(u * TARGET_RADIUS, -u * TARGET_RADIUS)          # row 0 = north
    rn = np.hypot(X, Y) / TARGET_RADIUS                                 # 0 centre … 1 rim
    fade = 1.0 - smoothstep(1.0 - FADE, 1.0, rn)
    pix = 2.0 * TARGET_RADIUS / OUT_SIZE
    relief_target = TARGET_PEAK - GROUND

    lines = ["Shasta → Sunland mountain", "",
             f"Summit {peak:.0f} m (real). Target: {TARGET_PEAK:.0f} m above sea, {GROUND} m ground → "
             f"{relief_target:.0f} m of relief on a {TARGET_RADIUS:.0f} m radius.", ""]
    previews = []
    theta = np.arctan2(Y, X)                                            # brush angle (east = 0, north = +90°)
    for Rkm in CROP_RADII_KM:
        Rc = Rkm * 1000.0
        kxy = TARGET_RADIUS / Rc                                       # horizontal shrink
        col = scol + (X / kxy) / WORK_RES
        row = srow + (-Y / kxy) / WORK_RES
        h = bilinear(dem, row, col)

        # Rim of the crop circle, per direction (same angles as the brush: east = 0, north = +90°).
        ang = np.linspace(-np.pi, np.pi, 721)
        rim = bilinear(dem, srow - np.sin(ang) * Rc / WORK_RES, scol + np.cos(ang) * Rc / WORK_RES)
        rim_min, rim_mean, rim_max = float(rim.min()), float(rim.mean()), float(rim.max())
        # Smooth the rim around the circle (±RIM_SMOOTH_DEG), so only its broad tilt is removed —
        # following every gully at the rim would draw radial grooves all the way in.
        ring = rim[:-1]
        sig = RIM_SMOOTH_DEG / (360.0 / len(ring))
        kk = np.arange(-int(3 * sig), int(3 * sig) + 1)
        ker = np.exp(-0.5 * (kk / sig) ** 2); ker /= ker.sum()
        ring_s = np.array([np.sum(ker * np.take(ring, i + kk, mode="wrap")) for i in range(len(ring))])
        rim_s = np.append(ring_s, ring_s[0])
        rim_min = float(rim_s.min())
        rim_at = np.interp(theta, ang, rim_s).astype(np.float32)
        # Base surface: rim_min at the summit, the rim's own height at the edge (r² blend), so the
        # edge sits at zero in every direction and the summit keeps its full height.
        w = np.clip(rn, 0, 1) ** 2
        base = rim_min + (rim_at - rim_min) * w
        rel0 = np.clip(h - base, 0, None)
        rel0[rn > 1.0] = 0.0
        top0 = float(rel0.max())
        pockets = float(((h - base) < -1.0)[rn < 0.9].mean() * 100)   # spots below the base (stay at ground)

        for gamma in CONCAVE:
            rel = (TARGET_PEAK - GROUND) * (rel0 / top0) ** gamma * fade
            v = (TARGET_PEAK - GROUND) / top0
            stretch = v / kxy

            gy, gx = np.gradient(rel, pix)
            slope = np.degrees(np.arctan(np.hypot(gx, gy)))
            inside = rn < 1.0
            mean_s = float(slope[inside].mean()); steep = float((slope[inside] > 45).mean() * 100)
            p90 = float(np.percentile(slope[inside], 90))
            upper = rn < 0.4; lower = (rn > 0.7) & (rn < 1.0)
            up_s = float(slope[upper].mean()); lo_s = float(slope[lower].mean())

            name = f"shasta_r{int(Rc)}_c{int(round(gamma * 10)):02d}_mountain.png"      # c10 = curve 1.0, c13 = 1.3
            top = float(rel.max())
            out = np.round(np.clip(rel / top, 0, 1) * 65535).astype(np.uint16)
            drv = gdal.GetDriverByName("MEM").Create("", OUT_SIZE, OUT_SIZE, 1, gdal.GDT_UInt16)
            drv.GetRasterBand(1).WriteArray(out)
            gdal.GetDriverByName("PNG").CreateCopy(os.path.join(FOLDER, name), drv)

            lines += [
                f"── crop {Rkm:.1f} km, curve {gamma:.1f}  →  {name}",
                f"  shrink ×{kxy:.3f}, vertical ×{v:.3f}  → slopes stretched ×{stretch:.2f} (before the curve)",
                f"  rim on the real mountain: {rim_min:.0f}–{rim_max:.0f} m (average {rim_mean:.0f}), lowered to ground level all round"
                + ("   (Shastina inside the crop)" if Rc > 2000 else ""),
                f"  steepness: mean {mean_s:.0f}° (upper cone {up_s:.0f}°, lower flanks {lo_s:.0f}°), 90% under {p90:.0f}°, {steep:.0f}% steeper than 45°"
                + (f", {pockets:.1f}% low pockets" if pockets > 0.5 else ""),
                f"  Cross-Edge Stamp: Target Heights · Texture Override {name} · Custom Size {2 * TARGET_RADIUS:.0f} · Sea Level {SEA_LEVEL:.0f}",
                f"                    Mode Max · Base Height {SEA_LEVEL + GROUND:.1f} · Stamp Height {top:.1f} · Rotation: your choice",
                f"                    → summit at world Y {SEA_LEVEL + GROUND + top:.1f}",
                "",
            ]
            previews.append((f"{Rkm:.1f} km / {gamma:.1f}", rel, stretch, mean_s))
            log(f"crop {Rkm} km, curve {gamma}: mean {mean_s:.0f}° (upper {up_s:.0f}°, lower {lo_s:.0f}°), {steep:.0f}% > 45°")

    # ── preview: shaded relief of every option side by side (north up, light from NW) ──
    S = 512
    tiles = []
    for label, rel, stretch, mean_s in previews:
        a = rel[::OUT_SIZE // S, ::OUT_SIZE // S]
        gy, gx = np.gradient(a, pix * OUT_SIZE / S)
        az, alt = np.radians(315), np.radians(40)
        slope = np.arctan(np.hypot(gx, gy)); aspect = np.arctan2(-gx, gy)
        shade = np.sin(alt) * np.cos(slope) + np.cos(alt) * np.sin(slope) * np.cos(az - aspect)
        shade = np.clip(shade, 0, 1)
        hn = a / max(a.max(), 1)
        rgb = np.stack([0.35 + 0.55 * hn, 0.45 + 0.4 * hn, 0.3 + 0.55 * hn], -1) * shade[..., None]
        rgb[rel[::OUT_SIZE // S, ::OUT_SIZE // S] <= 0] = [0.15, 0.15, 0.15]
        tiles.append(np.clip(rgb * 255, 0, 255).astype(np.uint8))
    strip = np.concatenate([np.pad(t, ((0, 0), (4, 4), (0, 0)), constant_values=255) for t in tiles], axis=1)
    drv = gdal.GetDriverByName("MEM").Create("", strip.shape[1], strip.shape[0], 3, gdal.GDT_Byte)
    for b in range(3):
        drv.GetRasterBand(b + 1).WriteArray(strip[..., b])
    gdal.GetDriverByName("PNG").CreateCopy(os.path.join(FOLDER, "shasta_preview.png"), drv)
    lines.append("Preview (left → right): " + ", ".join(p[0] for p in previews) + "  (crop / curve), north up, light from the north-west.")
    lines += ["", "Credit / license: USGS 3DEP 1/3 arc-second DEM, public domain (U.S. Government work)."]

    with open(os.path.join(FOLDER, "shasta_report.txt"), "w", encoding="utf-8") as fh:
        fh.write("\n".join(lines) + "\n")
    print("\n".join(lines))
    log(f"Wrote brushes, shasta_preview.png and shasta_report.txt to {FOLDER}")


if not globals().get("SHASTA_NO_RUN"):
    main()
