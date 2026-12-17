"""
STP LOD kit (Blender 5.x) - palette-coloured, flat-shaded prototypes.

Conventions (match the earlier reworks):
  <Base>_LOD0 .. <Base>_LODn objects, scale 1, Z up, pivot at base centre.
  <Base>_LODk_prenorm = same mesh with plain flat normals (kept hidden for comparison).
  Last LOD = single-triangle billboard in the XZ plane, normal (0,-1,0).

Pipeline per LOD:
  1. Per-island collapse decimation (every island is one palette colour, so colours can't bleed).
  2. Delete faces fully buried inside another closed island of the same LOD.
  3. Snap UVs to the palette block centre + rewrite vertex colours from the palette.
  4. Matched normals: each corner gets the area-weighted mean normal of the LOD0 faces of the
     same island around it (same hemisphere as the LOD face), so distant shading matches LOD0.
"""
import bpy, bmesh, math, collections
from mathutils import Vector
from mathutils.bvhtree import BVHTree
from mathutils.kdtree import KDTree

PAL_BLOCK = 32
PALETTE_PATH = r"D:\Unity projects\Shoot The Pig\Assets\HS_LowPoly\ForestEssentials\Textures\T_HS_LP_Palette.png"

# ---------------------------------------------------------------- palette
def palette_pixels(img):
    import os
    if img.size[0] == 0:          # not loaded yet, or the FBX importer pointed it at a non-existent path
        if not os.path.exists(bpy.path.abspath(img.filepath)):
            img.filepath = PALETTE_PATH
        img.reload()
    W, H = img.size
    assert W > 0 and H > 0, "palette image has no pixels (missing file?)"
    return W, H, list(img.pixels)

def preview_material(mat, img):
    """Palette on Base Color with Closest filtering (viewport only; export strips textures)."""
    mat.use_nodes = True; nt = mat.node_tree
    bsdf = next((n for n in nt.nodes if n.type == 'BSDF_PRINCIPLED'), None)
    tex = next((n for n in nt.nodes if n.type == 'TEX_IMAGE'), None) or nt.nodes.new('ShaderNodeTexImage')
    tex.image = img; tex.interpolation = 'Closest'
    if bsdf: nt.links.new(tex.outputs['Color'], bsdf.inputs['Base Color'])

def cell_of_uv(uv, W, H):
    return (min(W // PAL_BLOCK - 1, max(0, int(uv[0] * W) // PAL_BLOCK)),
            min(H // PAL_BLOCK - 1, max(0, int(uv[1] * H) // PAL_BLOCK)))

def cell_uv(cell, W, H):
    return ((cell[0] * PAL_BLOCK + PAL_BLOCK / 2) / W, (cell[1] * PAL_BLOCK + PAL_BLOCK / 2) / H)

def _lin2srgb(v):
    return 12.92 * v if v <= 0.0031308 else 1.055 * v ** (1 / 2.4) - 0.055

def cell_rgba(cell, pal):
    if pal is None or (isinstance(cell, tuple) and cell and cell[0] == "mat"):
        m = NONPAL_MATS[cell[1]] if cell[1] < len(NONPAL_MATS) else None
        c = m.diffuse_color if m else (0.5, 0.5, 0.5, 1)
        return (_lin2srgb(c[0]), _lin2srgb(c[1]), _lin2srgb(c[2]), 1.0)
    W, H, px = pal
    x = cell[0] * PAL_BLOCK + PAL_BLOCK // 2; y = cell[1] * PAL_BLOCK + PAL_BLOCK // 2
    i = (y * W + x) * 4
    return (px[i], px[i + 1], px[i + 2], 1.0)

# ---------------------------------------------------------------- islands
def islands_of(bm):
    rem = set(bm.faces); out = []
    while rem:
        s = rem.pop(); isl = {s}; st = [s]
        while st:
            f = st.pop()
            for e in f.edges:
                for g in e.link_faces:
                    if g in rem:
                        rem.remove(g); isl.add(g); st.append(g)
        out.append(isl)
    return out

def is_closed(isl):
    return all(len(e.link_faces) == 2 for f in isl for e in f.edges)

NONPAL_MATS = []   # non-palette mode: the prototype's materials (cells are ("mat", index))

def island_records(mesh, pal):
    """[{faces:set(idx), cell, closed, n, center, size}] for a mesh.
    pal None = non-palette mode: an island's cell is ("mat", majority material index)."""
    bm = bmesh.new(); bm.from_mesh(mesh); bm.faces.ensure_lookup_table()
    uv = bm.loops.layers.uv.active
    recs = []
    for isl in islands_of(bm):
        if pal is None:
            cells = collections.Counter(("mat", f.material_index) for f in isl)
        else:
            W, H, _ = pal
            cells = collections.Counter(cell_of_uv(f.loops[0][uv].uv, W, H) for f in isl)
        cs = [v.co for f in isl for v in f.verts]
        mn = Vector([min(c[i] for c in cs) for i in range(3)]); mx = Vector([max(c[i] for c in cs) for i in range(3)])
        recs.append(dict(faces={f.index for f in isl}, cell=cells.most_common(1)[0][0], closed=is_closed(isl),
                         n=len(isl), center=(mn + mx) / 2, size=mx - mn, zmin=mn.z, zmax=mx.z))
    bm.free()
    return recs

# ---------------------------------------------------------------- decimation
def mesh_from_faces(src_mesh, face_ids, name):
    bm = bmesh.new(); bm.from_mesh(src_mesh)
    bm.faces.ensure_lookup_table()
    keep = set(face_ids)
    bmesh.ops.delete(bm, geom=[f for f in bm.faces if f.index not in keep], context='FACES')
    bmesh.ops.triangulate(bm, faces=bm.faces[:])
    me = bpy.data.meshes.new(name); bm.to_mesh(me); bm.free()
    return me

def decimate_mesh(me, target_tris):
    n = len(me.polygons)
    if target_tris >= n:
        return me
    tmp = bpy.data.objects.new("_dec_tmp", me)
    bpy.context.scene.collection.objects.link(tmp)
    mod = tmp.modifiers.new("dec", 'DECIMATE')
    mod.decimate_type = 'COLLAPSE'; mod.use_collapse_triangulate = True
    mod.ratio = max(0.001, target_tris / n)
    dg = bpy.context.evaluated_depsgraph_get()
    out = bpy.data.meshes.new_from_object(tmp.evaluated_get(dg))
    bpy.data.objects.remove(tmp); bpy.data.meshes.remove(me)
    return out

def mesh_volume(me):
    v = 0.0
    for p in me.polygons:
        a = me.vertices[p.vertices[0]].co
        for i in range(1, len(p.vertices) - 1):
            b = me.vertices[p.vertices[i]].co; c = me.vertices[p.vertices[i + 1]].co
            v += a.dot(b.cross(c)) / 6.0
    return abs(v)

def bbox_extent(me):
    cs = [v.co for v in me.vertices]
    return Vector([max(c[i] for c in cs) - min(c[i] for c in cs) for i in range(3)])

def restore_volume(me, target_volume, max_scale=1.6, max_extent=None):
    """Scale a decimated closed island about its centroid so it keeps the original volume
    (collapse decimation shrinks convex blobs), but never beyond the original bounding box
    (flat cone tiers would otherwise grow wider)."""
    vol = mesh_volume(me)
    if vol <= 1e-9: return 1.0
    s = min(max_scale, (target_volume / vol) ** (1.0 / 3.0))
    if max_extent is not None:
        e = bbox_extent(me)
        for i in range(3):
            if e[i] > 1e-6: s = min(s, max(1.0, max_extent[i] / e[i]))
    c = sum((v.co for v in me.vertices), Vector()) / len(me.vertices)
    for v in me.vertices: v.co = c + (v.co - c) * s
    return s

def bipyramid_shell(pts, sides=5, ring_z=(0.82, 0.25), ring_shrink=(0.9, 0.8), name="_shell"):
    """Low silhouette shell: apex at top, two rings (fractions of height) sized from the
    support function of pts in each direction, flat bottom cap."""
    zs = [p.z for p in pts]; zlo, zhi = min(zs), max(zs); h = zhi - zlo
    cx = sum(p.x for p in pts) / len(pts); cy = sum(p.y for p in pts) / len(pts)
    verts = [(cx, cy, zhi)]
    for rz, sh in zip(ring_z, ring_shrink):
        z = zlo + rz * h
        for k in range(sides):
            a = 2 * math.pi * (k + (0.5 if rz != ring_z[0] else 0)) / sides
            d = Vector((math.cos(a), math.sin(a), 0))
            r = max((p.x - cx) * d.x + (p.y - cy) * d.y for p in pts) * sh
            verts.append((cx + d.x * r, cy + d.y * r, z))
    faces = []
    r1 = list(range(1, 1 + sides)); r2 = list(range(1 + sides, 1 + 2 * sides))
    for k in range(sides):
        faces.append((0, r1[k], r1[(k + 1) % sides]))
        faces.append((r1[k], r2[k], r1[(k + 1) % sides]))
        faces.append((r1[(k + 1) % sides], r2[k], r2[(k + 1) % sides]))
    for k in range(1, sides - 1):
        faces.append((r2[0], r2[k + 1], r2[k]))
    me = bpy.data.meshes.new(name); me.from_pydata(verts, [], faces); me.update()
    # make sure faces point outwards
    bm = bmesh.new(); bm.from_mesh(me); bmesh.ops.recalc_face_normals(bm, faces=bm.faces[:]); bm.to_mesh(me); bm.free()
    return me

def trunk_prism(pts, z_top, sides=3, name="_trunk"):
    """Open n-sided prism from z=0 to z_top around the given trunk points (no caps)."""
    low = [p for p in pts if p.z < z_top] or pts
    cx = sum(p.x for p in low) / len(low); cy = sum(p.y for p in low) / len(low)
    mid = [p for p in low if p.z > 0.15 * z_top] or low
    r = sum(math.hypot(p.x - cx, p.y - cy) for p in mid) / len(mid)
    verts = []
    for z, rr in ((0.0, r * 1.1), (z_top, r * 0.8)):
        for k in range(sides):
            a = 2 * math.pi * k / sides
            verts.append((cx + math.cos(a) * rr, cy + math.sin(a) * rr, z))
    faces = []
    for k in range(sides):
        a, b = k, (k + 1) % sides
        faces.append((a, b, sides + b)); faces.append((a, sides + b, sides + a))
    me = bpy.data.meshes.new(name); me.from_pydata(verts, [], faces); me.update()
    return me

def profile_shell(pts, sides=5, shrink=0.92, name="_shell"):
    """Data-driven silhouette shell: apex at the top, a ring at the widest height, a ring halfway to the top,
    and (if the widest point is not near the bottom) a ring near the bottom of the foliage. Ring radii come
    from the support function of the points near each ring height, per direction."""
    zs = [p.z for p in pts]; zlo, zhi = min(zs), max(zs); h = max(zhi - zlo, 1e-6)
    cx = sum(p.x for p in pts) / len(pts); cy = sum(p.y for p in pts) / len(pts)
    bins = 10; width = [0.0] * bins
    for p in pts:
        b = min(bins - 1, int((p.z - zlo) / h * bins))
        width[b] = max(width[b], math.hypot(p.x - cx, p.y - cy))
    bmax = max(range(bins), key=lambda b: width[b])
    z_wide = zlo + (bmax + 0.5) / bins * h
    rings_z = []
    if (z_wide - zlo) / h > 0.18:
        rings_z.append(zlo + 0.05 * h)
    rings_z.append(z_wide)
    rings_z.append(z_wide + 0.5 * (zhi - z_wide))
    def ring(z, offset):
        near = [p for p in pts if abs(p.z - z) < 0.12 * h] or pts
        out = []
        for k in range(sides):
            a = 2 * math.pi * (k + offset) / sides
            dx, dy = math.cos(a), math.sin(a)
            r = max(0.05, max((p.x - cx) * dx + (p.y - cy) * dy for p in near)) * shrink
            out.append((cx + dx * r, cy + dy * r, z))
        return out
    verts = [(cx, cy, zhi)]; ring_idx = []
    for i, z in enumerate(reversed(rings_z)):          # top ring first
        start = len(verts); verts += ring(z, 0.5 * (i % 2)); ring_idx.append(list(range(start, start + sides)))
    faces = []
    top = ring_idx[0]
    for k in range(sides): faces.append((0, top[k], top[(k + 1) % sides]))
    for ra, rb in zip(ring_idx, ring_idx[1:]):
        for k in range(sides):
            faces.append((ra[k], rb[k], ra[(k + 1) % sides]))
            faces.append((ra[(k + 1) % sides], rb[k], rb[(k + 1) % sides]))
    bot = ring_idx[-1]
    for k in range(1, sides - 1): faces.append((bot[0], bot[k + 1], bot[k]))
    me = bpy.data.meshes.new(name); me.from_pydata(verts, [], faces); me.update()
    bm = bmesh.new(); bm.from_mesh(me); bmesh.ops.recalc_face_normals(bm, faces=bm.faces[:]); bm.to_mesh(me); bm.free()
    return me, min(rings_z)

# ---------------------------------------------------------------- hidden-face cull
def cull_buried(bm, island_ids_layer):
    """Delete faces whose verts+centre are all inside the SAME other closed island."""
    isl = collections.defaultdict(list)
    for f in bm.faces: isl[f[island_ids_layer]].append(f)
    containers = {}
    for k, fs in isl.items():
        if not is_closed(fs): continue
        vs = list({v for f in fs for v in f.verts}); vi = {v: i for i, v in enumerate(vs)}
        tris = []
        for f in fs:
            for i in range(1, len(f.verts) - 1):
                tris.append((vi[f.verts[0]], vi[f.verts[i]], vi[f.verts[i + 1]]))
        containers[k] = BVHTree.FromPolygons([v.co.copy() for v in vs], tris)
    allc = [v.co for v in bm.verts]
    diag = (Vector([max(c[i] for c in allc) for i in range(3)]) - Vector([min(c[i] for c in allc) for i in range(3)])).length
    eps = max(diag * 1e-3, 1e-6)
    dirs = [Vector((0.9316, 0.3155, 0.1791)).normalized(), Vector((0.1245, 0.8807, 0.4562)).normalized()]
    def hits(o, d, bvh):
        c = 0
        for _ in range(64):
            h = bvh.ray_cast(o, d)[0]
            if h is None: break
            c += 1; o = h + d * eps
        return c
    def inside(p, bvh): return all(hits(p, d, bvh) % 2 == 1 for d in dirs)
    dele = []
    for f in bm.faces:
        pts = [v.co + f.normal * eps for v in f.verts] + [f.calc_center_median() + f.normal * eps]
        for k, bvh in containers.items():
            if k == f[island_ids_layer]: continue
            if all(inside(p, bvh) for p in pts):
                dele.append(f); break
    bmesh.ops.delete(bm, geom=dele, context='FACES')
    bmesh.ops.delete(bm, geom=[v for v in bm.verts if not v.link_faces], context='VERTS')
    return len(dele)

# ---------------------------------------------------------------- colour fix
def apply_palette(me, cells_per_island, pal, island_attr="island"):
    if pal is None:
        # non-palette mode: keep the original per-face materials; synthetic islands (shell/billboard, id >= 9999)
        # get the material of their cell
        ia = me.attributes[island_attr].data
        for p in me.polygons:
            c = cells_per_island.get(ia[p.index].value)
            if ia[p.index].value >= 9999 and isinstance(c, tuple) and c[0] == "mat":
                p.material_index = c[1]
        return
    W, H, _ = pal
    uvl = me.uv_layers.active.data
    col = me.color_attributes.get("Col")
    if col is None:
        col = me.color_attributes.new("Col", 'BYTE_COLOR', 'CORNER')
    ia = me.attributes[island_attr].data
    for p in me.polygons:
        cell = cells_per_island[ia[p.index].value]
        u = cell_uv(cell, W, H); c = cell_rgba(cell, pal)
        for li in p.loop_indices:
            uvl[li].uv = u
            col.data[li].color_srgb = c

# ---------------------------------------------------------------- normals
def set_flat_normals(me):
    me.attributes.get("sharp_face") or me.attributes.new("sharp_face", 'BOOLEAN', 'FACE')
    me.normals_split_custom_set([tuple(p.normal) for p in me.polygons for _ in p.loop_indices])

def match_normals(me, lod0, island_attr="island", radius_scale=0.75, min_radius=0.12, group_map=None):
    """Corner normal = area-weighted mean of LOD0 face normals (same island group, same hemisphere)
    within r of the corner. group_map maps LOD island id -> set of LOD0 island ids (default: same id)."""
    ia0 = lod0.attributes[island_attr].data
    by_isl = collections.defaultdict(list)
    for p in lod0.polygons: by_isl[ia0[p.index].value].append(p.index)
    kds = {}
    for k, ids in by_isl.items():
        kd = KDTree(len(ids))
        for i in ids: kd.insert(lod0.polygons[i].center, i)
        kd.balance(); kds[k] = kd
    ia = me.attributes[island_attr].data
    out = []
    for p in me.polygons:
        groups = group_map[ia[p.index].value] if group_map else [ia[p.index].value]
        groups = [g for g in groups if g in kds]
        vs = [me.vertices[v].co for v in p.vertices]
        maxe = max((vs[i] - vs[i - 1]).length for i in range(len(vs)))
        r0 = max(min_radius, radius_scale * maxe)
        for li in p.loop_indices:
            co = me.vertices[me.loops[li].vertex_index].co
            acc = Vector(); r = r0
            for _ in range(4):
                for g in groups:
                    for c, i, d in kds[g].find_range(co, r):
                        q = lod0.polygons[i]; dp = q.normal.dot(p.normal)
                        if dp <= 0: continue
                        acc += q.normal * q.area * (1.0 - d / r) * dp
                if acc.length > 1e-9: break
                r *= 2
            out.append(tuple(acc.normalized()) if acc.length > 1e-9 else tuple(p.normal))
    me.normals_split_custom_set(out)

# ---------------------------------------------------------------- objects
def link_obj(name, me, mat, coll, hide=False):
    old = bpy.data.objects.get(name)
    if old: bpy.data.objects.remove(old)
    o = bpy.data.objects.new(name, me); me.name = name
    if not me.materials:
        for m in (mat if isinstance(mat, (list, tuple)) else [mat]): me.materials.append(m)
    coll.objects.link(o); o.hide_set(hide); o.hide_render = hide
    return o

def join_meshes(parts, name):
    """parts: list of (mesh, island_id). Returns one mesh with int FACE attr 'island'."""
    bm = bmesh.new()
    for me, iid in parts:
        tmp = bmesh.new(); tmp.from_mesh(me)
        lay = tmp.faces.layers.int.get("island") or tmp.faces.layers.int.new("island")
        for f in tmp.faces: f[lay] = iid
        tme = bpy.data.meshes.new("_t"); tmp.to_mesh(tme); tmp.free()
        bm.from_mesh(tme); bpy.data.meshes.remove(tme)
    out = bpy.data.meshes.new(name); bm.to_mesh(out); bm.free()
    return out

# ---------------------------------------------------------------- review + finalize
def review_render(base, n, path, spacing=None, res=(1800, 560)):
    """Lay LOD0..n-1 side by side, workbench render to path, restore everything. Returns path."""
    import math as _m
    sc = bpy.context.scene
    objs = [bpy.data.objects[f"{base}_LOD{k}"] for k in range(n)]
    dims = objs[0].dimensions
    sp = spacing or max(dims.x, dims.y) * 1.35
    for k, o in enumerate(objs): o.location = (k * sp, 0, 0)
    cam = bpy.data.objects.get("_LODReviewCam")
    if not cam:
        cam = bpy.data.objects.new("_LODReviewCam", bpy.data.cameras.new("_LODReviewCam"))
        sc.collection.objects.link(cam)
    width = sp * (n - 1) + max(dims.x, dims.y) * 1.3
    cam.data.type = 'ORTHO'; cam.data.ortho_scale = max(width, dims.z * 1.3 * res[0] / res[1])
    cam.location = (sp * (n - 1) / 2, -60, dims.z * 0.5); cam.rotation_euler = (_m.radians(90), 0, 0)
    hidden = []
    for o in sc.objects:
        if o not in objs and not o.hide_render: o.hide_render = True; hidden.append(o)
    saved = (sc.render.engine, sc.camera, sc.render.resolution_x, sc.render.resolution_y, sc.render.resolution_percentage, sc.render.filepath)
    sc.camera = cam; sc.render.engine = 'BLENDER_WORKBENCH'
    sc.display.shading.light = 'STUDIO'; sc.display.shading.color_type = 'TEXTURE'
    sc.render.resolution_x, sc.render.resolution_y = res; sc.render.resolution_percentage = 100
    sc.render.filepath = path
    try:
        bpy.ops.render.render(write_still=True)
    finally:
        (sc.render.engine, sc.camera, sc.render.resolution_x, sc.render.resolution_y, sc.render.resolution_percentage, sc.render.filepath) = saved
        for o in hidden: o.hide_render = False
    return path

def finalize(base, n, save=True, strip_materials=True):
    """Final LODs to origin and visible, material slots removed (the FBX would otherwise carry the shared
    palette material into every prototype); everything else into an excluded 'Not exported' collection."""
    sc = bpy.context.scene
    final = {f"{base}_LOD{k}" for k in range(n)}
    col = bpy.data.collections.get("Not exported") or bpy.data.collections.new("Not exported")
    if col.name not in sc.collection.children: sc.collection.children.link(col)
    for o in list(bpy.data.objects):
        if o.name in final:
            o.location = (0, 0, 0); o.hide_render = False
            if strip_materials:
                o.data.materials.clear()
            continue
        for c in list(o.users_collection): c.objects.unlink(o)
        col.objects.link(o)
    def find(lc):
        if lc.collection == col: return lc
        for ch in lc.children:
            r = find(ch)
            if r: return r
    find(bpy.context.view_layer.layer_collection).exclude = True
    for name in final:
        o = bpy.data.objects[name]; o.hide_set(False)
    bpy.data.orphans_purge(do_recursive=True)
    if save and bpy.data.filepath: bpy.ops.wm.save_mainfile()
    return sorted(o.name for o in bpy.context.view_layer.objects)

def mean_colour_uv(me, mats, tex_path=None):
    """Area-weighted mean colour of a textured mesh (UV centroid per face) -> (uv, rgb) of the used texel closest
    to it. For gradient atlases where a far billboard needs one representative texel. None if no image."""
    img = None
    for m in mats:
        if m and m.use_nodes:
            img = next((n.image for n in m.node_tree.nodes if n.type == 'TEX_IMAGE' and n.image), None)
            if img: break
    if (img is None or img.size[0] == 0) and tex_path:
        img = bpy.data.images.load(tex_path, check_existing=True)
    if img is None or img.size[0] == 0:
        return None
    W, H = img.size; px = img.pixels[:]
    uvl = me.uv_layers.active.data
    tot = [0.0, 0.0, 0.0]; area = 0.0; used = {}
    for p in me.polygons:
        u = sum(uvl[li].uv[0] for li in p.loop_indices) / p.loop_total
        v = sum(uvl[li].uv[1] for li in p.loop_indices) / p.loop_total
        x = min(W - 1, max(0, int((u % 1.0) * W))); y = min(H - 1, max(0, int((v % 1.0) * H)))
        i = 4 * (y * W + x); c = px[i:i + 3]
        for k in range(3): tot[k] += c[k] * p.area
        area += p.area; used[(x, y)] = c
    if area <= 0: return None
    mean = [t / area for t in tot]
    (x, y), c = min(used.items(), key=lambda kv: sum((kv[1][k] - mean[k]) ** 2 for k in range(3)))
    return ((x + 0.5) / W, (y + 0.5) / H), list(c)

def compact_material_slots(obj):
    """Remove unused material slots (keeps order). Returns the names of the remaining materials."""
    me = obj.data
    used = sorted({p.material_index for p in me.polygons})
    remap = {old: new for new, old in enumerate(used)}
    mats = [me.materials[i] for i in used]
    for p in me.polygons: p.material_index = remap[p.material_index]
    me.materials.clear()
    for m in mats: me.materials.append(m)
    return [m.name if m else None for m in mats]
