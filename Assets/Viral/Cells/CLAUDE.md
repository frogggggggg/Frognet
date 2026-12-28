# Cells: interiors, organelles, metabolism, the focus view of a cell

Files: `CellProfile.cs`, `OrganelleType.cs`, `CellInterior.cs`, `CellInteriorView.cs` (+ `.Motes.cs`), `CellReadout.cs`,
`NucleusView.cs`, `CellInterior.hlsl/.shader`, `CellInteriorMotes.shader`; assets `RedBloodCell.asset`, `Mitochondrion.asset`.
Stores use `World/SubstanceStore.cs` (`Stores`, `StoreSlot`, `SubstanceCatalog`), shared with VirusInventory.

## Data (extension points: a new cell type = a CellProfile asset, a new organelle = an OrganelleType asset)
- `OrganelleType` (SO): inputs -> outputs per cycle, `cycleSeconds` per organelle, `shape` (shader outline), colour,
  `size`. Mitochondrion: GLUCOSE 1 + OXYGEN 6 -> ATP 10 per 10 s. **ATP is the universal energy.**
- `CellProfile` (SO): nucleus rule (Never / Chance / Always + `nucleusChance`), `organelleLimit` (rolled), allowed
  organelles + start counts, `slots` x `capacity`, `startWith`, `uptake` from the blood (rate, `upTo`: or oxygen fills
  every empty slot), `upkeep` (red cell: ATP 1.5/s, out through the membrane). **Every output needs a sink** (with none,
  ATP filled the free slots and the mitochondria stopped for good). **A nucleus is what allows organelles.** Red cell:
  3% nucleated (limit 5, 2-3 mitochondria); carries oxygen + glucose.
- `CellInterior` (Cell prefab root; `For(transform)` adds one with `ViralBuildAssets.defaultCellProfile`): rolled once in
  Awake from `UnityEngine.Random` (streamer-seeded per entity; **keep the draw order**: seed, start amounts, nucleus,
  limit, organelle counts). API: `GiveNucleus`, `AddOrganelle`, `Total` / `Room` / `Add` / `Take`, `Receive(gene, took)`
  (ImmuneSystem.Deliver: kept in `dna`, <= 8, oldest dropped). Ledger for the view: `used[]` / `made[]` per organelle
  kind, `Port.moved` per membrane flow (capped 50 units unshown), `ClaimPort` / `Claim` / `ForgetFlows`.
- `IWorldState`: JSON (nucleus, limit, seed, organelle names + counts, store, dna, vessel clock); load catches up the
  time away (<= 600 s, <= 16 sub-steps). Also `INetSync` (`NetSyncs.Invalidate(this)` in `OnEnable`): syncs `nucleus`,
  `limit`, organelle counts by `Profile.organelles` order (preserving live instances), and `0.5`-quantized stores (`> 0.55` tolerance).

## Metabolism
One static tick (PlayerLoopTick, Update): 32 cells round-robin, each handed the time since its turn; shown cells every
frame. Per turn: uptake, upkeep, then each organelle kind `Run`s min(count x dt / cycle, inputs, room for outputs)
cycles. `activity` (eased) and `Port`s (eased membrane flows, closed 0.5 s after flow stops) feed the view. Cost
O(32) a frame at any cell count; per turn O(uptakes + kinds) x slots. `All` is swap-removed (streamed cells churn).

## CellInteriorView (focus mode)
VirusMovement's `UpdateCell` calls `Show` for the cell under the virus each frame; up to 4 cells (slots 0..3).
- **Frame:** a unit ball over the mesh bounds (0.8 across, 0.55 through the thin side, z = thin axis). Nucleus in the
  middle (0.24), organelles on a golden-angle spiral from the seed, each snapped to the nearest home deep enough.
  Grows out over 0.9 s. Layout tunables are constants (they were never set in a scene / prefab).
- Four draws for every shown cell together: motes (`Custom/CellInteriorMotes` mode 0, Overlay+6, under the bodies),
  honey streams (mode 2, same material), bodies (`Custom/CellInterior`, instanced ball, Overlay+7), energy rings (mode 1,
  Overlay+8). **Motion is all in the vertex stages** (`CellInterior.hlsl`: `CellDrift` shared, so trips stay tied to
  drifting bodies). Motes at slot x 256 in one buffer.
- Looks: `World/SubstanceLook.hlsl`. **Honey (ATP) is a liquid** (user): metaball field per honey quad over the cell's
  honey motes (`_CellHoney`, count in the frame's `axisZ.w`, + 0.25 = has nucleus), drawn only where its own drop is the
  strongest. **A stream + a pool, not particles** (user sketch): near the nucleus a drop's field stretches x2.4 along the
  band; each honey-making body's stream (mode 2) is drawn **only while honey rides it** (`StreamSpans`, CPU,
  O(waves x 256): span [tail, head]; a drop's strand reaches back to the maker until 0.35 of its trip). `Where` /
  `HoneyPath` / `Drift` mirror the shader's `MoteAt` / `HoneyPath` / `CellDrift`: keep them alike. Honey never wanders
  (wobble 0.006); spent honey with no sink drains where it lies (end 3). Don't go back to per-drop straight strands.
  Per honey pixel O(honey motes + waves x 6).
- **Motes (`.Motes.cs`)** (user: resources spread through the volume, flowing to what uses them; nothing appears /
  vanishes): persistent, 256 per cell, count = store amount x 40 / capacity.
  - Homes: 384 per mesh inside its real shape via its `SurfaceMap` (>= 4.5% of the size deep; cached per map); no
    Surface: the frame ball. Lists `open` (outside the nucleus), `near` (band 0.03-0.2: honey pools there), `edge`
    (shallowest third: membrane crossings).
  - **Driven by the ledger, not the store's net change** (uptake refills what mitochondria burn). Per frame, whole
    units claimed (<= 2 per kind): used = the nearest available mote sucked into one of that kind's bodies; made =
    grows out of one to a free home; port in = grows in at the membrane spot facing it; port out = sucked out there.
    Leftover mismatch (> 1.5 motes): from a working maker / into a working user, else the membrane. First look: placed
    resting. Resting non-honey motes drift to a free home within 0.35 every ~14 s.
  - **Drained = sucked in, never vanishing** (user): slow to let go, then rushes (k^2 (0.35 + 0.65 k)), swallowed (end
    1) or out through the membrane (end 2). Nearest pick O(256) per event. Don't go back to stateless per-emitter motes.
  - CPU writes a mote only on events (the cell's 20 KB uploaded when dirty). Cost O(256 x substances) a frame per cell.
- **ZTest LEqual, not Always** (FocusSweep keeps only back faces in depth inside the sweep). Clipped to the sweep circle.
- `CellReadout`: under the cell in focus (below its bounds' lowest point, kept on screen): type, nucleus + organelles n
  / limit, code x count + % active per kind, per store its code, a `|` text bar and amount in its colour (rich text).
  Plain text, no panel, nothing to click (user: simple). Rewritten 5x a second. Hidden while the nucleus is open.

## NucleusView (click the nucleus)
User: the nucleus itself expands into a UI mode, **not like the player's inventory** (the head view's bubble + tube +
mounts read as the inventory). Swells in place into a disc (440 px at 1080p; centre eased to a spot that fits the
screen, then follows): body darkening to the sweep's fill, chromatin threads + nucleolus fading, double membrane (solid
outer ring, inner broken by 18 pores). Inside: "NUCLEUS" + name / id (typed); a bar per store (code, % of capacity,
pulsing lip); "ORGANELLES n / limit" + a circle per allowed slot (filled in its colour, ring pulsing by activity; hollow
= free; wraps past 10); foreign DNA as small helices (turning = took; dim + still = inert, `*` after its code), else "NO
FOREIGN DNA". One FlatMesh (`Hidden/GenomeStrand`) into a 768² MSAA RT on a RawImage, only while open; pooled UI Text,
strings built 5x a second only. Read only. `VirusMovement.UpdateCell`: hover lights the nucleus (`Hovered` / `Opened`
-> frame `axisY.w`), click toggles; it and the head view / rope menu close each other; `PointerOverUI` includes `Covers`.

## Open items (nothing run in play mode)
- Tubes between cells don't exist (the old unused `Transfer` / `Flow` API was cut; ports are keyed per flow, add a key
  range when tubes come). Nothing gives a nucleus or raises the limit in play yet. Nucleus view takes no clicks yet.
- Only the red cell profile exists; white cells aren't `CellInterior`s. Substances are a static catalog in code.
- Visual sizes / speeds / rates are guesses. Red cell: 2-3 mitochondria make 2-3 ATP/s from 0.2-0.3 glucose/s; uptake
  0.15/s, so glucose runs down and becomes the limit. One mote = 2.5 units.
- Far / streamed-out cells don't simulate; they catch up on load (capped).

---

# Surfaces, SurfaceMap, ripples, PathManager

Files: `Surface.cs`, `Surface.Collider.cs`, `Surface.Ripples.cs` (`Surface.Tendrils.cs` is in `Player/CLAUDE.md`),
`SurfaceSdf.cs`, `SurfaceMap.cs/.hlsl`, `RippleField.cs/.hlsl`, `PathManager.cs`, `PlayerLoopTick.cs`.

## Surface (`Surface.cs`)
Makes a MeshRenderer walkable. Fields: `meshRenderer`, `isCell` (off for chunks / white cells: no `CellSignal.For`, not
a command-mode "Cell", not a spawn anchor), `referenceSpeed` (ripple strength scale; 100 in the assets, ResourceChunk
sets it per size). Per *mesh*, shared, mesh space, queried through the renderer's Transform (any pose / scale):
`Map` (SurfaceMap: legs), `Sdf` (SurfaceSdf: crawlers walk it), `Graph` (A* NavMeshGraph scaled to 100 units for A*'s
mm precision: SurfaceField routing only; creates the AstarPath if missing; `GraphScale`). Start builds Sdf + Graph.
**Meshes need Read/Write.** (`creaseAngle`, the per-corner curvature fits and `SmoothNormal` went with the facet walk;
old scene / prefab values are ignored.)
- Awake swaps the MeshFilter to a shared copy with a crack-free displacement direction in UV3.xyz (angle-weighted);
  `BloodCellTriplanar` displaces along it. UV3.w = the longest edge at that position (mesh units), negative where the
  position has copies with different normals (hard edge): the shader's relief fade and Phong use it. Per position.
- `Surface.Of(transform)` (cached per Space), `All` (swap-removed; the command line's `all`).

## SurfaceSdf (`SurfaceSdf.cs`): the smooth walk surface
Signed distance (+ outside) on a grid over the mesh bounds + 4 cells: 40 cells across the longest side, two [1 2 1]
blur passes, read by a tricubic B-spline (64 nodes) with analytic gradient: C2, flats stay flat (both reproduce linear
fields), hard edges round over ~1.4 cells. Node values: `SurfaceMap.SmoothDistance` = distance along the interpolated
normal to the **Phong-tessellated** surface (alpha 3/4) where the corner normals agree, else Euclidean (hard edges);
sign by the angle-weighted pseudo-normal. Plain flat-triangle distance read a 320-tri sphere as flats joined by bends
(4x the old walk's normal roughness): don't go back. Built on a worker after the map (continues its Task;
`Parallel.For` over z): red cell (1280 tris) 197 KB / 110-210 ms, a 41^3 grid (cube, white cell) 460 KB / 75-210 ms.
`Sample(p, out value, out gradient)`: false outside the grid / not ready. Thin parts survive if thicker than ~2 cells
(red cell centre 1.37 m vs 0.25 m cells). Script reload: rebuilt (statics cleared; creatures re-land once ready).

## CellField (`CellField.cs`): the surfaces as data for Burst (swarm agents land and walk)
A stable slot per Surface (pose + velocity read each tick by an `IJobParallelForTransform`, bounding radius, mean scale,
its walk field) + every mesh's SurfaceSdf grid copied into one `nodes` array (`SurfaceSdf.Export`; meshes are few, the
atlas only grows). A freed slot bumps `generation`: an agent holds (slot, generation) and flies off when its cell
leaves. `Sync()` (main thread, O(surfaces) dictionary lookups) adds / frees slots and attaches fields built since;
`ReadPoses(dt)` schedules the pose job. `Sample` = SurfaceSdf.Sample on the atlas (keep them alike); `ToLocal` /
`ToWorld` / `NormalToWorld` convert through the slot's pose. Owned by Swarm (disposed with it). Scale is read once at
registration (a job can't read lossyScale): a chunk shrinking while walked keeps its old scale.

## Concave collider (`Surface.Collider.cs`)
A dynamic body only takes convex MeshColliders; the red cell's hull lidded both dimples (the body sank into the lid and
shoved its own cell). On Awake a convex MeshCollider over a concave mesh is split: the solid cut into boxes, the worst
halved (longest side) until each piece's hull is within 0.012 x mesh size of the surface (along the surface normal via
the support function; an incremental hull broke on coplanar cut faces), <= 48 pieces. Once per mesh (~0.1 s), shared,
pre-baked; logs the count. Red cell: 48 pieces, lid 15.8% -> 1.6%. (Tolerance / pieces / 50 m were inspector fields,
only the Cell prefab split: constants now.)
- **Collider LOD:** past `DetailDistance` (90 m) beyond its size from every viewer a cell keeps the hull; `StepColliderLod`
  activates detailed colliders within 90 m and incrementally prewarms colliders + `Map`/`Sdf` (<= 1/frame) within `PrewarmDistance` (130 m). Ground forces detail (`UseDetailedCollider`). `RemoveColliders` (bursting) turns everything off for good.
- `Colliders` / `ClosestPoint` over them. **Anything iterating a cell's colliders treats pieces as one body:**
  PathManager merges them into one sphere, WhiteBloodCell one push per body; query buffers raised (rope 256 / 16, WBC 256).

## SurfaceMap (`SurfaceMap.cs`, `SurfaceMap.hlsl`)
Nearest point on a mesh from anywhere around it, O(1), mesh space (+ `SmoothDistance` for SurfaceSdf; `Build` = the
worker Task). Grid over the padded bounds (40 cells on the longest
side for ~1300 triangles, x cbrt(triangles)); cells within 3 of the surface list every triangle within (nearest from
the centre + the diagonal): exact there; farther cells borrow the nearest banded list. Returns point, interpolated mesh
normal (hard edges stay hard), face normal, optional facing filter. Built on a worker thread (`Ready`; ~150 ms, ~1.7 MB
for 1500 tris). `GpuIndex` registers it for the GPU (`Pack`, uploaded by LegRenderer on `Version`). `Closest` mirrors
SurfaceMap.hlsl. Tried and dropped: tighter corner bound (~10% shorter lists at 4x the build); finer grid + narrower band.
**Don't put the build lambda back in `For`:** a lambda's captured locals are allocated where their scope starts, so
every cache hit paid for a closure (same in `SurfaceField.TopologyOf`); building lives in `Start`.

## Ripples (`Surface.Ripples.cs`, `RippleField`)
**`Surface.Impact`** = a ripple everyone sees: `AddImpact` here + `WorldEvents.Ripple` (surface uid, point in its
space, speed) in a session; the host relays it to everyone but the sender. Call it only where the cause is
simulated (`Organism.Emits`; RoundVirusAI runs only there); `AddImpact` alone = this machine only (the drill: every
machine runs its own). `Surface.AddImpact`: per surface 64 slots (renderer-local point, start, strength), faded ones dropped, the weakest
replaced, impacts within 0.6 m / 0.1 s merged (energy sum); the wave shape (`_Ripple*`) read from the renderer's
material on each impact (which is why chunks / white cells keep a hidden renderer carrying it). The cell shader reads
them from a property block. **`RippleField` reads the same lists** (`Surface.s_rippling`) and uploads them once a frame
as global arrays (<= 32 nearest cells, <= 256 ripples), so anything rides the waves via `RippleField.hlsl`
(`positionWS += RippleFieldOffset(...)`); legs / rope / body opt in with `_FollowRipples`. Cost O(rippling surfaces x 64).
- Each ripple carries its own radius from the cell's centre (the rider is projected onto that ripple's sphere); a cell
  is gated by its ripples' min..max radius + 2 m. **Don't go back to one radius per cell:** taken from whichever ripple
  was first, it jumped as ripples came and went on a non-spherical red cell, and every rider twitched in and out.
- Footstep dents (`SpiderLegWalker.Planted`) are the player's feet only: a crowd's steps kept all 64 slots full, so
  ripples were constantly replaced (popping).
- **No `Update()` on Surface:** one static tick (`EnsureTick` / `TickAll`) runs the collider LOD and drops faded
  ripples. An Update per Surface was ~1000 script calls a frame.

## PathManager (`PathManager.cs`)
Gridless potential-flow field (sink + doublets), trap-free: `GetDirection(pos, target, ignoreA, ignoreB, ignoreC, frame)`.
Tunables are constants (scene values): sink 1000, reach 20 m, safety 1.3, agent 0.5, cutoff 10, guard 1.2, scan 250 m.
- **Velocities are relative to `frame`** (`Organism.Fluid`): world velocities made every far cell a fast mover.
- **Sink reach** (20 m): past it the sink is scaled per query to its strength there (one scale for every term: still
  harmonic). A plain 1/d² pull lost to any moving body far off.
- Creatures are obstacles (one sphere each); a Surface one sphere. Body poses read once per Rigidbody per step,
  offsets / radii baked at scan.
- **Lazy:** `Rescan()` only flags; gather / per-step refresh run on the first query after it (once per physics step).
- **Two spatial hashes** (safety radius <= 4 m: creatures; larger: cells), each bucket sized to its tier's largest
  reach, so a query visits 27 buckets per tier and creatures no longer share the cells' ~900 m buckets.
- **Gathers from the registries, not physics:** `Organism.All` (one sphere round each creature's colliders) and
  `Surface.All` (one sphere round the renderer's bounds; body cached per Surface) within 250 m of clustered creature
  centres; a creature two thirds out from every centre triggers a new gather. A 250 m `OverlapSphereNonAlloc` returned
  ~4k colliders (split cells) and was 1.7 ms of a ~4 ms spike on every streamer rescan (~2 s while moving). Every
  collider-bearing prefab is a Surface or an Organism: **an obstacle of another kind must join one of those registries**.
  Cost per scan O(organisms + surfaces), a distance test each; a creature's sphere (in its body's space) is measured
  once and cached (`_creatures`).

## Mid-play script reload
No Awake / Start / RuntimeInitialize; OnDisable then OnEnable. Private fields of serializable types survive, but a
null array / list comes back **empty** (mark lazily built caches `[NonSerialized]`). Lost: auto-properties (use
`[field: SerializeField]`), readonly fields, dictionaries / sets, statics, events, GPU / native resources, A* graphs.
- Surface: `_hull` / `_pieces` / `_detailed` / tendril vectors serialized (hidden); OnEnable rejoins the LOD list,
  re-registers its baked mesh (`_bakedFrom`) and re-runs Start if Awake didn't run (`_awake`): Sdf rebuilds, `Graph` re-adds graphs
  and `Pathfinder()` revives a scene AstarPath (redoes its Awake's setup).
- Static per-frame ticks (Surface, CellInterior) install through `PlayerLoopTick.Install` from OnEnable behind a static
  flag; RippleField re-hooks its render event (`EnsureUpload`). GPU buffers released in OnDisable, remade on use.

## Open items
- With legs off the colliders, landing could use SurfaceMap too, letting cells go back to one hull.
- Touching detailed cells collide piece-vs-piece (up to 48 x 48 pairs): pieces only need to meet creatures.
- Collider LOD is O(split surfaces / 15 x organisms) a frame: hash organisms when there are thousands of AIs.
- PathManager's large tier still has ~900 m buckets (cutoff x a cell's radius): every cell within reach is visited.
