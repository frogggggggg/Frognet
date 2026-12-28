# Net: the network session (PurrNet), sync, remote players, the shared frame

Files: `NetSession.cs`, `NetMessages.cs`, `NetIds.cs` (+ `INetSync`, `NetSync`, `INetParent`, `NetObject`),
`NetMirror.cs` (+ `NetSyncs`), `NetAudit.cs`, `WorldEvents.cs`, `RemotePlayers.cs` (+ `RemoteAvatar`), `Network.prefab`,
`SteamPlatform.cs` (+ `SteamPump`), `Lobbies.cs`. The menus: `Player/MainMenu.cs`, `World/PauseMenu.cs`.

## Direction (the user)
Host = the source of truth; each player streams their own surroundings (explores alone); PurrNet (in
`Assets/FrogNetPackage`) behind a thin layer of our own; **PurrDiction** (installed, `dev.purrnet.purrdiction`) for the
player-facing layer only (players, ropes, things grabbed / pushed), not the world. **Systemized** (the user: adding things
to multiplayer must be easy, not built per thing): the rules below cover a new thing with no or one-line work.
Target: small co-op first, architecture aimed at 16-32 on a dedicated server.

## Making a thing multiplayer (the rules)
| The thing | What syncs it | Work |
|---|---|---|
| Generated from the world seed (streamed) | same uid everywhere (`WorldStreamer.GeneratedUid`) | none |
| ... and it moves (body, transform, AI) | NetMirror sends its pose, on its surface (ISurfaceContact) | none |
| ... with state a client must see | `INetSync.Sync(NetSync s)`: one line per value, both directions | one method |
| ... ticked by something | skip it while `NetIds.Mirrored(c)` (SimulationTicker does for Organisms) | one check |
| Made at runtime by the host | `NetObject` (kind) + `NetIds.Factory(kind, make)`; gate making on `NetIds.Authority` | ~5 lines |
| Posed on another networked thing | `INetParent.NetParent` (else its surface, else world) | one property |
| A change to the world | `WorldEvents` kind (Intercept: asked of the host; Share: own business) | a case |
| An effect others must see (ripple) | made where its cause is simulated (`Organism.Emits`), shared as an event (`Surface.Impact`) | the sharing call |
| Swarm groups | anchors: the host's schools are the only ones (clients make none, create / drop by the host's word); followers: counts per player | none |
| Checking it | NetAudit counts every streamed / host-made / swarm kind, schools, players, followers | none |

## PurrDiction: the player layer (`OrganismPrediction`, `NetPlayer`, `Editor/NetSetup`)
The user: PurrDiction for the players, host-authoritative with local prediction. Cells are formulas (World: Glide), so
the 3D physics provider re-simulates almost nothing on a rollback.
- **Setup** (`Temp/ClaudeNetSetup.request` or menu Viral/Net/Build Prediction Setup; idempotent, saves the scene): the
  scene player is `Prefabs/Virus.prefab` (with a `View` node round its model: PredictedTransform's graphics);
  `Prefabs/PlayerNet.prefab` = a variant + `OrganismPrediction`, `PredictedTransform` (Net/PlayerInterpolation.asset),
  `NetPlayer`, controls disabled; `Net/PredictedPrefabs.asset`; Network.prefab: tick 50 (= the physics step) +
  `Prediction` (PredictionManager: UnityPhysics3D, PredictedPlayerSpawner, 4 spawn points); **Network placed in the
  scene, inactive**: NetSession wakes it for a session (`Manager`).
- **Session flow:** NetSession puts the spawn points at this machine's player, physics -> Script (the prediction manager
  steps it; back to FixedUpdate on Leave). The spawner makes a PlayerNet per player on every machine. `NetPlayer`: the
  owner's takes the scene player's place (camera rigs, screens, `PlayerSwap.Retarget` of every scene reference) and the
  scene player goes inactive (back on Leave: `GiveBackAll`); others' lose their controls (VirusMovement, rope, drill,
  focus sweep, world button). RemotePlayers uses a predicted player when there is one (no copy avatar; followers pin to it).
- **OrganismPrediction** = `PredictedIdentity<OrganismInput, OrganismSnapshot>`: input = move, aim, intent bits
  (Organism.InputIntents) + Drill value (presses between ticks kept: `TakePresses`); `Simulate` -> `Organism.Step`
  (Tick + FixedTick + late effects on tick time); state = `Organism.SyncSim` into a float list (body, rotation, sling,
  state index + every state's times, every Effect's `Sync`, the walk's cell uid + mesh-space point). Re-asserts the
  driver every step (PurrDiction may destroy-and-reuse without a second LateAwake).
- **Organism under prediction:** `Driven` (SimulationTicker skips Tick / FixedTick, runs `Present` = body offset /
  squash per frame), `Now` (tick time for every timer), `Live` (not replaying: sounds, ripples, alarms), `Feels` (the
  local owner, live: camera, stir, smear), Rigidbody interpolation off (PredictedTransform smooths the View).
- **Verified (2026-11-14, editor + dev build):** the manager spawns, ticks 50 Hz, a PlayerNet per player on both
  machines with the right owners, both driven, the local one takes over (HUD, camera, controls), flies to a cell, lands,
  crawls (a scripted move: `Temp/ClaudeNet.request` "move" / "still"). Single player unchanged.
- **Fixed after the first two-machine runs:** the client's player sat ~3 m off the host's copy: it walked a hand-placed
  cell whose uid differed per machine (scene uids hashed sibling indices, which runtime roots shift: now names + the
  count of same-named siblings), so every correction detached it; sim time is the tick's (`localTickInContext x
  tickDelta`: a per-machine clock made every snapshot differ: a rollback every tick). The camera follows the View
  (PredictedTransform's graphics). Stores / ring / genes carry over (`NetPlayer.CarryOver`, JSON of Genome +
  VirusInventory, back on leaving). A predicted player's bump on a client moves a cell locally only (the host's own step
  of that player pushes it for real). Outside velocity changes on a predicted player (a rope's tug) go in as **input**
  (`Bodies.VelocityChange` -> `Organism.Tug` -> `OrganismInput.tug`): every machine applies the same in the same tick.
  The snapshot carries the world's hold (Seized).
- **Scene-placed things** (hand-placed AI viruses, a hand-placed cell: any Rigidbody outside the streamed world and the
  players): `NetIds.RegisterScene` at host / join gives each a `NetObject` (scene, uid bit 59 from its path); the
  mirror sends the host's when it moves; on a client it's mirrored (kinematic, AI skipped: `Organism.MirroredHere`).
- **Ropes:** each player's ropes (`VirusRope.Capture` JSON, its own body as `n:uid`: SaveRef's network-player form; `Thin`
  keeps `pumpFrom`) go owner -> host -> everyone (`NetRopes`, 15 Hz on change, else every 3 s); others' are **puppets**
  (`VirusRope.puppet`: updated in place by `VirusRope.UpdatePuppet`, no `FixedJoint` or `Split`, simulated for look).
- **Audit after the determinism fixes** (canonical generation, no live physics in placement, resting alert): cells,
  scene objects, antibodies, players, followers in sync; mirror pose error ~0.27 m mean; the client's own player within
  ~0.2 m of the host's copy. The 1-3 chunks off were drift: the audit's host query (`NetAuditQuery`: live / stored /
  pending / unknown + where) showed the host had them live 200-300 m from the client's copy; chunk drift is a shared
  formula now (World notes). Next run: every category exact, mirror error 0.06 m mean (was 0.73), one early stray chunk.
- **Replays are by design:** PurrDiction re-simulates from every verified (host) frame to the present, whether or not
  it differed: a few ticks of one Organism per player per tick (cheap for a handful; for 16-32 count it in a capture).
- **Remote players are real Organisms** on the host (PlayerNet): prey for antibodies / white cells like the host's own.
  **Captures:** only the host (Authority) grips / swallows; a client refuses to capture a driven organism and shows the
  host's verdict (`Organism.SyncSim` carries captured + captor uid + size -> `WhiteBloodCells.ShowCaptured / ShowFreed`);
  `WhiteBloodCells` counts a NetPlayer as a player; respawn falls back to the first spawn point.
- **Your focus events are the prefab's own** (onFocusModeEnter / Exit -> its FocusSweep): TakeOver copied the scene
  player's, which triggered the sweep on the object it deactivates (no blue screen in a session).
- **Others' drill / focus:** `NetPlayer.Shown` keeps their VirusRope (puppet) and InjectionDrill; with no VirusMovement
  the drill follows the organism's own state (`InState(grounded.focus)`), so it shows on their copy.
- A second session in one play works (prediction respawns, the scene player comes back between).
- **Gotchas:** a NetworkIdentity instantiated at runtime goes through PurrNet's Instantiate proxy and is never a scene
  object (the prediction manager never spawned): keep it in the scene. A MonoBehaviour's class must match its file name
  (renaming the file only left the prefab with a missing script; the first name, `PredictedOrganism.cs`, wasn't
  compiled by Unity at all). PlayerSwap must not swap runtime lists (it doubled the ticker's leg walker: legs everywhere).
  Status line: `NetPlayer.Describe()` per predicted player + the manager's state.

## Same build only (`NetHello`)
The host's first message to a joiner is `NetHello { build = Application.buildGUID }`. Different builds have different
messages (they misparsed: the joiner sat frozen in a half-built world the host never saw): a different GUID, or no
hello within 10 s of connecting (a host from before hellos), sends a menu joiner back with "THE HOST RUNS ANOTHER
BUILD". The editor's GUID is empty or all zeros and accepts any (editor <-> build tests).

## Steam + lobbies (`SteamPlatform`, `Lobbies`; the user: "a main menu people can use to join on things like steam")
- **SteamPlatform:** `SteamAPI.Init` on first use (the main menu) + `InitRelayNetworkAccess`, `RunCallbacks` every frame
  (`SteamPump`), shut down on quit. `Available` / `Problem` (not running, library missing) / `Name` / `Id` /
  `InviteDialog`. App id from `steam_appid.txt` (repo root; **copy it next to a dev build's exe**): 480 = Valve's
  Spacewar test app until the game has its own (the editor shows you "playing Spacewar" while Steam is up).
- **Lobbies** = FrogNet's PurrLobby `SteamLobbyProvider` (namespace `PurrLobby.Providers`; another platform = another
  `ILobbyProvider`) without its ready-room scene flow: drop-in co-op. `Steam` and `Lobbies` live on `DontDestroyOnLoad`
  (not `PlayObjects`) so `GameScene` resets don't drop the joined lobby or leak `SteamLobbyProvider`'s native
  callbacks. `Host()`: `NetSession.Host(steam: true)` first, then a public lobby with `game=viral`, `host=<steam id>`.
  `Search` (filter `game=viral`), `Join(id)` -> `Updated` marks `s_connected` before `GameScene.Enter` (same-frame
  duplicate callbacks ignored; `UpdateUserAvatar` bug with `IsOwner=false` on host ignored) -> `NetSession.Join(hostId,
  steam: true)` once. `Invite()` = the overlay's invite dialog. `NetSession.Leave` / `OnApplicationQuit` leaves the lobby.
- **Connecting state:** `NetSession` waits through `ConnectionState.Connecting` (SDR handshake) up to `JoinTimeout`
  (25 s) before returning to menu instead of kicking at 2 s while `isClient` is still false; `NetSession.Running` keeps
  PauseMenu's LEAVE SESSION usable while connecting and `ToMenu` calls `Leave()` unconditionally.
- **NetSession transports:** UDP (Network.prefab's) or `PurrNet.Steam.SteamTransport` (added on first use, P2P by Steam
  id; the host's own client connects to "127.0.0.1" = itself), switched in `Manager` while stopped (PurrNet throws
  otherwise: already in a session = refused). `InWorld` (hosting, or the host's world arrived), `OnSteam`.
- Viral.asmdef references `com.rlabrecque.steamworks.net`, `PurrNet.Steam.Runtime`, `PurrNetLobbySetup`.
- **Not tested over Steam** (needs two machines / accounts: one account can't join itself); UDP join through the menu
  is the same NetSession path the scripted tests use.

## Identity (`NetIds`)
One 64-bit uid per networked thing, the same on every machine: streamed = bit 62 (sector, layer, slot); host-made =
bit 61 + host counter (`NetObject.Uid`, given when first asked on the host); players = bit 60 + PlayerID
(`RemotePlayers.LocalUid` for your own). `NetIds.Find(uid)` -> transform here; `NetIds.Of(component)` -> uid.
`NetIds.Authority` = single player or host (clients make no host-made things, run no world-changing AI).

## NetMirror (host -> clients, the general sync)
**LateUpdate pipeline:** `PredictionManager` (1000, `UpdateViewMode.LateUpdate`) -> `NetSession.LateUpdate` / `NetMirror.ClientLateTick` (1050) ->
`SimulationTickerLate` (1100) -> `LegRenderer` (1150) -> `UniversalCamera` (1200) -> UI / drill / antibodies (`1300`).
(`GlideSystem` runs at `-35`, right after `Vessel` at `-40`.)
Host, `Rate` 20 Hz (`Range` 225 m, `FarFrom` 100 m every `FarEvery` 2 passes, `Channel.Unreliable`): every streamed thing with a uid that moved or
changed `INetSync` state (`NetSyncs.Invalidate`), + every NetObject. `NetBodies` carries `seq` + `sentAt`; `NetBody`: uid, parent uid + pose relative to it (resolves `NetPlayer.View`),
velocity, kind, state length; batched to ~1000 B. Client: maps `sentAt` to `Time.unscaledTime` via eased clock offset, drops out-of-order `seq`, heard -> `Mirrored`, kinematic body, buffered into a 2-snapshot
adaptive jitter buffer (`MinInterpDelay` 0.06 s..`MaxInterpDelay` 0.22 s, `MaxExtrapolate` 0.14 s, cross-parent aware),
evaluated at `LateUpdate(1050)` via parent-local Lerp or free-space cubic Hermite (stuck `Antibody` with `Prey` skipped and posed at `1300`). Unheard 2.5 s -> own again (host-made destroyed). Cost: host O(live) per send.
- Synced now: cells (bodies + `CellSignal` + `CellInterior`), chunks (`ResourceChunk` formula + `Remaining`/`_phase`/`Still`/`_push`), white cells (`WhiteBloodCell.Sync`), antibodies (`Antibody`: state, wiggle, `preyUid`, `_slot`; `NetParent` -> `Prey.Shown`), AI `Organism`s (`INetSync` state/surface/visual). `NetSession.WillJoin` defers world startup spawn/prime until host arrival.

## Players (`RemotePlayers`)
`NetPlayerState` (client -> host, unreliable 20 Hz, relayed as `NetRemoteState`): world pose, velocity, normal, flags,
+ the networked thing stood on and the pose relative to it, + follower counts per swarm kind. An avatar = a copy of
the local player's virus stripped to Transform / renderers / SpiderLegWalker + `RemoteAvatar`; posed 0.1 s behind,
each state placed on its cell **as that cell is here now** (it sticks to this machine's copy however it lags); its
ISurfaceContact reports that cell's Surface (legs plant on it). On the host a separate kinematic 0.6 m sphere follows
it by MovePosition (pushes cells) and its cell gets walking noise (ImmuneSystem.Activity).
**Followers / squads:** a follower born nearer another player isn't made here (`Swarm.FollowerHere`, set by
NetSession): each machine makes its own player's. `NetPlayerState.groups` = each of its agent groups (`Swarm.OwnGroups`:
id, members per kind, where they gather, with the player or not); here each is a mirror anchor (`Swarm.MirrorGroup`):
round its body when with it, else at the reported place (a commanded squad), members kept at the counts (matched every
0.5 s, flocking locally; not commandable or saved). One count round the avatar for all of them made commanded agents
stay round the player here while they went elsewhere there, and vanish / reappear as groups split (the user:
"teleporting to and from my friend"). Cost: ~30 B per group per state (20 Hz).
**Names / markers:** `NetPlayerState.name` every 2 s (Steam name, else "PLAYER n"; null between: kept);
`Player/PlayerMarkers` draws a coloured triangle + name + distance over each other player (`RemotePlayers.Bodies`:
a predicted player's View), held to the screen edge when off screen.
**PurrDiction `PredictedTime` drives shared tick time:** `OrganismPrediction.Simulate` reads `pm.time.tick * pm.tickDelta`
(identical on host and client for the same verified tick, including rollbacks), computes `Vessel.StepClock` for that tick
while posing the vessel wall and nearby `Glide` cells (`Glide.PoseNearForStep`), and leaves `StepClock` active across
`DoPhysicsPass` via ref-counted `s_stepDepth` until `LateSimulate` restores poses (`Glide.RestoreStepPoses`) and runs
`Organism.PostStep`. Non-predicted dynamic `Rigidbody`s are frozen during client rollbacks (`onStartingToRollback` /
`onRollbackFinished`), while `Organism.BeforeRollback` / `AfterRollback` keep cell-riding view smoothing continuous.
**The session's clock** (`Vessel.TickClock`): `_clockBase + (pm.time.tick + tickModule.floatingPoint) * tickDelta`, the
base fixed by the host when `PredictedTime` is ready and sent in `NetWorld` (`clockBase`); `Vessel.AnchorWall` anchors
deterministic `WallSAt(clock)` on both host and client. The clock snap every 2 s stops once `PredictedTime` is verified.

## NetAudit (is it all in sync?)
Host every 3 s per client: counts within 80 m of its player by category (`world:<key>`, `made:<kind>`,
`agents:<kind>`, `schools`, `players`, `followers:<uid>`); the client counts its own at 72 / 88 m and logs categories
off two audits running (warning) + the mirror's pose error; `audit()` in the console; the editor also writes
`Temp/ClaudeNetAudit.txt`. Swarm / follower counts get slack (2 + 10%). The report also carries the host's uids in
range (<= 512): the client lists up to 8 "here only" / "host only" with what each is, how far, mirrored or not, or
"not loaded here": the first place to look when something's off.
**Test loop** (no user needed): `Temp/ClaudeBuild.request` "dev mono" -> start `Builds/Viral/Viral.exe -host` (PowerShell
Start-Process; `cmd start` from bash didn't launch it) -> `Temp/ClaudeNet.request` "join 127.0.0.1" (the editor joins and
writes the audit) -> read `Temp/ClaudeNetAudit.txt` + the host's Player.log. Before building after script edits, stop
play and send `Temp/ClaudeRefresh.request` (it now forces the compile: a build against the editor's stale assemblies
fails on "class layout is incompatible").

## NetSession (the game's only door to PurrNet)
- Start: console `host()` / `join("addr")` / `leave()`; launch args `-host`, `-join addr`, `-port n`;
  `Temp/ClaudeNet.request` ("host" / "join addr"; EditorRequests enters play for it; each editor has its own Temp);
  **Unity's Multiplayer Play Mode**: a virtual player joins 127.0.0.1 (retrying every 3 s until it has a world); the
  main editor hosts when the Play Mode dropdown's config is a scenario with virtual editor instances
  (`Assets/Settings/PlayMode/NewPlayModeScenario`: Main Editor + Player 2; read by reflection, the API is internal) or
  another player is active in the Multiplayer Play Mode window. Else single player as ever.
- `Network.prefab` (ViralBuildAssets.network): NetworkManager (no auto start, tick 20, rules `Unsafe`, visibility
  `AlwaysVisible`, PurrLobby's NetworkPrefabs) + UDPTransport (port 5000). Steam transport / lobby: later.
- Other messages: `NetWorld` (seed, home, clock, wallS, frameAngle: to a joiner, then every 2 s: clock sync),
  `NetPlayerLeft`, `NetAnchor` (wandering swarm anchors within 1200 m of each client, 0.5 s, by seed, + kind and spawn
  key: `Swarm.ApplyAnchor` pulls the local school to it or makes it; one unheard 3 s goes; a client's SchoolSpawn
  makes nothing and it never stashes schools), `NetWorldEvent`, `NetPing` (command-mode double-click world/target ping
  relayed by the host to all players via `PlayerMarkers.ShowPing`), `NetAuditReport`.
- A joining client drops its own host-made things (`NetIds.DropOwn`) and regenerates the host's world
  (`WorldStreamer.Restore` with seed / home / clock) round its own player. `runInBackground` on in a session.
- The host streams round every player (`WorldStreamer.ExtraFocus` from `RemotePlayers.Positions()`).
- **Shared frame** (`Vessel.SharedFrame`): in a session the world frame turns with the centreline blood (rate 0, the
  same everywhere; `EnterSharedFrame` re-bases every body); `Vessel.SyncClock` takes the host's clock.
- Status line every 10 s (role, remote players, things mirrored, extra stream points, host-made objects).

## WorldEvents
`NetWorldEvent` (kind, uid, point, normal, a, b, i, color, text): Burst (CellBurst.Kill), Gene (ImmuneSystem.Deliver;
a client keeps its own `took` verdict for its UI), Infect (CellInfection.Begin; wild swarm agents infect only where
`NetIds.Authority`), ChunkLeft (extraction, every 0.5 s), ChunkGone, Push (formula cells), Ripple (`Surface.Impact`: any networked
surface by `NetIds.Find`, not only streamed). `Intercept` (client: asked of the host, not applied here; the host's relay
echoes it to the asker) / `Share` (applied at once, passed on; `shared` set: the relay skips the sender); `Applying`
stops re-sending.

## Gotchas
- **PurrNet's IL post-processor rewrites `Instantiate` in Viral** to `PurrNet.UnityProxy.Instantiate` (it plain-
  instantiates unless it's a network prefab): stack traces show it; harmless.
- Viral.asmdef references `PurrNet.Runtime` and `Unity.Multiplayer.Playmode`; Tools/check.py reads references from
  Viral.csproj: after an asmdef change, let Unity regenerate it (a Refresh) before trusting the offline check.
- **Unreliable packets cap at ~1160 bytes** on UDPTransport here (TooBigPacketException): NetMirror batches by bytes.
- **PurrDiction's `PredictionManager` with the UnityPhysics3D provider sets `Physics.simulationMode = Script` and
  re-simulates the whole physics scene on every rollback**: fine now cells are Glide formulas (kinematic); anything new
  that's a dynamic body near players gets stepped on replays too (make it a formula or predicted).
- INetSync chunks are matched by component type name: renaming a synced component mid-session breaks nothing but its
  own sync; two components of one type on one object: only the first reads.
- `NetObject.Uid` is given on the host on first ask: a NetObject made before hosting gets one when first sent.

## Verified (2026-11-14)
Dev build hosting, editor joining (localhost), by the audit: cells, chunks, players, followers in sync round the client;
mirror pose error ~0.3 m mean (max 1-6 m); no exceptions on the host. The first audit caught a real desync (an exosome
shoal of 1017 only on the client: each machine made its own schools) -> fixed by host-only schools; then one white
cell only on the client (before the uid listing existed; not seen in the last run). Not seen by eye: avatars on cells,
followers round another player, white cells / antibodies mirrored in action (none were near in the runs).
PurrNet's `NetworkManager.OnDrawGizmos` throws NullReferenceExceptions in the editor (its own bug, Scene view): ignore.

## Loners (`Swarm.Net.cs`)
Wild agents wandering alone carry a net id per row: a streamed record's uid (the same agent on every machine; kept
through Stash / respawn), or one the host makes in a session (bit 58). Host -> each client every 0.2 s (`Channel.Unreliable`): `NetAgents`
(`clock` + id, kind, position, velocity; 30 per message) within 70 m of its player; the client drops out-of-order updates by `clock`,
projects forward by `(Vessel.Clock - clock)` (<= 0.5 s), smoothly steers `_vel` within 8 m or snaps past 8 m (no smear), makes the missing, and drops its loners within 56 m unheard for 2 s. Infection stays host-only. Cost: host
O(rows) per client per send; client O(heard).

## Events on unloaded things
`WorldEvents.Apply` on a uid not loaded here: Burst / ChunkGone -> `WorldStreamer.Forget(uid)` drops its stored /
pending record so it never streams back. `WorldStreamer.Locate(uid)` = 1 live, 2 stored, 3 pending, 0 unknown (the
audit's host query uses it).

## Scene objects go everywhere
The host sends its scene NetObjects (hand-placed AI viruses / cells, ~a dozen) to every client however far (the far
rate): each machine had run its own since its play began and they wandered 100-300 m apart, out of mirror range.

## The host decides what's near a client (formula things)
A formula thing (Glide cell, chunk) live on the host drifts at its own rate while records turn at their band's, so it
can be near a client in a sector the client never loads, and the client can have one the host has elsewhere. NetMirror
on the client: a generated uid the host sends that isn't live here is **summoned** (`WorldStreamer.Summon`: its stored
or waiting record spawned now, then posed by the host's state; no record here = retried after 5 s); a formula thing
here within 100 m of the player the host hasn't mentioned for 6 s (it sends every one in range at least every 2 s) is
**parked** (`WorldStreamer.Park`: filed back into its sector's record). The audit prints the parked count; its host
answers print the gap in tube terms (along the loop / out / round). `WorldEvents.Received()` (status line): events in
per kind.

## Open items
- Chunks: the audit still found a few the client had that the host had 100-200 m away (cells fixed by summon / park);
  read the "host about" gaps (along the loop only = time / rate; out or round = placement).
- A parked record in a loaded sector comes back when that sector next loads (then parked again if still unheard).
- Mirror: things past 60 m go every 3rd pass (FarFrom / FarEvery), only moved / changed ones plus a 2 s keepalive;
  no per-field deltas: revisit for 16+.
- Followers of other players are counts, not positions (they flock locally round the owner): not commandable here.
