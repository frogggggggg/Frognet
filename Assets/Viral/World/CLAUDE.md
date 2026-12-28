# World: streaming, saves, pause menu, far field, the vessel loop

Prefab `Prefabs/WorldStreamer` (WorldStreamer + Vessel + FarField; the streamer needs the Vessel), bootstrapped from
`ViralBuildAssets.worldStreamer` into any scene with a VirusMovement. WhiteBloodCells skips its own
spawning while `WorldStreamer.Active`; the streamer makes sure ResourceField, WhiteBloodCells and ImmuneSystem exist.

## WorldStreamer
- Tunables are constants (prefab values): sectors 200 m, load 240 / unload 320 m (was 350 / 450: ~1/3 the live objects; the far
  stand-ins match and swap instantly), scan 0.25 s, regions 3 sectors,
  void below 0.2, home density 0.8, spawn budget 1 ms (2 was a 2x spike on a ~1.2 ms frame; pending records draw as stand-ins meanwhile), sweep 128 / unload 24 a frame, PathManager rescan >= 2 s,
  placement blocked by every layer. Seed: `ForcedSeed` (Perf) else random per play. **Changing SectorSize changes sector
  ids: old saves misfile** (no layout check any more).
- `layers` (data): a new kind of streamed thing = a layer (or a Pick in one) + an `IWorldState` for its state. Per
  layer: role (Vessel region scaling), weighted prefabs, perSector x region density (`followDensity`), sizing
  (Multiplier / Metres; chunks use their own `sizeRange`), skew, rotation, mass x size³, spacing, anchors (cells) and
  `nearAnchors` (hover off an earlier layer's anchor). Counts per 200³ m of volume (`VolumeScale`); nothing within the
  wall margin. Region density = value noise over sectors at clock 0. **Keep the rng draw order** (it is the world).
- Placement: **generation is a pure function of the seed and the sector** (multiplayer: every machine makes the same
  records, uids and places): only the sector's own placements count (16³ grid, `AddPlaced` / `PlacedFree`); not the
  neighbours' records, things swept in, or live physics (a `Physics.CheckSphere` and the neighbours' spawn state made
  machines place differently: the audit found chunks one machine had and the other didn't). 24 tries. Rare overlaps at
  sector borders; formula cells crowd apart.
  **Every check in generation is canonical too**: `KeyOf` (the sector a candidate falls in) and `Vessel.Density` (wall
  margin, narrows, regions: the wall at offset 0, where it stood at clock 0: `CanonicalWall`). With the wall / band
  angle *now*, two machines generating one sector at different times took different tries: the same uid ~100 m apart
  (the audit's tube gaps showed it: out and round, not along the loop) and different counts per sector.
  **Generated in the sector's canonical pose** (clock 0, frame 0: `_canonical` makes `Cell` / `CellCentre` use it) and
  stamped time 0, so `Advance` turns records to now: generated "now", density and wall checks fell elsewhere along the
  loop on a machine that got there later. White cells' density uses the regions' resting alert, never the live one.
- **Objects belong to the sector they're in**: the sweep stashes anything in an unloaded sector into that sector's
  record (pose, scale, velocity relative to the blood, mass, IWorldState strings) and destroys it; loading spawns
  records back, seeding `UnityEngine.Random` with the entity seed first so Awake-randomized looks match. Swept into a
  never-generated sector: generated on the spot (far field on). Destroyed by the game = gone for good.
- One queue (`_pending`, nearest sector first, `SpawnBudgetMs` a frame, at least one step): a loaded sector not yet
  generated is generated there (list null), then its records spawn one per step. `Prime()` drains it at once (start,
  after a load; logs count + ms), while `BeginPrime` / `StepPrime(ms)` primes incrementally behind `SceneTransition`
  (deferred while `NetSession.WillJoin || NetSession.WaitingForWorld`). Non-priming spawns > 25 m away ease scale in
  (`WorldEntity.BeginPopIn`/`StepPopping`, 0.28 s from 0.05x, restored on disable; `CaptureInto` keeps target scale). Markers `WorldStreamer.Scan/Sweep/Generate/Spawn/FarScan/FarGenerate`.
- **Schools layer** (`SchoolSpawn` picks: ExosomeShoal 0.8, AntibodySchool 1; 0.4-1.4 per sector, spacing 25): spawning
  the record adds the whole school as agents on one anchor (`Template.school`; Creatures/CLAUDE.md "Anchors"); the
  anchor stashes / saves back as this one record with its `AnchorState` (record `stateKeys` / `states`, `StateOf`,
  `Stash(..., stateKey, state)`). The kind is catalogued too (old single-agent records still spawn as loners). **A new school = a SchoolKind prefab in agentKinds + a SchoolSpawn pick.**
- **Swarm kinds stream as agents** (`ViralBuildAssets.agentKinds`: AutoVirus, RoundVirus): `Spawn` of such a record calls
  `Swarm.Add` (no GameObject; a wild one's first infection 15-60 s away) and returns null. The swarm hands an agent in
  an unloaded sector back (`Stash`: a record in that sector, far field updated), round-robin 512 rows a tick; agents in
  a goal-holding group (followers) never are. Saves: `Capture` adds every live agent as a record (`Swarm.Capture`);
  `Restore` clears the swarm (agents come back from the records). Hand-placed AI viruses in the scene stay GameObjects.
- `IWorldState` (`SaveState` / `LoadState` / `Pinned`), stored **keyed by type name** (`WorldStates` in WorldEntity.cs;
  `EntityRecord.stateKeys`), empty states not stored; a missing component is added on apply (on-demand ones like
  CellSignal come back); a throwing `LoadState` is logged. Implementers: ResourceChunk, CellInterior, CellSignal,
  Surface (tendrils), Organism (its footing by SaveRef; re-lands), WhiteBloodCell (pinned while gripping / engulfing /
  digesting), CellInfection, RoundVirusAI. Reparented off `WorldStreamer.Root` (swallowed) = pinned.
- **Ids:** `WorldEntity.uid` kept in its record through streaming and saves (`WorldSave.nextUid`); `Find(uid)`.
- Live list `Live` (+ native mirrors `LiveTransforms` / `LiveLooks` for FarField's job, same swap-back order): every
  removal through `RemoveLive`, also for destroyed entries (Restore used to clear the list and leave the mirrors).
- `SpawnNew(key, pos, size)` (the command line's spawn, RoundVirusAI's burst): a fresh stamped record spawned at once;
  `Keys` = the layers' prefab names (the unused `catalog` list is gone: a prefab must be in a layer to stream).
- **Mid-play script reload**: `OnBeforeSerialize` under `ScriptReload.Pending` copies records, loaded sectors, the
  unspawned queue and the uid counter into hidden serialized lists (works while disabled too); OnEnable with `_root`
  set but `_ready` false = `Resume` (catalog, cells, records back; loaded ungenerated sectors re-queued). Live objects
  re-track from WorldEntity.OnEnable (farLook, body serialized). Vessel's clock / frame are serialized. A chunk record's
  empty `states` (null comes back empty) still means "resize to scale".
- Cost: Scan O(cells near) every 0.25 s; sweep O(128); queue sort O(pending sectors) a frame; generation O(objects x
  24 tries x grid neighbours) per sector, budgeted; far scan 2 radial bands a frame.
- **No garbage while streaming:** `EntityRecord` / `SectorRecord` / record lists are pooled (`NewRecord`, `Recycle*`):
  pristine sectors dropped by the far scan, records once spawned, spawn lists once done; the sweep captures into a
  pooled record (`WorldEntity.CaptureInto`). Only hand a record to the pool when nothing else holds it (FarField copies
  records into pages; saves are written at once). Far sets / queues are pre-sized (~4k sectors). Left: Unity's own
  Instantiate wrappers, and the IWorldState strings stashed per streamed-out object (CellInterior JSON ~300 B).

## Glide: cells on formulas (`Glide.cs`: Glide, GlideMath, GlideSystem, Bodies)
The user: cells on formulas (multiplayer + prediction), still bumping things and each other. A streamed loose cell
(`Surface.isCell`, drifting dynamic body: `WorldEntity.Bind` adds it) is **kinematic, posed by a closed-form formula**:
pose at the last push (t0, frame0) + a glide through the blood easing off (v0, w0; drags 0.6 / 0.8 /s), turned round
the loop at the blood's rate at its depth (`Vessel.AngularRate`) minus the world frame's turn (as records' `Advance`).
Same state = same pose on every machine at any clock time; nothing simulated. `WorldEntity.Formula` marks them.
- **Pushes** (`Push(impulse, at, time)`): re-based at that clock time (exact however late it arrives; older than the
  last push = dropped). Sources: a dynamic body this machine simulates hitting it (`OnCollisionEnter`: impulse
  magnitude into the cell from the contact; mirrored bodies don't count), ropes (`Bodies.Force` gathered 0.1 s),
  console `vel` / `pos`. Local pushes are applied at once and shared (`WorldEvents.Push`, with the clock time).
- **Crowding** (cell-cell): host / single player only, every 0.25 s, a hash of core radii (mean mesh extent x scale);
  overlaps (x 0.8) push apart at 0.6 m/s per m. Clients get the result through the state sync.
- **Multiplayer:** `INetSync` = the formula state; NetMirror sends a formula thing's state only when it changed (or
  every 2 s), never its pose; clients pose it themselves.
- **Streaming / saves:** the record carries it (pose + glide velocity / spin relative to the blood: `CaptureInto` reads
  the formula, `Apply` calls `Begin`). No IWorldState.
- **`Bodies`** (Impulse / Force / VelocityAt / Movable): the one way to push, pull or read a body that may be a cell;
  never AddForce / GetPointVelocity on one directly (a formula cell ignores physics).
- **Cost:** one Burst `IJobParallelForTransform` (GlideSystem, order -120, before creatures read cells): every glide
  computed each frame, written within 120 m every frame, farther every 4th staggered (each write is a collider sync:
  all every frame was 0.44 ms of `SyncColliderTransformBatchJob` for ~720 cells; with the LOD 0.27 for ~840).
  Crowding O(glides) / 0.25 s (`Glide.Crowd`). The math lives in `GlideMath` (no statics: Burst gotcha).
- Not formula: hand-placed scene cells (stay physics), white cells (their crawl). Chunks drift on a formula of their own
  (Substances below).
- Open: crowding uses spheres (discs edge-on are pushed early); a rope segment brushing a cell doesn't push it
  (too many events); cells don't push the player's rope contact velocities beyond `VelocityAt`.

## Stream fade (`StreamFade.hlsl`)
Streamed things dissolve (screen-door dither, clipped in every pass so depth / outlines match) by their *centre's*
distance from the player over 120 m (0.5 m while the far field draws stand-ins: an instant swap, the stand-in matching the real thing.
The user found any visible dissolve cheap; 25 m read as a long dotty dissolve), gone 15 m inside the 240 m load distance: nothing pops in or out in view
(exp² fog alone left big cells 8-25% visible at the edge). Globals `_StreamFade` / `_StreamFadeEnd` from
`WorldStreamer.PublishFade` (off without a streamer). Instanced shaders (chunks, white cells, antibodies) fade by
instance position and cull fully faded instances in the vertex stage; cells (`STREAM_FADE_OBJECTS` in
BloodCellTriplanar) by `UNITY_MATRIX_M`'s origin, only renderers with rendering layer bit `WorldEntity.StreamedLayer`
(1<<30, set in `Bind`), so hand-placed scenery never fades. **A new streamed shader: include it and call
`StreamFadeClip` in every pass** (and `MixAtmosphere` before MixFog).
- **Atmospheric perspective** (`MixAtmosphere`, global `_Atmosphere` from `Vessel.perspective*`, zeroed in focus mode /
  without a vessel): colour drains and sinks into the fog colour from 40 to 700 m (strength 0.85), before MixFog, in
  cells (BloodCellForward, so legs too), white cells, chunks, antibodies and stand-ins alike (they match in the
  crossover). The deep fog is a dark orange (1500 m tube): that darkness is what reads as a tunnel. Keep desaturation low
  (0.45; 0.8 turned small things into grey specks). The wall sinks into a *darker* shade of the fog (Vessel, wall
  look), so fogged things read against it. Don't brighten the haze along the tube axis (tried: a lit
  vanishing point + a glow floor lost the tunnel's darkness and looked odd, haze only at the ends).

- **Wall is a background: soft and quiet** (the user: "too sharp for a background"): edges WALL_SOFTNESS (3.5) px wide,
  band contrast 0.55, lines 0.25 near / 0.04 far fading 120-800 m, junction light 0.25, glint 0.2, seams a lighter
  plum. Don't sharpen it back toward the cells' crispness: the cells in front should be the sharpest thing on screen.
  Scene DOF (Main Camera Profile) is Gaussian 20-60 m at URP's max radius 1.5; stronger means Bokeh (costly).

**Render distance** (`WorldStreamer.RenderDistance`, **OFF = 2000 since the user saw things vanish and reappear while
moving**; 120 m when on; `DrawNearOnly`; only ever verified in still screenshots): past it a live object keeps simulating but
its renderers are off (`WorldEntity.DrawnFar`, round-robin 256 a frame, +10 / +20 m hysteresis) and the far field's
dynamic stand-in draws it; the stream fade's swap moves in to it (`SwapEnd`). Only objects with a far look are hidden
(`FarField.CanStandIn`). Stand-ins draw only into `Camera.main`: any other camera (ShotRequest's `cells` / `grab`
renders) shows those objects missing; judge with the game-view capture.

## Far field (`FarField.cs` + `.compute` + `Custom/FarField`; added by code if missing)
The user wanted to *see* the world past the loaded bubble. Sectors within `FarField.distance` (1600 m) that aren't
loaded are generated too (`FarScan` every `scanInterval` / sector crossed, `GenerateFar` nearest first within
`generateBudgetMs`) and drawn from their records, nothing spawned.
- Stand-in meshes per prefab (its meshes shrink-wrapped onto `ChunkMesh.Icosphere` from its origin, 1280 / 320 tris (320 / 80 read blobby at the crossover);
  chunks a lumpy ball), cel shaded in the prefab's colours (`_Color` / `_DeepColor`, substance, WBC lilac).
  **Cell-family prefabs** (material has `_NoiseScale`: red cells; white cells via `WhiteBloodCells.Look`) use
  `Custom/FarFieldCell` on a copy of that material (the cells' own `SurfaceHeight` / `FarTone` / `CellShade`), so the
  crossover matches; plain `Custom/FarField` was a flat blob at 50-100 px. Pose / clip shared in `FarFieldCore.hlsl`.
  Records drift on the GPU (band rate x time since posed, as `Advance`), culled (frustum, `MinPixels`, far edge), LOD
  by pixels, appended per (look, LOD), one `DrawMeshInstancedIndirect` each. A new prefab needs nothing: its look is
  derived.
- Records in 32-slot pages owned per sector; a sector change rewrites only its pages (`Changed(key, fresh)`).
  `Rebuild` frees sectors that left the far set at once but writes changed ones within `RebuildBudgetMs` (0.5 ms, at
  least one sector; `generateBudgetMs` 0.5 too) a frame, the rest staying dirty (their old pages still draw): all at once was a 37 ms frame flying
  into new space. The page mirror is a NativeArray and touched pages a NativeList (growth / sort make no garbage).
- **Crossover:** a real object dissolves by StreamFade; its stand-in draws exactly the pixels it drops
  (`StreamFadeClipComplement`), so live objects in the band and loaded records not spawned yet get stand-ins too
  (per-frame dynamic list). New sectors fade in (`BornFade`). With the far field on the band is
  `WorldStreamer.CrossFadeLength` (0.5 m: effectively an instant swap), not `FadeLength` (120 m: ~90% of live objects dithered, "dotted cells").
  Poses: one Burst `PoseJob` over `WorldStreamer.LiveTransforms` + `LiveLooks` (same swap-back order as the live list:
  every removal through `RemoveLive`); on the main thread it was ~0.7 ms. `WorldEntity.farLook` is serialized.
- **Pristine sectors** (`SectorRecord.touched` false) are dropped when they leave range and left out of saves.
- **Fade rules are constants** (`EdgeFade` 350, `MinPixels` 2 fading in to 4, `ThinStart` 500 -> `ThinKeep` 0.25 by
  stable hash, against confetti); Platelets uses the same constants. Keep FarField.compute / Platelets.compute in step.
- Cost: CPU O(changed sectors' records) + O(live) per frame; GPU a thread per slot (~40k at 1600 m) + visible
  stand-ins' vertices; far scan spread over frames 2 radial bands at a time (all at once was 5-7 ms every second).
- Script reload: everything runtime is released in OnDisable and rebuilt by `Init` (re-dirtied from the far set).

## Platelets (`Platelets.cs` + `.compute` + `Custom/Platelets`; on the WorldStreamer prefab)
Scenery: spiky peach stars (activated platelets) zooming along the wall layers. Nothing per platelet on the CPU or
stored: the compute places each from its index (seed) + vessel clock, culls, appends to near / far lists; two
`DrawMeshInstancedIndirect`. The vertex stage shapes each from its seed off one template mesh (icosphere body +
`Spikes` (8) tendril tubes, ring offsets in position.xy, (k + 1, t) in uv); some tendrils missing, bent, swaying.
- Endless field: wraps in a window round the camera in loop angle phi x tube angle theta, each a whole fraction of a
  turn, >= 2.5x the draw distance across (inner side). Count = `Density` (6.2 per 1000 m²) x window area (~110k–220k, capped at 262k).
- Motion: blood's turn rate at its depth + own speed, quantized to whole windows per 4096 s, positioned from (clock mod
  period): exact, no float creep. Pause stops them (vessel clock). Not saved.
- Fade = the far field's (its `distance`, FarField's constants; pixel size by the body (`Solid` 1.4 radii), LOD by
  the reach). All tunables are constants (they were never changed from the code defaults).
- Cost: a compute thread per platelet per frame (~170k; 8 MB pose buffer), vertices only for the visible few thousand.
  Skipped beyond the draw distance from the band, in focus mode, for ortho cameras.
- Open: unverified in play mode. Theta window sized for the nominal radius (wrap edges may show in a narrow).

## Stir (`Stir.cs`, `Stir.hlsl`): the world reacting to what moves through it
User: "a world that reacts to you". Stateless field anything floating samples by position + time:
- **Wake:** the player's last 1.6 s of path (16 samples 0.1 s apart, newest live; velocity through the blood, radius
  0.8): what's beside the path is pushed out, rolled round it and nudged along, widening and settling as it ages;
  weighted by sample spacing (slow = denser samples, same push), drifting with the flow near the camera (`_StirFlow`).
- **Pulses** (`Stir.Pulse(at, reach, push, speed, settle, delay)`, 16, oldest replaced, > 150 m from the camera
  dropped): a front at `speed` shoves out (shape (1 - r / reach)^2) and settles. Sources: Burst (dash), drift release,
  Launch, landing (`Ripple.Enter`, by hardness), slams: the player's only; `CellBurst.Kill` (any, at Swell). **A new
  pulse = one call.**
- GPU: globals `_StirTrail` / `_StirTrailVel` / `_StirPulse` / `_StirPulseInfo` (16 each: sizes locked, see root
  Gotchas), `StirOffset(p)` = 32 tests. Users: AmbientParticles' specks. Burst: `Copy` into an array the job owns
  + `Player(out pos, out vel)` (the local player: `VirusMovement.Local`) / `Players(pos, vel)` (every player): Swarm's
  `Startle` / `Part` / `Hunt`.
- `Refresh` runs once a frame for whoever calls first (AmbientParticles, Swarm): no tick of its own. Time = `Time.time`
  (= the shaders' `_Time.y` in play).
- Not stirred yet: cells, chunks, platelets, legs (would need `StirOffset` in their vertex stages; cells are heavily
  tessellated: measure first).

## GameScene (`GameScene.cs`): menu scene <-> game scene
`MainMenu.unity` first in the build, `Viral.unity` the game. **Entering the game = a fresh play start**, as the editor
does one (no domain reload): `SceneTransition` (`Player/SceneTransition.cs`, order 2000, `DontDestroyOnLoad`) runs a
non-blocking terminal shutter over `LoadSceneAsync` + `WarmGameScene` (`WorldStreamer.StepPrime`, `FarField.StepWarmup`,
`Synth.StepWarmup`, `UniversalCamera.PrewarmPost`) and holds/cancels joins cleanly (`ShowHold`/`Dismiss`, `[ESC] CANCEL`).
Every `[RuntimeInitializeOnLoadMethod(SubsystemRegistration)]` in Viral runs (statics
reset, PlayObjects destroyed), then the scene loads, every `AfterSceneLoad` bootstrap runs (by reflection), then
Lobbies listens and the intent (Play / HostSteam / JoinSteam id / JoinAddress). `Enter` and `ToMenu` guard against
duplicate same-frame calls (`s_entering` / `s_leaving`: `LoadScene` is deferred to end-of-frame so `InMenu` stays true
all frame). **Back** (`ToMenu(note)`): calls `NetSession.Leave()` unconditionally (cleaning up connecting/dropped
sessions too), loads the menu, then the resets, then the menu's roots are toggled off / on (they woke before the reset:
the preview's leg walker lost its ticker). Rule for every system: correct after its SubsystemRegistration reset (play
start already demands it). `Hook()` heals sub-`960x540` leftover registry windows back to native `FullScreenWindow` on
normal standalone launches without `-screen-*` args. Bootstraps that act on launch args (NetSession, Perf, Swarm) return while `GameScene.InMenu`.
`NetSession.FromMenu`: a join from the menu waits through `Connecting` up to `JoinTimeout` (25 s) or returns with a
note if dropped/refused.

## Saves + pause
- `SaveGame` (static, version 2; older formats not supported): 3 JSON slots in `persistentDataPath/Saves`, the whole
  session: player (pose, velocity, IWorldStates = footing, `VirusInventory.Restore` stores + ring, genes + selection),
  `WorldStreamer.Capture()` (`nextUid`, `Vessel.Save`; objects `Dying` (bursting / being swallowed) left out),
  hand-placed scene objects (Rigidbody / Surface / IWorldState owners outside streamed / player / antibodies: pose,
  velocity, states, by scene path; on load a cell / creature the save lacks is destroyed; Viral.unity has 11 AI viruses
  + a red cell placed by hand), `ImmuneSystem.Capture` (antibodies), `VirusRope.Capture`, `CommandBoard.Capture`.
  Refuses to save while being digested or to load another scene's save.
- **References** go by `SaveRef` (in `SaveGame.cs`): "p" player, "e:uid" streamed, "a:i" antibody (list order;
  ImmuneSystem.Capture prunes it first, so capture it before the board), "s:name#k/..." scene path, "|path" down to a
  child. Resolve only once the target is back, hence the load order: free the player (`WhiteBloodCells.Free`), detach,
  clear ropes, move; world (`Restore` + `Prime`); scene objects; player states (re-lands) + stores + genes; antibodies;
  ropes; board; cameras teleport.
- A new system's state: `IWorldState` on the component if it lives on a world object, else a `Capture` / `Restore`
  pair called from SaveGame in that order.
- `PauseMenu` (creates itself, execution order -200): Escape opens it only when `VirusMovement.ClaimsEscape`, `!SceneTransition.Active`, and command
  mode / the main menu don't want it; alone: time scale 0, audio paused; in a session time runs on and a client can't
  save / load; cursor freed; SAVE / LOAD per slot + RESUME + session row (INVITE FRIENDS, LEAVE SESSION, MAIN MENU) +
  `MOTION BLUR: ON/OFF` toggle (`UniversalCamera.MotionBlurEnabled`, `PlayerPrefs`, `motionblur()` cmd). Built on `TerminalMenu` (Player notes); gameplay checks `TerminalMenu.AnyOpen`.

## Vessel (`Vessel.cs` + `VesselWall.shader` / `VesselWall.mat`)
The world is the inside of one blood vessel bent into a torus (`circumference` 24 km, tube `radius` 1.5 km, seeded
width wobble + 3 narrows), so drifting downstream brings you back round (lap = circumference / `centreSpeed`, ~7 min).
The streamer moves the vessel onto `_home` (centreline along the prefab's forward, axis its up). Only `circumference`,
`radius`, `centreSpeed`, `profileExponent`, `wallMaterial`, `drawWall` are fields; every other tunable is a constant
at the value the prefab used (the code default). A new region type = one row in `Types`.
- **Shared frame in a network session** (`Vessel.SharedFrame`, Net/CLAUDE.md): rate 0 (the centreline blood), the same on
  every machine; else:
- **World frame = the blood round the player:** turns round the loop's axis at the blood's rate where the player is
  (eased over 1 s, dead zone + snap: creeping kept every body awake); `FrameAngle` saved. A rate change is a change of
  reference only: every free Rigidbody (streamed + Organisms) gets the same velocity change (`Reframe`).
- **Flow** `Flow(p)` = a turn rate round the loop's axis: relative to the centreline blood -(v0/R)(r/a)^n
  (`AngularRate`, what stored records turn at), minus the frame's rate, times rho. n = `profileExponent` **1, not
  laminar 2** (r² moved the middle as one). Narrows squeeze the flow evenly: a radial part x * da/dS * v0 (1 - Lag(x)).
  Within `InnerMargin` (margin 40 + folds + relief) of the nominal wall, the old lumen push-in was replaced by walkable
  patch `MeshCollider`s (`Vessel.Wall.cs`, `Surface.isVesselWall`), keeping only an outer safety push (`a + 6 m`) outside
  open breaches plus `BreachMath.Suction` pulling nearby bodies/agents toward open breach throats; nothing generated in
  `InnerMargin`. Don't use linear speeds (minus the wall's rigid turn they left 1-4 m/s shear at the centre) or a
  continuity speed-up through narrows (the base's neighbourhood surged to ~100 m/s).
- **Currents** (`Vessel.Currents.cs` + `Currents.shader`; the user: "speed vortex current things like highways",
  "whirlpool slingshots"): on top of the flow, **for small things only** (`Vessel.CurrentAt`: Organism.Fluid, swarm
  agents via `FlowField` (`FlowData(ref table, ref currents, ...)`), Antibody, leg trailing; cells / chunks / white cells
  take the plain flow or they'd fly about). Maths in `CurrentsMath` (shared by C# and Burst: keep one).
  - 3 spiral **streams** round the whole loop, fixed to the wall (core at depth x radius, angle theta0 + turn x S, whole
    turns: no seam), 85 m/s along the spiral within a ~32 m gaussian core + a pull back in. Stream 0 winds 0.1 x radius
    from the centreline (findable).
  - 10 **whirlpools** drifting with the blood at their depth (S = S0 + v0 (1 - lag) x Clock: closed form, saves need
    nothing), Rankine (core 24 m, 110 m/s, 1/r out to 160 m), a 45 m disc, weak pull in. Whirlpool 0 sits on the
    centreline 350 m ahead of the start.
  - **Slingshot:** Organism takes a strengthening current's change at once (caught: riding in, round a whirlpool); a
    weakening one leaves the body its speed, counted in `Organism.SlingSpeed` (eases back: 0.3 of itself /s + 3 m/s², normal again ~7 s after a fling; cap 140); Thrust keeps extra
    speed only up to SlingSpeed while heading where it steers; Burst adds SlingSpeed (dashes don't stack on dashes). Steering out of a whirlpool's core flings you off at ~100 m/s.
  - Drawn in two procedural passes on `Hidden/Currents`, faded by `1 - _focus` (skipped in Focus mode; `_CurCamera.w`):
    - **Solid 3D Figures & Gates (Pass A, ZWrite On, Cull Back):** `320`-triangle subdivided icosahedra deformed by
      smooth-max of `4` orbiting 3D metaball spheres (`68` per stream, `44` per vortex) tumbling in the flow, plus
      beaded 3D undulating toroidal portal hoops (`18` per stream `64x10`, `8` per vortex `56x8`) with `LiquidShade`-style
      3D cel marbling, `HueRotate` bands, and silhouettes. Zero 2D billboard sprites or bubble stickers.
    - **Sculptural Wormhole Walls & Breach Streaks (Pass B, ZWrite Off, Cull Off):** meandering/chambered `224x48`
      streams and `88x40` whirlpool tori (`1.95 x VortexCore`, open ~48 m eye) with ray-parallax 3D domain-warped cel
      fluid (sheer coral-plum plasma outside; deep cosmic parallax indigo/cyan/orchid fluid inside), plus wall breach
      suction streaks (`96x4`). Keep in ViralBuildAssets.
  - Cost: CurrentAt = 13 cheap tests; the swarm's flow sample the same per agent per tick.
- Everything floating takes the flow: `Organism.Fluid`; `FixedUpdate` drags loose streamed dynamic Rigidbodies
  (`WorldEntity.Drifts`; cells are Glide formulas now, skipped as kinematic) toward it, compensating their own damping; ResourceChunk turns its home at its band's rate (a formula), Antibody and
  WhiteBloodCell to their step; AmbientParticles carried by it.
- Coordinates: `ToTube` -> phi, s (world arc), S (wall frame = s + S0), r, theta; `FromTube`; `Clock` (double, saved).
- **Regions:** 1600 m stretches of seeded types (Plasma (always the start), Rich, Inflamed, Crowded, Sparse), each
  scaling streamer layers by `Layer.role`, tinting the fog, holding an alert that `Alert` raises, decaying to the
  type's rest alert (half-life 120 s). Immune density rises toward the wall (margination), capped 4.
- **Atmosphere:** drives URP fog (exp², density 0.0012 = gone by ~1600 m = FarField.distance; keep matched): deep warm
  orange in the middle, wall glow within 600 m of the wall, region tint, alert colour; no fog in focus mode (ortho
  camera far back). `_Atmosphere` (MixAtmosphere: 40-700 m, desaturate 0.45, strength 0.85) zeroed in focus mode and
  on disable. Fog, clear flags and far plane aren't restored on disable (play mode's scene changes revert anyway).
- **Wall:** one grid mesh (`WallSegments` 320 rings x `WallSides` 640 sides, rings nearest the camera first: unordered ~4 ms) placed in the vertex
  stage from globals (`_VesselCentre/E1/E2/Axis`, radius profile `_VesselRadiusTex`), covering the **whole loop** with
  rings packed toward the camera, hazed by its own haze. Look = `VesselWall.mat`. Collision: `Vessel.Wall.cs` maintains
  a rigidly turning `_wallRoot` (`-wallS / R` round `Axis`, kinematic `Rigidbody`, `Surface` with `isVesselWall = true`,
  `NetIds.VesselWallUid`, `SaveRef` `"v"`) carrying 16 pooled `36x36` static patch `MeshCollider`s around near-wall actors
  matching `VesselWall.shader`'s bit-exact `WallPcg` Voronoi + fold + breach rim/bed/heal-warp displacement (`ProjectToWallLocal` fixed-point
  surface projection; `VesselWall.shader` uses a `384x768` grid with near-wall `phi` and `_WallV` UV packing via `_WallFocus` so triangle chords track `22 m` Voronoi relief) with open breach holes cut out; `NavSurface` / `LegSimulation.compute` probe the analytical wall fast path and `VirusMovement` disables Focus mode on
  the wall. Camera far plane raised to
  4 sqrt(R a) ~ 10 km. While drawn the camera clears to the fog colour and SkyboxCache stops baking (`HidesSky`); a
  runtime global Volume (priority 1000) pushes DOF's far blur out (it smeared the wall). Focus mode skips the wall.
- **Wall breaches & clotting (`Vessel.Wall.cs`, `Platelets.compute`, `VesselWall.shader`, `Currents.shader`):**
  Periodic tears (`36–86 m` radius, ~1x–2x, and console `breach(pos, radius)`) open in the wall, replicated across host and clients in
  `NetWorld.breaches`. Open breaches show a dark recessed throat (`VesselWall.shader`, no `clip()` so bright `fogColor`
  camera clear never bleeds through) with `Currents.shader` Section 5 drawing accelerating plasma suction streaks into the
  hole. Real wall-hugging `Platelets.compute` stream platelets (`Place1`) are captured directly by upstream/crossing flux (`_BreachTiming`), curve around open throats onto an outside-in clot rim leaving a real downstream depletion wake, and shrink/fade as surrounding Voronoi endothelial wall cells heal inward (`heal01`), replenishing downstream (`refill01`) once sealed. Open throats
  physically pull nearby organisms, cells, chunks, antibodies, and swarm agents (`BreachMath.Suction`, reach/pull scaled for 2x holes) and swallow anything
  pulled past into the abyss (`WhiteBloodCells.SwallowIntoAbyss`, `WorldEvents.Kind.Abyss`, `Swarm` `EventAbyss`).
- Wall look: real relief in the vertex stage (endothelial Voronoi pillows + nuclei 35 m on wavy folds 70 m; tiles
  320 x 110 m, whole numbers both ways), cel shaded; detail faded by on-screen cell size. Laid out **conformally**
  (round the tube by the isothermal angle, along it by the warp in the radius texture's b).
  - Colour (VesselWall.mat): a muted dusty rose / plum, cooler and less saturated than the crimson red cells (they
    read apart by hue + saturation); each cell soft two-tone (plum seams `_WallDeep` -> rounded lighter top by pillow x
    dome), nucleus a slightly lighter pink oval with a faint dark ring, a thin peach line of light in each junction
    (`_JunctionGlow`, not dark ink), wet glint, rim (faded with the lines: far off it lit fold backs as bright
    branching streaks). Lines fade 300 -> 2000 m to 0.12 (stronger far lines read as a net over everything).
  - Heartbeat: lub-dub rings (`_PulseLength` 1100 m, whole number round the loop, `_PulsePeriod` 1.1 s) run
    downstream (toward decreasing S) lifting cell tops (+~12%) and the junction light. Fragment-only (S passed in
    `tile.w`, linear so it interpolates exactly; in the vertex stage it aliased between far rings ~190 m apart).
  - Depth: own exp² haze (`_WallHaze` 0.00055/m, max 0.92) toward **`fog colour x _DeepShade` (0.6), darker than the
    fog**: near wall (< ~1 km) keeps its colour, the tube recedes into darkness, and fogged cells / stand-ins (which
    go to the fog colour) stay lighter than the wall behind them. The old linear haze toward the fog colour itself
    (0.0018/m, max 0.8) left the wall 80% fog at 1.5 km: a flat brown that far cells sank into. Don't haze the wall
    toward the fog colour or anything lighter (cells vanish into it; brighter haze down the axis was rejected).
  - Cost: one Voronoi 3x3 (9 cells, 2 sin-hashes each) + ~3 exp per pixel; the heartbeat / two-tone / glow added
    ~15 ALU ops (+~10% of the wall's fragment), no textures, no CPU change.
- **Streaming in the loop:** sectors are drifting cells = radial band b x slice along the loop *in that band's own
  turning frame* x slice round the tube; each band turns rigidly, so a stored record never changes cell; records carry
  `time` + `frame` and are turned into place (`Advance`) when spawned. Record velocities are stored *relative to the
  blood*. Cells near the wall stream past, so new ones keep generating there.
- **Drift vs simulation LOD:** anything carried by the flow must move every frame while on screen: far chunks step
  every 4 frames but are drawn carried on by their last velocity; antibodies / white cells split `Carry(now)` from
  `Tick`; streamed dynamic cells are interpolated within 200 m of the camera (10% hysteresis, `Interpolates`).
- Cost: `FlowAt` O(1) per body turn; drag at most 256 bodies per physics step, round-robin, each given the time since
  its last turn (all per step was 60-260 ms in slow frames: don't go back); regions O(regions) once a second; wall 1
  draw, ~130k verts.

## Open items (all unverified in play mode; tuning guessed)
- Flying 40 m/s (dev build, `-perf -fly 40`): worst frames ~5-6 ms are one far sector generated whole (`FarGenerate`
  ~1.4 ms: the "at least one sector" step can't split a sector) + `FarScan` ~0.9 ms in the same frame. Next: resume
  generation mid-sector, or generate far sectors in a Burst job.
- Not saved: white cells' hunt / arm pose (they re-think), a gene effect waiting on its delay, extraction / injection
  in progress, camera angle, UI. A hand-placed object destroyed since the scene loaded can't come back (needs a scene
  reload). A rope end anchored to a streamed object that streams out comes loose (as before). Sector records stay in
  memory for every visited sector (page to disk if worlds get huge).
- Far field: colours / band thresholds guessed from the materials, not matched side by side in the crossover band;
  stand-in shrink-wraps run once at start (~10 ms per 1k-tri mesh; the virus prefab may be bigger). Growing the page
  buffer re-uploads it whole. If far space feels empty, raise `Crowded` / `Rich` densities rather than the base.
- Vessel: generated cells are
  all kept, so a save grows with every stretch seen (whole loop ~30k cells); a "filler" tier (untouched records dropped
  and regenerated, fresh each lap) would bound it. Only streamed Rigidbodies and Organisms feel the flow. Band drift is
  quantized (records turn at their band's middle rate). Records ignore narrows (the push moves them out). HoloMap
  doesn't show the loop / regions; nothing names the current region on screen. Far side of the loop is ~7.6 km from
  home: fine for floats; a floating origin is needed if the loop grows.

---

# Substances: resource chunks, extraction, inventory

Prefabs `GlucoseChunk`, `ProteinChunk`, `ResourceField` in `Assets/Viral/Prefabs`. `Crafting.cs` (the synthesizer) is
documented in `Player/CLAUDE.md`. Audio: `Audio/ResourceAudio.cs`.

## Substance / chunks
- `Substance` = name / code / colour / `look`, in `SubstanceStore.cs`; slots match by name. **`SubstanceCatalog` is the
  truth for colour + look** (a new substance = one line in `Known`); chunk prefabs take theirs from it by name. ATP
  gold, OXYGEN sky blue, GLUCOSE pale yellow, PROTEIN deep orange; unknown names grey. No red substances.
- **Looks (`SubstanceLook`, drawn by `SubstanceLook.hlsl` `SubstanceMote`, premultiplied):** one shape per kind so they
  read apart: Honey = liquid amber glass (ATP; see-through, Fresnel-dense edge, flow bands, caustic, crisp highlights,
  rippling normals; no additive glow; only F / G / t drive it, not the seed: seams where drops join), Bubble (O2),
  Crystal (glucose: turning hexagonal ring), Coil (protein: five beads), Chunk (unknown). Used by cells' motes, the core's
  lumps and the extraction stream / poof. A new look: add it there once.
- `Stores` (same file): the slot rules every store follows (VirusInventory, CellInterior): top up, then empty slots;
  take from the last; `Room`, `SlotFor`, `Fit`. No allocations.
- **Units: the player counts in bars** (the user: "each bar of material worth 1"). `Stores.Bar` = 100 units = one full
  slot (capacity 100). Stores, yields, rates stay in units; everything shown goes through `Stores.Bars(units, up)`:
  "1", "1/2", "1 3/4" (exact halves / thirds / quarters, else the quarter below; `up` for what's still needed; "~0" a
  trace). Recipes are written in bars (`Crafting.Costs(0.5f, 0.5f)`); the console's `glucose` = one bar.
- `ResourceChunk`: the prefab is the type (substance, `ChunkMesh.Shape` Lumpy / Coil, size range skewed small, yield
  ~ r³, `bob` range). Float / bump / tint / ripple tunables are constants (same on both prefabs). A new shape = an
  enum value + a radius function in `ChunkMesh.RadiusFunction` (draw groups follow the enum).
- **Drawn LODs** (`ChunkMesh.Get`): near icosphere level 4, far level 3 (past 45 m and the far field's stand-ins: the
  same mesh). Level 2 melted a protein coil's beads into an orange disc until you came within 45 m.
- **Landable:** a `Surface` (`isCell` off) + non-convex MeshCollider on `ChunkMesh.Walk` (1280 tris, knobs smoothed
  off: walking every knob flicked the crawler's up and shook the camera).
- **Kinematic, moved by its own code, not physics:** `Step` bobs it and turns it from a phase that only advances while
  nobody stands on it (settles over 1.5 s); a dynamic bump nudges it (by the masses, capped, damped). (Dynamic and
  feather-light it was shoved by the rider's collider and interpolation fought the pose: camera jitter.)
- **Its drift is a formula** (`Home`): rest place (home0, t0, frame0) turned round the loop at its band's rate
  (`WorldStreamer.DriftRate`), exactly `Advance`'s turn: live or stored, stepped often or rarely, on every machine, it's
  in the same place. A bump re-bases it. `WorldEntity.Formula` + `INetSync` (formula + `Remaining` / `_phase` / `Still` / `_push`;
  `Shrink()` on read): the mirror sends the host's state on change, never poses; `Bodies` forwards `ResourceChunk` and
  dynamic `WorldEntity` pushes via `WorldEvents.Kind.Push`. Don't integrate `FlowAt` per step again: its own depth's rate vs the band's and far
  steps past the 0.5 s dt cap put host and client copies 200-300 m apart within a minute (NetAudit's host query found
  it). Cost: one quaternion turn per step. Drifts at the band's middle rate (up to ~4 m/s off the local blood at band
  edges, like stored records).
- The transform's scale *is* the radius; draining shrinks it (`Shrink`, `CurrentRadius`); poofing detaches riders.
- Ripples: impacts go to `RippleField`; `Custom/ResourceChunk` rides it. Wave shape = the shared chunk material's
  `_Ripple*` (every chunk's hidden renderer carries `ResourceField.SharedChunkMaterial`); strength via
  `Surface.referenceSpeed = 100 / radius`.
- `IWorldState`: radius + remaining; pinned while extracted.

## ResourceField
- Placed and made by the WorldStreamer (no spawning or bootstrap of its own; its prefab's old spawn / tuning fields are
  ignored). All shaders by `Shader.Find` (every one is in ViralBuildAssets); tunables are constants.
- `Update` (order -20): who stands on what (one pass over `Organism.All`), then steps chunks: near (45 m) / stood on /
  settling / extracted every frame, others every 4 (8 off screen) frames staggered; a chunk at rest writes nothing.
  Chunks cache their pose (`Pos` / `Rot` / `Size` / `StepTime`): no transform reads per frame. `DrawChunks` draws each
  at `Pos + Velocity x (now - StepTime)` out to 600 m, one buffer, one `RenderMeshPrimitives` per (shape, LOD); **no GPU
  motion: the pose must match what's walked**. Agitation blends fixed-speed waves; never `t * f(agitation)`.
- Focus mode: `VirusMovement.UpdateCores` calls `ShowCores`; only the chunk the virus stands on shows a core
  (`Custom/ResourceCore` + `ResourceCoreMotes` lumps). A click toggles extraction (stops when that body steps off or the
  head view closes: `StopExtracting`) into `VirusInventory`: dust + lumps stream in (`DustClouds.Stream`, 18/s, owed per
  chunk in `streamOwed`), it shrinks, past 0.9 it bursts (`DustClouds.Burst`) and is destroyed. One label beside the
  shown core while hovered / extracting. Hover + agitation ease through one `_easing` list. `Extracting` drives the
  head view's flow and ResourceAudio (keep it to chunks really being extracted).
- `DustClouds`: analytic GPU puffs (burst / stream along a curve), CPU writes new ones into a 4096 ring buffer;
  Overlay+5 so they show over the focus sweep. A puff given a `SubstanceLook` is a lump of that substance.

## VirusInventory / InventoryView
- `VirusInventory`: slot maths through `Stores`; `slotCount` slots up to `capacity`, plus the head's `ring`
  (`Ring(genes)`, `AddMount` / `RemoveMount` (empty only) / `MoveMount`), `SlotFor`, `TakeFrom`, `GeneRemoved`, `Restore`.
- `InventoryView`: always-on top-left mini head (disc, cyan rim, the same ring: DNA as short ladders, stores as bars),
  "05 // HEAD" + the loaded strand; read only, one `FlatMesh` into a 256px texture; folded while the head view is open.

## Open items
ResourceField's draw / step loops are O(chunks) per frame (fine into the thousands); past ~10k give them a spatial grid
and step them in a TransformAccessArray job. Kinematic chunks don't collide with each other. Chunks at 1 km are
sub-pixel in the far field.
