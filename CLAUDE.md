# Frognet: notes for Claude

Unity 6000.0.63 URP project (new Input System only; A* Pathfinding Project free 4.2; DOTween).
Gameplay lives in `Assets/Viral` (assemblies `Viral` + `Viral.Editor`, both `autoReferenced: false`). The rest of
`Assets` is third-party only: A*, DOTween (`Plugins`, `Resources/DOTweenSettings`), TextMesh Pro, URP `Settings`.
The old unrelated project is parked in `OldProject/` at the repo root, outside `Assets`, so Unity ignores it (move it
back with its .meta files to restore it); don't bother learning it.
The game: you're a virus inside one blood vessel bent into a loop. Space-exploration / factory / RTS at virus scale;
you never attack directly, so evasion and defence matter.

## How I like to work

- Simplify and systematize. Systems separate but pluggable, reusable across creatures
  (and ideally games), easy to extend.
- Don't be afraid to restructure or cut overdone code.
- Quick turnarounds without dropping quality.
- **Build for huge scale from the start.** Assume thousands of anything (creatures, antibodies, legs,
  ropes, puffs) and make each system cheap, near-perfect and scalable the first time, not "fine for 90":
  - Draw: one instanced/indirect draw per mesh+material group from a GraphicsBuffer (LegRenderer,
    fumes, antibodies), never a renderer + MaterialPropertyBlock per object. Per-instance data
    (pose, seed, state) goes in the buffer.
  - Animate on the GPU (vertex stage: wiggle, sway, ripples), shared by every pass so depth/outlines
    follow. The CPU only eases a few numbers per object.
  - LOD everything: a lighter mesh past a distance, cull off screen / past a draw distance (the
    shared `SimulationTicker.OnScreen` / `CameraPosition`, never `Camera.main` per object), and tick
    far / off-screen things every few frames, staggered, with the skipped time handed back as dt.
  - Shared, built once: meshes, materials, lookup tables. No per-frame allocations.
  - Neighbour queries through a spatial hash / grid, never all-vs-all. If something is still
    O(n x m), say so and note it under Open items.
  - When adding a system, state its cost per object and what bounds it.
- After editing, check for compile errors (see **Verifying changes**) and fix them.

## Where the system notes are

**Each folder of `Assets/Viral` holds one area with its own `CLAUDE.md`**, which loads by itself when you read a file
there. Read it before editing. After changing a system, update its notes (not this file), tersely: facts, rules,
costs, and "don't do X (why)"; no narration. A new file goes in its system's folder; the root holds only the scene,
`ViralBuildAssets` and the input actions.

| Folder | System |
|---|---|
| `Creatures` | Organism, states / effects, SimulationTicker, VirusMovement, VirusAI, legs (SpiderLegWalker, LegRenderer, LegSimulation.compute), wild viruses (RoundVirusAI, CellInfection), **Swarm** (data-oriented agents, 100k target) |
| `Cells` | Surface (+ Collider / Ripples / Tendrils), SurfaceMap, RippleField, PathManager; CellInterior (organelles, stores, metabolism), interior / nucleus views |
| `Player` | camera (UniversalCamera), TerminalUI, WorldButton, ControlsHint; head view (Genome, GenomeView, VirusHead, InjectionDrill, cell burst / shards); VirusRope; command mode |
| `Immune` | ImmuneSystem, CellSignal, antibodies, BodyHull, alarm motes, white blood cells, ShrinkWrap |
| `World` | streaming, StreamFade, FarField, Vessel, SaveGame, PauseMenu, Platelets; substances (chunks, ResourceField, DustClouds, inventory, Crafting) (+ `Assets/SpawnManager.cs`) |
| `Rendering` | cell shaders (BloodCellCore / Forward / Triplanar), FocusSweep, transparent depth, sky, HoloMap, ambient particles; models + their materials |
| `Audio` | every sound + the music |
| `Console` | CommandLine (the / console), Cmd language, CmdWorld; Perf (overlay P, capture F8, experiments F9) |
| `Editor` | editor tools, Claude request hooks (`EditorRequests`), camera inspector |
| `Net` | the network session (PurrNet; host = source of truth), remote players, the shared frame; multiplayer direction |

## Verifying changes without Unity

Unity is usually open on this project, so a second Editor instance can't be launched.

- **`python Tools/check.py`** does all of the below and prints only errors: C# (Unity's Roslyn, ~12 s) + every pass of
  shaders changed in git or including a changed .hlsl (in parallel, fxc optimizer skipped). `--all` every Viral shader
  (~1 min), `--full` with the optimizer (slow; catches failed unrolls), `--cs` / `--shaders`. A **Stop hook**
  (`.claude/settings.json`, `--hook`) runs it at the end of each turn when C# / shaders changed since the last clean
  run and hands the errors back to fix (one round per turn). The details below are how it works / for doing it by hand.
- **C#:** Unity's compiler (`<Unity>/Editor/Data/NetCoreRuntime/dotnet.exe <Unity>/Editor/Data/DotNetSdkRoslyn/csc.dll
  @check.rsp`) with `Viral.csproj`'s HintPaths and project references (`Library/ScriptAssemblies/<name>.dll`) as `-r:`,
  its DefineConstants, `-nostdlib+ -noconfig -target:library`, and the file list from disk (the csproj's is often
  stale): `Assets/Viral/**/*.cs` minus `Editor/`; then `Viral.Editor` (the `Editor/` files) with `-r:` the Viral dll.
  A new package/assembly Viral uses goes in `Viral.asmdef`'s references. Expect 0 errors.
- **Shaders:** `python Tools/hlslc.py` compiles them outside Unity with Windows' `d3dcompiler_47.dll`
  (D3DCompile, includes inlined from `Library/PackageCache`, Unity's backwards-compatibility flag, D3D11 defines):
  `shader <file.shader> <pass name | #index> <vs> <ps> [KEYWORD...]` (the HLSLINCLUDE + that pass, default variant plus
  the keywords given) or `compute <file.compute> <kernel>`; `HLSLC_FAST=1` skips the optimizer (LegSimulation 95 s -> 23 s). Real fxc errors, including clashes with SRP names (it caught
  a `Sq` that SRP's Common.hlsl already defines). Run it on every pass after shader edits. Unity also imports on focus
  and writes errors to `~/AppData/Local/Unity/Editor/Editor.log`; grep it for `Shader error`. That log is also the
  fastest way to find runtime exceptions the user hasn't mentioned.
- **Performance:** `Console/Perf.cs` does it all, editor and builds alike. Create `Temp/ClaudeProfile.request` (empty:
  ~5 s capture; `full`: + experiments, ~2 min; `seconds N`: a longer capture to catch hitches) and Unity plays, writes
  `Temp/ClaudeProfile.txt` (frame spread, CPU main / render / GPU, every marker's ms per frame, hitches with their
  markers, world counts) and stops. Never delete that report; wait for its mtime to change. In a build: F8 capture, F9
  + experiments, report `perf.txt` next to the player log (`%LOCALAPPDATA%Low/DefaultCompany/Mouse Simulator`).
  **Legs:** `Temp/ClaudeLegs.request` (`name X`, `every S`, `far`) drives the player onto a cell, walks and turns it,
  and writes a 16-frame close-up contact sheet `Temp/ClaudeLegs_X.png` (ShotRequest.cs). Note: `strings` can't see
  .NET string literals in a dll (UTF-16): use `strings -el` to check a compile picked something up.
  Editor requests (Temp/*.request, `Editor/EditorRequests.cs`): Profile, Refresh (compile without focus), Stop (end a
  stuck play session), PlayMode (fast/slow), Build, Quality, Memory, Pref (EditorPrefs), Reload (mid-play reload test),
  **Alloc** (`Temp/ClaudeAlloc.request`, `frames N`: ~120 frames with the profiler, every GC.Alloc summed by the marker
  it sat in -> `Temp/ClaudeAlloc.txt`, KB/frame largest first: the way to find who makes garbage; Perf only totals it,
  and in the editor Perf's GC counts the editor's own ~250-300 KB/frame. `stacks`: + call sites; `settle S` (default 3:
  the first ~10 s are warm-up growth, use 15+ for steady state); `fly V`: player pushed along the loop at V m/s; also
  the worst frame ms of streamer / far field / simulation markers).
  Stop and Reload run even while a compile is pending. **If the hook itself can't run** (old code loaded, stuck), send
  Unity its Play toggle instead of asking the user: PowerShell `WScript.Shell` AppActivate the Unity process's window,
  `SendKeys('^p')` (Ctrl+P). Build without the user: `Temp/ClaudeBuild.request` (`dev` for markers; `mono` forces Mono) -> `Builds/Viral/Viral.exe`
  (+ `Temp/ClaudeBuild.txt`). **Builds are IL2CPP** (C# compiled to native ahead of time; needs Unity's Windows IL2CPP
  module + VS 2022 Build Tools C++, both installed 2026-11-14); the editor stays Mono. The project setting is Master
  (fastest; first build 17 min, its link redoes everything); requested builds use Release (incremental) unless `master`. `Builds/Viral/Viral.exe -perf [full]` captures and quits (opens a window ~25 s). Baseline 2026-11-14 IL2CPP Release config,
  2560x1440, RTX 5070 / 7800X3D: 978 fps mean (median 0.96 ms), CPU main 1.02 ms (the bound), GPU 0.83 ms, 72
  batches, ~820 streamed live (load 240 m, drawn 120 m: stand-ins past it), the world's small viruses as swarm agents;
  `-fly 40`: 851 fps; `-spawn AutoVirus 1000` (agents now): 801 fps (as GameObjects: 203); `-swarm 10000`: 798;
  `-swarm 100000`: 410. Mono was 843 / 687 fps with 13-15 ms JIT frames. GPU by elimination: vessel wall 0.24, post 0.17 (far blur 0.06), cells 0.04 (tessellation ~0). SSAO and TransparentDepthForPost are off in every renderer (SSAO was 0.85 ms GPU+CPU
  and is lighting the style rules out; the other only served the old DOF).
  **GPU costs: measure in a build**; editor GPU deltas and D3D11 per-sample GPU times are noise. In the editor,
  `EditorLoop` (inspector, Scene view) is ~40% of the frame: editor FPS isn't the game's. Unity imports edited scripts
  only on focus; `Temp/ClaudeRefresh.request` makes it refresh + compile without focus (not in play mode).
  `Temp/ClaudeMemory.request` (content `play`: edit mode, then 40 s into play) -> `Temp/ClaudeMemory.txt`: live managed
  heap + bytes held per Viral field. The editor itself holds ~700 MB, so the overlay's "managed" is mostly editor.
  `Temp/ClaudeQuality.request` (a tier name) switches the editor's quality tier. Both in `Editor/EditorRequests.cs`.
- Nothing here has been run in play mode by Claude. Say so when reporting.
- **Sounds:** synthesized clips can be rendered to WAV outside Unity: compile the scripts as above
  into a dll, then a tiny console program (Unity's `NetCoreRuntime/dotnet.exe`, a `runtimeconfig.json`
  for its bundled Microsoft.NETCore.App) that calls the builders by reflection and writes 16-bit WAVs.
  Hand the user the files to listen to. Piano (Resources samples) only plays inside Unity.

## Rules for every system

- **Look:** stylized, cel shaded; the user doesn't want lighting or shadows (real-time shadows are off in every URP tier).
- **Sound / music:** Breath of the Wild meets Spore: sparse, soft, wet, underwater, background. Full direction in
  `Assets/Viral/Audio/CLAUDE.md`; read it before making any sound.
- **Ticking:** creatures and legs are ticked by `SimulationTicker` (`Tick(dt)` etc.), not Unity callbacks; use the passed dt.
  Per-object camera queries go through `SimulationTicker.CameraPosition` / `OnScreen`.
- **New objects / enemies / pickups** are prefabs in `Assets/Viral/Prefabs`.
- **Builds:** `Assets/Viral/Resources/ViralBuildAssets.asset` (`ViralBuildAssets.cs`) references every Viral shader,
  WhiteBloodCellBake.compute, LegSimulation.compute (`legSimulation`), FarField.compute (`farField`) and the bootstrap
  prefabs (WhiteBloodCells, ResourceField, WorldStreamer), so `Shader.Find` and bootstraps work in a build
  (AssetDatabase is editor only: the first build had no antibodies, legs, chunks, white cells or head view). **Add any
  new shader found by name, or prefab spawned from code, to it.** A `shader_feature` keyword that a runtime-built
  material needs is stripped unless a material asset uses it: make it `multi_compile`.
- **Streamed things** (anything the WorldStreamer spawns) fade: a new streamed shader includes `World/StreamFade.hlsl`
  and calls `StreamFadeClip` in every pass (+ `MixAtmosphere`); see the World notes.
- **Blood flow:** anything floating must take the vessel's flow (`Vessel.FlowAt`, `Organism.Fluid`) and, if carried,
  move every frame while on screen; see the World notes.
- **Noise:** new noisy player actions go through `ImmuneSystem.Alarm(cell, point, normal, signal)`.
- **UI screens** use `TerminalUI` (palette, sprites, font, `Typed`).
- **Keyboard shortcuts** read `CommandLine.Keys` (null while the command line has the keys), not `Keyboard.current`.
- **Meshes** used by Surface / SurfaceMap / VirusHead / BodyHull need Read/Write.

## Gotchas

- **Entering play mode skips the domain reload** (Enter Play Mode Options; `Temp/ClaudePlayMode.request` "slow" turns it
  back on). Statics survive between sessions and static constructors don't re-run, so **every static that holds state
  is reset in a `[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)] static void
  ResetStatics()`** in its file, or marked `// static-ok: <why>` (scratch buffers, caches that check for destroyed
  objects). `Tools/check.py` enforces it (lint `static_state`). **GameObjects made with DontSave flags outlive play
  mode**: make them with `PlayObjects.Make` (destroyed at the next play start; also linted); a bootstrap that finds last
  session's object would otherwise skip and its OnEnable never re-runs. Editor code: play has started only at
  `EnteredPlayMode` (`isPlaying` turns true earlier, while statics still point at last session's objects).
- **Code must survive a mid-play reload** (goal: edit code while playing, it recompiles, play goes on). On a reload
  Unity calls OnDisable, serializes, reloads, calls OnEnable: **no Awake / Start / RuntimeInitialize**, statics back to
  their initializers, coroutines gone. Private fields of serializable types survive (a null list / array / string /
  [Serializable] class comes back empty, not null: lazy `??=` caches on them need `[NonSerialized]`); lost: statics,
  readonly fields, auto-properties, dictionaries / sets, non-[Serializable] classes, delegates / events, GPU and
  native resources, A* graphs. A field pointing at another object's [Serializable] instance comes back as a copy
  (`[NonSerialized]` it). `ScriptReload.Pending` (Player) tells a reload's OnDisable / OnBeforeSerialize from gameplay.
  So: register / subscribe in OnEnable (undo in OnDisable); build
  runtime-only state (buffers, caches, references to objects you made) in OnEnable or lazily, re-finding what still
  exists rather than duplicating it; release native / GPU resources in OnDisable; state that must outlive the reload is
  serialized or captured (ISerializationCallbackReceiver / the save paths). Check with `Temp/ClaudeReload.request`
  (enter play, reload mid-play, report errors + statics + "inst Type.field" runtime fields set before and still empty
  after -> `Temp/ClaudeReload.txt`).
- **Fast Script Reload was removed (2026-11-14):** its bundled `0Harmony.dll` made Burst fail to hash assemblies on every
  editor compile, so every Burst job (the swarm) ran as managed code: 10-50x slower, the swarm overran its tick and
  the game hitched round whirlpools. It also never managed to patch an edit here. Don't add it back; if Burst jobs
  look slow in a capture (`ExecuteJobFunction.Invoke` instead of job names), check the log for Burst errors first.
  Shaders saved mid-play still hot-reload: a new shader property the running C# doesn't set yet must have a safe
  default (0 = off). A .compute saved several times in quick succession left the asset DB's timestamp stale (the
  PreviewImporter failed ~7400 times until the next refresh): save a .compute once.
- **Script changes while playing: "Recompile After Finished Playing"** (editor pref `ScriptCompilationDuringPlay` = 1, set
  via `Temp/ClaudePref.request`). Recompiling mid-play reloads the domain: instance fields and every static wiped while
  objects live on (registries empty, singletons null). Don't switch it back.
- **`runInBackground` is off**: the editor runs no play-mode frames while unfocused (a requested run sat at frame 1).
  Perf turns it on for a run. Anything automated in play mode must do the same.
- **Never build a `MaterialPropertyBlock` in a MonoBehaviour's field initializers** (or in a plain object a field
  initializer makes): Unity throws there, the constructor aborts and every later field stays null (a rewrite did this
  in ImmuneSystem / WhiteBloodCells / HoloMap: ~8k NullReferenceExceptions a session, choppy play). Make it lazily.
- **Global shader arrays lock their size** at first `SetGlobalVectorArray` for the editor session. Growing one means
  renaming the property.
- URP drives `_Time.y` from `Time.time` in play mode (not `timeSinceLevelLoad`).
- **`atan2(0, 0)` is NaN on D3D.** Guard any atan2 of a direction that can be on the axis (a mesh pole vanished).
- `UNITY_ANY_INSTANCING_ENABLED` is always *defined* (0 or 1): test its value, or use `UNITY_PROCEDURAL_INSTANCING_ENABLED`.
- **`Mathf.Max` / `Min` with 3+ arguments allocate** (a `params float[]`): nest two-argument calls. Per object per
  frame it was ~40 KB/frame of garbage in FarField (GC spikes 12-14 ms). `Tools/check.py` flags them.
- **A Burst job must not read a `static readonly` field of its enclosing class** (a job struct nested in a MonoBehaviour):
  it drags in the class's static constructor, and one with `Shader.PropertyToID` fails the *build* (BC1091) while the
  editor's lazy Burst never complains. Use `const`s.
- HLSL has no short-circuit `||`. fxc can drop RWStructuredBuffer stores placed right before a `continue`: do each
  item's work in a function with early returns and one store after the call (`Creatures/CLAUDE.md`).
- Unity UI draws a material's **first pass only**. A fully clear UI `Image` click catcher is culled
  (`cullTransparentMesh`) and the EventSystem misses it.
- Writing the transform of an interpolated Rigidbody every frame fights interpolation (see Organism's rotation gotcha).

## Open items (cross-cutting; per-system ones are in their notes)

- **Nothing was verified in play mode.** Shaders compiled by Unity without errors after the last fixes, but visuals and
  performance are unconfirmed.
- **Crowd performance:** profile again after GPU legs + ticker LOD + collider compression. Candidates: PathManager's
  two-tier grid, agent-vs-agent physics collisions, A* `GetNearest` per crawler per step, piece-vs-piece cell contacts,
  antibodies' O(n x m) loops (see the Movement, surfaces and immune notes).

## Compact instructions

When compacting, keep: the task and what the user asked for, files changed, decisions and corrections the user made,
unresolved errors, and which notes files were read.
