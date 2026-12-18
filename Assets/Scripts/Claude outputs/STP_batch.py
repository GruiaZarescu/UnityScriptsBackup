"""
STP batch (BUILDONLY-v3, src_blend): find -> import -> build LODs -> review render -> finalize -> save .blend -> export FBX.
Set bpy.app.driver_namespace["STP_BATCH"] = dict(names=[...], overwrite=False, cfg={name: {...}}) then exec.
Result: dict per name with report + review png path.
"""
import bpy, os, glob, tempfile

KIT_DIR = r"D:\Unity projects\Shoot The Pig\Assets\Scripts\Claude outputs"
SRC_ROOT = r"D:\Unity projects\Shoot The Pig\Assets\HS_LowPoly\ForestEssentials\Models"
DST_ROOT = r"D:\Unity projects\Shoot The Pig\Assets\HS_LowPoly\ForestEssentialsRework\Models"
BLEND_DIR = r"D:\Blender Projects\Some trees"

# the user's "Tree/Foliage" FBX export preset
FBX_EXPORT = dict(
    use_selection=False, use_visible=False, use_active_collection=False, global_scale=1.0,
    apply_unit_scale=True, apply_scale_options='FBX_SCALE_NONE', use_space_transform=True,
    bake_space_transform=True, object_types={'MESH'}, use_mesh_modifiers=True,
    use_mesh_modifiers_render=True, mesh_smooth_type='OFF', colors_type='SRGB',
    prioritize_active_color=False, use_subsurf=False, use_mesh_edges=False, use_tspace=False,
    use_triangles=False, use_custom_props=False, add_leaf_bones=False, bake_anim=False,
    path_mode='AUTO', embed_textures=False, batch_mode='OFF', axis_forward='-Z', axis_up='Y')

def load_texts():
    for fn in ("STP_lodkit.py", "STP_build.py"):
        s = open(os.path.join(KIT_DIR, fn), encoding="utf-8").read()
        t = bpy.data.texts.get(fn) or bpy.data.texts.new(fn)
        t.clear(); t.write(s)
    return bpy.data.texts["STP_lodkit.py"].as_module()

def find_fbx(name):
    if os.path.isabs(name) or name.lower().endswith(".fbx"):
        raise RuntimeError("pass other-pack sources via cfg[name]['src_path']")
    hits = [p for p in glob.glob(os.path.join(SRC_ROOT, "**", "*.fbx"), recursive=True)
            if os.path.splitext(os.path.basename(p))[0].lower() == ("hs_lp_" + name).lower()]
    if len(hits) != 1:
        raise RuntimeError(f"{name}: expected 1 source FBX, found {len(hits)}: {hits}")
    return hits[0]

def process(name, overwrite=False, cfg=None, export=True):
    cfg = cfg or {}
    if cfg.get("src_path") or cfg.get("src_blend"):
        # other packs: explicit source FBX (or src_blend: a .blend holding the source object, e.g. a part split
        # off a pack model) and output folder; file names keep the pack's own naming
        src = cfg.get("src_path") or cfg["src_blend"]
        blend = os.path.join(cfg.get("blend_dir", BLEND_DIR), f"{name}_rework.blend")
        out_fbx = os.path.join(cfg["dst_dir"], f"{name}_rework.fbx")
        sub = ""
    else:
        src = find_fbx(name)
        sub = os.path.relpath(os.path.dirname(src), SRC_ROOT)
        blend = os.path.join(BLEND_DIR, f"HS_LP_{name}_rework.blend")
        out_fbx = os.path.join(DST_ROOT, sub, f"HS_LP_{name}_rework.fbx")
    if not overwrite and (os.path.exists(blend) or os.path.exists(out_fbx)):
        raise RuntimeError(f"{name}: output exists ({blend} / {out_fbx}); pass overwrite=True")

    bpy.ops.wm.read_homefile(use_empty=True)
    win = bpy.context.window_manager.windows[0]
    with bpy.context.temp_override(window=win, screen=win.screen, scene=win.scene, view_layer=win.view_layer):
        return _process(name, src, sub, blend, out_fbx, cfg, export)

def _process(name, src, sub, blend, out_fbx, cfg, export=True):
    K = load_texts()
    if src.lower().endswith(".blend"):
        with bpy.data.libraries.load(src, link=False) as (data_from, data_to):
            data_to.objects = [n for n in data_from.objects]
        for o in data_to.objects:
            if o is not None:
                bpy.context.scene.collection.objects.link(o)
                o.select_set(True)   # like a fresh FBX import: the build applies transforms to the selection
                bpy.context.view_layer.objects.active = o
    else:
        bpy.ops.import_scene.fbx(filepath=src)
    rx = (cfg or {}).get("pre_rot_x")   # degrees about X, baked into the mesh data (Y-up packs Blender reads as Z-up, e.g. the Emilulz rose: +90)
    if rx:
        import math, mathutils
        for o in bpy.data.objects:
            if o.type == 'MESH': o.data.transform(mathutils.Matrix.Rotation(math.radians(rx), 4, 'X')); o.data.update()
    nonpal = (cfg or {}).get("palette") is False
    if not nonpal and not any(i.name.startswith("T_HS_LP_Palette") for i in bpy.data.images):
        bpy.data.images.load(K.PALETTE_PATH, check_existing=True)
    bpy.app.driver_namespace["STP_CFG"] = {k: v for k, v in (cfg or {}).items() if k not in ("src_path", "src_blend", "dst_dir", "blend_dir", "pre_rot_x")}
    ns = {}
    exec(compile(bpy.data.texts["STP_build.py"].as_string(), "STP_build.py", "exec"), ns)
    rep = ns["result"]
    base, n = rep["base"], rep["n_lods"]
    png = K.review_render(base, n, os.path.join(tempfile.gettempdir(), f"stp_review_{base}.png"), res=(1100, 340))
    K.finalize(base, n, save=False, strip_materials=not nonpal)
    os.makedirs(os.path.dirname(blend), exist_ok=True)
    bpy.ops.wm.save_as_mainfile(filepath=blend)
    if export:   # export=False: build + review only (user approves the renders first, then rerun with export=True)
        os.makedirs(os.path.dirname(out_fbx), exist_ok=True)
        bpy.ops.export_scene.fbx(filepath=out_fbx, **FBX_EXPORT)
    rep.update(src=src, blend=blend, fbx=out_fbx if export else None, png=png)
    return rep

cfgb = bpy.app.driver_namespace.get("STP_BATCH", {})
out = {}
for nm in cfgb.get("names", []):
    try:
        out[nm] = process(nm, cfgb.get("overwrite", False), cfgb.get("cfg", {}).get(nm), cfgb.get("export", True))
    except Exception as e:
        import traceback
        out[nm] = {"error": str(e), "trace": traceback.format_exc()[-1500:]}
result = out
