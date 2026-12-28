# Immune system: signals, antibodies, the alarm glow

Files: `ImmuneSystem.cs` (+ the shared `LodBatch<T>` / `SpatialHash<T>`), `CellSignal.cs`, `Antibody.cs`
(+ `AntibodyHold`, `AntibodyMesh`), `Antibody.shader`, `BodyHull.cs`, `CellSignalGlow.hlsl`. White blood cells: further down.
Tunables are constants (the values the scene / prefabs used); only asset references stay serialized.

## Shared building blocks (reuse them)
- `LodBatch<T>` (struct instance type): near / far LOD instances in one GraphicsBuffer (near first), one
  `RenderMeshPrimitives` per LOD (`_InstanceOffset`); per-LOD `Props` for extra values. Antibodies and white cells.
- `SpatialHash<T>`: pooled buckets, no garbage once warm. `ImmuneSystem.Near(at, r, list)` = organisms (hash rebuilt at
  most once a frame, enabled only); `ImmuneSystem.CellsAt(p)` = cell spheres (+ CellMargin), rebuilt with the signals at 10 Hz.
- `Spring.Step` (in `WhiteBloodCell.cs`): damped spring sub-step, float (optional speed cap) and Vector3.

The game's idea: you never attack directly, so evasion and defence matter.

## Signals
`ImmuneSystem` (manager, creates itself when the scene has Surfaces; the streamer also ensures it). `CellSignal` per
cell, added on demand by `CellSignal.For(transform)` (only `Surface.isCell`). Ten times a second every `Organism.All` on
a cell raises that cell's signal (`IdleRate` / `WalkRate` / `FocusRate`, around a moving `Hotspot`); signals halve every
`HalfLife`. Antibodies are pulled toward loud cells (strength / (1 + (d/falloff)^2), over `ImmuneSystem.Loud`). `Silence()` (blight) stops
it for good. Noise also raises the vessel region's alert (`Vessel.Alert`).
- `ImmuneSystem.Alarm(cell, point, normal, signal)` raises the signal (shown on the cell): **use it for new noisy actions.**
- An infected cell (`CellInfection`, `Assets/Viral/Pathogens`) alarms itself every 0.5 s until it bursts.
- `ImmuneSystem.Landed` (the `LandAlarm` effect, x impact speed); `Deliver(cell, gene, site, normal)` (`Player/CLAUDE.md`).

## Antibodies
Command-mode targets "Antibodies"; ticked in one loop by the manager: far / off-screen every 2..8 frames
(`ImmuneSystem.SkipTick`, shared with the white cells), stuck ones every frame. 24 wander from the start; loud cells
call more in (`ReinforceRate`, capped at 90). Immune density rises toward the vessel wall (margination).
- **Behaviour:** Drift along the pull + noise -> Patrol (circle over a loud cell's hotspot) -> Chase a virus they see
  (`StickChance`, else ignore it a while). Chase = 14 m/s (faster than a crawl (8), not a flight (30)), darting, aimed
  `ChaseLead` s ahead along the virus's measured motion; within `DiveDistance` they stop keeping clear of cells and dive in (else they hovered above a crawling virus and only stuck
  when it stopped) -> Stuck.
- Drift: `Carry(now)` (velocity + flow) runs every frame on screen, separate from the LOD'd `Tick`.
- **Look:** `AntibodyMesh.Build(detail)`: lumpy looped arms (closed tube loops with a hole), stem = two twisted chains,
  hinge blob; Worley beads displaced along the normal; vertex colours blue / magenta folds / teal patches, alpha = fold
  occlusion; uv0 = part + hinge-to-tip. Two details (near beaded, far ~500 verts, past 30 m).
- `Custom/Antibody` wiggles it in every pass: arms flap / clap / bend / twist about the hinge, stem sways, a wave crawls
  along the chains; grip opens the arms nearly flat (`_HugOpen`), flops the stem over (`_StemLean`), then `Wrap` bends
  the whole antibody round the virus's centre both ways (wiggle.w = hinge to centre in antibody sizes, from
  `AntibodyHold.Wrap`) so the arms follow its curve; free flapping damped. Glassy shading (wrap diffuse, back-light, rim).
- Drawn only by `ImmuneSystem.Draw` (a `LodBatch`): frustum + 400 m culled, one draw per LOD from one buffer (pose + `Antibody.Wiggle` = seed, agitation by state, grip, hug). Each antibody keeps a
  `forceRenderingOff` MeshRenderer with the far mesh only for Selectable's box.

## Antibody schools (`AntibodySchool.cs`: a swarm kind, Creatures/CLAUDE.md "Schools")
Hundreds of antibodies flowing in fish-like schools, as swarm agents (no GameObjects), beside the single ones above
(drift, chase, stick). Same mesh and wiggle: `Custom/Antibody` has a `FAR_POSE_SWARM` variant posing from the swarm's
rows (FarFieldCore.hlsl), laid flat arms first, stem trailing like a tail; seed from the agent: its own roll round the
heading (drifting slowly) and a small tilt (a school matches headings: every member had one rotation).
**Recruits:** a member within RecruitRange of a player (the nearest: schools hunt every player) peels off as a real
antibody after that player, host only; a client kills its copy (the host recruits its own, mirrored here: refused, a
client's school hung on the player in one spot). Hunters keep their spacing while chasing (separation x hunting).
**They act** (the user: "I don't think the antibodies actually do anything when they are in their groups"; `SchoolKind.hunts`,
Swarm `Hunt`): the loudest call within 300 m pulls the school (signal / (1 + (d / 80)^2), full at 10), circling 14 m round
its hotspot; the player within 25 m -> the school comes at it (1.5x cruise, aimed up to 0.6 s ahead); a member within
3.5 m asks (EventRecruit) and `ImmuneSystem.Recruit` makes it a real Antibody at its pose, already chasing (6 / s, bursts
of 4, under MaxAntibodies) -> sticks / is shaken off as any other. Hunters don't part round or shy from the player (pulses
still scatter them). Not yet: a real antibody that gives up rejoining a school.

## Holding on (`AntibodyHold`, one per creature with antibodies on it)
- Slots in latitude rings round the creature's *shown* body (`Organism.Shown`, so they ride its animation), top down to
  55° off its underside, each hinge just off the farthest *drawn* surface under the antibody (`BodyHull`: per-direction
  star hull of the meshes under `Organism.Shown`, a 6x12x12 cube map of farthest distances built once per creature from
  its triangles; needs Read/Write, else the collider sphere; also the stick distance). Rings an antibody's width apart,
  slots an arm span apart, alternate rings staggered, arms along the ring: no overlaps. Full -> a second / third shell
  (else it gives up on that virus).
- A stuck antibody takes the free slot nearest where it touched (they spread round from the approach side) and climbs
  there (`SettleTime`). Posed in ImmuneSystem's LateUpdate (execution order 150, after the ticker) so they don't trail.
- **Shaking off:** the hold measures the shown body's turn rate and acceleration past `ShakeTurn` / `ShakeJolt`
  (low-passed ~0.1 s so jitter / single steps don't count; capped 1.5); each antibody has a random `GripHealth`
  (seconds of full shaking) that wears down and slowly comes back while not shaken. As it wears it loosens visibly
  (arms open, lifts, rattles), then is flung off (+ the body's velocity) and ignores that virus a while. `AntibodyHold.CountOn` = the hold's count (white cells sense it). `EatStuck` destroys them when swallowed.

## The alarm on the cell (`CellSignal.ShowGlow` + `CellSignalGlow.hlsl`; replaced the alarm motes)
The user found the amber alarm motes (and the green fumes before them) hard to notice and out of place: the cell shows
its own alarm. Its renderer's `_CellSignal` (xyz renderer-local hotspot, w level = (signal - 1) / 29, full at 30) is
written at 10 Hz (ImmuneSystem's decay tick) only when it changes visibly; the cell shader (ForwardLit, with the
tendrils: `CELL_TENDRILS`) adds a broad soft inflamed flush round the hotspot (gaussian, 3 m x (0.5 + level)), mottled
(value noise) and breathing at 1.1 /s. **No rings** (pulsing rings read goofy and jumped when the hotspot moved); the
shown hotspot glides toward the real one (15% a tick). A calm cell (w 0) skips it in a uniform branch. Far stand-ins don't show it.

## Multiplayer (Net/CLAUDE.md)
The host's immune system is the only one: `ImmuneSystem` (`LateUpdate` order 1300) defers initial ambient spawn until
world priming finishes and `NetSession` isn't joining/waiting, and plays immediate local surface ripples in `Deliver` before
`WorldEvents.Intercept`. Antibodies are NetObjects ("Antibody"; made only where `NetIds.Authority`,
clients get copies by factory, skipped by Tick / Follow while `NetIds.Mirrored`, `Sync` = state, wiggle, `preyUid`, `_slot`;
stuck ones set `NetParent` -> `Prey.Shown` and pose directly via `FollowMirrored` + `AntibodyHold.ClaimExactOrNearest` at 1300); white cells `Sync` their look (a mirrored one only runs `Shown`); `CellSignal` syncs
level / hotspot; remote players on the host's cells count as walking noise. Not yet: remote players as prey.

## Saving
`ImmuneSystem.Capture` / `Restore` (every antibody: pose, velocity, state, prey by SaveRef, seed / agitation /
grip / wrap / grip health; stuck ones re-`Stick` at their saved pose, settled). CellSignal is an IWorldState (signal,
hotspot, converted; decays by `HalfLife` over vessel time while stored), so it streams and saves with its cell.
Not kept: `_ignored`, reinforcements owed.

## Cost
Per antibody tick: O(loud cells) for pull + patrol, one cell-hash bucket for `Avoid`, an organism-hash look every
~0.25 s (asking each cell's renderer per tick was 0.37 ms a frame). Per 10 Hz signal tick: O(organisms + cells) (+ the
cell hash: each sphere into the 24 m buckets it overlaps). Draw: O(1) per antibody into one buffer.

## Open items
- Past thousands of antibodies: a data-only (Burst jobs) simulation instead of a GameObject each (Selectable, SaveRef
  and CmdWorld use the GameObject today).

---

# White blood cells (+ ShrinkWrap)

Files: `WhiteBloodCell.cs` (per cell), `WhiteBloodCells.cs` (manager), `WhiteBloodCellMesh` (in `WhiteBloodCells.cs`),
`WhiteBloodCell.shader/.hlsl` (`Custom/WhiteBloodCell`), `WhiteBloodCell.mat` (editable, assigned on the manager prefab),
`WhiteBloodCellBake.compute`, `ShrinkWrap.cs/.hlsl`, `ShrinkWrapCapture.shader`. Prefabs `WhiteBloodCell` (the cell) +
`WhiteBloodCells` (manager: material, bake compute); the editor auto-adds the manager prefab if the scene has none.
Audio: `Audio/WhiteBloodCellAudio.cs`.

## What it is
Phagocytes: they only eat pathogens. Placed by the WorldStreamer (the manager doesn't spawn any). A walkable ball (Surface with `isCell` off; kinematic Rigidbody, sphere collider,
never turns so standing viruses don't spin; MeshRenderer `forceRenderingOff`, only for the walkable mesh + command box
"White Cell" + ripple material). Carried by the flow: `Carry(now)` every frame on screen, kept as `_drift` so grip /
swallow maths use its real velocity.

## The spot / arm
Exactly one absorbing **spot**, the tip of a pseudopod (`Spot`, `Reach`): swings over the body or out along a stretched
arm (pulls the arm in to swing far; won't extend through another cell). The arm is **sprung**, not tweened: angle and
length each follow a damped spring (`SpotSpring` Hz, `SpotDamping`), capped at `SpotSpeed` / `ExtendSpeed`, sub-stepped
at 30 Hz for long dts (`Spring.Step`); the spot's velocity (`Sway`) bows the arm behind it in the shader. Anything the mouth really
touches (`Touching`: within `MouthSize` across, up to its size + `TouchMargin` in front) is swallowed: flying, on
another cell, or on this one (the spot then crawls across the body after you).

## States
Patrol (crawl to a nearby cell, louder CellSignal = likelier) -> Examine (spot feels over that cell) -> Hunt (a virus
within `SenseRange` of its surface, + `AntibodyRange` per antibody stuck on it, or touching it) -> **Grip** -> Engulf ->
Digest.
- Targeting in a crowd: commits to its prey for `CommitTime`, then only switches for one `SwitchMargin` better (or one
  crawling on its body; it used to flip every think and the arm swung back and forth); skips viruses another cell grips;
  `SharePenalty` per other cell already after a virus (hunter counts kept by `Prey`'s setter, O(1)) spreads a group
  over a crowd.
- Crawl is amoeboid (surging speed, eased), pushed off other colliders (one overlap per think).

## Grip (physics, not an animation)
`WhiteBloodCells.Grip` plucks the catch off its surface and holds `Intent.Seized` on it; it stays a live body with its
own controls. Every physics step `WhiteBloodCell.Pull` accelerates it toward the reel point (`GripStiffness`, capped
`GripStrength`, damped mostly along the arm); the reel winds in at `ReelSpeed` only while the catch keeps up; the mouth
stays on it (the arm stretches after it). Dragged `BreakStretch` past the hold (a Burst can; plain Thrust at up to
80 m/s² can't) it tears free (`RegrabDelay`). The catch keeps the orientation it was bitten in, relative to the arm's
frame (`ArmFrame`: reach + carried side), turning with the arm, and can only turn `GripTurn`° from that
(`Organism.Restrain`, cleared by `Release`). `Engulfing` fires at the grip (gulp sound on the grab). `Tension` for audio.

## Merge / swallow (`WhiteBloodCells.Capture/Hold/Finish`)
- At the body it's Captured and **merged**, like a drop into a pool (the user: not carried into the cell, no jumps,
  "dynamic merging"): picked up where and as fast as it is (`_held` / `_heldVel` in the cell's rotation frame), settles
  on a spring (`MergeSpring`) half out of the surface where it touched, then sinks under and shrinks over
  `SwallowTime`; splats and jiggles on a squash spring (kicked by how hard it came in), applied through a temporary
  pivot it's parented to (`Hold(o, pos, scale, axis, height)`, volume kept; `Unpivot` at Finish), so its own mesh
  flattens. The arm just follows; the mouth never jumps onto a catch (`AimAt` eases `_aimSlack` away).
- Shader: `MergeShape` (instance `merge`: blob radius, centre distance along the reach, neck softness, squash) ->
  `MergeInto` in WhiteBloodCell.hlsl: surface = smooth union (polynomial smin) of the body and an ellipsoid blob a
  little inside the catch, found per vertex by sphere tracing inward along its ray from the centre (<= 16 steps, only
  near the blob), so the neck climbs its sides and widens until the body closes over it; maps shift with the surface.
  The lips' wrap melts away over the first quarter. (A tip-only wrap was a pinched, streaky bulge.)
- The victim is detached; its Organism, VirusAI, legs and colliders switched off; stuck antibodies destroyed
  (`ImmuneSystem.EatStuck`); settled in the mouth, the lips wrap round it (`Mood.y`, prey radius in `Mood.w`). Then an AI virus is destroyed and the player respawns at its start after `RespawnDelay`.
  Camera: `UniversalCamera.StandIn` at the cell's surface. `Free` releases (used by load; a captor disabled mid-swallow
  finishes the job). Events `Noticed` / `Engulfing` / `Gulped` / `TornFree` / `Merging` / `Absorbed` / `Respawned`.

## Look (all in the vertex stage, every pass)
- Mesh = unit sphere in the *reach frame* (+Z = the spot, rings packed in the cap `CapAngle` = shader `CAP_ANGLE`).
  Membrane sampled in the *body* frame so it stays put while the spot slides: soft undulation + ruffles (ridged value
  noise in patches; Worley popcorn lumps were rejected as "balls"), **spikes** (Worley thorns, each growing / retracting
  on its own beat and curling along a drifting flow + trailing the crawl: "more spiky and flowy"; search the 8 nearest
  lattice cells, exact for `_SpikeWidth` <= 0.5), rolling swells, fine creases per pixel from the noise's analytic
  gradient; leading-edge lobes + tapered tail from its velocity (lobes wander round the lead by a body-frame noise
  vector, no basis). Spikes / ruffles fade toward 70 m (`extra.x`) so the far mesh doesn't pop.
- The arm is the **body stretched** ("literally stretching a part of its body"): the cap becomes a round tip + a tube
  flaring back into the body (`_Flare`, meets it exactly at the cap rim), the body's front slides after it (`_Pull`).
  Bows behind the spot's motion (`_Lag`), meanders when slack, and under grip tension thins with swallowing waves
  running to the body (`_Peristalsis`).
- `side` (reach frame's x axis) is parallel-transported with the arm on the CPU (`WhiteBloodCell.Track`); picking it
  from a fixed body axis flipped it 90° near that axis and every arm-local feature jumped.
- **Material maps** (membrane geometry + pixel lumps) follow where the surface really is, never where a point started
  (that smeared the arm and wrap into streaks, rejected): `map` fixed to the body (the arm slides out through it),
  `mapTip` fixed to the tip, cross-faded along the arm by evaluating both and blending the *results* (contrast kept by
  1/sqrt(a²+(1-a)²) in the fragment); blending coordinates would stretch. Second Membrane / SurfaceHeight only in that band.
- **Lit as the red cells' family** (it looked flat otherwise): includes `BloodCellCore` (`_SPACE_WORLD`, lumps on the
  material maps, metres), shades with `CellShade`, white / lilac instead of red / navy.
- **Mouth inside = its own material** (`MouthShade`): wet flesh, radial folds wandering into a dark throat, swallowing
  rings running in, glossy highlight, wrapped flesh lighting in the same bands (`_MouthColor` / `_MouthDeepColor` /
  `_MouthWet` / `_MouthFolds` / `_MouthFoldDepth`); polar coords round the mouth from the instance; bump from screen
  derivatives (no branch). Its settings are plain uniforms outside `UnityPerMaterial` (the core owns it); LOD flag is
  `_LodDetail` (`_Detail` is the core's fine detail). Mouth at rest: irregular breathing rim, ruffled lip, drifting wisps.
- **The bite** (springs, "nice and satisfying"): `Bite()`: the mouth gapes as prey nears (`GapeRange`: lips peel back,
  mouth widens); on the grab the lip spring is flung shut (`LipSpring`, `LipDamping`) and bounces off closed; a squeeze
  spring is kicked (`BiteSqueeze`); smaller gulp kicks every `GulpInterval` while reeling, a last one at the swallow;
  lips pucker into folds where they meet.
- **Slime wrap is simulated** (`SlimeWrap.cs`, user: "satisfyingly wrap over you like a physics simulation"): while
  gripping / swallowing, a sock of 15 x 30 particles hangs from a throat ring round the catch's back (pinned at the
  mouth); its rim is dragged over the catch as `_wrapping` creeps (inner rings drape behind through cloth links whose
  rest lengths follow their targets), collides with and sticks to `BodyHull`, carried with the catch, wobbles (damping
  0.9), each gulp squeezes it in, cinched shut at full coverage. Drawn as one mesh in the catch's space with
  BloodCellTriplanar on the white cells' material (two-sided, no tessellation). The shader's own wrap is off while it
  runs (wrap slot -1; no ShrinkWrap capture). Debug: `Temp/ClaudeShot.request` `grab` (a white cell grabs the player,
  five shots close from the side). Cost ~450 particles x 8 passes per grip per frame (CPU).
- **The wrap crawls on like slime** (user: "should look like slime wrapping you"): its coverage (instance `state.y`) is
  the eased creep `_wrapping` while gripping, not the bouncy lip spring (the latch kick and each gulp yanked it shut and
  open: the skin teleported round the catch); gulps show as squeezes. In the shader every tip vertex is skin as soon as the
  wrap starts (blended from the mouth over the first 6% only): unreached ones bunch in the rim, so it's one sheet growing
  from the throat. **Don't blend vertices between the open mouth and the far skin** (a cross-fade or a sweeping front):
  half-blended vertices stretched into white spikes. Skin 0.12 x the catch's size, gentle wobble (0.2 + a big wobble
  stood off the catch as a blob).
- **The wrap is a thin skin** (a double-layer ball on a swollen tip "made a big bulge"): the arm necks down to a
  throat just behind the catch (`tipD` from the hull's back); from it a skin (hull + ~12% of the catch's size) creeps
  forward over the catch's *real* shape (ShrinkWrap); rim = a rounded lip rolling onto the catch, ahead of it a lining
  tucked under the catch's uncovered front (the catch shows there); closes at uneven pace. Hull filtered like skin
  (`Hull`: five taps ~0.18 rad apart, each cut to the lowest + 15% of the catch's size; misses count as the lowest):
  thin parts (legs, crystal points) made sharp needles otherwise.
- Rides `RippleField`; normals by finite differences, ripples included.
- **Bake:** near cells are baked once a frame by `WhiteBloodCellBake.compute` (one Shape per vertex, then normals from
  the mesh grid's neighbours; reads the material's shape floats, copied each frame; `_WbcTime` = Time.time) into one
  buffer every pass reads (`_UseBaked`); before, each pass rebuilt it 3x per vertex in every pass incl. shadow
  cascades. Far cells shape in the vertex stage (no spikes / ruffles). Ripples go on in the draw vertex stage either way
  (compute doesn't see the global ripple field), normal bent by two taps. Baked record = 4 float4s (64 B: position +
  lump, map + mouth, normal + tendril, mapTip). Instance = 10 float4s (160 B: incl. `side`, `merge`, `sway` = spot
  velocity / tension, `extra` = LOD fade, gape, squeeze, `burst` = bursting (CellBurst, `Player/CLAUDE.md`)).
- Gotcha: **`atan2(0, 0)` is NaN on D3D** (the mouth pole vanished); guard atan2 of directions on the axis.

## Cost
One `RenderMeshPrimitives` per LOD (`LodBatch`; near ~15.6k verts with spikes and ruffles, far ~1k without). Per cell: a
think every 0.15 s = `ImmuneSystem.Near` (organism hash) + one overlap query (buffer 256); idle far / off-screen cells
tick every 2..8 frames. The shader instance is packed by `WhiteBloodCell.Instance(fade, wrapSlot)`.

## ShrinkWrap (`ShrinkWrap.cs`, `.hlsl`, `Hidden/ShrinkWrapCapture`)
Generic "wrap round a thing's real shape". Per slot (8), the farthest surface distance from a centre in every world
direction (star-shaped outer hull) as a dual-paraboloid pair in one RHalf Tex2DArray (48x48, slice slot*2 = +Z, +1 = -Z).
Capture draws the object's Mesh/SkinnedMeshRenderers (`maxExtent` filters out e.g. a trailing rope) with BlendOp Max,
placing vertices by the same `ShrinkWrapUV` the reader uses (orientation can't mismatch); triangles reaching 53° past a
hemisphere's edge are dropped there (the other has them). `Begin` / `Capture` / `Submit` each frame; unused slots freed.
Cost: 2 draws per renderer per captured object per frame.

## Mid-play script reload
Private fields of serializable types survive it; statics, readonly fields, dictionaries, plain classes, GPU buffers and
property blocks don't. `ScriptReload.Pending` (Player/ScriptReload.cs) is true in the OnDisable before it.
- ImmuneSystem: OnEnable re-finds its antibodies (children); OnDisable releases the instance + mote buffers.
- Antibody: `Current` / `Prey` serialized; a stuck one re-claims a slot on its next Tick (`Regrab`), grip kept.
- CellSignal: `Signal` / `Converted` serialized (a converted cell stays yours).
- WhiteBloodCell: `Current`, `_prey`, `BurstState` serialized; under a reload OnDisable keeps its catch (no Finish /
  Release) and OnEnable re-counts its claim. WhiteBloodCells keeps captives, grips and players' spawn points in
  serialized instance lists (a handful: linear lookups), so they survive as is; OnEnable re-asserts `Intent.Seized` and
  the camera's StandIn pin (statics elsewhere). The player's respawn is a time (`Captive.respawnAt`), not a coroutine.
