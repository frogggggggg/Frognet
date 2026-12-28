# Rendering: cell shaders, focus sweep, sky, misc visuals

Files: `BloodCellCore.hlsl`, `BloodCellForward.hlsl`, `BloodCellTriplanar.shader`, `FocusSweep.cs`,
`FocusSweep.*`, `FocusSweepDepthFeature.cs`, `TransparentDepthForPost*`,
`AstrophageCrystalTop.shader`, `SkyboxCache.cs`, `StylizedCellSky*`, `AmbientParticles.*`, `HoloMap*`, `FarBlur.*`.
Stream fade / atmosphere (`World/StreamFade.hlsl`) is in `World/CLAUDE.md`.

## Style
**Stylized, cel shaded; the user doesn't want lighting or shadows.** Real-time shadows are off in every URP tier
(Laptop / PC / Mobile RP assets): on the laptop iGPU they were ~15 ms of a ~24 ms frame, nearly all the cells'
tessellated ShadowCaster. If they come back: `EdgeFactor` caps tessellation at 4 in orthographic views (a directional
light's cascades sat a few metres from everything and tessellated every patch round the player to `_TessMax`).

## Cell shader family
`BloodCellCore.hlsl` (properties, noise, ripple, bump, depth fragments) and `BloodCellForward.hlsl` (cel/PBR lighting,
`CellShade`) were cut verbatim out of `BloodCellTriplanar.shader` so cells, legs, rope beads and white cells share one
code path. `BloodCellTriplanar` keeps tessellation (for planets); legs use `_TessMax = 1`. Displaces along UV3
(`Cells/CLAUDE.md`). `CELL_TENDRILS` (blight), `CELL_BURST` (cell death; both `Player/CLAUDE.md`) and `STREAM_FADE_OBJECTS` live here too.
- **Tessellation** (`EdgeFactor`): the original density (`_TessDensity` pieces per radian, ortho capped at 4), raised
  where a live ripple's ring band crosses an edge (`RippleEdgeFactor`: 4 pieces per wavelength, up to 64, while a
  wavelength is >= 12 px: the cylinder / cube's long faces rippled in coarse steps). The displaced relief is band-limited
  near a live ripple band by how much denser the ripple makes the mesh (`ReliefAt` band, 1 elsewhere = as before), so extra
  vertices sharpen ripples, not lumps; and its amplitude eases off (cap / wanted pieces) where the mesh's own edges want
  more pieces than `_TessMax` (64 in a ripple band) gives: the edge length per position is baked in UV3.w (Surface),
  interpolated, so shared edges agree (a cylinder's capped long sides sampled the lumps as spikes). **Everything that
  moves a vertex is a function of per-position data, never per patch:** a per-patch value displaced a shared vertex
  differently in each neighbour and the seams spiked (cylinder, cube). **Phong only at smooth positions** (`PhongCorner`;
  UV3.w < 0 = a hard edge, flat there): split normals bowed a cylinder's rim one way on the cap and another on the side
  and opened a seam round both ends. Hard-edged meshes lose the Phong rounding (their faces were flat anyway). **Don't thin by facing or screen size:** tried 2026-11-14 (facing patches at a third): the relief went spiky on
  big flat triangles and ripples coarse, for ~0 ms (Perf "cells untessellated" measured nothing). Perf experiment kept.
- **Noise LOD by pixel footprint:** `SurfaceHeight(p, fade, PixelMetres(posWS))` (`FBM3DLod`): each fBm octave fades to
  its mean (0.5, flat) between 0.15 and 0.4 cycles per pixel, in every stage (distance-based, no derivatives), so far
  cells go smooth instead of speckled / moire and displacement stops crawling. Used by cells (frag + domain), legs,
  white cells; rope beads use the unfiltered overload (their map isn't metres). `DetailFade` still applies on top.
- **Far tone** (`FarTone`, in `CellShade`): as the lumps' first octave fades by footprint (~60-150 m on Cell), the
  albedo height leans from their mean 0.5 to `_FarTone` (Cell.mat 0.7; 0 = off). Cell's ridges are red and valleys
  dark blue, so the plain mean read as muddy purple far away. Don't add coarse blotches instead (tried "far mottle",
  3 m two-octave noise: blue patches, cells read as jellybeans, not red cells).

Tunables in FocusSweep, HoloMap, AmbientParticles and SkyboxCache are constants (the scene's values; SkyboxCache's
code defaults); only references stay serialized (FocusSweep: point, camera, material, DOF volume; AmbientParticles:
camera, speed source; SkyboxCache: `useCache`, which Perf toggles). Shaders are found by name (ViralBuildAssets keeps
them in builds). The renderer features keep their `Settings` classes as is (referenced by the URP renderer assets).

- **Liquid marbling + form** (`BloodCellForward.hlsl`, CellShade, constants `MARBLE_*` / `FORM_*`): slow domain-warped
  swirls of darker / lighter haemoglobin with a thin bright seam, drifting (the user: red cells liquid, not textured);
  albedo only; fades by pixel footprint to its average (seam first), so nothing brightens or crawls with distance.
  Replaced a Worley "pebble" membrane (read as rock / reptile skin). Form = the geometric facing in 3 hard bands at one
  strength (0.6) at every distance. **Nothing on a cell may change visibly with distance:** detail fades only near
  the pixel limit (2-4 px a cycle: FBM octaves, swirls, the coarse layer), FarTone off; earlier fades / a distance-
  rising form read as the texture revealing itself as you approached (the user: cheap). Cell.mat: relief kept terrain-like (lumps 1.6 / m,
  displace 0.5, bump 1.8, detail 1: the user wants ground with varying heights; halving them read flat), colour steps 3
  (crisp: a smooth gradient read blurry, "horribly low quality"), deep colour crimson (navy valleys read muddy purple),
  gloss 0.62, no distance detail fade (Distant* multipliers 1: the per-octave pixel-footprint filter already
  thins detail; the 20-100 m fade read as texture visibly fading in, "cheap"). The liquid feel is the marbling + gloss on top of that relief, not a smoother surface.

## Focus sweep (`FocusSweep.cs`)
**Look (FocusSweep.mat): the blue blueprint (navy fill, blue background, white grid / outlines, scanlines) is what
the user likes: keep it** (a plum restyle was undone at once). Only the wavefront changed (2026-11-14): a thin smooth
rim (`_RingSegments` 0, `_RingWidth` 0.012, 3 echoes); the wide dashed 0.3 band read as a silly sunburst. The head view
(GenomeView) takes its fill / outline from this material.
- Play mode only (no ExecuteAlways). 0.5 s, exponential ease-in. Sweep starts from the impact under the virus (surface
  point captured on trigger, pinned in the surface's space); ripple echoes trail the front. Drawn with the `FocusSweep.mat` asset itself (edit it live;
  per-frame values via a property block). Outlines within 2.5 m of the player (nearest outline tap, world
  position from depth) use the material's Player Outline colour. Fades depth of field while the sweep covers the
  screen (its outlines were blurred into a glow). Global `_InvertSweep` = centre + eased progress, zeroed at the end.
- **Backs:** while sweeping (play mode), cell materials go `_Cull` Off (restored after; shared assets) and global
  keyword `INVERT_BACKFACES` makes BloodCellTriplanar's colour and depth passes drop front faces inside the sweep
  circle (`InvertSweepClip` in BloodCellCore, same clip-space maths as FocusSweep), so depth outlines trace the
  insides. Shadow pass untouched.
- **Plain outlines:** inside the circle (`InvertSweepCover`) cells drop texture displacement and bump but keep ripples
  (the user wants ripples outlined). The sweep compares the scene normals texture (requested by
  FocusSweepDepthFeature), not normals rebuilt from depth (faceted every triangle). Rule: smooth-shaded
  surfaces show no geometry, only silhouettes and real hard edges.
- X-ray things only inside the circle (Overlay+10, ZTest Always): InjectionDrillXRay, ResourceCore, rope base cores.
  Their circle test is `FocusSweep.hlsl` (`SweepCover`; include it, don't copy it). Cell interiors
  (`Assets/Viral/Cells`) use it at Overlay+6..8 with ZTest LEqual (cells keep only back faces in depth there).
- `FocusSweepDepthFeature`: only while `FocusSweep.AnyShowing`; transparents (queues 2501-3999, all layers, hard-coded)
  into R16 `_TransparentSceneDepthTexture` before transparents + requests depth & normals. Kept separate from
  TransparentDepthForPost (different event, target, purpose; Perf's experiments toggle each). Back faces: BloodCellTriplanar
  materials only (hard-coded). No debug views / contours / test menus: inspect with the Frame Debugger.

## Anti-aliasing
**SMAA, Low quality, for every machine** (set on the camera at start by `UniversalCamera.Awake`, not in the scene):
the user wants one setting that runs anywhere. Edges only (FXAA softens the whole image: the cells' detail must stay
crisp); ~1.5x FXAA's cost. Cel shading's hard bands shimmered with none. Don't use TAA (smears fast motion: dashes,
spinning legs, swarms) or MSAA (tessellated cells, and it doesn't fix shading edges).

## Soft outlines (`SoftOutline.cs` + `Hidden/SoftOutline`)
A thin line on the near side of every depth step: per axis, the two neighbours' average depth lies well behind the
pixel (relative to its depth: 2-7%), the second difference, so flat slopes and grazing surfaces never streak. The line
**multiplies** the pixel's own colour (0.45 at full: a darker shade, never black; no colour copy), 1 px at 1080p (scaled,
rounded), fades 30-160 m. Injected like FarBlur (same cameras, same focus-sweep fade), one event before it. Cost: one
full-screen pass of 5 depth loads. Perf experiment "soft outlines off".

## Painterly cel (`CelShade` in BloodCellForward.hlsl: cells, legs, white cells, far stand-ins, agents, debris, rope blood)
- **`_ViewLight`** (material toggle, 0 = off, in the shared CBUFFER): the key light fixed to the camera (upper left, a
  little in front: `UNITY_MATRIX_V` rows) instead of the sun. For small round things (Exosome.mat): a 0.65 m sphere
  seen from the sun's shadow side was one dark band, from the lit side one light band: it flipped with the camera.
- **Hue-rotated bands:** shadow side `HueRotate(albedo x ambient, -5 deg)` (toward magenta; -14 read pink up close), lit side
  `HueRotate(albedo x (ambient + light), +6 deg)` (toward orange), bands step between: same brightness as plain bands.
  **Rotate, don't mix toward a colour:** mixing toward a plum at equal luminance added blue to crimson and turned every
  red cell pink (tried first).
- **Environment tint:** the ambient (probe) is lighter / warmer with 15% fog colour facing the tube's middle (x1.18)
  and darker facing the wall (x0.8; a -10 deg rotation there added to the pink), from the vessel's globals `_VesselCentre` / `_VesselAxis`
  (declared here, set by Vessel); no vessel = the plain probe.
- **Wet highlight:** broad two-band sheen (power 10, 0.22) under the crisp glint, and a thin wet edge on lit silhouettes
  (1 - N.V past 0.78, x0.55), both scaled by smoothness.
- Big dark patches on cells vary run to run with the world (checked against a neutral render): not this shading.

## Far blur (`FarBlur.cs` + `Hidden/FarBlur`)
Distance softness so far things (wall, far cells) read soft and near ones crisp. **Replaced URP depth of field** (off in
`Main Camera Profile`): DOF blurred transparents wrongly (they write no depth) and its Gaussian maxes at radius 1.5.
- Injected from code (static `RenderPipelineManager.beginCameraRendering` hook, `EnqueuePass`), not a renderer-asset
  feature. Cameras: base, `CameraType.Game`, post-processing on, perspective (Game view incl. edit mode, ShotRequest's
  copy). Not Scene view / previews / overlay / orthographic (focus mode). Faded out by `FocusSweep.Coverage` (gone at
  0.5): the X-ray close-up wants crisp outlines. `FarBlur.Enabled` = Perf experiment "far blur off".
- `BeforeRenderingTransparents`: shell, particles, rope blood, world UI draw sharp on top. Reads the camera's **depth
  attachment** (`activeDepthTexture`), not `_CameraDepthTexture`: with SSAO's DepthNormals prepass that texture lacks
  the wall (no DepthNormals pass), which would read as sky. Skips MSAA / backbuffer targets.
- Passes: half-res down (colour x coc, coc in alpha, RGBA16F) -> 9-tap Gaussian H -> V (5 bilinear taps each) ->
  full-res composite **blended** onto the camera colour (alpha = coc x gathered weight; near pixels discard). Coc 0
  pixels add nothing, so near objects never halo onto the background. Blending instead of a new colour texture +
  `cameraColor` swap: no full-res copy and no colour read in the composite.
- Tunables (constants): `Start` 60 m, `End` 450 m (smoothstep on linear eye depth), `Strength` 1, `Radius` 1
  (half-res texels at 1080p, scaled by height: sigma ~3.6 px at 1080p). Gentle by design; Radius > ~1.5 shows tap gaps.
- Cost: O(pixels), constant; 4 small draws, no allocations (one scratch MaterialPropertyBlock, material built once).
- Reload: re-hooked by `[InitializeOnLoadMethod]` (editor) / `BeforeSceneLoad`; material destroyed before assembly reload.

## Other
- `AstrophageCrystalTop.shader`: virus shell. DNA frames built once per pixel, DNA faded and march shortened with
  distance, wire noise skipped away from edges. Transparent, no depth (so the sweep doesn't show it). Rides ripples
  rigidly (`RippleFieldOffset` at the object's origin): per vertex, the field's height fade squashed the shell on landing.
  Long riders (legs, rope) stay per vertex; compact bodies should do the same as the shell.
- `SkyboxCache.cs`: the cell sky (`StylizedCellSky.hlsl`, 30 noise layers per pixel) drawn from crossfaded cubemaps
  baked a strip at a time. Face size fits the camera's *rendered* height at enable (render scale included; ~1280 at
  810p), bakes every 2 s; F6 flips cached / live. (Old fixed 2048 / 1 s baked about as many pixels as drawing live and
  hitched seconds at start.) Stops baking while the vessel wall hides the sky (`Vessel.HidesSky`).
- `AmbientParticles.cs`: GPU fields round the camera, each wrapped into a box, carried by the blood flow (`_FlowOffset`),
  smeared by the **player's** velocity, one draw per layer (`Looks`): **specks** (2500 tiny, 24 m box: speed lines, faded in
  from 3 to 12 m/s *through* the blood, a faint 35% hang at rest: past 10 m/s only they "barely ever show up"), stirred (`World/Stir.hlsl`: pushed aside by the wake, blown out
  by pulses). **No always-on fleck layer:** tried (3000 plasma motes): the user found it silly and the screen too full
  once they streaked in motion.
- `HoloMap.cs` + shaders: hologram map, top-right. Real scene geometry (grouped by mesh, instanced) + virus dots into a
  render texture, viewed from the camera's direction, faded toward the range sphere (50 m); redrawn at 30 Hz, not every
  frame (reading every mapped transform per frame was 0.17 ms). The scene holds it (no bootstrap). Doesn't show the
  vessel loop or regions yet. Creature roots are skipped before their renderers are walked (they're dots; 1000 of them
  made a 3.3 ms rescan). Geometry groups keyed by mesh (dictionary); groups empty for a rescan are dropped. Rescan (1 s): `OverlapSphereNonAlloc` round the player (1.5 x range + margin) ->
  bodies -> their MeshRenderers; only bodies with colliders are mapped. Don't go back to `FindObjectsByType` over the
  scene (30-65 ms spikes with the streamed world, thousands of far transforms walked per frame).
- `TransparentDepthForPostFeature.cs`: stamps transparent objects into depth before post so DOF stops blurring them
  (always on, every camera; one pass + optional debug pass via a shared `AddPass`). With DOF off (FarBlur instead) nothing
  post reads it: likely pure cost now (candidate to remove).
- **GPU costs** (build, PC tier 1920x1200 x1, frozen frame, F9 `Perf`; ~11 ms total): SSAO 3 (its
  depth-normals prepass redraws every opaque object, cells re-tessellated), vessel wall 3, cells 2.3, post 1.2, holo map
  0.9, white cells 0.8; the rest under ~0.6 (noise ~0.5). SSAO runs half-res with the low (Kawase) blur: -1.6 ms, frame
  mean diff ~0.1/255. **Depth priming breaks the look** (the wall has no DepthNormals pass, so it vanished; outlines
  too). The wall draws at `Geometry+100`, far-field stand-ins at `Geometry+50`: after the near opaques, so early-Z
  skips what cells cover (one huge-bounds draw each, distance sorting can't place them). The holo map draws chunks with
  `ChunkMesh.Get(shape, false)`, not their 1280-triangle walk hull. After those: ~10.3 ms (cells 2.75, wall 2.0, SSAO
  1.5, post 0.85). PC tier's opaque texture is off: nothing samples `_CameraOpaqueTexture` (turn it back on for a shader
  that does). Perf's "CPU main" excludes the present wait (GPU-bound frames read as CPU-bound before).

## Open items
- **DOF (now off; FarBlur replaces it) blurred transparent objects / world-space UI.** The stamp pass runs (log-confirmed) but its debug view drew
  nothing, so its renderer lists come back empty. Uses an override *material* (override *shader* drew nothing). Unresolved.
  FocusSweepDepthFeature builds its list the same way, so its transparent outlines may be empty too; test by ticking
  TransparentDepthForPost `debugShowStamped` (magenta = stamped). If both are empty, the stamp feature is pure cost.

## Mid-play script reload
HoloMap builds in LateUpdate (not OnEnable) and its canvas is a child: Discard finds and destroys every child canvas, so
a lost reference never leaves a second one; its command buffer is released in OnDisable, remade lazily. FocusSweep
builds its overlay lazily in LateUpdate and destroys it immediately under `ScriptReload.Pending`.
Renderer features: URP re-runs Create().
