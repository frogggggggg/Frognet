# Camera and shared UI: UniversalCamera, TerminalUI, WorldButton, ControlsHint

Everything the player drives: camera + shared UI, the head view (genome, injection, crafting), the rope, command mode.
Pause menu: `World/CLAUDE.md`.

## UniversalCamera (`UniversalCamera.cs`)
One rig in the scene (CameraFollow, `DefaultExecutionOrder(1200)` after `SimulationTickerLate`), modes Flying / Grounded / Focus (`SetMode(name)` from VirusMovement), each an
ordered step list run in LateUpdate on a `CameraFrame` that starts from the visible pose. New behaviour = a
`CameraBehaviour` subclass (`Apply(ref frame, target, dt, snap)`, `RequiresTarget`, `Initialise`); the inspector's
"Add Step" menu lists every subclass (UniversalCameraEditor = default inspector + that menu).
- Steps: MouseRotation (`space` Self = free look; TargetUp = yaw round target.up, pitch clamped to `pitchLimit`;
  `dragToLook` = LMB, else needs a locked cursor), TargetPosition / AddPosition (in the frame's rotation), AimAtTarget,
  SpeedFOV, Projection. Each owns its channel outright, so there's no per-channel feedback: the incoming frame only
  seeds a step on its first tick in the mode (a step easing from its own last output would need feedback back).
- MouseRotation TargetUp and AimAtTarget follow target.up 1:1 continuously while crawling the same support
  (`_lastSupport`); only discontinuous support changes / landing snaps ease via `StepTargetUp` (`UpJump` `25°`,
  `UpCrawlRate` `900°/s`, `UpCatchUp`). On small grounded supports (`<= 4 m`..`>= 16 m` world radius via
  `SmallSupportFactor`), look smoothing (`smoothTime`, `!dragToLook`) tightens from `0.05 s` to `0.015 s` and
  `PitchSettle` scales from `4` to `10 /s` so high-curvature walking never strands the boom or flips WASD projection
  (don't cap horizon `up` roll speed). Views seeded past pitch limits ease back in (`PitchSettle`).
- **Post / MotionBlur:** `Awake` enables `renderPostProcessing`; `PrewarmPost()` creates and primes Boost (`LensDistortion` +
  `ChromaticAberration`) and `MotionBlur` (`CameraOnly`, Medium) global volumes behind `SceneTransition`. `StepMotionBlur`
  scales URP motion blur smoothly from small-support orbit turn rate (`30–210°/s`) + flight/boost speed (suppressed in Focus,
  CommandMode, Pause/MainMenu, ortho) and honours `UniversalCamera.MotionBlurEnabled` (`PlayerPrefs`, PauseMenu + `motionblur()`).
- Only a mode with a SpeedFOV / Projection step (`frame.fovDriven` / `projectionDriven`) touches the Camera's FOV /
  projection; leaving one eases back to the Camera's authored lens (`fieldOfViewSmoothing`).
- **Transition in** (`transitionDuration`, `transitionCurve`): pose lerps / slerps, FOV follows the curve, projection
  matrix morphs persp <-> ortho. **Momentum** (`transitionMomentum`, `transitionDamping`): the pose gap decays on a
  damped spring seeded with the camera's own velocity, so it carries its motion instead of easing from a standstill.
- **`Kick(trauma, fovPunch)`** (static): a trauma shake (squared, decays in ~0.4 s, Perlin, 2.2° at full) + a FOV punch
  on a spring, put on after the steps and taken off at the start of the next LateUpdate (the steps and momentum never
  see it). Called by Burst, Launch, landings, slams for the player. **`Boost(amount)`** (Burst): a global post volume
  made on first use (`PlayObjects.Make`; barrel LensDistortion + ChromaticAberration), weighted by a pulse fading in
  ~0.4 s; disabled at 0. **`Zoom(degrees, seconds)`**: a held FOV push (in fast, held, out gently); the dash uses it, with
  `Boost(1, hold)` held too (a spring punch sprang back mid-dash: "comes out way too early"). **`Bank(degrees)`**: a roll about the view axis (Thrust's drift), eased, applied with the shake
  and taken off with it next frame.
- **`HitStop(seconds)`** (heavy landings): `Time.timeScale` 0.05 for that much real time, only from timeScale 1 (never
  fights the pause menu / Perf), restored in LateUpdate only when not paused (else resume would bring back the 0.05).
- **View distance** (the user: zoom out from where it is to 2x, flying or walking): the mouse wheel moves a shared
  factor 1..2 (`WheelStep` 0.18 a notch, eased 12/s; Input System `UniformAcrossAllPlatforms` gives `[-1, 1]` notches so
  raw deltas are only `/ 120` when `KeepPlatformSpecificInputRange` or `>= 20`; not while a menu, command mode, the console
  or the head view / rope menu has the mouse); applied as an offset along camera - target after the steps and taken off
  next frame like the shake (never compounds); not in Focus.
- `StandIn(root, standIn)`: a camera whose target is `root` or under it follows `standIn` instead (WhiteBloodCells pins
  a swallowed creature's camera at the cell's surface, never deeper, so it doesn't clip).
- `SpeedFOV` measures speed against the movement's top speed, but that reference only rises as fast as the body really
  speeds up (a Burst raised it instantly and the FOV dipped).
- `PointerCaptured`: gameplay owns the pointer (rope bases, command mode), drag-to-look ignores that click.
  `FreeCursor`: unlock / show the cursor whatever the mode says (look that needs a locked cursor stops).
- Steps are `[SerializeReference]`: the scene stores class + assembly name (`asm: Viral`) and they carry
  `[MovedFrom(sourceAssembly: "Assembly-CSharp")]`. Never rename a step class or a serialized field (scene YAML still
  has dropped fields such as `axes`, `space`, `smoothTime`: ignored on load).
- Cost: one rig, a handful of steps a frame.

## TerminalUI (`TerminalUI.cs`)
The focus-mode terminal look shared by every screen: palette (cyan, acid green = engaged, `Target` blue, blood red),
generated sprites (chamfer, dial, disc, scanlines, `BoxSprite`, `PillSprite` keycaps, `MouseSprite`), OS terminal
font, canvas/rect builders (`Rect`, `Graphic`, `Label` = text + `Style`, `Img` = never-clickable image, `Stretch`,
`Bar` = image laid from a to b, `Alpha`), `Typed` text, `TerminalScaler` (`CanvasScaler` subclass on `TerminalUI.Canvas`:
invalidates/re-dirties child `Text`s when `scaleFactor` changes or the canvas turns on, since uGUI leaves point-anchored
`Text` meshes at their old raster scale). **Use it for any new screen** instead of copying from the rope menu.

## TerminalMenu (`TerminalMenu.cs`): every menu's widget
Panel over a dim, buttons easing to acid green, labels, rules, one-line text fields (click to type, Enter submits,
Escape lets go; characters from `Keyboard.onTextInput`: legacy `Input` throws here), hit-tested in screen space.
`Mark` / `Clear` rebuild what was added after the header (pages, lists). **`TerminalMenu.AnyOpen`** is the one gate
gameplay checks (VirusMovement, CommandMode, CommandLine), never a particular menu. **A new menu = a TerminalMenu**, not a
copy of the pause menu's code.

## MainMenu (`MainMenu.cs`, its own scene `Assets/Viral/MainMenu.unity`: World/CLAUDE.md GameScene)
The user: "main menu should be like a different scene". First in the build; the editor plays the open scene (Viral:
no menu). **Bare terminal style** (the user: "more of a terminal vibe and not be in the box"): `TerminalMenu(bare:
true)` = no panel / frame / button boxes, monospace (`TerminalUI.MonoFonts`), buttons as command lines ("  PLAY",
pointed at "> PLAY_" in acid green). VIRAL, a subtitle, the Steam line, a shell prompt, PLAY / HOST ON STEAM / JOIN ON
STEAM / QUIT (no join-by-address, no customize page), `GameScene.Note`. Each way in is `GameScene.Enter(intent)`; a
Steam lobby joined there enters as JoinSteam. Automated launches (-host / -join / -perf / -fly / -spawn / -swarm /
-nomenu / -batchmode, or SessionState `Viral.Automated` from `EditorRequests.Play()`) go straight to the game.
- **Your virus** (its renderers' bounds projected, padded for the legs) grows 8% under the pointer (eased); a click
  pops the colours out right of it (bare TerminalMenu): CORE / BODY tabs, ten swatches each (two rows of five; the first
  = as made; the chosen one on a bright border; the user: "just like 10 or something color choices", a free picker
  was dropped), DONE; Escape closes it. Saved on a click (VirusLook.Mine), applied to the preview.
- **Edges** (`MenuHud`, the user: "more hacker / informational virus effects on the outer areas"): corner brackets, a
  header + run clock / signal, an RNA / hex column scrolling up the left, a drifting virus readout down the right (the
  odd value glitching), a genome ticker and a "sequencing host" bar along the bottom; its own canvas (940) under the menu.
- Scene built by `Editor/MenuSceneSetup` (menu Viral/Build Menu Scene or `Temp/ClaudeMenuScene.request`; idempotent):
  camera (plum backdrop), light, the menu, `preview` = a copy of Virus.prefab's View/model on a pivot, turning; legs
  included. **Backdrop** (`MenuBackdrop`, the user: "the blue grid hacker information space"): focus mode's terminal view
  held on over the whole screen (a FocusSweep on the camera, `showBacks` off), 10 small red-cell copies drifting and
  tumbling (wrapping round), real swarm schools (`Swarm.Flock`) flocking round pins on slow figure-eights. **The preview
  draws over the sweep in its own colours**: its material copies' queues past the sweep quad (Overlay 4000, no depth
  write): opaque 4001, the crystal 4002 (`OverSweep`); LegRenderer's groups follow their source's queue. (An overlay
  camera drew only the crystal: dropped.) Its leg walker gets `cruise` = up x 10 (flying in place).
- Screenshot: `Temp/ClaudeShot.request` "menu" (GameScene.ToMenu, then the shot). Console `menu()` / the pause menu's
  MAIN MENU: `GameScene.ToMenu`. The pause menu's session row: INVITE FRIENDS (Steam lobby), LEAVE SESSION, MAIN MENU;
  in a session it doesn't stop time and a client can't save or load. `MainMenu.IsOpen` hides the HUD.

## VirusLook (`VirusLook.cs`, `LookState.cs`): your colours
The user: customise your virus, seen in multiplayer; "one for core and one for body", a real picker, a change you can
see. Any colour per part: CORE (`leg 1.mat`, the ball), BODY (`leg.mat`: tail, collar and the legs, which share it).
A look is a ulong: per part 32 bits (0 = as authored, else 0x1000000 | RGB; core low, body high), PlayerPrefs
`Viral.Look` (hex), `NetPlayerState.look` with the name every 2 s. `Apply(virus, look)`: per-virus material copies made
once (`LookState`, matched by the authored material's name; the legs get their own copy of leg.mat), repainted from the
originals: `_Color` the colour, `_DeepColor` 0.7 of it, `_SubsurfaceColor` toward it (the white rim glow with a 0.45 deep
tone washed colours out: "doesn't have that big of an effect"). Applied: VirusMovement.OnEnable (yours), the menu's
preview, others' NetPlayer / avatar. Players only (copies, not property blocks, are fine for a handful).

## WorldButton (`WorldButton.cs`)
Screen-space terminal prompt 2.5 m above `followPoint` (its up): keycap with the bound key, filling ring, dial, typed
"HOLD // INJECT" tag. `SetVisible` fades it (`IsVisible`, not `enabled`); a new hold needs a fresh press; completes once
per showing (`onCompleted`). Static `All` (HoldTickAudio). It stuttered "off frame" over a moving cell: the camera
(LateUpdate 0) raced the ticker's late re-pin (0), so the camera's up was a frame old and the prompt, 2.5 m out along
the player's up, swung; the late pass now runs first (`SimulationTickerLate`, -100: Creatures notes). In a session it
follows the smoothed `View` like the cameras (NetPlayer.TakeOver): on the root it stepped at the 50 Hz tick. Input action `Player/Inject` (F). Tuning is constants (the
scene's old values). UI built in `Start`, hidden (built on first show it was a ~220 ms hitch: OS font list, sprites, JIT).
`VirusAccess.cs`: inert legacy stub; the scene's "VirusAccess" object + VirusMovement's OpenUI / CloseUI calls can be
deleted in the editor, then the file.

## ControlsHint (`ControlsHint.cs`)
Bottom-right panel with the controls for the current mode. **Extension point:** `Modes` is data (name, when, rows;
first match wins): a new mode = one entry. In a row "[RMB][RMB]" = two prompt icons, plain words are tags. Retyped on
change, H folds it. Creates itself on play; no settings (TerminalUI's look).
**Small and essential (user: "way too big and way too detailed"):** 3-4 rows per mode, 210 px wide, 18 px rows, 8-11 px
text. Don't grow it back into a full key list; the rest is learned by playing.

## Gotchas
- Unity UI draws a material's **first pass only**.
- A fully clear UI `Image` click catcher is culled (`CanvasRenderer.cullTransparentMesh`) and the EventSystem doesn't
  hit it: set `cullTransparentMesh = false`, or test the shape directly.

---

# Head, genome, injection, crafting, gene effects

Files: `Genome.cs`, `GenomeView.cs`, `GenomeBubble.shader`, `GenomeStrand.shader`, `VirusHead.cs`, `FlatMesh.cs`,
`InjectionDrill.cs`, `InjectionDrillXRay.shader`, `CellBurst.cs/.hlsl`, `CellDebris.shader`; `World/Crafting.cs`,
`Cells/Surface.Tendrils.cs`, `CellTendrils.hlsl`. Stores / inventory / InventoryView: `World/CLAUDE.md`. Audio:
`InjectionAudio`, `CraftAudio`. All tuning is constants (these are made by code; InjectionDrill's from `Viral.unity`).

## Genome + gene effects
- `Genome` = genes (code, name, colour, `targets` (`GeneTarget` flags), `effect`, `delay`) + the one loaded (`Select`,
  `SelectedGene`). Starts with **no genes**; they're crafted. `Consume` (one use) after `VirusInventory.GeneRemoved`.
- **Extension point:** a new gene = a `Crafting` recipe (data); a new effect = a `GeneEffect` value + one case in
  `GeneEffects.Now`. `WorksOn(gene, body)` by the body's kind (Surface: red cell / white cell / chunk).
- `delay`: `Awaitable.WaitForSecondsAsync` (game time), entry kept in the body's space, skipped if it's gone. A wrong
  gene's alarm is at once. KIL-1 (3 s, `Glyph.Burst`): `ImmuneSystem.Lysed` + `CellBurst.Kill`. BLT-1 (`Glyph.Tendrils`,
  red cells): `CellSignal.Silence()` + `Surface.Infect(point, normal, colour, BlightRadiusTime 2.5)`.
- **Tendrils** (`Surface.Tendrils.cs`, `CellTendrils.hlsl`): set once into the renderer's property block
  (`_TendrilOrigin/Normal/Color`), grown from the clock in the cell's ForwardLit only (`CELL_TENDRILS`, uniform branch:
  clean cells pay nothing). Surface distance = chord + normal turn. Saved via Surface's IWorldState; far field doesn't show it.
- Delivery: `ImmuneSystem.Deliver(drill.Cell, gene, site, normal)` applies it if it works on that body, else bursts the
  signal; true = taken over. Either way the cell keeps the strand (`CellInterior.Receive`).

## Cell death (`CellBurst.cs` + `CellShards`, `CellBurst.hlsl`, `Hidden/CellDebris`)
`CellBurst.Kill(body, at)`; manager made on demand. `Bursting(t)` is free while nothing bursts (WorldEntity.Dying,
SaveGame, RoundVirusAI ask it often).
- Timeline (s, same constants in C# and hlsl): `Swell` 0.3 (body inflates ~0.09 R), then the body is clipped whole and
  its broken copy takes over the same frame; pieces thrown over `Break` 0.35, far side `Spread` 0.2 later. At `Swell`:
  riders detached (4 m/s off, player leaves focus), `Surface.RemoveColliders` + child colliders off. At `Gone` the root
  is destroyed (WorldEntity, else Rigidbody, else Surface / IBurstable object), PathManager rescans.
- **Extension point:** a body bursts if it's a MeshRenderer whose shader defines `CELL_BURST` (BloodCellTriplanar:
  `_Burst` = entry q + start, `_BurstInfo` = centre + radius, per-renderer block) or implements `IBurstable`
  (`BurstShape`, `BurstVelocity`, `Burst`; WhiteBloodCell: lets its catch go, stays pinned, hands over its swell seed).
- Pieces (`CellShards.Build`, once per mesh; unreadable / null = level-3 icosphere in its bounds): 96-seed weighted
  Voronoi of the source triangles (distance + normal bend, per-seed Perlin wander + weight; seeded `System.Random(4217)`:
  same pieces every run). Each piece a closed solid: outer surface, the same sunk 0.08 R reversed, walls on broken
  edges (welded by position); uv2.w = radius of its volume's ball. Fine (Phong-subdivided once, `_PhongStrength`) and
  coarse meshes share the pieces (separate assignments flickered on a switch); coarse below 150 px across the radius.
- `Hidden/CellDebris` vertex stage, from the clock only: the body's surface at the kill's pose (relief from `_Displace` +
  `BurstSwellStill`, the body's seed: handoff matches), crack, release, thrown along its normal with drag + tumble,
  rounds into its ball over 0.45 s, drifts with the body's velocity, life 1.4-3 s: noise dissolve + shrink to 75%.
  Material = `CopyMatchingPropertiesFromMaterial` of the source (`_SHADING_CEL` copied; multi_compile_local).
- Don't: give pieces `BurstSwell`'s shiver (57 Hz buzz) or per-vertex `PixelMetres` / `DetailFade` (relief crawls as
  they move): both at the pivot / without shiver. The relief FBM runs only until a piece is round (`[branch]`).
- Cost: CPU O(bursts) a frame; GPU one `RenderMeshPrimitives` per (look, shape, detail) with visible bursts (red cell
  fine ~14k tris, coarse ~4k; 3 passes); off screen / past 900 m skipped. First kill of a shape builds it (~1 ms, unmeasured).
- Not done: sound, stores spilling as resources. WBC pieces are a sphere. A save mid-burst leaves the cell out.

## VirusHead (`VirusHead.cs`)
Splits the head off the body mesh at start: the renderer with a `Custom/AstrophageCrystalTop` slot; every other
*triangle* with its centre in the crystal's ellipsoid goes with the crystal into a child "Head" pivoted on the crystal's
point facing the mesh's middle; the body keeps a per-instance copy. So the head grows under the cursor by plain scaling
(1.3x over 0.12 s, bottom fixed) and depth / outlines follow. Needs Read/Write (virus.blend). `Sphere()` = the ball (the
crystal is transparent in focus mode): a sphere fitted to the biggest connected piece wholly inside the crystal.

**Dash charge on the core ball:** VirusHead sets `_CrackCharge` (the dash's cooldown progress: `flying.charging`
TimeSinceExit / burst.cooldown, 0 while dashing) and `_CrackFlare` per material slot of the head renderer except the
crystal (last). BloodCellForward's `CrackGlow` (Worley edges at 7 / m, warm peach, globals outside UnityPerMaterial, a
uniform branch: 0 on every other renderer) shows cracks spreading as it charges, throbbing when full, flaring when
spent. Spent also bursts `Hidden/DashBlast` (Player/DashBlast.shader, in ViralBuildAssets; one procedural draw, additive, a
hash per item): beams off the ball (40), sparks (24), and **the shell shattering** (the user: "a satisfying energy
shatter", "more shatter like"): a closed shell 1.35x the ball tiled by a subdivided icosahedron (80 pieces that fit:
shared corners jittered alike) holds 0.09 s with its cracks (the pieces' rims) blazing, then comes apart, each piece out
along its normal at its own speed (most a little, a few far), tumbling, shrinking, fading over 0.8 s; cel (a thin hard
rim burning toward white, a faint fill); its origin trails the virus (3/4 of the way from where it broke to the ball);
a thin shockwave ring square to the dash opens behind it. Rejected: 44 big equal triangles (panes filling the screen).
Sounds: `CreatureAudio.Shatter` on release, `Charged` ("ching") when full again, both from the ball. Screenshot
test: `Temp/ClaudeShot.request` "dash" (5 shots 0.05-0.75 s after a dash press).
Beams are in the head's space (`_Rot`; world-fixed they slid round the head as it turned: read as jitter) and the
full-charge leak fades in and out (a hard on/off blink).

## InjectionDrill (`InjectionDrill.cs`, on the Virus)
Fluted drill that screws from under the virus to the centre of what it stands on when focus starts (VirusMovement focus
events), spins, ripples the cell at entry, winds back on exit. `Site`, `Span`, `Cell`, `Deliver(strength)`. Second
material `InjectionDrillXRay` draws it over everything inside the sweep circle. Fields: `virus`, `material`,
`xrayMaterial` (empty = the shader). **Scene bug:** `Viral.unity` has `xrayMaterial` = `Cell.mat` (fix in the editor:
clear it). Reload: stays out (the re-fired focus enter finds it engaged).

## GenomeView (head view)
Opens in focus mode by clicking the head, or E anywhere (out of focus a strand click only loads: `CanInject`).
Extraction opens it. Escape or a click elsewhere closes it; it and the rope menu close each other. Clicks are hit-tested
in code: `Covers` (VirusMovement's `PointerOverUI`) and angle picking; the canvas takes no raycasts.
- **Bubble:** a tube grows out of the ball and swells into a sphere off to one side (50 deg off the virus's up, the side
  that fits, **picked once per opening**, then kept as an offset from the head and eased; re-aiming swung it).
  `Hidden/GenomeBubble`: head circle + tube + sphere smooth-unioned in canvas units; focus mode's sweep colours.
- **Mounts:** `VirusInventory.ring` round the inside (DNA = flat double helix spoke, A-T / G-C rungs; store = outlined
  bar filling inward; empty DNA = dashes), labels outside. One FlatMesh (`Hidden/GenomeStrand`) into a 1024 MSAA RT.
  Drag reorders (others reflow), "+" adds (LMB store, RMB DNA), RMB frees an empty one; pointing jiggles.
- **Strands:** one `Helix` along a `Spine` struct (straight: mounts, glyphs; path: the injection). A new spine shape =
  a case in `SpineAt`. No closure: drawing allocates nothing.
- **Injection:** the strand slides along a canvas path (spoke, tube, body, `InjectionDrill.Span`), shrinking toward
  the tube (never under 14 px): expo legs 0.7 / 0.4, pause 0.25, `Intent.Inject` pump, shot down the drill (0.45, cubic
  out, streak); at the tip `ImmuneSystem.Deliver` + `InjectionDrill.Deliver(1.6 took / 1)`; the gene is spent.
  `InjectSpeed` + `Injection` stages drive InjectionAudio. **Lock:** while `Injecting` the view ignores the pointer and
  VirusMovement holds focus; only a forced exit `CancelInjection`s (kept before the tip, spent after).
- **Delivery** shows 2.2 s: shockwaves, white ring, flash, 12 spikes (red: rejected), sphere kick + colour flash, labels.
- **Extraction flow:** drops from each extracted chunk on screen -> head -> tube -> its store's bar, timed chunk->head
  (Hermite, 0.18-0.5 s) then 320 px/s. Drops share a trunk and pick their branch by the store current *when they pass*
  (`Stream.targets` / `since`: swinging the line looked like a spill). Bars show amounts delayed by travel time
  (`Look.delay` + history).
- Travelling strand + flows: one canvas-sized overlay RT, only while something moves.
- Allocation: mount labels rebuild their string only on change; the two text lines still concatenate a few strings a
  frame while open (one view; fine).

## Synthesizer (`World/Crafting.cs` data; drawn by the last section of `GenomeView.cs`)
- Hub + nozzle in the sphere. Click the hub: mounts pull back (`Len`) and recipes pop out in rings (shrunk to fit; no
  paging: recipes past what fits don't show). Each disc: its `Crafting.Glyph` (**a new glyph = one case in
  `DrawGlyph`**; Burst, Tendrils drawn, anything else a plain strand) + cost pips (one per quarter bar). Costs and store
  amounts read in bars (`Stores.Bars`: 1/2 GLU), the amount set 1.35x the text round it (`Big`; the user: fractions
  bigger; labels overflow vertically). BLT-1 1/2 + 1/2, KIL-1 1/4 + 1/4. `TerminalUI.Typed` types rich text tag-whole.
- Pointing at one shows on the bars what it would use (stripes, boxed green / red) and what's short (red dashes).
- Making it: nozzle turns to each store, sucks its share (`TakeFrom` as it goes), turns to the output, pushes the strand
  out. Shut mid-way: carries on unseen; a lost genome / other virus / script reload finishes it at once (`FinishCraft`).
  Strand recipes only (the `liquid` path is gone). Events: `Synthesis` (`CraftStage`), `Drawing`.

---

# Rope: VirusRope, RopeBlood, RopeRadialMenu

Files: `VirusRope.cs`, `RopeBlood.shader/.mat`, `RopeRadialMenu.cs`. Audio: `Audio/RopeAudio.cs` (listens to events).

## VirusRope
XPBD rope (10 substeps, after the physics step on true Rigidbody poses, drawn interpolated), no input of its own.
Tuning is constants at the top (the scene's old values: spacing 0.2, radius 0.1, max 16 ropes / 400 m, break 250 N
sustained 0.25 s...). Materials are fields: rope, phantom (empty = rope's), blood (`RopeBlood.mat`, also the beads' look).
Handles = rope id * 2 + end; the held rope's player end is always B (`Anchor.view` resolves `NetPlayer.View` for smooth rendering). Events: `Anchored(point, normal)`, `Spooled(metres)`, `Stowed`.
- **Puppets (`UpdatePuppet`):** `Seal` skips `FixedJoint` creation and `StepRope` skips `Split` when `puppet`; `Restore` and
  `UpdatePuppet(Save)` share `ApplySavedRope`, reusing existing `_ropes`/meshes in place and blending particles.
- **Collision:** broadphase an overlap box per 16 segments, (segment, `Shape`) pairs reused 4 steps / 0.2 m drift.
  Spheres and capsules analytic (a sphere = a capsule of no length), anything else `Physics.ComputePenetration` with a
  capsule probe. A new primitive = a case in `Shape.Fill` + `Shape.Collide`. Still ropes sleep (woken by moving ends,
  or a dynamic body in their bounds, checked every 4th step); off-screen ropes only update bounds.
- **Mesh:** every piece (tube, end caps, web dome, web strands) is a run of rings + optional pole recorded as written
  (`AddRun`); triangles are stitched from the runs, rebuilt only when the topology key (n, end styles) changes. A new
  end style = its rings + a run. Caps on free / player ends, webs on anchored ends.
- **Bases:** either anchored end. Focus mode: a glowing core each (`DrawBaseCores`: `Custom/ResourceCore`, one instanced
  draw, 64-byte instances = the shader's `Core`; cyan, green straightened, red cauterizing; hidden behind cells by a
  raycast per base every ~0.15 s; `ShowBaseCores` set by VirusMovement). Hover grows it; click opens the radial menu.
- **Straighten:** with two bases = a rigid rod of the rope's length welded square to both surfaces (`RodForces`), moves
  and turns the bodies to fit, doesn't snap; rods sharing bodies settle as a network.
- Pulling up a base (grab or tug) marks the rope `suspended`: settings kept but dormant until the held end is placed.
  Any spool length change replaces a pending length. `SetLength`: every segment scaled alike, re-spaced past 0.6-1.6x.

## Cauterize (`Cauterize(handle)`, rod only)
Blood front climbs from that base (3 m/s), drawn as **beads that don't exist**:
- `BuildBlood` makes a see-through proxy per rope (a tube as wide as the beads can reach, one ring per rope ring plus
  one past each end; a closed puck over each base) on its own renderer; `Custom/RopeBlood` ray-traces the beads per pixel.
- Marching: steps of <= 3/4 bead through only the band the beads sit in, testing the ~4 nearest lattice beads per step,
  a fixed distance from where the ray enters (spread or fixed-count steps skipped beads = see-through). Skirts are
  pucks marched lid to floor (a flat stop cut bead undersides open). Writes SV_Depth and sphere normals.
- Rules in the shader (five per-rope `_Bead*` vectors): 20 strands in a 3-start helix on the shell `ShellRadius(s)`
  (swell, bolus at the front, lub-dub `Heartbeat`, flare into each base); a bead appears once the fill passes its hash.
  Skirts = 3 rings sized from the live `ShellRadius` at the base. Each bead is a tiny cell (`SurfaceHeight` lumps,
  `BumpNormal`, `CellShade`). Look = `bloodMaterial`'s own (`_SHADING_*` is `multi_compile`).
- CPU per rope: a tiny proxy mesh + 5 vectors per frame. No loose beads ahead of the front.
- At the far base it **seals**: particles frozen in A's anchor space, sim skipped, bodies welded by a `FixedJoint` on
  the dynamic one. Straighten / length / grab locked; losing a base unseals.

## Controls (in VirusMovement)
- LMB pays out (`StartFromSpool`: anchored under you on a surface, a loose trailing end in the air); a grounded tap
  slams + `PlaceAnchor`.
- Nothing held: the nearest loose end within 3 m (else a base within 1.5 m, from the body surface) shows a phantom rope
  (`PhantomEnd`); an LMB click `GrabEnd`s it (reversed so the held end is B, gap bridged with particles).
- RMB held reels; RMB click = `ReleaseHeld` (after the double-click window). Double RMB = `Tug`: far end torn loose and
  whipped in; already loose = slurp until gone.
- **Mouth:** the held end attaches at the back of `playerRopePoint` (-forward), 0.1 m out. Placement only: a body-wrap
  solver shoved the player and the planet. The curl into the mouth is drawn only (`CurlToMouth`): keep it out of the solver.
- `LeanRequest` feeds `Organism.Lean` while reeling / paying out / slurping.

## RopeRadialMenu
Terminal style (TerminalUI). Focus mode, clicking a rope base opens it there: Straighten toggle + Length field +
Cauterize (blood-red progress). Talks to the rope only by handle. Click elsewhere or Escape closes it; it and the head
view close each other. A new entry = a `Panel(side, title)` + a button / field + a line in `Refresh`.

## Saving
`Capture` / `Restore` (SaveGame): particles, rest lengths, pins, anchors (SaveRef + world point / normal; gone = the
end comes loose), held rope, settings, cauterize front; sealed ropes are welded again as they lie. Handles are new
after a load.

---

# Command mode (RTS): CommandMode, CommandBoard, Selectable

Files: `CommandMode.cs`, `CommandBoard.cs`, `Selectable.cs`. Agents obey via `ICommandable.Order` (VirusAI:
`Assets/Viral/Creatures/CLAUDE.md`). All hit-testing is in screen space in CommandMode, not the EventSystem.

## Mode
Q toggles (`ToggleKey`; Escape leaves). Settings are constants (no scene instance; it bootstraps itself). `UniversalCamera.FreeCursor` frees the cursor; `CommandMode.Active` makes
VirusMovement drop its mouse handling (keys still move) and sets `PointerCaptured`. Returns early while the pause menu
is open.

## Selectable
Category Agent / Target, `kind`, `GroupName`, `affords`, static `All`, screen box. VirusAI viruses (agents, "Virus")
and Surfaces (targets, "Cell") get one when the mode opens (only those present then). Chunks are targets named after
their substance, antibodies "Antibodies", white cells "White Cell".
- Boxes fitted to the shape: `ScreenRect` projects, per renderer, the mesh's extreme vertex along ~40 directions (found
  once; unreadable meshes use their bounds' corners), not the world AABB. Computed once a frame (`FitBoxes`).
- No idle boxes (a gray box on everything was spam): hovered or inside the drag box pulses `TerminalUI.Target` blue;
  selected is bold yellow (`Selected`, stays yellow when hovered); every saved group's members keep a box in the group's
  `color` (CommandBoard palette, no blue / yellow; a ring per group stacked outward; bold while the group is pointed at).
  Full outlines (`TerminalUI.BoxSprite`), drawn in a layer in the order used.

## Selecting and groups
- Click selects, drag boxes (box centre inside); Shift toggles (adds, or removes if all of it was selected; no Ctrl).
- **Double-click pings** (`DoubleClickTime` 0.32 s, `DoubleClickSlop` 14 px): double-left-clicking a selectable, group
  tag, scene entity/cell/organism/player ray hit, or empty space sends `NetSession.SendPing` (`NetPing` ->
  `PlayerMarkers.ShowPing`, 7.5 s lifetime, max 8 pings). Pings render on `PlayerMarkers`' HUD canvas (`sortingOrder` 800:
  diamond reticle, sonar pulse, sender tint or `TerminalUI.Live` in solo, label + distance, edge clamping, live
  `NetIds.Find` tracking), remaining visible after exiting Command Mode and across all connected players.
- A selection opens a radial menu (`_pick`) that follows the selection's middle in the world (`CentreOnCanvas`: mean of
  members' bounds centres, projected, kept on screen), split by kind; an entry saves it: agents ->
  `CommandBoard.Squad` ("Agents 1"), targets -> `CommandBoard.Task` ("Cells 1", numbered per group name).
- Each group gets a world **tag** (`PlaceTags`: name + count + an X, in its colour, on the middle of *all* its members,
  off-screen ones included, kept on screen; overlapping tags pushed apart): click selects the members, X or RMB removes
  the group. Clicking a *squad's* tag (or node) opens its link menu (again: its next link; no links: a hint to drag it
  onto targets).
- **Drag straight onto things:** a link line can be dropped on anything in the world, and dragged from a *selected*
  agent (`Press.Agents`; a press on anything else still box-selects). The dropped-on thing (with the rest of the
  selection of its kind, if selected) and the dragged agents are saved on the way (`CommandBoard.FindOrSave` reuses a
  group with exactly those members). Squad -> target, task -> agent, task -> target chains.

## Links (`CommandBoard.Link`: squad, task, `job`, `oneAtATime`)
- Drag a squad onto a task (tags or board nodes, either way round) -> `Connect` (default job: extract, else attack,
  else move) and the **link menu** (`_linkMenu`, compact radial in rows (`Slot`), read top to bottom like a form,
  "SQUAD > TASK" header, follows the middle of the link's world line): ATTACK | EXTRACT | MOVE TO as one segmented row
  over the dial (the one in force lit; greyed unless some target's `Selectable.affords` allows it: cells MoveTo,
  antibodies Attack|MoveTo), SPREAD | FOCUS under it (`CommandBoard.ModeName`; code says `oneAtATime`), UNLINK below.
  A new `Job` (enum + `Jobs` flag + `AllJobs` + `Name` + `JobColor`) gets its own segment: entry indices follow `AllJobs`.
- Lines join the tags in the world and the nodes on the board (`Lines` pool per view, `DrawEdges`; an edge's `key` is the
  `Link` or chain (`CommandBoard.Then`); job-coloured, flow dots, "EXTRACT // SPREAD" label; chains orange "THEN"); click
  either to reopen the menu, RMB removes it.
- Spread = agents shared over the open targets; focus (one at a time) = all on the target nearest the squad
  (`Link.active`, kept until complete, then the next nearest); for MOVE TO just the nearest.
- Task -> task drag chains (`CommandBoard.Chain`): when `Task.Done(link)` (attack / extract: every target gone or
  `Selectable.Complete`, an `ICompletable` next to it, `CellSignal` = converted; move to: every agent within
  `ArriveDistance` of its goal's bounds) the squad moves on to the next tasks not yet `Complete` (`Advance`, run by
  `Dispatch`; job kept where allowed, and the mode).
- `Dispatch` (on change + every second) deals each squad's agents over its links (agent i -> link i % n); per link the
  task's `Prepare(link)` runs once (TargetTask: open targets, focus target), then `GoalFor(link, i, n)` per agent, O(1).
  Cost O(agents + links x targets) per Dispatch. New work types (guard an area...) subclass `Task` (`Prepare`,
  `GoalFor`, `Done`, `Complete`, `Affords`). Agents get `ICommandable.Order(Transform, Job)` (the job doesn't change
  VirusAI's behaviour yet).

## Tasking board (bottom middle)
A web: a node per group, re-laid out on every change (`Layout`: layered left to right, tasks by chain depth, each squad
one column before its earliest task, each column in creation order, centred; no crossing reduction), nodes and board
easing to their new places. Nodes and world tags are one `Marker` type.

## Open items
- `FitBoxes` calls `Selectable.ScreenRect` for every selectable every frame while the mode is open: O(selectables);
  cull / spatial-hash it before agents reach thousands. Tag overlap push is O(tags^2) (groups are few).
- Colours are `TerminalUI`'s plus `Selected` / `Unavailable` statics; CommandMode has no colour or font settings.
Selectables only for cells present when the mode opens. Saved: `CommandBoard.Capture` / `Restore` (groups with members
by SaveRef + their Selectable settings, links, chains, numbering, colours; a member without a Selectable gets one;
`Dispatch` re-gives orders). Members that streamed out are gone (as before).

## Mid-play script reload
Survives: private fields of serializable types (Unity objects, arrays, lists, [Serializable] classes). Lost: statics,
readonly fields, dictionaries / hash sets, plain classes, interfaces, delegates / runtime listeners, coroutines.
**A null [Serializable]-class / list / array / string field comes back non-null (empty / default)**, and a reference to
another object's [Serializable] instance comes back as a copy: mark such references `[NonSerialized]` (GenomeView
`_job` / `_pressed` / `_outMount`, CommandMode `_link` / `_noTask` / `_pressGroup`).
- `ScriptReload.Pending` (ScriptReload.cs): true in the OnDisable / OnBeforeSerialize just before a reload; skip
  gameplay side effects then. Always false in a build.
- VirusRope: Anchor / Shape / Rope [Serializable], `_ropes` / `_active` / `_phantom` [SerializeReference] (shared refs
  kept): ropes and their visuals survive. Mesh scratch [NonSerialized]; OnEnable re-gets the contact, player body and
  colliders and forces a regather; OnDisable releases the core buffer.
- CommandBoard: the whole plan is one [Serializable] `Kept` object (groups, links, chains `Then`, numbering, colours;
  [SerializeReference] lists so shared refs survive); CommandMode holds it over a reload (`CommandBoard.Keep` in
  OnBeforeSerialize, `Unkeep` in OnEnable). `TargetTask._open` is [NonSerialized], made on use.
- GenomeView: a craft in progress is finished at once in OnDisable under a reload. CellBurst: bursts in flight have
  their bodies destroyed then. UI screens (CommandMode, ControlsHint, GenomeView, RopeRadialMenu) rebuild their canvas
  when a Typed field is null; WorldButton re-wraps its label.
