import bpy, bmesh, math, collections
from mathutils import Vector
K = bpy.data.texts["STP_lodkit.py"].as_module()

BASE = "Tree_Willow_01"
img = bpy.data.images["T_HS_LP_Palette.png.001"]
pal = K.palette_pixels(img)
lod0 = bpy.data.objects[BASE + "_LOD0"]
mat = lod0.data.materials[0]
coll = lod0.users_collection[0]
report = {}

# ---- LOD0: keep an untouched backup, triangulate the cap, tag islands, cull buried faces
bk = bpy.data.objects.get(BASE + "_LOD0_orig")
if not bk:
    bk = lod0.copy(); bk.data = lod0.data.copy(); bk.name = BASE + "_LOD0_orig"
    coll.objects.link(bk); bk.hide_set(True); bk.hide_render = True
else:  # re-run: start again from the untouched original
    old = lod0.data; lod0.data = bk.data.copy(); bpy.data.meshes.remove(old)
lod0.data.name = BASE + "_LOD0"

me0 = lod0.data
recs = K.island_records(me0, pal)
bm = bmesh.new(); bm.from_mesh(me0); bm.faces.ensure_lookup_table()
lay = bm.faces.layers.int.get("island") or bm.faces.layers.int.new("island")
for i, r in enumerate(recs):
    for fi in r["faces"]: bm.faces[fi][lay] = i
bmesh.ops.triangulate(bm, faces=bm.faces[:])
report["lod0_buried_removed"] = K.cull_buried(bm, lay)
bm.to_mesh(me0); bm.free()
cells = {i: r["cell"] for i, r in enumerate(recs)}
K.apply_palette(me0, cells, pal)
K.set_flat_normals(me0)
report["lod0_tris"] = len(me0.polygons)

def kind(r):
    if r["closed"] and r["n"] <= 8: return "root"
    if r["closed"] and r["zmin"] < 0.05: return "trunk"
    if r["closed"]: return "blob"
    if r["n"] == 26: return "strand"
    return "branch"
kinds = {i: kind(r) for i, r in enumerate(recs)}
report["kinds"] = dict(collections.Counter(kinds.values()))

TARGETS = {  # tris per island, per LOD
    1: dict(blob=48, strand=18, branch=14, trunk=36, root=6),
    2: dict(blob=28, strand=10, branch=6, trunk=20, root=4),
    3: dict(blob=20, strand=0, branch=0, trunk=10, root=0),
    4: dict(blob=8, strand=2, branch=0, trunk=6, root=0),
}

for lod, tg in TARGETS.items():
    parts = []
    for i, r in enumerate(recs):
        t = tg[kinds[i]]
        if t <= 0: continue
        # decimate from the ORIGINAL closed island (backup), so blobs are still closed
        me = K.mesh_from_faces(bpy.data.objects[BASE + "_LOD0_orig"].data, r["faces"], "_isl")
        v0 = K.mesh_volume(me)
        me = K.decimate_mesh(me, t)
        if kinds[i] == "blob": K.restore_volume(me, v0)
        parts.append((me, i))
    joined = K.join_meshes(parts, "_j")
    for me, _ in parts: bpy.data.meshes.remove(me)
    bm = bmesh.new(); bm.from_mesh(joined); lay = bm.faces.layers.int["island"]
    culled = K.cull_buried(bm, lay)
    bmesh.ops.delete(bm, geom=[f for f in bm.faces if f.calc_area() < 1e-8], context='FACES')
    bm.to_mesh(joined); bm.free()
    K.apply_palette(joined, cells, pal)
    pre = joined.copy()
    K.set_flat_normals(pre)
    K.link_obj(f"{BASE}_LOD{lod}_prenorm", pre, mat, coll, hide=True)
    K.match_normals(joined, me0)
    K.link_obj(f"{BASE}_LOD{lod}", joined, mat, coll)
    report[f"LOD{lod}"] = dict(tris=len(joined.polygons), culled=culled)

# ---- LOD5: one low hull around the foliage (blobs + strands), dominant foliage colour
fol = [i for i, k in kinds.items() if k in ("blob", "strand")]
area = collections.Counter()
for p in me0.polygons:
    i = me0.attributes["island"].data[p.index].value
    if i in fol: area[cells[i]] += p.area
dom = area.most_common(1)[0][0]
pts = [me0.vertices[v].co.copy() for p in me0.polygons if me0.attributes["island"].data[p.index].value in fol for v in p.vertices]
hull = K.bipyramid_shell(pts, sides=5, ring_z=(0.8, 0.2), ring_shrink=(0.95, 0.85), name="_hull")
hull.uv_layers.new(name="UVMap")
hull.attributes.new("island", 'INT', 'FACE')
for d in hull.attributes["island"].data: d.value = 9999
cells5 = dict(cells); cells5[9999] = dom
K.apply_palette(hull, cells5, pal)
pre = hull.copy(); K.set_flat_normals(pre)
K.link_obj(f"{BASE}_LOD5_prenorm", pre, mat, coll, hide=True)
K.match_normals(hull, me0, group_map={9999: fol}, radius_scale=0.5)
K.link_obj(f"{BASE}_LOD5", hull, mat, coll)
report["LOD5"] = dict(tris=len(hull.polygons), colour=dom)

# ---- LOD6: billboard triangle (XZ plane, normal -Y), dominant foliage colour
fz = [c.z for c in pts]; fx = [c.x for c in pts]; fy = [c.y for c in pts]
zlo, zhi = min(fz), max(fz)
w = max(max(fx) - min(fx), max(fy) - min(fy))
cx = (max(fx) + min(fx)) / 2
base_z = zlo + 0.05 * (zhi - zlo); apex_z = zhi + 0.12 * (zhi - zlo); W = 1.25 * w
bb = bpy.data.meshes.new("_bb")
bb.from_pydata([(cx - W / 2, 0, base_z), (cx + W / 2, 0, base_z), (cx, 0, apex_z)], [], [(0, 1, 2)])
bb.uv_layers.new(name="UVMap")
bb.attributes.new("island", 'INT', 'FACE'); bb.attributes["island"].data[0].value = 9999
K.apply_palette(bb, cells5, pal)
bb.normals_split_custom_set([(0, -1, 0)] * 3)
K.link_obj(f"{BASE}_LOD6", bb, mat, coll)
report["LOD6"] = dict(base_z=round(base_z, 2), apex_z=round(apex_z, 2), width=round(W, 2))

# lay them out side by side for review (x offsets only; reset before export)
for k in range(7):
    o = bpy.data.objects.get(f"{BASE}_LOD{k}")
    if o: o.location = (k * 5.5, 0, 0)
result = report
