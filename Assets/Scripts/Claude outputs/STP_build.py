"""
STP generic LOD builder for palette-coloured, flat-shaded prototypes (LP Forest Essentials style).
Usage in Blender (file open, prototype imported, palette image in the file):
    edit CFG below (or set bpy.app.driver_namespace["STP_CFG"] before running), then exec this file.
Needs the STP_lodkit.py text block (loaded from Assets/Scripts/Claude outputs).
"""
import bpy, bmesh, math, collections
from mathutils import Vector
K = bpy.data.texts["STP_lodkit.py"].as_module()

CFG = dict(
    src=None,            # source object name; None = the only mesh not ending in _LODn/_orig/_prenorm
    base=None,           # output base name; None = src name without "HS_LP_" prefix
    palette=None,        # image name; None = first image starting with T_HS_LP_Palette
    # per-kind triangle targets per LOD (0 = drop). Fractions (<1) = fraction of the island's tris.
    targets={
        # int = tris per island, float <= 1 = fraction of the island, (int, float) = the smaller of both
        1: dict(blob=(48, 0.7),  branch=14, strand=18, trunk=0.65, wood=0.65, root=6, fruit=12, tiny=1.0),
        2: dict(blob=(28, 0.45), branch=6,  strand=10, trunk=0.37, wood=0.37, root=4, fruit=8,  tiny=0),
        3: dict(blob=(20, 0.3),  branch=0,  strand=0,  trunk=0.18, wood=0.18, root=0, fruit=4,  tiny=0),
        4: dict(blob=(12, 0.15), branch=0,  strand=0,  trunk=0.11, wood=0.11, root=0, fruit=0,  tiny=0),
    },
    min_trunk_tris=6,
    foliage_kinds=("blob", "strand"),
    dead_far=dict(trunk=0.05, wood=0.05),   # extra far LOD for trees without foliage (broken/burnt/dead)
    # mode "prop": logs, stumps, fallen trees, rocks... every island decimated by the same fraction,
    # islands smaller than drop * object size removed, no shell; billboard last.
    # prop_lods: (fraction, min tris per island, drop size fraction) per LOD.
    mode="tree",
    prop_lods=[(0.7, 12, 0.0), (0.45, 10, 0.04), (0.25, 8, 0.08), (0.12, 6, 0.15)],
    shell=dict(mode="profile", sides=5, shrink=0.92, ring_z=(0.8, 0.2), ring_shrink=(0.95, 0.85)),  # LOD(n-2) shell
    billboard=dict(base_frac=0.05, apex_frac=0.12, width_mul=1.25),     # last LOD
    kind_overrides={},   # {island_index: kind}
)
CFG.update(bpy.app.driver_namespace.get("STP_CFG", {}))

def is_woody(rgb):
    """Brown/grey bark colours: r >= g >= b, not saturated (autumn orange leaves are saturated)."""
    r_, g_, b_ = rgb[:3]
    if not (r_ >= g_ >= b_): return False
    return r_ <= 1e-6 or (r_ - b_) / r_ < 0.7

def classify(r):
    s = r["size"]; mx = max(s)
    ground = r["zmin"] < 0.05
    if mx < 0.08: return "tiny"                       # stems, specks: invisible past LOD1
    if mx < 0.3 and r["closed"] and not ground: return "fruit"
    if ground:
        rgb = K.cell_rgba(r["cell"], pal)
        if rgb[1] > rgb[0] * 1.05 and r["closed"]: return "blob"   # green island on the ground = foliage (cypress, juniper)
        return "trunk" if s.z > 0.5 else "root"
    if r["closed"]:
        return "wood" if is_woody(K.cell_rgba(r["cell"], pal)) else "blob"
    if r["n"] == 26 and min(s.x, s.y) < 0.35: return "strand"  # willow-style hanging twigs
    return "branch"

# ---------------------------------------------------------------- setup
objs = [o for o in bpy.data.objects if o.type == 'MESH']
src = bpy.data.objects[CFG["src"]] if CFG["src"] else (
    next((o for o in objs if o.name.endswith("_LOD0")), None) or
    next(o for o in objs if "_LOD" not in o.name and not o.name.endswith("_orig")))
BASE = CFG["base"] or src.name.replace("HS_LP_", "").replace("_LOD0", "")
coll = src.users_collection[0]
if CFG["palette"] is False:
    # non-palette prototypes (plain colour materials, other packs): keep the materials as they are
    pal = None
    mat = list(src.data.materials)
    K.NONPAL_MATS = mat
else:
    img = bpy.data.images[CFG["palette"]] if CFG["palette"] else next(i for i in bpy.data.images if i.name.startswith("T_HS_LP_Palette"))
    pal = K.palette_pixels(img)
    mat = src.data.materials[0]
    K.preview_material(mat, img)
report = dict(base=BASE)

if src.name != BASE + "_LOD0":
    # apply rotation + scale without operators (works with no window context too)
    from mathutils import Matrix
    loc = src.matrix_basis.to_translation()
    src.data.transform(Matrix.Translation(-loc) @ src.matrix_basis)
    src.matrix_basis = Matrix.Translation(loc)
    src.name = BASE + "_LOD0"
lod0 = src
bk = bpy.data.objects.get(BASE + "_LOD0_orig")
if not bk:
    bk = lod0.copy(); bk.data = lod0.data.copy(); bk.name = BASE + "_LOD0_orig"
    coll.objects.link(bk); bk.hide_set(True); bk.hide_render = True
else:
    old = lod0.data; lod0.data = bk.data.copy(); bpy.data.meshes.remove(old)
lod0.data.name = BASE + "_LOD0"

me0 = lod0.data
recs = K.island_records(me0, pal)
kinds = {i: CFG["kind_overrides"].get(i, classify(r)) for i, r in enumerate(recs)}
cells = {i: r["cell"] for i, r in enumerate(recs)}
report["kinds"] = dict(collections.Counter(kinds.values()))
report["lod0_in"] = len(me0.polygons)

bm = bmesh.new(); bm.from_mesh(me0); bm.faces.ensure_lookup_table()
lay = bm.faces.layers.int.get("island") or bm.faces.layers.int.new("island")
for i, r in enumerate(recs):
    for fi in r["faces"]: bm.faces[fi][lay] = i
bmesh.ops.triangulate(bm, faces=bm.faces[:])
report["lod0_buried_removed"] = K.cull_buried(bm, lay)
bm.to_mesh(me0); bm.free()
K.apply_palette(me0, cells, pal)
K.set_flat_normals(me0)
report["LOD0"] = len(me0.polygons)

# remove LOD objects from a previous run (the LOD count can change between runs)
for o in list(bpy.data.objects):
    if o.name.startswith(BASE + "_LOD") and o.name not in (BASE + "_LOD0", BASE + "_LOD0_orig"):
        bpy.data.objects.remove(o)
def make_lod(tg):
    parts = []
    for i, r in enumerate(recs):
        t = tg.get(kinds[i], 0)
        if isinstance(t, (tuple, list)):
            # closed blobs below ~8 tris flatten into shards -> keep at least 8 (or the island itself)
            t = min(r["n"], t[0], max(8 if r["closed"] else 4, round(r["n"] * t[1])))
        if t <= 0: continue
        if t <= 1.0 and isinstance(t, float):
            t = max(CFG["min_trunk_tris"] if kinds[i] == "trunk" else 4, round(r["n"] * t))
        me = K.mesh_from_faces(bk.data, r["faces"], "_isl")
        v0 = K.mesh_volume(me) if r["closed"] else 0
        e0 = K.bbox_extent(me)
        me = K.decimate_mesh(me, int(t))
        if r["closed"] and (kinds[i] in ("blob", "fruit") or CFG["mode"] == "prop"): K.restore_volume(me, v0, max_extent=e0)
        parts.append((me, i))
    if not parts: return None
    joined = K.join_meshes(parts, "_j")
    for me, _ in parts: bpy.data.meshes.remove(me)
    bm = bmesh.new(); bm.from_mesh(joined); lay = bm.faces.layers.int["island"]
    K.cull_buried(bm, lay)
    bmesh.ops.delete(bm, geom=[f for f in bm.faces if f.calc_area() < 1e-8], context='FACES')
    bm.to_mesh(joined); bm.free()
    K.apply_palette(joined, cells, pal)
    return joined

def add_lod(joined, label):
    """Link as the next LOD unless it isn't a real reduction. Returns True if added."""
    global out_lod
    prev_tris = report[f"LOD{out_lod - 1}"]
    if joined is None or len(joined.polygons) >= min(CFG.get("min_reduction", 0.88) * prev_tris, prev_tris - 4):
        report.setdefault("skipped", []).append(f"{label}: {len(joined.polygons) if joined else 0} tris vs {prev_tris}")
        if joined is not None: bpy.data.meshes.remove(joined)
        return False
    pre = joined.copy(); K.set_flat_normals(pre)
    K.link_obj(f"{BASE}_LOD{out_lod}_prenorm", pre, mat, coll, hide=True)
    K.match_normals(joined, me0)
    K.link_obj(f"{BASE}_LOD{out_lod}", joined, mat, coll)
    report[f"LOD{out_lod}"] = len(joined.polygons)
    out_lod += 1
    return True

out_lod = 1
if CFG["mode"] == "prop":
    obj_size = max(K.bbox_extent(me0))
    for k, (frac, mint, drop) in enumerate(CFG["prop_lods"], start=1):
        tg = {}
        for i, r in enumerate(recs):
            if max(r["size"]) < drop * obj_size: continue
            tg[i] = min(r["n"], max(mint, round(r["n"] * frac)))
        kinds_saved = kinds
        kinds = {i: i for i in range(len(recs))}          # make_lod looks targets up by kind -> use island ids
        add_lod(make_lod(tg), f"prop LOD{k}")
        kinds = kinds_saved
else:
    for lod, tg in CFG["targets"].items():
        add_lod(make_lod(tg), f"target LOD{lod}")

nl = out_lod   # shell LOD index
tree_h = max(v.co.z for v in me0.vertices)
fol_all = [i for i, k in kinds.items() if k in CFG["foliage_kinds"]]
# low foliage bits (moss, ground clumps) would drag the shell down to the ground -> ignore them for the shell
fol = [i for i in fol_all if recs[i]["zmax"] > 0.5 * tree_h] or fol_all
ia0 = me0.attributes["island"].data
dead = not fol_all or CFG["mode"] == "prop"
if CFG["mode"] == "prop":
    report["prop"] = True
    nl = out_lod - 1
    fol = list(kinds)
elif dead:
    # no foliage at all (broken/burnt/dead tree): one more hard-decimated LOD instead of a shell,
    # billboard over the whole object in its biggest colour
    add_lod(make_lod(CFG["dead_far"]), "dead far LOD")
    report["dead"] = True
    nl = out_lod - 1
    fol = list(kinds)                     # all islands for the billboard extents/colour
area = collections.Counter()
for p in me0.polygons:
    if ia0[p.index].value in fol: area[cells[ia0[p.index].value]] += p.area
dom = area.most_common(1)[0][0]
if CFG.get("billboard_cell") is not None:          # e.g. ("mat", 0) or (6, 7): force the far-LOD colour
    dom = tuple(CFG["billboard_cell"])
pts = [me0.vertices[v].co.copy() for p in me0.polygons if ia0[p.index].value in fol for v in p.vertices]
if not dead:
    sh = CFG["shell"]
    if sh.get("mode") == "profile":
        shell, shell_bottom = K.profile_shell(pts, sides=sh["sides"], shrink=sh["shrink"], name="_hull")
    else:
        shell = K.bipyramid_shell(pts, sides=sh["sides"], ring_z=sh["ring_z"], ring_shrink=sh["ring_shrink"], name="_hull")
        shell_bottom = min(c.z for c in pts) + sh["ring_z"][1] * (max(c.z for c in pts) - min(c.z for c in pts))
    shell.uv_layers.new(name="UVMap")
    parts = [(shell, 9999)]
    trunk_ids = [i for i, k in kinds.items() if k == "trunk"]
    if trunk_ids and CFG.get("shell_trunk", True) and shell_bottom > 0.1:
        tid = max(trunk_ids, key=lambda i: recs[i]["n"])
        tpts = [me0.vertices[v].co.copy() for p in me0.polygons if ia0[p.index].value == tid for v in p.vertices]
        ztop = shell_bottom + 0.02
        pr = K.trunk_prism(tpts, ztop); pr.uv_layers.new(name="UVMap"); parts.append((pr, tid))
    hull = K.join_meshes(parts, "_hull")
    for me, _ in parts: bpy.data.meshes.remove(me)
    cells5 = dict(cells); cells5[9999] = dom
    K.apply_palette(hull, cells5, pal)
    pre = hull.copy(); K.set_flat_normals(pre)
    K.link_obj(f"{BASE}_LOD{nl}_prenorm", pre, mat, coll, hide=True)
    prev_tris = report[f"LOD{nl - 1}"]
    if len(hull.polygons) >= min(CFG.get("min_reduction", 0.88) * prev_tris, prev_tris - 4):
        # very low-poly prototypes (bushes): the shell would not be cheaper than the last LOD -> skip it
        report.setdefault("skipped", []).append(f"shell: {len(hull.polygons)} tris vs {prev_tris}")
        bpy.data.objects.remove(bpy.data.objects[f"{BASE}_LOD{nl}_prenorm"])
        bpy.data.meshes.remove(hull)
        nl -= 1
    else:
        K.match_normals(hull, me0, group_map={9999: fol, **{t: [t] for t in trunk_ids}}, radius_scale=0.5)
        K.link_obj(f"{BASE}_LOD{nl}", hull, mat, coll)
        report[f"LOD{nl}"] = len(hull.polygons)

else:
    cells5 = dict(cells); cells5[9999] = dom
    trunk_ids = []

bbp = CFG["billboard"]
if dead: bbp = dict(bbp, base_frac=0.0, apex_frac=0.05)
bb_pts = pts
# trunk-dominant trees (foliage only on top, e.g. hollow/broken trees): billboard covers the whole tree
# and takes the trunk colour if the trunk's silhouette is bigger than the foliage's
fzmin = min(c.z for c in pts)
trunk_dominant = (not dead) and trunk_ids and fzmin > CFG.get("trunk_dominant_frac", 0.45) * tree_h
if trunk_dominant:
    tid = max(trunk_ids, key=lambda i: recs[i]["n"])
    tpts_all = [me0.vertices[v].co.copy() for p in me0.polygons if ia0[p.index].value == tid for v in p.vertices]
    fsz = max(max(c.x for c in pts) - min(c.x for c in pts), max(c.y for c in pts) - min(c.y for c in pts))
    tsz = max(recs[tid]["size"].x, recs[tid]["size"].y)
    if recs[tid]["size"].z * tsz > (max(c.z for c in pts) - fzmin) * fsz:
        cells5[9999] = cells[tid]
    bb_pts = pts + tpts_all
    bbp = dict(bbp, base_frac=0.0)
    report["trunk_dominant"] = True
fz = [c.z for c in bb_pts]; fx = [c.x for c in bb_pts]; fy = [c.y for c in bb_pts]
zlo, zhi = min(fz), max(fz); w = max(max(fx) - min(fx), max(fy) - min(fy)); cx = (max(fx) + min(fx)) / 2
base_z = zlo + bbp["base_frac"] * (zhi - zlo); apex_z = zhi + bbp["apex_frac"] * (zhi - zlo); W = bbp["width_mul"] * w
bb = bpy.data.meshes.new("_bb")
flat_bb = bbp.get("flat", False)
if flat_bb:
    # flat objects (lily pads): a horizontal triangle covering the footprint, meant to be rendered as a normal
    # mesh (registry billboardStartLOD >= LOD count) so it is visible from above
    y0, y1 = min(fy), max(fy); x0, x1 = min(fx), max(fx); zc = (zlo + zhi) / 2
    wx, wy = x1 - x0, y1 - y0
    bb.from_pydata([(x0 - 0.5 * wx, y0, zc), (x1 + 0.5 * wx, y0, zc), ((x0 + x1) / 2, y1 + wy, zc)], [], [(0, 1, 2)])
else:
    bb.from_pydata([(cx - W / 2, 0, base_z), (cx + W / 2, 0, base_z), (cx, 0, apex_z)], [], [(0, 1, 2)])
bb.uv_layers.new(name="UVMap")
bb.attributes.new("island", 'INT', 'FACE'); bb.attributes["island"].data[0].value = 9999
K.apply_palette(bb, cells5, pal)
if pal is None and CFG.get("billboard_uv") == "mean":
    # textured gradient atlases (EmaceArt desert pack): billboard UV = the LOD0 texel closest to the mean colour
    _uvm = K.mean_colour_uv(me0, mat, CFG.get("tex_path"))
    if _uvm:
        for _l in bb.uv_layers.active.data: _l.uv = _uvm[0]
        report["billboard_uv"] = [round(_uvm[0][0], 4), round(_uvm[0][1], 4)]
        report["billboard_rgb"] = [round(c, 3) for c in _uvm[1]]
bb.normals_split_custom_set([(0, 0, 1) if flat_bb else (0, -1, 0)] * 3)
if bbp.get("none", False):
    # no billboard at all (thin see-through things like spider webs): the last mesh LOD stays until cull;
    # set registry billboardStartLOD >= LOD count via the overrides file
    bpy.data.meshes.remove(bb)
    nl -= 1
    report["no_billboard"] = True
else:
    K.link_obj(f"{BASE}_LOD{nl + 1}", bb, mat, coll)
    report[f"LOD{nl + 1}"] = dict(billboard=1, base_z=round(base_z, 2), apex_z=round(apex_z, 2), width=round(W, 2), colour=dom)
report["n_lods"] = nl + 2
if pal is None:
    report["lod_slots"] = [K.compact_material_slots(bpy.data.objects[f"{BASE}_LOD{k}"]) for k in range(nl + 2)]
bpy.app.driver_namespace["STP_LAST"] = dict(base=BASE, n=nl + 2)
result = report
