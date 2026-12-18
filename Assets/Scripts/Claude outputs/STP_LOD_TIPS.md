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

## Forest variants of the dead-wood props (2026-12-15, user's mixes plan)
  Per forest, Hollow/Broken/Burnt/Fallen/Log/Stump/Log_Hollow get a variant built from the forest's dominant tree, and
  Branch_01-03 + Ground_Twigs_01 a recolour. Plan + order are in C:/Users/My PC/Desktop/plan/current subplan.txt
  (Oak -> Fir -> Dark -> Light(Silver Birch 01) -> Blue spruce; jungle/swamp/beach use the originals).
  - Oak/Dark/Fir trees are SimpleNaturePack (Tree_03/02/05): texture NaturePackLite_Texture_01.png is a palette of
    32 px cells in the top-left (cell(c,r) uv = ((16+32c)/1024, (1024-16-32r)/1024)). Oak bark = cell(2,0),
    dark bark (1,0), sapwood (4,7), heartwood ring (6,0), leaf green (4,5).
  - Build: one Blender file per variant D:/Blender Projects/Some trees/<Name>_<Forest>_rework.blend, generator script
    as a text block (<Name>_<Forest>_build.py), references (tree, HS original, camera, ground) in the excluded
    "Not exported" collection. Simple props (stump, log): hand-made LODs in the generator. Props made of the tree's
    own geometry (fallen tree): LOD kit prop mode with {"palette": False}, then FIX THE BILLBOARD UV (it comes out
    grey) to the bark cell, then K.finalize(base, n, strip_materials=False) (keeps the Nature_Mat_01 slot).
  - Export with the batch FBX preset to ForestEssentialsRework/Models/<subfolder>/<Name>_<Forest>_rework.fbx
    (entry name = file name minus _rework). Overrides JSON per variant: "_template": <original entry>,
    "_materials": {"Nature_Mat_01": SimpleNaturePack_Texture_01.mat}, "_lodSlots": [["Nature_Mat_01"]] * n,
    "_impostorMaterials": {"Nature_Mat_01": ..._CustomInstancingPipeline_forTree03.mat} (importer option added
    2026-12-15: existing registry material instead of a colour copy).
  - USER RULES: show renders and ASK before every export. NO MOSS on any variant (procedural moss later).
    Oak fallen tree: no root plate (oaks root deep); stumps may show a few low root flares.
    Exposed roots: most blue spruce, a lot fir, least oak/birch.
  - Done: Stump_01_Oak 102/50/30/10/1, Log_01_Oak 100/52/32/12/1, Tree_Fallen_01_Oak 196/136/88/48/24/1
    (Tree_03 wood laid down, roll 280 deg, base end = stump cross-section on LOD0, uniform sapwood on LOD1-4 because
    the kit decimation mixed the ring colours - do the same for every cut end that goes through the LOD kit),
    Tree_Broken_01_Oak 226/156/102/56/26/1 (Tree_03 wood snapped at 1.25 m, fork lying beside, jagged pale break).
  - DROPPED: Tree_Hollow_01 variants (user 2026-12-15). Original hollow stays in the jungle only; trunk openings,
    moss and tree-attached objects (nests, beehives) become procedural features later. An abandoned
    D:/Blender Projects/Some trees/Tree_Hollow_01_Oak_rework.blend exists (never exported) - ignore it.
  - Tree_Burnt_01_Oak 136/92/58/32/16/1 (user shortened the branch ends by hand in Blender: lightning broke them off;
    rebuilt LODs from the edited LOD0 by copying it into _orig first - the builder restores LOD0 from _orig!),
    Log_Hollow_01_Oak 170/80/32/16/1 (procedural tube, inside dark brown near the ends + black middle). OAK DONE.
  - Recolours (Branch_01-03, Ground_Twigs_01) ONLY for Fir (trunk 0.47,0.35,0.21) and Light (white birch bark).
    Originals are 0.37,0.26,0.15 = same as Oak/Dark/Blue spruce trunks -> those keep the originals (user agreed).
  - Next: Fir (Tree_05) - stump, log, fallen, broken, burnt, log hollow (more exposed roots than oak, dead trees
    rarer), then Fir recolours; then Dark (Tree_02), Light (Silver Birch 01, HS palette!), Blue spruce (HS palette).
  - FIR DONE (2026-12-15), all procedural on Tree_05 (6-sided, ANG/JIT read from its z<-0.4 base verts, bark cell (3,1),
    dark (2,1)): Stump 96/44/26/7/1 (roots ~45% by user choice), Log 80/40/24/8/1, Fallen 132/66/39/12/1 (whorls of 3
    stubs, no root plate), Broken 123/99/70/21/1 (12-point jagged breaks: 6 sides only give 3 splinters = pencil tip),
    Burnt 108/84/48/12/1 (closed: bottom cap + stub caps, stub bases sunk to 0.55 r), Log_Hollow 132/60/48/12/1,
    recolours Branch_01/02/03_Fir + Ground_Twigs_01_Fir (HS reworks, all UVs -> (3,1), Nature_Mat_01; one blend
    Branches_Twigs_Fir_rework.blend, exported per collection with use_selection). Registry material forTree05.
  - USER RULES added: burnt = fully charred (no unburnt patches; also fixed on Oak burnt). Prefer closed meshes for
    LOD0 (stub bases inside trunk, capped); existing open stub bases/stump bottoms left as is unless flagged.
  - Next: Dark (Tree_02, SimpleNaturePack, registry material ..._forTree02), no recolours; then Light (Silver Birch 01,
    HS palette, + recolours white birch); then Blue spruce (HS palette, no recolours).
  - DARK DONE (2026-12-15), all procedural on Tree_02 (5-sided slender conifer, 4.4 m; ANG/JIT from verts with
    z < zmin+0.05; bark (1,0), dark (0,0)); every LOD0 closed (stub bases at 0.55 r + capped, bottom caps, closed roots):
    Stump 110/37/23/7/1, Log 74/34/20/8/1, Fallen 152/64/34/12/1 (4.2 m), Broken 136/86/57/21/1 (10-point breaks,
    snap 1.4 m + 2.8 m top), Burnt 110/90/56/12/1 (3.4 m, char greys only). Registry material forTree02.
  - NOTE (user): the trunk spikes on fallen/broken variants stand for the part normally hidden inside the canopy. When
    canopies become see-through from inside, live trees need those spikes too (logged in current subplan).
  - Next: Light (Silver Birch 01, HS palette, mesh variants + white-birch recolours of Branch_01-03/Ground_Twigs_01),
    then Blue spruce (HS palette, no recolours).
  - LIGHT DONE (2026-12-15), procedural on HS Silver Birch 01 rework (8-sided, radius ~0.26, 5.4 m). HS palette
    T_HS_LP_Palette (256px, 8x8 cells of 32 px -> same cell() formula). Blender material named M_HS_LP_Forest;
    overrides _materials -> ForestEssentialsRework/Materials/M_HS_LP_Forest.mat, _impostorMaterials ->
    M_HS_LP_Forest_ImpostorInstanced.mat (= importer defaults). Cells: white bark (3,0), alt (0,6), dark dashes (4,0),
    grey base (2,0)/(7,1), rim (2,0), cream wood (3,2), tan centre (5,0), inner rot (1,0), black (3,6), char (1,6)/(3,6)/(4,0).
    Lenticel dashes = thin extra rings (3-4 cm) with 3 of 8 faces dark, LOD0 only (~16 tris per band).
    Stump 204/68/32/10/1, Log 232/52/32/12/1, Fallen 364/114/51/16/1 (new birch generator: broadleaf branches),
    Broken 346/135/91/28/1, Burnt 100/68/44/16/1, Log_Hollow 268/80/64/16/1; recolours Branch_01/02/03 +
    Ground_Twigs_01 _Light (bands by position along the long axis so all LODs match). User: dead wood is sparse, some
    extra LOD0 cost is fine as long as it's not absurd.
  - GOTCHA: per-collection export with use_selection silently skips HIDDEN objects (hide_set) - Branch_01_Light first
    exported LOD0 only. Unhide + verify the selection count before exporting; re-import to check LOD count.
  - Next: Blue spruce (HS palette, no recolours): Stump, Log, Fallen, Broken, Burnt.
  - BLUE SPRUCE DONE (2026-12-15), procedural on HS Blue Spruce 01 rework (8-sided, r ~0.27, 6.1 m; its base has 3
    root-flare verts -> read the trunk ring with 0.24 < |xy| < 0.31). HS palette: bark (1,0), grey-brown (4,5) (NOT (4,6),
    that cell is orange), rim (5,0), sapwood (3,2), heartwood (2,2). Stump 170/58/34/10/1 (9 roots, longest of all),
    Log 136/52/32/12/1 (Light log generator, marks off), Fallen 212/100/53/16/1 (root plate tried and dropped by user:
    read as a nail head; plain cut end instead), Broken 196/131/93/28/1 (16-point breaks), Burnt 152/120/68/16/1.
  - Whole-scene exports (use_selection=False) DO include viewport-hidden LODs (verified by re-import); only
    selection-based exports skip hidden objects.
  - ALL FOREST VARIANTS DONE: 28 mesh variants (Oak 6, Fir 6, Dark 5, Light 6, Blue spruce 5) + 8 recolours (Fir, Light).
    Next: forest mixes (discuss with the user first).

## Desert pack (EmaceArt - raft on the desert), 2026-12-17
  27 objects from the user's list (subplan top). Pack ships LOD0-2 per FBX; the builder takes <name>_LOD0 and replaces
  the rest. One 132 px gradient-strip texture (Textures/texture.png), materials Material_standard/organic differ only in
  smoothness. Batch cfg per name: mode prop, palette False, billboard_uv "mean" (NEW: billboard UV = LOD0 texel closest
  to the area-weighted mean colour; needs tex_path), src_path Meshes/EA04_Env_<name>.fbx, dst_dir Rework/Models,
  blend_dir D:/Blender Projects/Desert. Entry names = pack names minus "EA04_Env_" ('.001' kept).
  NEW batch flag export=False: build + review renders only; rerun with export=True after approval (deterministic).
  Cacti prop_lods [(0.7,12,0),(0.45,10,0.04),(0.25,8,0.08)]; Cactus_01a/Dry_01a gentler [(0.8,12,0),(0.6,10,0)].
  Terrain_Rock_Desert_01a-c: billboard none + billboardStartLOD 99 (user: no billboard on big cliffs).
  Registry: rocks/cliffs _template Rock_Large_01, cacti Stump_01, grass Fern_01 + distance mode.
  Impostor materials: Materials/Material_<standard|organic> customInstancingPipeline.mat (copy of forRock05, texture
  swapped). Grass_Dry_01b.001 is actually green (same UVs as Grass_01b).
  objectRadius for rocks: existing rocks use ~0.55 x max horizontal extent (groundCoverClearRadius ~0.37 x).

## Split cliff pieces (EmaceArt grey clusters), 2026-12-18
  The Rocks_Gray cluster models are separate pillars (loose mesh islands, ~24 verts each). Split per model by
  pillar height: Main = islands >= 0.6 x tallest, Small = the rest. Parts saved as .blend (one object, the pack's
  own transform kept: rot X 90, scale 1; origin moved to the part's bottom-centre) in D:/Blender Projects/Desert/split.
  Do NOT round-trip the parts through FBX with the rework export preset: they come back x100 and flipped.
  NEW batch cfg src_blend (instead of src_path): the source object is appended from that .blend and selected.
  Always pass base=<entry name> for other-pack sources: the build bakes the object's rotation into the mesh only
  when the source object's name differs from <base>_LOD0; without it LOD1+ lie on their side.
  Entries: Rocks_Gray_01a_Main/_Small, 01c_Main/_Small, 01b_Main and the 02 twins (02a.001, 02c, 02b.001).
