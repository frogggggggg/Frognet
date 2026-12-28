# Movement: Organism, states, ticker, player / AI control, crawling

Legs are further down this file; Surface / SurfaceMap / PathManager are in `Cells/CLAUDE.md`.

## Organism (`Organism.cs`)
Generic creature: Rigidbody, rotation, visual body offset, intent, weighted state tree. Knows nothing about input,
cameras, UI. Tuning that was the same everywhere is constants (rotation sharpness 8, offset return 10, lean 30° at 6/s,
lead axis down, no gravity).
- **Intent** (written by controllers): `Move` (world dir, 0-1), `aimForward`, `aimUp`, `Press(intent)`,
  `Hold(intent, value)`. Names are strings in `Intent` (OrganismStates.cs).
- **ISurfaceContact**: `OnSurface`, `SurfaceNormal`, `Surface`. Legs, rope, UI, AI read this, not Organism.
- **Brain** (`IOrganismBrain`): ticked just before the organism, same rate; having one marks it as crowd (LOD ticks).
  **`OrganismBrain`** (abstract, in Organism.cs) is the base for AI: binds as Brain in OnEnable (Init when `_o` is
  missing, i.e. also after a reload), `ThinkDue()` staggered timer, `Steer(dt, s)` eases Move toward `_move`,
  `Fly(pos, goal, ignore...)` through PathManager relative to the blood, `SurfacePoint(cell, near)`. A new creature AI =
  a subclass with `ThinkInterval` + `BrainTick`.
- Ticked by `SimulationTicker`: `Tick(dt)`, `LateTick(dt)`, `FixedTick(dt)`; everything uses the passed dt.
- `Lean(axis, toward, strength)`: a body axis turned toward a direction (max 30°, eased) on top of the states'
  rotation; `Rotate` eases an un-leaned `_base` so the lean never feeds back. VirusMovement feeds it `VirusRope.LeanRequest`.
- `Restrain(rotation, maxAngle)` / `ClearRestraint()`: a white cell's bite; rotation stays within maxAngle.
- `keepUpright`, `Face(dir)`, `Rotate(t)`, `BodyOffset` (visual lift along `up`), `Shown` (turned, leaned, lifted
  visual), `Fluid` (blood flow at the body, each FixedTick), `up` (serialized hidden: survives a reload).
- **Footing** (one path for loads and script reloads): `_footing` = SaveRef of the surface stood on + surface-local
  point. `IWorldState` saves it; OnDisable writes it only when `ScriptReload.Pending` (+ held intents but
  `Seized`). `Reland` lands there via `Ground.Land`; while waiting (surface / graph not back yet) `Tick` is frozen (no
  states), up to 3 s, then it unfreezes and floats. Re-landing replays Landing (soft ImpactSound).
- Init forces `ContinuousSpeculative`: a dash (0.6 m a step) went through thin parts of cells. Continuous /
  ContinuousDynamic only sweep against static / CCD bodies; cells are dynamic.
- **Rotation gotcha:** `body` empty or the Rigidbody's own object -> rotation goes through `Rigidbody.MoveRotation` in
  the physics tick. Writing an interpolated Rigidbody's transform every frame fights interpolation. Real bug.
- Cost per organism: a state pick + its chain's effects per tick; intents are a dictionary + set (no allocations).

## Prediction (Net/CLAUDE.md, PurrDiction)
In a session a player's Organism is **driven** (`Drive(IOrganismDriver)`): stepped only by `Step(input, dt)`; timers use
`Now` (tick time), presentation checks `Live` (not replaying) / `Feels` (the local owner). **Sim-owned holds are snapshot state, not input**: Focus (the slam's result) and Seized are synced in `SyncSim`;
input only *presses* Focus (in when not held, out when held: `VirusMovement.ExitFocusMode` presses while driven). As
an input hold the host, finishing the slam a tick apart from the client, dropped it: focus never held in a session.
**`StateChanged` is presentation**: fired once per change of the shown state (driven: the per-frame net change, from
`Present`; replays re-run transitions: fired from SetState they flipped focus on / off, the sweep showed or not and the
head view / injection got cancelled). **PredictedTransform
snapshots / restores the Rigidbody's pose**: a kinematic body posed by transform is handed to its Rigidbody at the end
of every `Step` (else stale rotations were saved, smoothed toward and restored: the body swung loose). **On a cell the drawn body rides the cell per frame** (`RideView` in `Present`, using `RecordRide` only when `Live`):
the View interpolates smoothly in the cell's space, invoking `OnResetViewInterpolation` (`PredictedTransform.ResetInterpolation`)
and exponentially smoothing residual world view error (`_viewPosError`/`_viewRotError`) on attach/detach. Airborne
`Intent.Focus` presses/holds are blocked (`ApplyInput`), and `OrganismState.OnExit` (`Grounded.OnExit`, `Focus.OnExit`, plus
`CellBurst.Tear`) clears `Focus`/`Drill`/`Tether` holds and cancels `Slam`s so landing on another player's cell never triggers Focus.
Mirrored AI `Organism`s implement `INetSync` (state, `up`, `speed`, `_offset`, `_squash`, surface contact) and run `PresentMirrored`
every frame in `SimulationTicker.Late()` so remote AI legs plant cleanly. `CellInfection.Begin` syncs rolled incubation + clock
and gates `Burst()` on `NetIds.Authority`. **Every Effect with state
overrides `Sync(NetSync)`** (one line per field) and every state's times sync (`SyncTimes`); `Organism.SyncSim` is the
whole snapshot. New effects: keep sim state in fields you Sync, time with `O.Now`, put sounds / camera / squash
behind `O.Live` / `O.Feels`, world alarms also `NetIds.Authority`, and **effects others must see (ripples) behind
`O.Emits` (the owner of a predicted player, whoever simulates anything else) through the sharing call
(`Surface.Impact`)**: a remote player's jump reaches other machines inside a corrected snapshot, never live there. Presses from a controller while driven go
out with the next input (`Press` -> bits).

## Emotes (`Emotes.cs`; the user: "an easy way or system to build emotes")
`Emote` = a name, a duration, `Body(t, out bob, out spin)` (metres along up, degrees round it, on the drawn model)
and `Legs(t, out amount, out phase)` (alternate legs lift, the other half half a cycle behind). **A new emote = a
subclass + a line in `Emotes.All`; its index is its number key** (1-9, VirusMovement, out of focus / command mode).
1 = LegDance (4 s, 1.6 lifts a second, a bounce and a sway), 2 = BodySpin (1.4 s, two eased turns, a hop).
- Simulation state: `Organism._emote` + `_emoteAt` (Now) in `SyncSim`; `PlayEmote(id)` (driven: out with the next input,
  `OrganismInput.emote`, so every machine starts it on the same tick). Moving (|Move| > 0.2) ends it.
- Body: `ApplyBodyOffset` turns / lifts the visual only while one plays (and puts its rotation back once after: other
  creatures' visuals are turned by their own code).
- Legs: SpiderLegWalker packs amount and phase (8 bits each) into the record's flags bits 16-31 (flag bits stop at
  1024); LegSimulation lifts planted tips after UpdateGround (`FD x 0.9` at full; tips reset every frame, no build-up).
- **Shown blended** (the user: no snapping between moving and an emote or emote and emote): `BlendEmotes` (presentation
  only) eases the playing one in over 0.25 s; one that ends, is cut short by moving or is replaced keeps playing on its
  own clock while it eases out; the pose is the weighted sum (spin the short way round), the legs' lift the larger
  weighted one. The sim's emote state stays exact.
- Test: `Temp/ClaudeLegs.request` "emote N" (a second on a cell, then the emote, still).

## States / effects (`OrganismStates.cs`, `OrganismEffects.cs`)
State = `When()` + Effect fields + child-state fields (found by reflection in `Organism.Add`). Highest-weight valid
option, descend into children; children outrank parents, later siblings earlier ones. Only states have `enabled`
(RoundVirus turns Tethering / Drilling off); effects time themselves with `Time.time`, so they survive low-rate ticks.
State class names show in the console (`state` prop): don't rename.
```
Flying    Still [Coast], Moving [Thrust], Charging [Burst, BurstSound]
Grounded  [Kinematic, Ground] -> Still, Moving [Crawl, WalkBob (body rise / fall per 3.5 m walked, <= 3 Hz, 0.07 m;
          once per footfall was ~11 Hz at crawl speed: a buzz)], Landing [Ripple, ImpactSound, LandAlarm, SnapRotation],
          Tethering [Slam: tap], Drilling [Slam: hold], Focus [Halt, SnapRotation, Slam: pump]
Jumping   [Launch] (crouch 0.07 s + 0.2 s, outranks Grounded): captures `Ground.LastSurface` & surface-local crouch pose (`Sync`ed for rollbacks), stays pinned via `PoseCrouch` (`RideSupport`) while dipping 0.22 m
          (BodyOffset), then launches relative to the surface velocity (`Glide.VelocityAt` / `WallVelocityAt` / `Rigidbody.GetPointVelocity` / `FlowAt`) and ripples the surface it pushed off (`LiftoffRipple`); Exit launches if cut short. Kinematic = still crouching.
```
- **`Slam`**: one lift-and-slam effect, the beat picked by its state at Bind (constants from the scene):
  tap (Tethering: Tether held lifts 0.2 over 0.12 s; released within 0.25 s slams 0.16 deep in 0.1 s, ripple 5,
  `Impact` event -> rope anchor; `Committed` = held past the tap), hold (Drilling: Drill's value lifts 0.3 x p^1.35;
  at 1 or a Focus press it halts, slams, ripple 75, holds Focus after 0.18 s; `Cancel`), pump (Focus: an Inject press
  draws up 0.22 over 0.38 s, plunges 0.18 in 0.08 s, ripple 90 + thump 10; `ImpactDelay` for GenomeView). A new beat =
  a `Beat` row + its state type. Ripple speeds are against the cell's `referenceSpeed` (100 here).
- **Drift** (Thrust): a sharp turn (> 30°, full at 100°) above 0.55 x top speed slides: grip drops to 0.3, the camera
  banks into it (`UniversalCamera.Bank`, up to 9°) and the warp holds at the drift's strength; straightening out of a real
  drift (peak > 0.5) kicks +6 m/s along the new heading with a camera punch. Coast brakes at 12 m/s² (6 drifted too long).
- **Drift charge** (the user: "make drifting even more satisfying"): charge = seconds of drift x its strength;
  straightening out with >= 0.25 releases a kick of DriftBoost x 1..1.8 (full at 0.9), a tier-2 release adds a harder
  camera punch and +0.3 momentum; weaker flicks fade. While drifting the body rolls into the turn (`Organism.Lean`, 0.55
  of max). A drift keeps momentum (the heading swings with it, nothing shed). No sound (kept soft).
  **The look is the body's own mesh smeared** (`DriftSmear.cs` + `DriftSmear.hlsl`; the user: "more of a blur like the
  legs", then camera-facing ribbons were "too 2D, looks like it spawns in": "literal parts of the mesh stretched"):
  DriftSmear records the shown body's pose every frame (24, globals `_SmearPos/_SmearRot/_SmearState/_SmearShape`) and
  flags its renderers (`_SmearOn` in every material slot's property block: VirusHead's per-slot blocks read first, so
  both keep). `DriftSmearWS` (BloodCellTriplanar's EvaluateCell, AstrophageCrystalTop's vertex: every pass) drags a
  trailing vertex (judged by its position from the body's centre, never its normal: the flat-shaded crystal's corner
  copies tore apart) back to where it was up to 0.09 s ago (0.3 "went way too far", 0.12 "a bit less") along its own
  path, and never farther than 5 x the body's mean radius (`_SmearCentre.w`: uncapped a dash "went way too far"; 2 and
  the dash "doesn't really smear at all"). Also from plain speed (any flight state, through the base blood so a current ride counts): 16 -> 70 m/s, up to
  0.75 of a full drift's (follows the slide's curve), the length rolled
  per chunk of the body (5 per mean radius; few long, many short; re-rolled 12 /s). Unflagged renderers return at once.
  The head (AstrophageCrystalTop) smears 0.45 as far in pieces 2 per radius (keeps its shape); the player's **legs**
  smear too (BloodCellLegs: `DriftSmearLeg`, matched by their hub = `_SmearHub`, the player walker's body this frame).
  Driven by its own gentler slide measure (`SlideAngle` 8 deg .. `SlideFull` 45 off its
  motion, above 0.4 x top speed; max with the physics drift); a release flares it (`Kick`). The physics thresholds are
  unchanged. Player only; one procedural draw while sliding.
- **Momentum** (Thrust, the user: "a slight speed gain if you kept in a direction, 1.3-1.5x max"): keeping a heading
  builds a speed multiplier to 1.4x over ~5 s (eased); the reference heading follows slowly (1.5 /s) so gentle curves
  keep it; turns past 25° shed it (all of it in ~0.25 s at 90°+); no input bleeds it 0.8 /s; kept through a dash in the
  same heading, reset after a second out of flight. Flight only (crawling round a cell turns constantly). AIs too.
- **Impact feel:** `Organism.Squash(alongUp, alongForward)` kicks the visual's scale on springs (volume kept; Burst
  stretches along the dash, the crouch squashes, the launch stretches tall, slams / landings squash by force);
  `UniversalCamera.Kick(trauma, fovPunch)` for the player's own moves only (`Organism.IsPlayer` = no brain). Thrust
  pushes up to `StartKick` (2.5x) harder from a standstill, easing to plain at cruise.
- Burst's speed curve = 1 -> 0.4 smoothstep, **on top of the currents** (the user: whirlpool speed, then "boost on top",
  but not "keep on getting faster"): relative to Fluid (inside a current it adds already) + `Organism.SlingSpeed` (speed a
  current left it, only its part along the dash (a dash turned away spends the rest: reversing didn't carry speed back): grows as a current weakens, eases back: 0.3 of itself /s + 3 m/s², normal again ~7 s after a fling; cap 140), turned along the dash. Thrust keeps extra speed
  only up to SlingSpeed: a dash's own leftover fades at the normal acceleration, so dashes never stack; Crawl's speed curves (`useSpeedCurves`) = smoothstep over
  `accelerationTime` / `decelerationTime` (the old AnimationCurves were exactly that).
- Thrust / Coast (6 m/s²) / Burst / Launch move relative to `Organism.Fluid`.
- `Intent.Seized`: held by a white cell (Ground won't land it).
- Ground ignores collisions with the surface it's attached to (`Physics.IgnoreCollision`, restored on leaving; only
  *enabled* colliders) and forces its detailed collider. A hard landing is re-found by a ray from `StepStart`.
  Crawling: NavSurface below.

## SimulationTicker (`SimulationTicker.cs`)
One loop for every Organism (+ brain) and SpiderLegWalker instead of thousands of Unity callbacks, plus
**simulation LOD**: crowd organisms tick every 1..4 frames between 30 and 90 m, x2 off screen (max 8), staggered,
skipped time handed back as dt (capped 0.25 s). Player (no brain) every frame. Also the **shared per-frame camera**
(`CameraPosition`, `OnScreen`): use it instead of `Camera.main` in anything per-object. Markers `Simulation.Brains`,
`.Organisms`, `.Late`, `.Legs`, `.Fixed`. Created on demand (constants, no inspector).
- **The late pass (LateTick: re-pin onto the moving cell, eased rotation; legs) runs from `SimulationTickerLate`
  (order 1100, after `PredictionManager` 1000 & `NetMirror` 1050, before `LegRenderer` 1150 and `UniversalCamera` 1200)**: the camera and everything projecting the player (WorldButton, head
  view, menus) see the frame's final pose. At the ticker's own order 0 it raced UniversalCamera: the F prompt,
  2.5 m out along the player's up, stuttered by the camera's one-frame-old up. Don't move it back.
- Registration keeps a handle on the object (`Organism.tickEntry`, `SpiderLegWalker.tickIndex`): O(1) unregister,
  no dictionary. Index loops: something ticked may register a newcomer (appended).
- OnEnable re-claims `s_instance` after a script reload (FindAnyObjectByType misses HideAndDontSave objects; a hidden
  spare destroys itself); everything re-registers in its own OnEnable.

## VirusMovement (`VirusMovement.cs`)
Player controller only: input -> intent, camera modes, WorldButton, focus, rope mouse control, focus clicks.
Tuning is constants (pick radii 40 / 40 / 26 / 30 px, RMB click 0.25 s, double 0.3 s, button grace 0.3 s, keys E / F,
camera modes Flying / Grounded / Focus).
- **F** held on a surface = the WorldButton's hold (input action `Player/Inject`) -> focus; F in focus leaves it.
  **E** toggles the head view. Escape exits focus only when no menu / view is open (`ClaimsEscape`). **Space / South**
  in focus exits and jumps in one press.
- **Focus clicks = one pick list** (`UpdatePicks`), highest first: rope base -> RopeRadialMenu, head ->
  GenomeView, chunk core -> extraction, nucleus -> NucleusView. The first under the pointer is hovered and takes the
  click; a click elsewhere closes what's open. The menu, head view and nucleus view close each other.
  **Extracting holds the head view open** (`HeldOpen`: click-off, rope bases and nucleus clicks can't close it); any
  close stops every extraction. `PointerOverUI` also asks `GenomeView.Covers` / `NucleusView.Covers`.
- **Injecting** in focus: all input skipped until the strand is in; a forced exit from focus cancels it.
- Subscribes to `StateChanged` / `Slam.Impact` in OnEnable (a reload drops subscribers); the made-on-demand screens
  are serialized hidden fields so a reload keeps them; OnEnable re-binds the views (`EnsureViews`).
- Ground movement is screen-relative using the camera's right projected on the surface (NOT `Cross(normal, forward)`,
  which flips on the far side). Drops its mouse while `CommandMode.Active`; returns early while `PauseMenu.IsOpen`.

## VirusAI (`VirusAI.cs`, an OrganismBrain)
Autonomous viruses chasing a target (the player by default). Tuning is constants (AutoVirus.prefab: air stop 20,
ground stop 2, slow-down 4, burst past 999, crowd radius 2.5 air / 1.5 ground at strength 0 / 1.5, settle 0.5 s,
regroup 1, steer 0.2 s, think 0.1 s).
- Flying -> `PathManager` field. Target on a cell -> fly at the surface point under it with that cell *and* the
  creature on it excluded from the field (the goal is inside its bubble: it skimmed round and never landed), then crawl
  the shortest way round via `SurfaceField`. Wrong cell -> jump off.
- Crowds (static spatial hash, 3.125 m buckets, rebuilt at most every 0.05 s; 3D in air, along the surface on a shared
  cell): overlaps are *distances* eased apart over the settle time, not pushes (stale positions made crowds vibrate).
  A virus touching a stopped one ahead and nearer the goal stops too (queues). Regroup + start/stop dead zone =
  hysteresis. Disables a leftover `VirusMovement`.
- `ICommandable.Order(Transform, Job)`: the order (`_order`, `_job`) is serialized and re-issued by Init after a reload.

## SurfaceField (`SurfaceField.cs`)
Shortest way round a Surface to one goal, any shape. Dijkstra over the graph's welded vertices from the goal triangle,
then a per-vertex gradient; a crawler blends its triangle's three barycentrically (`NavSurface.Node`, found lazily;
the only user of the A* graphs now). Cached per (Surface, goal id);
reflooded only when the goal changes triangle, at most every 0.25 s; dropped after 5 s unused. Cost: O(V log V) per
chased goal per reflood, O(1) per crawler query; topology built once per graph.

## NavSurface (`NavSurface.cs`): crawling = walking a smooth implicit surface
Walks the zero level set of the mesh's `SurfaceSdf` (`Cells/CLAUDE.md`): C2 everywhere, so no facets, creases or
special cases. Only `hoverHeight` is a field (0.5 player, 0.6 round virus); snap 2 m, sub-step 0.5 cell are constants.
- State: point, field gradient and heading in the surface's **mesh space** (rides it as it moves / turns / scales).
  The walk runs in world space through the transform's matrices: step along the tangent, Newton back onto the zero set
  along the world gradient W^T g (the shortest world move: right under non-uniform scale), heading parallel-transported
  by the normal's turn (minimal rotation) and stored as a mesh-space tangent (maps exactly under any affine).
  `Normal` = normalized W^T g. Walkable side = outside (+). No pose smoothing: the shown pose is the walked one
  (Organism's rotation easing is all that's left; positions came out smoother than the old eased ones).
- `TryAttach(point, surface, forward)`: SurfaceMap's nearest mesh point, then Newton onto the field; refused past 2 m
  or while the field builds (a collision retries next step; `Reland` waits up to 3 s). The landing normal isn't used
  (the field decides; Footing keeps only the point).
- `Node` (SurfaceField's triangle): one A* `GetNearest` when asked after moving (VirusAI's think), not per step.
  `GraphPosition` = mesh point x `Surface.GraphScale`.
- Cost per crawl step: ceil(step / half a cell) sub-steps x ~2 field samples (64 nodes each) + 2 matrix reads; Pose =
  2 matrix reads, no sample. Edit mode ~2.5 us per step + pose (the old facet walk ~12 us). No allocations.
- **Removed (don't bring back):** facet stepping through A* GetNearest, per-corner curvature arcs, SmoothNormal, the
  hard-edge roll (JumpAngle / CurveDegreesPerUnit / MaxBend / EdgeRoll), the 0.1 s pose easing, `ToShown` /
  `SurfaceNormal` (shown = real now). Each patch fixed one shape and broke another (cylinder vs jerky elsewhere).
- **Walk test:** `Temp/ClaudeWalk.request` (edit mode, `Editor/WalkTest.cs`) -> `Temp/ClaudeWalk.txt`: normal turn per
  67 mm step (max / mean / kink = first difference / rough = second difference: facet spikes), heading, position
  second difference, distance off the real mesh, steps/ms, field build / memory, over red cell, white cell, chunk,
  cube, cylinder, stretched cube. Baseline 2026-11-13 (raw walk, old -> new): red cell kink 1.72 -> 0.20, rough
  1.07 -> 0.07 (the old 0.1 s easing only got it to 0.39 / 0.14); chunk 2.40 -> 0.74, 1.84 -> 0.52; cylinder 7.20 ->
  0.41, 6.88 -> 0.07; white cell 0.17 -> 0.04; position 2nd diff 7.5 -> 4.3 mm (red cell). Hard edges turn faster
  than the old 1 m roll: cube 10 max 10 deg/step (old eased 3.3), stretched 10x5x20 17 (rounding is per mesh axis:
  the 5 m side's cell is 0.12 m).

## Open items
- Crowd cost candidates: agent-vs-agent physics collisions;
  VirusAI's hash is a Dictionary of lists (fine at hundreds; Swarm's counting sort for thousands).

---

# Legs: SpiderLegWalker + LegRenderer + LegSimulation.compute + BloodCellLegs

Files: `SpiderLegWalker.cs`, `LegRenderer.cs`, `LegSimulation.compute`, `LegData.hlsl`, `BloodCellLegs.shader/.hlsl`.
Feet use `SurfaceMap` (`Cells/CLAUDE.md`). **The legs run on the GPU.** Nothing per leg happens on the CPU.

## SpiderLegWalker (per walker, CPU)
Per-walker state only: ring heading / phase / mirror, velocity relative to the support, turn, cadence, flight pose,
landing spot (one raycast a frame in the air), wiggle, the support's turn since last frame, mode changes as flags.
Fills one `LegRenderer.Walker` record (27 float4s) a frame and `Submit`s it. Ticked by SimulationTicker.
- Shape / gait / air are fields (a creature's legs); cull 90 m, LOD tube past 35 m (7 rings x 5 sides), off-screen
  margin 4 m are constants. Ground comes from the body's **ISurfaceContact** (none: always in the air).
- `_vel` is the **world** velocity; `UpdateAir` takes the blood out itself (swim = vel - flow - current). Taking it out
  in `_vel` too subtracted the flow twice (legs off by the whole flow in a session). `cruise` (the menu's preview) is a
  swim; it's given back the flow so UpdateAir gets it.
- **The body's up (the air ring's axis) is measured to the drawn body** (`_shown`: a predicted player's View, else the
  physics root; `Build` falls back to the `ISurfaceContact` component's transform when `_rb` is null, as on `AgentLegs`
  swarm proxies so `BodyUp` points toward the proxy root instead of `hub.up`): the View trails the root by ~a tick,
  a metre in flight, so hub -> root pointed along the flight and the ring tipped over (legs swung round the pivot when flying in a session).
- **Render layers vs physics Layer 9:** `PC_Renderer` / `Laptop_Renderer` use `m_OpaqueLayerMask: 55` (Layers 0, 1, 2, 4,
  5 — Layer 9 `organism` is excluded from opaque rendering and used only for `9 vs 9` physics ignore in `DynamicsManager`).
  `AutoVirus` (`model`, `Icosphere.001`, `Icosphere`, root) and `RoundVirus` (`Body`, `Ball`) visuals sit on Layer 0 with
  their colliders kept on Layer 9; `LegRenderer.Submit` maps Layer 9 walkers to Layer 0 while leaving custom preview layers intact.
- Legs swinging round the body's pivot on the ground in a session were the body's pose, not the walker: see Prediction (RideView).
  Rotating the contact normal into the View's frame made it worse: don't.
- Off screen (by more than 4 m) or past 90 m: submits nothing, re-plants when seen again. The shared view trails a
  frame: visibility is padded. Bounds are conservative (MaxSpan reach). No shadows (none in any tier).

## LegRenderer (GPU state owner, order 1150)
- Runs at execution order `1150` (after `SimulationTickerLate` at `1100` and before `UniversalCamera` at `1200`).
- Per walker a slot (`Allocate` / `Free`): a walker slot (gait cycle + hub height) and a block of `legCount` leg
  states (392 B each), grown by copy kernels.
- `LateUpdate`: sorts the frame's records by draw group (material, tube resolution; undrawn = simulate only),
  dispatches `Simulate` (one thread per walker), then one `DrawMeshInstancedProcedural` per group (`_LegBase`).
- Footsteps: the kernel writes per walker which legs planted and where; `AsyncGPUReadback` (a frame or two late) ->
  `SpiderLegWalker.Planted` -> `CreatureAudio.Step`.
- `Generation` changes on every OnEnable / OnDisable (odd, never 0) so walkers re-allocate. OnDisable drops everything
  (buffers can't outlive a reload). OnEnable re-claims `s_instance`. Never dispatch with n = 0. Copies the leg material
  every frame only in the editor. Uploads `SurfaceMap.Pack` when its `Version` changes.
- **Don't change the buffer layouts** (Walker 432 B, LegState 392 B, LegData 128 B, events 16 B, walker state 8 B):
  they're LegSimulation.compute's / LegData.hlsl's.

## LegSimulation.compute
Gait (phase-locked wave round the ring, feet aimed where they'll sit at mid-stance, catch-up steps), swing arcs,
air pose, takeoff / landing reach, spin wiggle, rootDir / bendUp / hipUp easing, hub height, knee springs, CornerSink.
- Anchors are stored in the walker's **support's** local space (identity in the air); re-anchored on a support change.
- **Feet are placed with the support's SurfaceMap, never raycasts:** `Probe` = nearest point over faces within 60° of
  the probe direction, accepted when it's what a ray would meet, in the height range and reach. Past a hard edge `Wrap`
  probes back in from beyond it. No map = feet step in the body's plane. Feet plant only on the surface stood on.
- **Feel** (constants at the top, live-editable in play): gait = a wave round the ring (every other leg in turn, opposite
  legs together; two legs alternate). Planted tips sit `StickDepth` tip radii *into* the surface (the clearance plane
  stays FootLift under it). A swing: stuck for `PeelTime` while the leg arches off (`PeelArch`), a flick off, travel,
  then a plunge past the stick depth (`PlungeOvershoot`) that settles. The lower control point trails the tip's
  velocity on its support (`LowerLag`, ground only). Planted legs carry a slow ripple (`GroundFlow`), more mid-swing
  (`SwingFlow`). The player's plants dent the surface (`SpiderLegWalker.Planted`, AddImpact; not a crowd's).
- Tried and undone (2026-11-14): easing `uprightFeet` (0.6, a lower control point) to stop the feet hooking: the user
  felt the legs got worse. **Judge legs with `Temp/ClaudeLegs.request`** (ShotRequest.cs `LegShot`): drives the
  player (`VirusMovement.DebugMove`) into the nearest cell, walks, turns 120°, stops; 16 close frames -> a contact sheet.
- **Step shape** (the user: "smooth wiggly circular up and down"): after the peel, the way along follows a half circle
  (0.5 - 0.5 cos), rolling back `StepLoop` (0.12) of the stride as it rises (a loop, not a peaked arch), height
  sin^0.8, and one small sway across the step (`StepWiggle` 0.04 x stride, phase per leg). Then the plunge as before.
- **Turning reads the body too** (SpiderLegWalker.UpdateGround): the body's own turn round the normal, relative to the
  support (`carry`), counts as a turn when it beats the travel's (dead zone `BodyTurnDeadZone` 25 deg/s, capped; 12 let aim jitter flicker the turn), and
  standing still the ring turns with it: the feet step round to follow instead of standing while the body swivels.
  **Consistent, not uniform** (the user: "I don't know how they'll act one moment to another"; "there's a difference
  between random and consistent"): per-leg character is fixed (timing 0.1 x Organic, `TurnScatter` 0.35: the same every
  time) and fine; what to avoid is behaviour that flips: the step order never switches (`TurnWave` 0), thresholds are
  soft ramps (the body-turn dead zone subtracts, it doesn't gate). `StepWiggle` 0.04: legs step round one after another. Turn steps lift `TurnLift` 0.75 higher, stance widens `TurnSpread` 0.3.
  **Legs lead the turn** (the user: the legs didn't look like they were doing the turning): every step reaches
  `TurnReach` x turn² (0.45 rad at full; linear made aim jitter re-aim every leg at once: a "frenzy") into the turn on top of the timed lead (cap `TurnLeadMax` 1.1), rest spots shear `TurnAngle` 36°.
- **Turning:** `Lead` aims each step where its rest spot will have turned to by mid-stance (`W.normal.w` x
  `FullTurnRate`, per leg +- `TurnScatter`), so feet step round the body in different directions; steps lift higher.
  Rest spots in a turn: the stance widens (`TurnSpread`), outside legs reach `TurnRadius` farther, inside tuck 40% of it.
  Lead capped at `TurnLeadMax`. The turn (SpiderLegWalker) ignores frames where last frame's travel, projected onto the
  new surface plane, is short: crossing onto a new face it was noise, a fake full turn that flung the legs out.
- **Flight:** the flight direction (trail, spin speed) is the velocity **through the blood** (`Vessel.FlowAt` taken off),
  like the body's heading: the world velocity put the legs ~10 deg off the body's axis in a cross-current (the user). The
  landing ray still looks along the world velocity.
  Legs stream back in a cone round `-airAxis * away + trail`, each at its own angle round the cone's axis
  (adding the trail per leg folded the front legs through the others); spread pulses round the ring (`AirPulse`);
  legs bow back against the spin (`AirSwirl`). In flight the cone opens wider (`AirReachOut`) and legs keep only
  `AirArch` of their walking curve (straight, reaching out); every leg bows outward from the cone (`hipUp` / `bendUp` =
  -cone axis: bending toward one shared axis bundled every knee under the hub); after takeoff roots ride the ring
  exactly and carry their knees (eased roots lagged ~70° at full spin and crossed).
- **Landing:** cock (flared wide, tips lifted off the surface, trembling: `LandCock` / `LandFlare` / `LandTremble`),
  reach in a wave round the ring with overshoot, held `LandHover` above the spots (writhe stills: `LandTense`), then
  EnterGround's strike: no peel, a low arc (`StrikeArc`), one foot after another (`TouchdownWave`), plunging in.
  **Planned reach + IMPACT** (the user): legs reach nearly together (`LandReachWave` 0.07), accelerating (r²(2-r)), past
  their spots (`LandOvershoot` 0.12), held close (`LandHover` 0.12); the strike lands near at once (`TouchdownWave` 0.03),
  stabbing (`StrikeArc` 0.2), plunging (`PlungeOvershoot` 0.4; 0.6 stretched the legs). The body side is OrganismEffects
  `Ripple`: squash 0.14-0.69, ripple x1-1.2 (x1.6 stretched the legs: they ride the ripple per vertex), and the player's: camera kick 0.15-0.75 + FOV punch.
  No hit-stop (read as a stutter), no puff clouds (the user didn't like them).
- Edges: upper leg arches off the body's surface (`hipUp`), lower comes down onto the foot's (`bendUp`), both lifted by
  exactly how deep the root-to-foot line sinks into the corner (`CornerSink`), else not at all.
- A foot steps out of turn past rest reach + the planned lead + `SpanMargin` (capped `MaxSpan`).
- HLSL has no short-circuit `||`: probe fallbacks are explicit `if (!ok)` chains.
- **fxc dropped RWStructuredBuffer stores placed right before a `continue`** (legs froze mid-step): each leg's work is
  a function (`StepLeg`) with early `return`s and one unconditional store after the call.

## Shader (BloodCellLegs)
Builds geometry in the vertex stage from the leg buffer; shares BloodCellCore / BloodCellForward with the cells.
`_TessMax = 1`. Bulges flow down every leg to the foot (`LegPulse*` defines in BloodCellLegs.hlsl: constants because
the walker's material is copied onto this shader, so new properties wouldn't reach it). **Spin blur** (`LegBlur.cs` + `Hidden/LegBlur`, in ViralBuildAssets; the user, after LegTrail
ribbons, a mesh spin smear ("hard to see with them spinning", flat blades) and a stepped low-fps spin (too slow / wagon
wheel): "a stylized blur"): free legs spinning in flight carry their angular velocity in `LegData.ground` (w = 1;
ground is only read with clampN), from the walker's spin rate in `Walker.ids.w` / C# `pad` (float bits). LegRenderer
draws, per group while a walker's pad is set, one procedural transparent fan per leg: its curve from 0.18 to the tip
turned back round the hub over the arc swept in 0.07 s (cap 1.3 rad: a full spin's fans overlap into a disc), two flat
alpha steps (cel), striped along the leg, the far edge ragged per stripe, in the leg's colour, faded in 5 -> 14 rad/s.
A real surface in the cone, not camera-facing. 8 x 6 quads per leg. The spin is drawn smooth at the real rate.
The sliding player's legs still take the body's drift smear (`DriftSmearLeg`: sparse 0.6, tapered to the spine; swept
whole a thin tube reads as a flat blade).
Rounded nub caps, tapered tip; inside the focus sweep legs go plain (`LegSweepCover`); never
`INVERT_BACKFACES`. `_FollowRipples` rides RippleField. `_SHADING_*` is `multi_compile` (runtime-copied material).

## Cost
CPU O(walkers in view), a record each; GPU one thread per walker, SurfaceMap lookups only when a foot lifts or plants.

## Open items
Unverified in play mode. Watch: feet on small chunks, footstep timing (a frame or two late).

---

# Pathogens: wild viruses that live their own lives

Files: `RoundVirusAI.cs`, `CellInfection.cs`; prefab `Prefabs/RoundVirus.prefab` (model `virusRound.blend`, materials
`virusRound.mat` / `virusRoundCore.mat`, Read/Write on for BodyHull). Idea (user): a bustling world you're not the
centre of. **Growth must never be exponential.**

## Round virus (`RoundVirusAI`, an OrganismBrain)
- Prefab: root (Rigidbody, SphereCollider r 0.6, Organism, RoundVirusAI) -> `Body` (Organism.visual) -> `Ball`
  (rolled) -> `Model` (scale 0.6). No legs. Thrust 16, Burst 40, Crawl 6 with speed curves, hover 0.6, tether / drill off.
- Fields: `ball`, `strain` (a new pathogen kind = a prefab with its own strain). Behaviour tuning is constants
  (from the prefab: think 0.2 s, decide 4 s, sense 45 m, roam 30% / 4-10 s, infect 35%, max 3 infections, enter 2.5 s,
  cooldowns 15-60 s world-made / 50-90 s born, shake 0.5-1.2 s, air spin 35°/s, roll-out 1 s).
- **Roll:** `Ball`'s world rotation, turned by the distance moved over the cell under it (cell-local), the spin carried
  into the air and eased to a slow tumble. On landing the tangential speed it came in with is added to Move, fading
  (squared) over 1 s. Shown = `Body`, not the ball (a rolling Shown would shake AntibodyHold's slots).
- Modes: **Drift** (wander via PathManager at 0.3) -> **Roam** (land on a nearby cell, roll about, take off) ->
  **Infect** (land on a free cell, then **Enter**: holds `Intent.Focus`, sinks ~2.2 r + hover over 2.5 s spinning,
  then `CellInfection.Begin` and it's destroyed) -> **Shake** (antibodies on it: jump off, `Charge` jinks).
- **Can't enter with an antibody on it** (`AntibodyHold.CountOn`). Gripped / captured by a white cell: stops.
- Cell choice: one `Physics.OverlapSphereNonAlloc` (256) per decision, nearest x random(1..2).
- `IWorldState`: `readyAt` (vessel clock; serialized for reloads). Pinned while entering.
- `Spawn(key, pos, vel)`: `WorldStreamer.SpawnNew(key)`, else `ViralBuildAssets.pathogens` by name.

## Infection (`CellInfection`, on the cell's Surface object while infected)
`Strain`: key, `sacrificeDelay`, `incubation`, `yield`, `maxPopulation`, `signal`, `burstSpeed`, tendril `color`.
Inside -> Infected (Surface.Infect tendrils timed to wrap the cell by the burst; `ImmuneSystem.Alarm` every 0.5 s) ->
Burst (`ImmuneSystem.Lysed` + `CellBurst.Kill`; new ones come out at swell + half the break). Vessel clock: a cell
streamed out keeps incubating, bursts >= 1 s after it's back. All state is one serialized `State` struct, saved as is.

## Population (why it stays bounded)
- Go-to-infect needs: cooldown over, no antibodies, `CellInfection.All` < 3, live + infected < `maxPopulation` (24);
  chance 0.35 x (1 - crowd).
- `CellInfection.Yield`: yield x (1 - crowd²), clamped to the room left: nothing at the cap.
- Counts are what's loaded round the player. The immune system does the rest.

## Cost
Per virus: a think every 0.2 s (one PathManager query in the air), the roll per tick, an overlap per decision when
looking for a cell. Per infected cell: one Update (<= 3). Not crowd-separated in the air: fine at tens.

## Open items (nothing run in play mode)
- Prefab hand-written: check the model sits centred, its look, the blend's material remap. Tuning guessed.
- No sounds of their own yet; no threat to the player beyond bursting cells and drawing the immune system.

---

## Scale: GameObject creatures vs Swarm (stress-tested 2026-11-14, IL2CPP dev build, 7800X3D)
- **GameObject creatures** (Organism + brain + SpiderLegWalker): ~3.6 µs main thread each (`-perf -spawn AutoVirus
  1000`: 881 -> 210 fps): legs 1.1 ms, brains 0.45, organisms 0.36, physics + interpolation ~0.5, renderer bounds 0.3.
  Linear, all main thread (`-laptop` changes nothing). Fine for hundreds; **thousands of followers must be Swarm agents.**
  Landing raycast: every frame within `LodDistance` (35 m), else every 4th frame staggered (`CastEvery`); a following
  crowd gathers near the player, so it still costs ~0.5 µs each there (next: one batched `RaycastCommand` job).
  Brains spike to ~4 ms with 1000 (unprofiled below the marker).
- **Swarm**: 10k agents ~+0.06 ms CPU, 100k +0.7 ms; GPU culled since (below).

# Swarm (`Swarm.cs`, `SwarmCull.compute`, `AgentLook.cs`): every small creature as a data row

**Direction (user, 2026-11-14):** two kinds of thing: cells (landable terrain, GameObjects + Surfaces) and small
creatures. **All small creatures become swarm agents** (followers, wild viruses, antibodies...): rows in flat arrays,
Burst jobs, one indirect draw per look part; the player stays a GameObject. Phases: 1 draw (cull, LOD, looks: done) ->
2 movement (fly / land / walk cells via SurfaceSdf in Burst, blood flow, GPU legs) -> 3 behaviour (follow, command mode,
infect, antibodies; retire VirusAI / RoundVirusAI GameObjects) -> 4 world (streamed, saved, whole-loop tick LOD).

Every agent is a row in flat NativeArrays (pos / vel double-buffered, seed, kind, group), stepped at 30 Hz by Burst
jobs. No GameObject / script per agent. Target (user): 100k agents, cheap on a weak laptop; lockstep multiplayer
later. Tuning is constants (code-made, no inspector), read straight by the jobs.
- Tick = KeyJob (hash key, 2.4 m cells) -> SortJob (counting sort, deterministic) -> SteerJob (group goal + personal
  spot with arrive; wander = 3 personal sine waves; <= 8 neighbours from the 27 cells: time-to-collision sidestep +
  hard push; cells as spheres (Surface.All bounds every 0.5 s into a 32 m coarse hash): slide round on a personal
  side, pushed out inside the padding). SteerJob also writes the draw rows (prev, cur, seed | kind in the low 2 bits).
- **A tick runs over its whole interval** on the workers and is landed only when the next one is due (one tick of
  display delay); the main thread waits (`Swarm.Wait`) only if a tick takes longer than 1/30 s.
- **States** (phase 2): Fly (steering above, relative to the blood, carried by `Vessel.FlowField.Sample`: the flow in
  Burst, the radius table copied into the swarm's own array each tick) and Walk (held `Clearance` above a cell's walk
  field through `CellField`: the point kept in the cell's mesh space, so it rides the cell; wanders its tangent plane at
  `WalkSpeed`; draw up = the surface normal). Personal timers (`RestTime` / `FlyTime` x 0.5..1.5): a tired flier heads
  for the nearest landable cell in its obstacle bucket (`SeekRange`) and attaches within `LandReach`; a rested walker
  takes off along the normal (+ the cell's velocity). Its cell gone (slot generation) = flies on. State arrays are
  single-buffered (each agent writes only its own row). Instance `up` = the draw's up, octahedral 16:16
  (`PackUp` / FarFieldCore `SwarmUp`).
- **Legs** (`AgentLegs.cs`): `NearJob` lists legged-kind agents within `LegDistance` (40 m) of the camera each tick,
  sorted (distance bits << 32 | row) and trimmed to a pool's worth on the worker (20k followers in range sorted on the
  main thread was ~2 ms); agents that have legs keep them while within `LegKeep` (1.15) x the range, then free proxies go to the nearest new
  ones (reassigning to the nearest every tick popped legs on and off as the camera moved); one of `LegsPerKind` (48) pooled proxies: a transform placed every frame exactly on the drawn body
  (same lerp + basis as FarFieldCore), an `ISurfaceContact` (walking: the cell's transform + normal) and a
  `SpiderLegWalker` with the kind prefab's settings (JsonUtility copy, body = a hub at the prefab walker's offset; `Build`
  resolves `_self` to the `AgentLegs` component transform so legs sit on the proxy rather than floating below the hub).
  `AgentLook.FromPrefab` prefers cell-family (`_NoiseScale`) materials when picking the far stand-in `main` material. So the
  legs are the real GPU legs; a reassigned proxy is switched off and on (re-plants). Cost: ~1 µs per proxy walker.
  **A proxy follows an agent's identity = row + seed** (`AgentLegs.seed`, `Pool.For(row, seed)`): rows are reused by
  newborns anywhere, and the candidates are last tick's; kept by row alone a proxy jumped to another agent with its feet
  left planted (the user: legs "extend super long for a period, almost like their ends are teleporting"). PickLegs also
  skips dead rows and rows now out of range. Standing still, a proxy keeps its heading (a fixed fallback snapped it).
- **Owns its job inputs:** anything a running job reads must belong to the swarm (the vessel freed a shared table in
  its OnDisable mid-job: "must call JobHandle.Complete before you can deallocate").
- **Files:** `Swarm.cs` (rows, lifecycle, API, tick), `Swarm.Jobs.cs` (Burst jobs + Schedule), `Swarm.Draw.cs` (looks,
  cull, legs). Rows have a capacity (doubling) and a free list; `_n` = rows in use (jobs run over them), `_live` alive.
  **Births / deaths are queued** (`Add`, `Kill`) and applied when a tick lands (`ApplyChanges`): the jobs own the rows
  meanwhile. A free row sits at `Nowhere` with `DeadBit` (bit 2 of seedKind): not drawn, not anyone's neighbour.
  Every job loops `_n`, never an array's length (the arrays are the capacity).
- **Behaviour per kind, from its prefab's brain** (`EnsureKinds`): VirusAI = Follow, RoundVirusAI = Wild (its strain
  kept), else Drift. Groups: 0 none (wander), 1 = with the player (followers' default), 2.. = squads. A goal per group
  (`_goals`, w = has one; a group's cloud widens as cbrt(members / `SpreadPer`): 20k followers in 14 m were a solid
  ball): followers rest only within `FollowRest` of it and take off when it's `FollowLeave` away.
  **Wild:** at the end of a rest, once its `readyAt` passed (born: `InfectDelay`), a job event asks the main thread
  (`HandleEvents`) to go in: RoundVirusAI's rules (cell free, < `MaxInfections`, population < strain.maxPopulation
  counting agents too) -> `CellInfection.Begin` + `Kill`. **CellInfection's burst makes agents** when the strain's key
  is a swarm kind (`Swarm.KindOf`), else the GameObject pathogen. Growth stays capped (never exponential).
- **Command mode:** each group with followers gets an `AgentSquad` (child GameObject: a Selectable "Swarm" boxed round
  the members by `Selectable.customBounds`, from `GroupJob`'s per-group bounds, + an ICommandable): an order sets the
  group's goal to the target (`Swarm.Order`); none = back with the player. Splitting a cloud into squads by box-select
  is not done yet (one squad: all followers).
- **Streaming (phase 4):** agents of swarm kinds are the streamed form of those prefabs (World/CLAUDE.md): spawned from
  sector records, stashed back when their sector unloads (`SweepToStreamer`), saved as records. **Tick LOD:** a flier
  past `FarTick` (250 m) from the camera steers every `FarEvery`-th (4th) tick, staggered, coasting on its velocity +
  the blood between (no neighbours: nobody sees them dodge).
- **Anchors** (`Swarm.Anchors.cs`; the user: shoals mustn't desync in multiplayer, and "systemize, not built for the
  shoals"): every group of agents has one: a shared pose (position, swim, spread, count, seed, kind), the one thing
  about a group kept identical for everyone; members flock round their own slot in it locally. An agent's `group` = its
  anchor id: 0 none (loners), 1 the player's followers (Pinned to the player), 2.. made as needed: schools / shoals
  (Wander: `SchoolSpawn` -> `AddSchool`), command-mode squads (Pinned to their `Order` target; `AgentSquad` per pinned
  anchor with members). Wandering anchors step on the main thread each tick (`StepAnchors`: `WanderDir` field, hunting
  kinds' `AnchorHunt`: the player in sight, else the loudest call in reach, circling it; carried by blood + currents;
  kept 60 m off the wall); the jobs read `_anchorPose` / `_anchorVel` (school members: velocity through the blood here +
  back to a seeded slot in the anchor's heading frame, 1.5x longer along the motion, `SlotGain`; aligned 0.4 x) and
  `_goals` (pinned: the goal Follow kinds' FlyStep / WalkStep use). **Streaming / saves: an anchor is one record**
  (spawn key = its SchoolSpawn prefab, state `AnchorState` JSON under `Swarm.AnchorStateKey`: wall-frame S / r / theta,
  swim, spread, count, seed, clock): `StashAnchors` (unloaded and > SchoolKeep from the camera: members killed),
  `CaptureAnchors`; its members never stash one by one. `AnchorState` is frame-independent: the network unit (a host
  simulates anchors and sends them; members stay local). Wandering anchors with no members for 2 s are freed. Per-anchor
  arrays grow (from 64) with a job Complete. Cost O(anchors) a tick on the main thread; members as before.
- **Multiplayer** (Net/CLAUDE.md): in a session a Follow-kind birth nearer another player is skipped
  (`FollowerHere`: that player's machine makes it); other players' followers = pinned **mirror** anchors round their
  avatars (`MirrorFollowers` / `DropMirror`; members matched to the reported counts every 0.5 s in `MatchMirrors`,
  O(rows); not commandable, not saved); `FollowerCounts` = yours per kind (16 bits each). Wild agents infect only
  where `NetIds.Authority`. Any pinned group takes the followers' reduced startle. On a client a host's school keeps
  the host's member count (`hostCount`: MatchMirrors trims / adds, like a mirror). SimulationTicker skips Organisms
  whose WorldEntity is `Mirrored`.
- **Schools** (`SchoolKind` on a kind's prefab -> `Behaviour.School`; the user: "a fish flock type of motion", "split
  around you if they go through you"): `SchoolStep` = boids over the same <= 8 neighbours (apart inside `spacing`, any
  kind; heading matched `SchoolAlign`, drawn to the mates' middle `SchoolCohesion`, own kind), cruising `Current` (a
  smooth field of position / 180 m and slow time, shared, so a school sweeps along broad curves as one; 1/70 turned a fast
  shoal constantly: "not fluid"), its own slow sway (`SchoolWobble` 0.12 x cruise), soft separation, round cells (`AroundCells`, shared
  with fliers), Startle at least `shy` however slow the player, and **`Part`** (the user: "huge fast moving clusters
  that actually parted to move around you"): its course relative to the player over `PartHorizon` (1.4 s); passing
  within the kind's `partRadius` it steers sideways (out to the side its miss leans: the school splits down the middle,
  closes behind), eased in (smoothstep), up to `PartPush` 1.3 x cruise over `PartHorizon` 2 s, cohesion relaxed while
  parting; no speed burst (a school flows round, doesn't flee: the startle is halved and barely raises the cap).
  **Schools aren't stashed within `SchoolKeep` (1200 m) of the camera** (a fast shoal left the loaded sectors in plain
  view and vanished). Never lands. Per-kind cruise / spacing /
  shy / part radius copied into `_kindParams` each Schedule. **Hunting schools** (`hunts`: antibodies; Immune/CLAUDE.md):
  `Hunt` instead of parting (the player in sight; recruits via `EventRecruit` -> `ImmuneSystem.Recruit` in
  HandleEvents, rate-limited; distant calls are the anchor's `AnchorHunt`) (written while a job read it once: don't write it elsewhere).
  Look: `SchoolKind.BuildLook()` (null = the prefab's) scaled by `size` (`AgentLook.Scale`; `ownsMeshes` for code
  meshes). Spawned whole by `SchoolSpawn` (a streamer pick: `Swarm.AddSchool`, seeded); members stream back one record
  each under the kind's name. Kinds now (MaxKinds 4, full): AutoVirus, RoundVirus, **Antibody** (`Immune/AntibodySchool`:
  the real wiggling antibody, cruise 6, spacing 2.2, shy 0.5, part 3 m, 30-70 a school) and **Exosome** (`Prefabs/Exosome`:
  built-in sphere 0.65 m (0.35 was hard to see) in `Exosome.mat`, a light pink-lilac copy of Cell.mat -> the cells' cel
  look, `_ViewLight` on: lit from the camera's upper left, so a bubble never flips light / dark as the camera goes
  round it (with the sun each showed one whole band); huge fast shoals: cruise 16, spacing 1.9, shy 1, part 8 m,
  1500-3000 a shoal). A fifth kind needs MaxKinds raised (the kind sits in the seed's low 2 bits). Test:
  `Temp/ClaudeShot.request` "school Exosome 350". ~7.6k agents in a normal world: Swarm ~0.15 ms.
- `Swarm.Make()` makes the swarm anywhere (the menu's backdrop); `Swarm.Flock(kind, count, pin)` = a school pinned to a
  transform (members flock round it wherever it goes).
- **Every player, not one:** SteerJob reads `players` / `playerVels` (`Stir.Players`: this machine's first, then each
  session NetPlayer's Organism, <= 8): Part takes the most urgent, Startle adds them, Hunt chases the nearest. Cost
  x players per agent (bounded 8). With one player the host's loners (whose positions clients take) never parted for a
  client, and nothing parted for another player anywhere.
- **The local player is `VirusMovement.Local`** (the enabled one; set in OnEnable): never cache a
  FindAnyObjectByType<VirusMovement>: in a session the scene player is deactivated, not destroyed, and caches kept it
  (Stir's wake stayed where it was left: shoals and specks stopped parting round you).
- **Startle** (World/Stir): `Startle` in SteerJob: within `StartleRange` (5 m + a quarter of the player's speed) agents
  swerve out of the player's path (k² x speed), pulse fronts that reached them (out to 2x the pulse's reach) shove them
  out; fright raises the speed cap (up to 3x) and the turn rate; a walker past `StartleTakeoff` takes off away from it.
  The player's followers a third (never scatter). Per agent: 1 + 16 tests a tick.
- **Landing search:** the 27 obstacle buckets round the agent (a cell is in every bucket its padded sphere touches; one
  bucket only saw cells within ~8 m), every 8th tick staggered, the target remembered in `cellSlot` meanwhile.
- **Kinds** = `ViralBuildAssets.agentKinds` (prefabs, <= 4; now AutoVirus, RoundVirus). **Look = the prefab's own**
  (`AgentLook.FromPrefab`): near = every opaque MeshRenderer submesh as a part (matrix in the root's space), far = the
  far field's shrink-wrap (`FarField.ShrinkWrap`, 320 tris) in the main material; materials converted like the far
  field's stand-ins (cell family -> `Custom/FarFieldCell` copy, else `Custom/FarField` in its colours) with keyword
  `FAR_POSE_SWARM`: FarFieldCore.hlsl then poses from `_Swarm` / `_SwarmVisible` (lerped, +Z along the motion, +Y
  toward world up) and places the part by `_FarPart`. Transparent parts (the crystal shell) are left out.
  **A new kind = a prefab in agentKinds**: nothing else to draw it.
- **Schools are seen from any distance** (the user: "they shrink as you go further"): kept at least `SchoolMinPixels`
  (1.3 px radius) on screen (`_KindRadius.y` in SwarmCull: never culled for size; `_SwarmFade.w` grows them in
  `SwarmShrink`), drawn far as a 20-triangle shrink-wrap (`AgentLook.FromPrefab(prefab, 0)`), live to `SchoolKeep` 1200 m.
- **No pops at the pixel floor (other kinds):** agents shrink to nothing as they near the cull's `MinPixels` (`SwarmShrink` in
  FarFieldCore.hlsl / Antibody's swarm path; `_SwarmFade` per draw entry = the kind's radius x pixels per metre): small
  fast ones twinkled in and out at the hard cut.
- **Draw (every frame, `SwarmCull.compute`):** Cull = a thread per agent (frustum by the kind's radius, past 1600 m,
  under 1.5 px gone; under 10 px the far mesh), appended to its group's list (group = kind x 2 + LOD); Finalize = a
  thread per draw entry copies its group's count into its indirect args. Then one `DrawMeshInstancedIndirect` per
  entry (part). Measured (IL2CPP release, 2560x1440): 100k agents GPU 0.89 ms (unculled spindles: 1.59, 6.7M tris);
  10k at 1005 fps.
- Test: F7 spawns / clears 10k round the player; build arg `-swarm N`; profile request `swarm N`; screenshot request
  `swarm N`. Markers `Swarm.Wait/Upload/Schedule/Draw`.
- Script reload: OnDisable disposes the native arrays + looks and keeps the count (`_carried`); OnEnable remakes that many.
- Cost per agent per tick: 27 hash lookups + <= 8 pair tests + its coarse obstacle bucket. Bounded. GPU: a cull thread
  per agent per frame + vertices of the visible ones.

## Open items (Swarm)
- Not played by hand (screenshots + build perf only). Command-mode squads untested in play; splitting followers into
  squads by box-selecting agents isn't built (one squad = all followers). World-made followers join the player at once
  (as VirusAI chased the player by default). No combat / attack / extract jobs for agents yet. Hand-placed AI viruses
  in Viral.unity are still GameObjects (delete them or convert them to agents).
- One editor screenshot 20 s into play showed the player shooting down the vessel at speed (boost lens on); not seen
  again at 10 s: unexplained, watch for it.
- Not deterministic across machines (float maths). Not in command mode, no combat, no agendas, not saved / streamed.
  2-worker spikes at 100k. Walkers are drawn from tick-time cell poses (the cell itself draws interpolated): up to a
  tick of drift (~0.1 m at 2 m/s); fix by drawing walkers in cell space from a GPU cell-pose buffer.
