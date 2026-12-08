# STP LOD workflow - notes for Claude (read this first when context was lost)

Project: Unity "Shoot The Pig" at D:\Unity projects\Shoot The Pig. Blender 5.2 via Blender MCP.
Blend files: D:\Blender Projects\Some trees\<Name>_rework.blend (user creates/opens them, prototype already imported + palette image).
Toolkit (this folder, Assets\Scripts\Claude outputs):
  STP_lodkit.py  - library (load into a Blender text block "STP_lodkit.py", then `K = text.as_module()`)
  STP_build.py   - generic builder. Optional per-asset config: bpy.app.driver_namespace["STP_CFG"] = {...} then exec.
  STP_willow_build.py - first (willow-only) version, kept for reference.

## Standard loop per prototype
1. Read file state: objects, images (palette "T_HS_LP_Palette.png*"), texts.
2. Load kit text from disk into Blender text block (overwrite), exec STP_build.py. It:
   applies rot/scale (FBX comes in at rot X 90, scale 0.01), renames to <Base>_LOD0 (Base = name minus "HS_LP_"),
   keeps hidden <Base>_LOD0_orig, triangulates, culls faces buried inside other closed islands,
   per-island collapse decimation (each island = one palette colour -> no colour bleeding),
   volume restore for blobs/fruit, palette snap (UV to block centre + vertex colours rewritten),
   matched normals from LOD0, hidden _prenorm copies, LOD(n-2) = 5-sided shell, last LOD = 1-tri billboard.
3. Review: K.review_render(base, n, tempfile path) then read the PNG back as base64 inside the same
   execute call (screenshots of the Blender window come back BLACK - don't use them).
   Base64 result is big (~1 MB) -> it gets saved to a tool-results file; decode it with python in the container.
   Use a smaller resolution (e.g. 1400x440) to keep it manageable.
4. Adjust CFG targets if needed, rerun (builder restores LOD0 from _orig on rerun).
5. When the user approves (or by default now - user said just go ahead): K.finalize(base, n) -> LODs at origin,
   everything else in excluded "Not exported" collection, file saved. User exports with his Tree/Foliage preset
   (Path Mode Strip, no embedded textures) and does the registry himself.

## Fast path (one Blender call per prototype)
  load STP_lodkit.py + STP_build.py from disk into text blocks (assert a marker string so a stale file is caught),
  bpy.app.driver_namespace["STP_CFG"] = {}  (or overrides), exec STP_build.py, K.review_render(base, n, temp png, res=(1400,440)),
  return {"rep":..., "b64":...}. Result overflows to a tool-results file -> `python3 /home/claude/dec.py` (decodes the
  newest one to /home/claude/review.png and prints rep; recreate dec.py if the container was reset). Then K.finalize(base, n).
  Builder is rerunnable: it finds <Base>_LOD0 and restores it from <Base>_LOD0_orig.

## File writes to the device
  ALWAYS device_stage_files first, then device_commit_files with expectedMtimeMs. force=true gets DENIED.
  Blender reads the files from disk -> sleep ~6 s in the Blender call and assert a marker string.

## Island kinds (classify in STP_build.py)
  tiny (<8 cm: stems) -> LOD1 only | fruit (closed, <30 cm, off ground) | trunk (touches ground, >0.5 m tall)
  root (touches ground, short) | blob (closed foliage) | strand (willow twigs, open 26-tri) | branch (other open).
  Shell LOD gets a 3-sided trunk prism (6 tris) from the ground to 20% up the crown (shell_trunk=False to disable).

## Export
  User exports with his Tree/Foliage FBX preset. Strip Path did NOT stop the material being exported, so finalize()
  clears the material slots of the final LODs (vertex data/UVs/colours survive). The _orig/_prenorm copies keep it.

## Batch mode (STP_batch.py)
  bpy.app.driver_namespace["STP_BATCH"] = dict(names=["Tree_X_01", ...], overwrite=False, cfg={name: {...}}); exec file.
  Per name: finds HS_LP_<name>.fbx under ForestEssentials/Models, read_homefile(use_empty), import, build, review png
  (Temp/stp_review_<base>.png), finalize, save D:/Blender Projects/Some trees/HS_LP_<name>_rework.blend,
  export FBX (user's Tree/Foliage preset values) to ForestEssentialsRework/Models/<same subfolder>/HS_LP_<name>_rework.fbx.
  Then the user clicks Tools/STPTME/Import New Reworked Prototypes (one click) in Unity (ReworkPrototypeImporter.cs).
  /home/claude/dec.py decodes every {"b64":...} in the overflow result to /home/claude/review_<name>.png.

## CRASH RULE (Blender access violation, 2026-12-07)
  NEVER keep a reference to window/screen/scene/view_layer/any bpy datablock across read_homefile/open_mainfile.
  Fetch `win = bpy.context.window_manager.windows[0]` AFTER each file load, then temp_override with it.
  (A stale window from before read_homefile crashed Blender in python313.dll PyType_GenericNew.)
  Avoid open_mainfile inside the same MCP call as other file loads; one file load per call when possible.
  After read_homefile the MCP call has no window context -> wrap operators in temp_override (batch does this).

## Builder rules added 2026-12-07 (conifers)
  - blob targets are (abs, frac): min(abs, max(4, n*frac)) -> small conifer tiers decimate proportionally.
  - restore_volume capped to the original bbox (flat cone tiers grew wider otherwise).
  - green closed island touching the ground = foliage blob, not trunk (cypress/juniper bottom blobs).
  - LOD skipped (and later ones renumbered) when it keeps >= 88% of the previous LOD's tris -> LOD count can be 6.
    Unity importer handles any LOD count.
  - shell mode "profile" (default): rings at widest height, halfway to top, and near the bottom if the widest
    point is high; trunk prism only if the shell doesn't reach the ground.
  - Prefab folder = FBX folder mirrored (Models -> Prefabs). Batch exports into the SOURCE pack subfolder
    (cherry blossoms are in Trees_Fruit in the pack).

## Builder rules added (hollow tree)
  - shell ignores foliage islands whose top is below half the tree height (moss/ground clumps).
  - trunk-dominant tree (foliage starts above 45% of the height): billboard from the ground up over the whole tree,
    trunk colour if the trunk silhouette is bigger. Report shows "trunk_dominant": True ("colour" field is then stale).

## Builder rules added (dead trees)
  - closed, off-ground, brown/grey (r>=g>=b, (r-b)/r < 0.7) island = "wood" (decimated like trunk), not foliage.
    Autumn leaves (saturated orange) stay foliage. Override per island via CFG kind_overrides if needed.
  - no foliage at all -> "dead" mode: extra hard-decimated LOD (dead_far: trunk/wood 5%) instead of a shell,
    billboard from the ground over everything, biggest colour.
  - a LOD is skipped unless it is below 88% of the previous AND at least 4 tris fewer.
  - builder now uses make_lod(tg) / add_lod(mesh, label) helpers.

## Low-poly rules (bushes)
  - closed blobs keep >= 8 tris (or their own count): icosahedron blobs below that flatten into shards.
  - the shell LOD is skipped when it isn't cheaper than the last LOD (bushes: 28-tri shell vs 24).
  -> very low-poly prototypes end up with 3-4 LODs; the importer handles that.

## Prop mode (logs, stumps, fallen trees; later rocks etc.)
  cfg={name: {"mode": "prop"}} in STP_BATCH. Every island decimated by the same fraction per LOD
  (prop_lods = (frac, min tris/island, drop-size frac)), islands smaller than drop*object size removed,
  closed islands volume-restored, no shell, billboard from the ground in the biggest colour.
  Tree mode on horizontal objects was bad (moss became "foliage", open log body collapsed to a wedge at LOD1).
  Do NOT auto-detect by aspect ratio: wide flat tree crowns (Cherry 03) would be misclassified.

## User rules for registry/LOD config
  - Work in groups of 3 (user's choice, known safe).
  - Low-density randomly placed props (branches, logs, stumps...) use the tree settings: chunk-ring mode, no
    distance mode, same prefab LOD distances. Chunk-ring rule: if the first instanced LOD is 1, the prefab LODGroup
    must not show LOD2 closer than where instanced LOD1 starts (avoid 0 -> 1 -> 2 -> 2). Same distances = safe.
  - Only very DENSE things (grass, plants, flowers...) need reconfig (distance mode; can't use chunk rings) ->
    ask the user and write ReworkRegistryOverrides.json before he imports.

## Unity importer facts (ReworkPrototypeImporter.cs)
  - "New" = FBX with no prefab of the same file name anywhere under Prefabs root AND not used by any registry entry
    (the first version only checked the mirrored path -> user moved CB02/03 prefabs to Deciduous -> duplicates at idx 40/41).
  - Menu "Tools/STPTME/Rework Importer - Repair Duplicate Prefabs" fixes such duplicates.
  - Registry overrides: Assets/Scripts/Claude outputs/ReworkRegistryOverrides.json
    { "<EntryName>": { "_template": "<entry>", "<field>": value, "sizeVariability.enabled": true, ... } }
    Ask the user for settings for non-trees, then write this file BEFORE he clicks import.
  - Unity's Editor.log (C:/Users/My PC/AppData/Local/Unity/Editor/Editor.log, granted) contains the importer reports:
    grep "[ReworkImporter]" instead of asking the user to paste the console.

## Gotchas learned
- Palette image may be unloaded (size 0,0) -> cells (-1,-1). The FBX importer often points it at a non-existent
  path next to the FBX. kit.palette_pixels repoints to Assets/HS_LowPoly/ForestEssentials/Textures/T_HS_LP_Palette.png, reloads, asserts.
- Palette = 8x8 grid of 32 px colour blocks; Blender img.pixels are sRGB values -> compare with color_srgb.
- Collapse decimation shrinks round blobs -> restore_volume (cube-root scale about centroid).
- Thin hanging twigs/strands turn into wide bright blades when decimated hard -> drop them at LOD3.
- Convex hull + decimate gives an ugly tent for LOD5 -> use bipyramid_shell instead.
- Even-odd inside test only against CLOSED islands (open branches/trunks give garbage).
- result of execute_blender_code must be a dict.
- Partial failures in a libraries.load loop leave imported objects behind: clean up orphans.
- Old workflow conventions (from earlier reworks): <Base>_LOD0..n, _prenorm, _old; billboard tri in XZ plane normal (0,-1,0);
  registry billboardStartLOD -1 = last LOD.
- Pack facts: LP Forest Essentials, one material M_HS_LP_Palette, flat shaded, vertex colours == palette,
  Beehive_Wild_01 / Vine_Hanging pivot at top. Pipeline script HS_ForestPipelineSetup.cs resets the material on editor load.

## Done list (base -> LOD tris)
- Tree_Willow_01: 1127/730/402/166/74/18/1 (7 LODs) - built with the old willow script (shell has no trunk; hidden by strands anyway)
- Tree_Apple_01: 1133/774/431/234/87/24/1 (7 LODs). 372 buried faces culled from LOD0 (apples/branches inside blobs).
  Defaults of STP_build.py, LOD4 blob=12.
- Tree_Apple_02: 1007/674/392/229/86/24/1 (7 LODs), defaults, 444 buried faces culled. File was unsaved ->
  saved as D:\Blender Projects\Some trees\HS_LP_Tree_Apple_02_rework.blend (naming: HS_LP_<name>_rework.blend).
- Tree_CherryBlossom_01: 739/491/302/181/113/24/1 (7 LODs), defaults, 243 buried culled. Wide flat crown -> wide billboard.
- Tree_CherryBlossom_02: 780/520/312/183/113/24/1, Tree_CherryBlossom_03: 690/487/291/177/110/24/1 (batch, Trees_Fruit)
- Unity importer run 1: CB01 idx 34 reg[39], CB02 idx 35 reg[40], CB03 idx 36 reg[41]. All correct per user.
- Tree_BlueSpruce_01: 363/253/167/121/24/1 (6 LODs, LOD4 skipped). Tree_Cypress_01: 304/203/124/95/59/28/1.
  Tree_Juniper_01: 402/251/156/113/71/28/1. (Trees_Conifers)
- Repair run 22:47: CB02/CB03 back to idx 35/36 (prefabs in Prefabs/Trees_Deciduous, FBX in Models/Trees_Fruit).
  Conifers: BlueSpruce idx 37 reg[42], Cypress 38 [43], Juniper 39 [44].
- Tree_SilverBirch_01: 554/379/227/135/68/34/1. Tree_PaperBirch_01: 581/441/245/163/89/34/1 (two trunks; shell gets the
  biggest one). Tree_SilverBirch_02: 572/391/230/136/67/34/1. Birch bark spots classify as "fruit" (fine).
- User note: a prototype with a different material needs an "...ImpostorInstanced" duplicate material for the registry;
  ask the user if I can't make it.
- Birch import 22:54: PaperBirch_01 idx 40 reg[45], SilverBirch_01 41 [46], SilverBirch_02 42 [47].
- Tree_Orange_01: 1120/794/439/247/100/34/1. Tree_Lemon_01: 1138/781/421/233/90/34/1 (Trees_Fruit).
  Tree_Hollow_01: 368/259/150/77/49/34/1, trunk-dominant brown billboard (Trees_Character).
- Tree_Broken_01: 325/257/177/66/51/43/1 (dead mode, stub + fallen piece). Tree_Burnt_01: 328/242/142/10/5/1 (6 LODs).
  Both in Trees_Character. ALL 17 TREES DONE after this import.
- Prop mode: Tree_Fallen_01 289/216/163/122/22/1 (Trees_Character), Log_01 65/47/31/19/11/1, Stump_01 63/53/45/38/1 (Logs).
  User: these three use tree registry settings (no overrides, no distance mode).
- Prop mode, Logs: Branch_01 56/44/36/24/18/1, Branch_02 46/34/26/16/1, Branch_03 56/44/36/24/18/1. Tree settings.
- Prop mode, tree settings: Log_Hollow_01 331/235/153/93/52/1 (Logs, dark bark is the palette colour),
  Roots_Arch_01 223/166/122/104/46/1 (Logs), Campfire_01 410/302/222/162/130/1 (Campsite; stones keep min tris).
  "Campfire deferred" only meant in-game placement.
- Bush_01 56/41/24/1 (4 LODs), Bush_02 54/41/24/1, Bush_Berry_Red_01 88/24/1 (3 LODs; berries are mostly buried in the
  blobs anyway, gone after LOD0). Tree settings (sparse). Other bushes in pack: Bush_03, Berry_Blue_01, Bramble_01,
  Dead_01, Holly_01, Small_01, Wide_01.
- Bush_Berry_Blue_01 92/16/1 (3 LODs, tree settings). Fern_01 156/102/66/42/30/1, Fern_02 182/119/77/49/35/1
  (prop mode; ~1.2 m wide, 0.3 m tall). Ferns: user wants instanceAlways, no collision; dense-ish ->
  overrides JSON: _template Poppy, distance mode [4.5,7.5,15,30,75,600], keep [1,.9,.8,.7,.55,.2],
  capacity 0 (= global table), slopeAlign 0.5. Dense prototypes in registry for reference: Grass02, Grass003, Wheat,
  Poppy, Tomato, Sunflower1 (all useDistanceLOD + instanceAlways). lodInstanceCapacityOverride <= 0 = global table.
- Flowers (forest, sparser than poppy fields but can be dense in meadows): prop mode with prop_lods=[(0.5,4,0.0)]
  -> 3 LODs: White 56/44/1, Yellow 52/40/1, Red 52/40/1. Deeper prop LODs collapsed the stem+leaf island into a
  huge blade (2-tri stem) - never go below ~4 tris on thin stems. Billboard = petal colour (good for distant colour).
  Overrides: Poppy template, distance [4,40,900], keep [1,.85,.15] (a bit more quality than Poppy), capacity 0, slopeAlign 0.
- Flower_Blue_01 48/36/1, Flower_Purple_01 56/44/1: same flower settings/overrides.
- Rocks (prop mode, tree settings per user, may change later): Rock_Small_01, Small_03, Medium_01, Medium_03 are all
  20-tri icosahedra -> 20/14/8/1 (4 LODs). User now OK with 4 per batch.
  Remaining rocks: Large_01, Large_02, Flat_01, Cliff_01, Cliff_02, Arch_01 (16 on map), Cairn_01 (72) - tree settings.
- Rock_Large_01 35/26/19/12/1, Rock_Large_02 35/26/20/12/1 (two-part rocks), Rock_Flat_01 20/14/8/1,
  Rock_Cliff_01 20/14/8/1, Rock_Cliff_02 20/14/8/1. Tree settings. Flagged: cliff pieces are stacked into big
  cliffs -> triangle billboards may sawtooth at distance; option = never billboard (keep 8-tri mesh to cull).
- Rock_Arch_01 343/257/169/105/42/1 (Rocks), Cairn_01 120/96/72/48/1 with gentler prop_lods
  [(0.8,12,0),(0.6,10,0),(0.4,8,0)] - default prop LODs flattened the stacked flat stones and opened gaps from LOD1.
  Tip: stacked thin pieces -> gentler prop_lods. ALL ROCKS DONE. Cliff billboards: user may switch to squares in the
  post-decoration testing pass.
- Water (prop mode, Water folder): LilyPads_01 449/329/215/99/50/1 with FLAT billboard (cfg billboard flat=True:
  horizontal tri covering the footprint, normal +Z) + override billboardStartLOD 99 so it renders as a mesh seen from
  above. Reeds_01 184/150/122/100/60/1 (2.1 m tall). Plants_01 55/46/1.
  Overrides (Poppy template, more quality, less dense): LilyPads [6,12,25,50,100,600] keep [1,1,.9,.8,.7,.4];
  Reeds [6,12,25,50,100,800] keep [1,.95,.9,.8,.7,.3]; Plants [6,50,800] keep [1,.9,.3]. slopeAlign 0, capacity 0.
- Mushroom_Red_01 79/41/1, Mushroom_Red_02 69/38/1, Mushroom_Brown_01 44/22/1 (Mushrooms): flower prop_lods
  [(0.5,4,0)] and the flower overrides (user: flower sized).
- Ground details (GroundDetails folder, prop mode): Pebbles_01 157/112/80/64/48/1, Pebbles_02 120/84/60/48/36/1,
  Twigs_01 60/42/30/24/18/1, Pinecone_01 60/50/36/1, Pinecone_02 56/48/36/1, Mound_02 20/1 (prop_lods=[] -> LOD0 +
  billboard; 60 buried faces = 3 pebbles fully inside the mound). Mound = sparse, tree settings (no override).
  Overrides: pebbles/twigs dense [4,10,20,40,80,400] keep [1,.95,.9,.85,.6,.15] slopeAlign 1;
  pinecones "distance but not aggressive" [5,15,40,300] keep [1,1,.9,.5].
- Wildlife (Wildlife folder, prop mode, tree settings except feathers): Nest_Bird_01 317/254/176/1,
  Beehive_Wild_01 285/214/152/93/45/1 (pivot at top kept; billboard hangs below), Antlers_01 204/154/114/55/12/1,
  SpiderWeb_01 348/162 with NO billboard (cfg billboard none=True) + override billboardStartLOD 99 (a solid grey
  triangle would be wrong for a see-through web), Ground_Feathers_01 48/40/1 flat billboard + Poppy-based dense
  override [4,30,300] keep [1,.85,.3], slopeAlign 1, billboardStartLOD 99.
- Other packs ARE imported: Grass4/Grass5 at Assets/Nature/GrassAndFlowers/Grass/Models (same pack as the Sunflower
  reworks), sugar cane at AGWYN's Low Poly Destructible Vegetation/Models/Misc_SugarCane(.fbx, _Crown, _Stump).
  They do NOT use the HS palette -> builder palette assumptions (one colour per island, palette snap) don't hold;
  need a texture-agnostic path + their own ImpostorInstanced materials. Check before running.

## Other packs (non-palette) - done 2026-12-08
  Builder cfg {"palette": False}: island cell = ("mat", material index), original per-face materials kept, no palette
  snap; shell/billboard face gets the dominant material (force with cfg "billboard_cell": ["mat", k]); unused slots
  compacted per LOD -> report["lod_slots"]; finalize keeps materials (they define submeshes; Unity Material Creation
  None). Batch cfg "src_path" + "dst_dir" for sources outside ForestEssentials (blend/FBX named <name>_rework).
  Importer overrides for these: "_fbx", "_prefabDir", "_materials" {slot: "x.mat" | "model.fbx#Mat"}, "_lodSlots"
  (copy from lod_slots), "_impostorDir"; it creates "<slot>_ImpostorInstanced.mat" from Flower1Leaves_ImpostorInstanced
  with the source colour. Grass4 412/144/92/52/30/1, Grass5 1236/432/276/156/90/1 (Grass02 template, distance),
  Misc_SugarCane 803/278/212/100/32/1 (Wheat template, distance; billboard forced to SugarCane colour).
  ALL 68 PROTOTYPES BUILT after this.
