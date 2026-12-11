# ─────────────────────────────────────────────────────────────────────────────
#  Stockholm 1:1 stamp
#
#  Turns the Lantmäteriet 1 m terrain model into one brush set PER POLYGON of the areas
#  file, each at real size (no warp), so every piece can be placed and rotated on its own.
#  Land outside a piece's polygon becomes water. Water inside the polygon stays at channel
#  depth, and so does a ring ~SHALLOW_REACH wide around it; beyond that the seabed drops to
#  the ocean floor over SHELF_WIDTH.
#
#  Run it in QGIS: Plugins → Python Console → (Show Editor) or type:
#      exec(open(r"D:\Carry over\Elevation\rasters_EUDTM\Stockholm work\stockholm_stamp.py", encoding="utf-8").read())
#
#  Outputs (in FOLDER), for each polygon <name>:
#      stockholm_<name>_height.png   16-bit heightmap brush (ocean floor = black, peak = white)
#      stockholm_<name>_land.png     8-bit land mask brush (land = white) for the texture sketch
#  plus stockholm_report.txt with every piece's brush size and stamp height.
# ─────────────────────────────────────────────────────────────────────────────
import os, math
import numpy as np

# ───────── settings ─────────
FOLDER          = r"D:\Carry over\Elevation\rasters_EUDTM\Stockholm work"     # folder holding the two files below; outputs go here too
DEM_FILE        = "stockholm_dem.tif"     # merged grid 1+ tiles, SWEREF99 TM (EPSG:3006), metres
AREAS_FILE      = "stockholm_areas.gpkg"  # every polygon in it is kept at 1:1
AREAS_LAYER     = "areas"
VERTICAL        = 1.0                     # height multiplier (1 = real heights)
COAST_HEIGHT    = 1.1                     # DEM height (m) treated as the waterline. Mälaren sits ~0.7 m,
                                          # Saltsjön ~0 m; quays are ~1.5–3 m. Check the land mask.
CHANNEL_DEPTH   = 12.0                    # depth (m) of water close to land: channels, harbours
NEAR_WIDTH      = 60.0                    # metres from the shore to reach CHANNEL_DEPTH
SEA_DEPTH       = 1000.0                  # sea level above the ocean floor the stamp starts from (m)
SHALLOW_REACH   = 120.0                   # shallow water extends ~this far beyond each polygon
SHELF_WIDTH     = 300.0                   # then the seabed drops from channel depth to the floor over this
MIN_LAND_PIXELS = 30                      # drop land specks smaller than this (moored boats, piers…)
OUT_SIZE        = 4096                    # output brush resolution (square)
FLAT_PER_PLANET = 1.0 / 0.895             # flat (Unity) metres per planet metre near a face centre at sea level
OUT_PREFIX      = "stockholm"
ONLY            = []                      # names to (re)build, e.g. ["skeppsholmen"]; empty = all


def log(*a):
    print("[Stockholm]", *a)


def smooth(t):
    t = np.clip(t, 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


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


def drop_specks(land, min_px):
    """Remove connected land blobs smaller than min_px (4-connected flood labelling)."""
    try:
        from scipy import ndimage
        lab, n = ndimage.label(land)
        if n == 0:
            return land
        sizes = ndimage.sum(land, lab, index=np.arange(1, n + 1))
        keep = np.zeros(n + 1, bool)
        keep[1:] = sizes >= min_px
        return keep[lab]
    except ImportError:
        log("scipy not available: land specks are not removed.")
        return land


def safe_name(n):
    return "".join(ch if ch.isalnum() or ch in "-_" else "_" for ch in n).strip("_").lower() or "area"


def build_piece(gdal, ogr, ds, dem, gt, lyr, fid, name):
    """One brush set for the polygon with this FID. Returns its report lines."""
    px, py = gt[1], -gt[5]
    H, W = dem.shape
    lyr.SetAttributeFilter(f"FID = {fid}")
    feat = lyr.GetNextFeature()
    env = feat.GetGeometryRef().GetEnvelope()      # (minx, maxx, miny, maxy)
    poly_km2 = feat.GetGeometryRef().GetArea() / 1e6
    lyr.ResetReading()

    mem = gdal.GetDriverByName("MEM").Create("", W, H, 1, gdal.GDT_Byte)
    mem.SetGeoTransform(gt)
    mem.SetProjection(ds.GetProjection())
    gdal.RasterizeLayer(mem, [1], lyr, burn_values=[1])   # honours the FID filter: this polygon only
    mask = mem.GetRasterBand(1).ReadAsArray().astype(np.float32)
    lyr.SetAttributeFilter(None)
    lyr.ResetReading()

    margin = (SHALLOW_REACH + SHELF_WIDTH) * 1.3
    x0, x1 = env[0] - margin, env[1] + margin
    y0, y1 = env[2] - margin, env[3] + margin
    ext = max(x1 - x0, y1 - y0)
    cx, cy = 0.5 * (x0 + x1), 0.5 * (y0 + y1)
    x0, y1 = cx - ext / 2, cy + ext / 2
    pix = ext / OUT_SIZE

    xs = x0 + (np.arange(OUT_SIZE) + 0.5) * pix
    col = (xs - gt[0]) / px - 0.5
    height = np.zeros((OUT_SIZE, OUT_SIZE), np.float32)
    land = np.zeros((OUT_SIZE, OUT_SIZE), bool)
    poly = np.zeros((OUT_SIZE, OUT_SIZE), np.float32)
    CH = 256
    for r0 in range(0, OUT_SIZE, CH):
        rows = np.arange(r0, min(r0 + CH, OUT_SIZE))
        ys = y1 - (rows + 0.5) * pix
        row = (gt[3] - ys) / py - 0.5
        R, C = np.meshgrid(row, col, indexing="ij")
        hgt = bilinear(dem, R, C, outside=-1.0)
        m = bilinear(mask, R, C)
        lnd = (m > 0.5) & (hgt > COAST_HEIGHT)
        land[r0:r0 + len(rows)] = lnd
        poly[r0:r0 + len(rows)] = m
        height[r0:r0 + len(rows)] = np.where(lnd, hgt * VERTICAL, 0.0)

    land = drop_specks(land, MIN_LAND_PIXELS)
    height = np.where(land, np.maximum(height, 0.05), 0.0)

    # Seabed: shore → channel depth over NEAR_WIDTH; inside the polygon (+ SHALLOW_REACH) it stays
    # there; beyond that it drops to the ocean floor over SHELF_WIDTH.
    lf = land.astype(np.float32)
    near = smooth(np.clip(2.0 * gaussian_ish(lf, (NEAR_WIDTH / 2.0) / pix), 0.0, 1.0))
    shallow = (gaussian_ish(poly, SHALLOW_REACH / pix) > 0.16) | land
    far = smooth(np.clip(2.0 * gaussian_ish(shallow.astype(np.float32), (SHELF_WIDTH / 2.0) / pix), 0.0, 1.0))
    far = np.where(shallow, 1.0, far)
    water = -CHANNEL_DEPTH * (1.0 - near) - (SEA_DEPTH - CHANNEL_DEPTH) * (1.0 - far)
    elev = np.where(land, height, np.minimum(water, -0.5))
    top = float(height.max())
    rng = SEA_DEPTH + top
    v = np.clip((elev + SEA_DEPTH) / rng, 0.0, 1.0)

    def write_png(path, arr, dtype):
        drv = gdal.GetDriverByName("MEM").Create("", OUT_SIZE, OUT_SIZE, 1, dtype)
        drv.GetRasterBand(1).WriteArray(arr)
        gdal.GetDriverByName("PNG").CreateCopy(path, drv)

    tag = f"{OUT_PREFIX}_{safe_name(name)}"
    hp = os.path.join(FOLDER, tag + "_height.png")
    lp = os.path.join(FOLDER, tag + "_land.png")
    write_png(hp, np.round(v * 65535).astype(np.uint16), gdal.GDT_UInt16)
    write_png(lp, np.where(land, 255, 0).astype(np.uint8), gdal.GDT_Byte)
    log(f"'{name}': wrote {hp}, {lp}")
    try:
        iface.addRasterLayer(hp, tag + "_height")  # noqa: F821 (QGIS console global)
    except Exception:
        pass

    land_km2 = land.sum() * pix * pix / 1e6
    GEOREF.append(dict(name=name, centreE=round(cx, 3), centreN=round(cy, 3), brushExtent=round(ext, 4),
                       brushPixels=OUT_SIZE, customSize=float(f"{ext:.0f}"), seaLevel=SEA_DEPTH))
    lines = [
        f"── {name} ──  ({tag}_height.png / {tag}_land.png)",
        f"  Land {land_km2:.2f} km²  (polygon {poly_km2:.2f} km², water included)",
        f"  Custom Size (m @ sea level):  {ext:.0f}   ({pix:.2f} m/pixel, north up at Rotation 0)",
        f"  Flat brush size near a face centre: {ext * FLAT_PER_PLANET:.0f} m",
        f"  Heights: Mode Max · Base Height = ocean floor · Stamp Height {rng:.1f}  (= {SEA_DEPTH:.0f} sea + {top:.1f} peak)",
        f"  Texture: Target Texture · grass layer · {tag}_land.png · same size / centre / rotation",
        "",
    ]
    return lines


GEOREF = []   # per-piece real-world frame, written to stockholm_georef.json (Unity: Tools/STPTME/Georeference)


def main():
    from osgeo import gdal, ogr
    import json
    GEOREF.clear()

    ds = gdal.Open(os.path.join(FOLDER, DEM_FILE))
    if ds is None:
        raise RuntimeError(f"Can't open {DEM_FILE} in {FOLDER}")
    gt = ds.GetGeoTransform()
    band = ds.GetRasterBand(1)
    dem = band.ReadAsArray().astype(np.float32)
    nd = band.GetNoDataValue()
    if nd is not None:
        dem[dem == nd] = -1.0                       # no data = water
    H, W = dem.shape
    if gt[1] > 50:
        raise RuntimeError(f"DEM pixel is {gt[1]} — expected metres (SWEREF99 TM). Reproject first.")
    log(f"DEM {W}×{H} px at {gt[1]:.2f} m, heights {dem.min():.1f}…{dem.max():.1f} m")

    vds = ogr.Open(os.path.join(FOLDER, AREAS_FILE))
    if vds is None:
        raise RuntimeError(f"Can't open {AREAS_FILE} in {FOLDER}")
    lyr = vds.GetLayerByName(AREAS_LAYER) or vds.GetLayer(0)

    pieces = []
    for f in lyr:
        idx = f.GetFieldIndex("name")
        name = (f.GetField(idx) if idx >= 0 else None) or f"area{f.GetFID()}"
        pieces.append((f.GetFID(), name))
    lyr.ResetReading()
    if not pieces:
        raise RuntimeError("No polygons in the areas file.")
    if ONLY:
        wanted = {n.lower() for n in ONLY}
        pieces = [(fid, n) for fid, n in pieces if n.lower() in wanted]

    lines = ["Stockholm 1:1 pieces — one stamp per piece, place and rotate each freely",
             f"Sea level ends up at floor + {SEA_DEPTH:.0f} · channel depth {CHANNEL_DEPTH:.0f} m · shelf {SHELF_WIDTH:.0f} m", ""]
    for fid, name in pieces:
        log(f"building '{name}'…")
        lines += build_piece(gdal, ogr, ds, dem, gt, lyr, fid, name)

    gp = os.path.join(FOLDER, OUT_PREFIX + "_georef.json")
    old = {}
    if ONLY and os.path.exists(gp):                       # partial rebuild: keep the other pieces
        with open(gp, encoding="utf-8") as fh:
            old = {p["name"]: p for p in json.load(fh).get("pieces", [])}
    for g in GEOREF:
        old[g["name"]] = g
    with open(gp, "w", encoding="utf-8") as fh:
        json.dump({"crs": "SWEREF99 TM (EPSG:3006)", "pieces": list(old.values())}, fh, indent=2)
    log(f"Wrote {gp}  (real-world frame of each brush — keep it with the stamps)")

    rp = os.path.join(FOLDER, OUT_PREFIX + "_report.txt")
    with open(rp, "w", encoding="utf-8") as fh:
        fh.write("\n".join(lines) + "\n")
    print("\n".join(lines))
    log(f"Wrote {rp}")


if not globals().get("STOCKHOLM_NO_RUN"):
    main()
