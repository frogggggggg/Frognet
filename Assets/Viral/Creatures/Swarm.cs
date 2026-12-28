using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.InputSystem;
using static Unity.Mathematics.math;

/// <summary>
/// The world's small creatures: every one a row in flat arrays, stepped at a fixed tick by Burst jobs on worker threads
/// (Swarm.Jobs.cs), drawn by kind with GPU culling (Swarm.Draw.cs). No GameObject, Rigidbody or script per agent.
/// Two states: flying (steering = its group's goal + personal wander + neighbour avoidance + cells as obstacles, carried
/// by the blood) and walking a cell (CellField: its walk field). Kinds = ViralBuildAssets.agentKinds; each kind's
/// behaviour comes from its prefab's brain: VirusAI = Follow (a group's goal: the player by default), RoundVirusAI = Wild
/// (roams, rests on cells, infects them through CellInfection when ready), else Drift. Agents are born (<see cref="Add"/>:
/// infections' bursts, tests) and die (infecting, <see cref="Kill"/>) between ticks: rows are reused from a free list.
/// F7 spawns / clears a test swarm; build arg `-swarm N`; profile / screenshot requests `swarm N`.
/// Notes: Creatures/CLAUDE.md (Swarm).
/// </summary>
public partial class Swarm : MonoBehaviour
{
    // Tuning (code-made, no inspector). Distances in m, times in s.
    const float TickRate = 30f;          // fixed ticks/s: the sim runs on workers between ticks, drawing interpolates
    const float AgentRadius = 0.6f, Speed = 14f, TurnRate = 3f; // TurnRate: per second velocity eases toward the want
    const float AvoidHorizon = 1.2f;     // looks this far ahead for collisions with a neighbour
    const int MaxNeighbours = 8;         // neighbours considered per agent (nearest cells first): bounds the cost
    const float Wander = 0.35f, ObstaclePadding = 2f; // padding: kept clear of a cell's surface
    const float GroupSpread = 14f, Size = 1f;
    const float SpreadPer = 40f; // a group's cloud widens as cbrt(members / SpreadPer) past that many (20k in 14 m was a ball)
    // An agent's group = its anchor (Swarm.Anchors.cs): 0 = none (a loner), 1 = the player's followers, 2.. = schools /
    // squads, made as needed.
    const int NoGroup = 0, PlayerGroup = AnchorFollowers;
    // Followers rest only within FollowRest of their goal and take off when it's FollowLeave away.
    const float FollowRest = 25f, FollowLeave = 45f;
    // Stirred (World/Stir; the user: "a world that reacts to you"): agents within StartleRange (+ a quarter of the
    // player's speed) swerve out of its path, harder the faster it swims; pulse fronts that reach them (out to
    // StartlePulseReach x the pulse's reach) shove them out. Walkers startled past StartleTakeoff take off. The
    // player's own followers a third as much (they never scatter).
    // Schools (Behaviour.School, SchoolStep): neighbours within SchoolReach x spacing; heading matched SchoolAlign of
    // the way, drawn to the mates' middle at SchoolCohesion /s, pushed apart inside the spacing; the current varies over
    // ~1 / CurrentScale m. SchoolTurn: per second velocity eases toward the want (quicker than a lone flier: a school
    // turns together).
    const float SchoolReach = 2.5f, SchoolAlign = 0.6f, SchoolCohesion = 0.3f, SchoolSeparation = 0.9f, SchoolTurn = 1.4f;
    const float CurrentScale = 1f / 180f; // broad, slow curves (1/70 turned a fast shoal constantly: "not fluid")
    // Parting (schools): looks PartHorizon s ahead along its course relative to the player; inside the part radius it
    // steers sideways at up to PartPush x its cruise.
    const float PartHorizon = 2f, PartPush = 1.3f;
    // Hunting schools (SchoolKind.hunts: antibodies): the player within HuntSight -> after it, aimed up to HuntLead s
    // ahead, at HuntSpeed x cruise; members within RecruitRange become real antibodies (RecruitRate a second, bursts of
    // RecruitBurst; ImmuneSystem's cap). Else the loudest call within AlarmReach (signal / (1 + (d / AlarmFalloff)^2))
    // pulls the school, circling PatrolRadius round its hotspot once there; full pull at AlarmFull.
    const float HuntSight = 25f, HuntLead = 0.6f, HuntSpeed = 1.5f, RecruitRange = 3.5f, RecruitRate = 6f, RecruitBurst = 4f;
    const float AlarmReach = 300f, AlarmFalloff = 80f, AlarmFull = 10f, PatrolRadius = 14f;
    const float SchoolKeep = 1200f; // schools aren't stashed back to the streamer within this of the camera
    const float SchoolMinPixels = 1.3f; // a school's agents never draw under this radius in pixels (seen from any distance)
    const float SchoolWobble = 0.12f; // each member's own slow sway, x cruise (a school alive inside, not a rigid cloud)
    const float StartleRange = 5f, StartlePush = 1.2f, StartlePulseReach = 2f, StartleTakeoff = 0.35f, FollowerStartle = 0.33f;
    // Drawing (SwarmCull.compute, every frame): culled to the view, past DrawDistance and under MinPixels (bounding
    // radius on screen); the light mesh under LodPixels. Unculled, 100k agents were 6.7M triangles a frame.
    const float DrawDistance = 1600f, MinPixels = 1.5f, LodPixels = 10f;
    const int MaxKinds = 4;      // the kind sits in the seed's low 2 bits ...
    const uint DeadBit = 4u;     // ... a dead row is flagged in bit 2 (not drawn, not a neighbour)
    // Walking (state Walk): held Clearance above the cell's walk field, wandering at WalkSpeed; rests RestTime, flies
    // FlyTime between rests (each personal, x 0.5..1.5); lands when the field is within LandReach; leaves at TakeoffSpeed.
    const float WalkSpeed = 3f, Clearance = 0.55f, RestTime = 10f, FlyTime = 14f, LandReach = 0.6f, TakeoffSpeed = 7f;
    const float SeekRange = 90f; // a flier looking for rest heads for the nearest landable cell in its bucket within this
    const byte Fly = 0, Walk = 1;
    // Wild agents: may infect once their ready time passes (born ones wait InfectDelay); a refused try waits InfectRetry.
    const float InfectDelay = 60f, InfectRetry = 20f;
    // Legs (AgentLegs): the nearest agents within LegDistance of kinds with a SpiderLegWalker get a pooled leg proxy.
    const float LegDistance = 40f, LegKeep = 1.15f; // legs kept until 15% past the pick-up range
    const int LegsPerKind = 48;
    // Streaming: SweepPerTick rows a tick are checked; one in a sector the streamer has unloaded (and not with a
    // goal-holding group: followers stay with you) is handed back to it as a record (WorldStreamer.Stash).
    const int SweepPerTick = 512;
    // Tick LOD: past FarTick metres from the camera an agent steers every FarEvery-th tick (staggered), coasting on
    // its velocity + the blood between; no neighbours out there (nobody sees them dodge).
    const float FarTick = 250f;
    const int FarEvery = 4;
    // Dead rows sit at (Nowhere, Nowhere, Nowhere), hashed far from everyone. A const: Burst jobs must not touch the
    // class's static readonly fields (they pull in its static constructor: Shader.PropertyToID, BC1091 in a build).
    const float Nowhere = 1e7f;

    public enum Behaviour : byte { Drift, Follow, Wild, School }

    public static Swarm I { get; private set; }
    /// <summary>Live agents.</summary>
    public static int Count => I ? I._live : 0;

    // No domain reload on play: a DontSave swarm outlives play mode; destroy it (OnDisable disposes its native arrays).
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        PlayObjects.DestroyLeftovers<Swarm>();
        I = null;
        FollowerHere = null;
    }

    const float CellSize = 2.4f, ObstacleCell = 32f, Lookahead = 6f; // hash cells (m); obstacles looked for this far ahead
    const int ObstacleMask = 4095;                                   // coarse obstacle buckets - 1

    // Agent rows (capacity _cap, rows in use 0.._n, _live of them alive). Double-buffered pos / vel: a tick reads _pos /
    // _vel and writes _pos2 / _vel2, then they swap. The rest each agent writes only its own row of: single-buffered.
    NativeArray<float3> _pos, _vel, _pos2, _vel2, _local;
    NativeArray<uint> _seed;
    NativeArray<byte> _kind, _state, _alive;
    NativeArray<ushort> _group;
    NativeArray<int> _key, _sorted, _cellSlot, _cellGen;
    NativeArray<float> _timer, _readyAt;
    NativeArray<Instance> _instances;
    NativeArray<int> _start, _count; // hash buckets
    NativeArray<Vector4> _stir;      // World/Stir's pulses, copied each tick (the job owns its inputs)
    NativeArray<Vector4> _players, _playerVels; // Stir.Players, filled each tick: every player the agents react to
    int _cap, _n, _live, _mask;
    readonly Stack<int> _free = new Stack<int>();

    // Births / deaths asked for between ticks, applied when a tick lands (the jobs own the rows meanwhile).
    struct Birth { public int kind, group; public float3 position, velocity; public float readyIn; public long netId; }
    readonly List<Birth> _births = new List<Birth>();
    readonly List<int> _deaths = new List<int>();
    // What the jobs ask the main thread to do (a wild agent at a cell, ready to infect it).
    NativeQueue<Event> _events;
    struct Event { public int agent, slot, type; public float3 point, normal; } // type: EventInfect / EventRecruit / EventAbyss
    const int EventInfect = 0, EventRecruit = 1, EventAbyss = 2;

    // Kinds (from ViralBuildAssets.agentKinds): behaviour bits for the jobs, a wild kind's strain.
    struct KindInfo { public Behaviour behaviour; public CellInfection.Strain strain; public string key; public float4 school; }
    KindInfo[] _kinds;
    int _wildKinds, _followKinds, _schoolKinds, _huntKinds;
    float _recruits = RecruitBurst; // recruit budget (RecruitRate a second, up to RecruitBurst)
    NativeArray<float4> _kindParams; // per kind, schools: x cruise (m/s), y spacing (m), z shy (0..1), w part radius (m); filled each Schedule

    CellField _cells;
    NativeArray<float> _noRadius;  // a stand-in flow table when there's no vessel (jobs need every container assigned)
    NativeArray<float> _flowTable; // the vessel's radius profile, copied each tick (ours: nothing else can free it mid-job)
    NativeArray<float4> _currentsTable; // the vessel's currents (streams, whirlpools), copied each tick; _noCurrents: none
    // Legs: agents near the camera found by a job each tick; the nearest get proxies (their rows kept for the frames).
    NativeList<long> _legCandidates; // (distance² bits << 32 | row), nearest first, at most a pool's worth
    AgentLegs.Pool _legs;
    int _legKinds; // bit per kind whose prefab has legs
    Vector3 _legCamera;
    readonly List<(int agent, int kind, uint seed)> _wanted = new List<(int, int, uint)>();
    readonly Dictionary<int, LegRow> _legRows = new Dictionary<int, LegRow>();
    struct LegRow { public Instance row; public bool walking; public int slot; }
    // Obstacles: cells as spheres (+ their CellField slot), hashed into coarse cells (linked lists per bucket).
    NativeList<float4> _spheres;
    NativeList<int> _sphereSlot;
    NativeArray<int> _obsHead;
    NativeList<int> _obsNext, _obsSphere;
    JobHandle _job;
    bool _running;
    float _acc, _time, _nextObstacles;
    uint _rng = 12345;

    static readonly ProfilerMarker WaitMarker = new ProfilerMarker("Swarm.Wait"), UploadMarker = new ProfilerMarker("Swarm.Upload"),
                                   ScheduleMarker = new ProfilerMarker("Swarm.Schedule"), DrawMarker = new ProfilerMarker("Swarm.Draw");

    // = SwarmCull / FarFieldCore: seedKind = seed (bits 3+) | dead (bit 2) | kind (bits 0-1); up octahedral 16:16
    struct Instance { public float3 prev; public uint seedKind; public float3 cur; public uint up; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (I || GameScene.InMenu) return; // the menu scene: made when the game loads (GameScene)
        Make();
        string[] args = System.Environment.GetCommandLineArgs();
        int at = System.Array.IndexOf(args, "-swarm");
        if (at >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], out int n)) Spawn(n);
    }

    /// <summary>The swarm, made if there's none (the menu's backdrop starts one; the game's bootstrap otherwise).</summary>
    public static void Make()
    {
        if (I) return;
        PlayObjects.Make("Swarm", HideFlags.DontSave).AddComponent<Swarm>();
    }

    // A mid-play script reload calls OnDisable (native arrays can't outlive it: disposed), keeps only serialized
    // fields, then OnEnable without Awake: a test swarm of as many agents is made again (fresh positions).
    [SerializeField, HideInInspector] int _carried;
    [System.NonSerialized] bool _awake;

    void Awake() => _awake = true;

    void OnEnable()
    {
        I = this;
        if (_awake) return;
        _awake = true;
        if (_carried > 0) Spawn(_carried);
    }

    void OnDisable()
    {
        _carried = _live;
        Clear();
        if (I == this) I = null;
        if (!Application.isPlaying) return;
        DestroyLooks(); // not left behind by a reload
    }

    // ------------------------------------------------------------------ API

    /// <summary>The swarm kind made from the prefab named 'key' (an agentKinds entry), or -1.</summary>
    public static int KindOf(string key)
    {
        if (!I) Bootstrap();
        I.EnsureKinds();
        for (int k = 0; k < I._kinds.Length; k++) if (I._kinds[k].key == key) return k;
        return -1;
    }

    /// <summary>Live agents of a kind (O(rows); for population caps, not every frame).</summary>
    public static int CountOf(int kind)
    {
        if (!I || !I._kind.IsCreated || kind < 0) return 0;
        I._job.Complete(); // reads rows the running tick only reads: cheap, it's nearly done when this is asked
        int n = 0;
        for (int i = 0; i < I._n; i++) if (I._alive[i] != 0 && I._kind[i] == kind) n++;
        foreach (Birth b in I._births) if (b.kind == kind) n++;
        return n;
    }

    /// <summary>A new agent of 'kind' at 'position' moving at 'velocity' (in the next tick). Wild ones can't infect for
    /// 'readyIn' seconds. Group: Follow kinds go with the player, the rest wander.</summary>
    public static void Add(int kind, Vector3 position, Vector3 velocity, float readyIn = InfectDelay, long netId = 0)
    {
        if (!I) Bootstrap();
        I.EnsureKinds();
        if (kind < 0 || kind >= I._kinds.Length) return;
        int group = I._kinds[kind].behaviour == Behaviour.Follow ? PlayerGroup : NoGroup;
        // In a session a follower nearer another player is theirs: made on their machine, shown here as theirs.
        if (group == PlayerGroup && FollowerHere != null && !FollowerHere(position)) return;
        I._births.Add(new Birth { kind = kind, group = group, position = position, velocity = velocity, readyIn = readyIn, netId = netId });
    }

    /// <summary>Every live agent not in a wandering anchor as (prefab key, seed, position, velocity relative to the blood),
    /// for saves (anchors: CaptureAnchors, one record each).</summary>
    public static void Capture(System.Action<string, int, Vector3, Vector3> each)
    {
        if (!I || !I._alive.IsCreated) return;
        I._job.Complete();
        I.EnsureKinds();
        for (int i = 0; i < I._n; i++)
            if (I._alive[i] != 0 && !I.InWanderingAnchor(i) && !I.InMirror(i)) each(I._kinds[I._kind[i]].key, (int)I._seed[i], I._pos[i], I._vel[i]);
        foreach (Birth b in I._births)
            if (b.group <= AnchorFollowers) each(I._kinds[b.kind].key, 0, b.position, b.velocity);
    }

    int _sweep;

    // Rows in sectors the streamer has unloaded go back to it as records (round-robin, SweepPerTick a tick).
    void SweepToStreamer()
    {
        WorldStreamer streamer = WorldStreamer.Active ? WorldStreamer.Instance : null;
        if (!streamer || _n == 0) return;
        StashAnchors(streamer); // whole schools go back as one record each
        for (int k = 0; k < SweepPerTick && k < _n; k++)
        {
            if (_sweep >= _n) _sweep = 0;
            int i = _sweep++;
            if (_alive[i] == 0 || _goals[_group[i]].w > 0f || InWanderingAnchor(i)) continue; // followers, school members stay
            Vector3 p = _pos[i];
            if (streamer.IsLoaded(p)) continue;
            streamer.Stash(_kinds[_kind[i]].key, (int)_seed[i], p, _vel[i], _netId[i]); // keeps its network identity
            _deaths.Add(i);
        }
    }

    /// <summary>Agent 'agent' dies (in the next tick).</summary>
    public static void Kill(int agent) { if (I) I._deaths.Add(agent); }

    /// <summary>A test crowd round the player, replacing the swarm: a fifth Follow kind (with the player), the rest of the
    /// other kinds wandering within 160 m.</summary>
    public static void Spawn(int count)
    {
        Clear();
        if (!I) Bootstrap();
        I.EnsureKinds();
        var player = VirusMovement.Local;
        Vector3 centre = player ? player.transform.position : SimulationTicker.CameraPosition;
        int follow = -1, other = -1;
        for (int k = 0; k < I._kinds.Length; k++)
            if (I._kinds[k].behaviour == Behaviour.Follow) { if (follow < 0) follow = k; }
            else if (other < 0) other = k;
        var rng = new Unity.Mathematics.Random(12345);
        for (int i = 0; i < count; i++)
        {
            bool follower = follow >= 0 && (other < 0 || i % 5 == 0);
            int kind = follower ? follow : max(other, 0);
            float radius = follower ? 30f : 160f;
            Vector3 at = centre + (Vector3)(rng.NextFloat3Direction() * radius * pow(rng.NextFloat(), 1f / 3f));
            Add(kind, at, Vector3.zero, rng.NextFloat(5f, InfectDelay));
        }
    }

    public static void Clear()
    {
        if (!I) return;
        I._job.Complete();
        I._running = false;
        I.Dispose();
        I._births.Clear();
        I._deaths.Clear();
    }

    // ------------------------------------------------------------------ rows

    // The kinds' behaviour (from their prefabs' brains), once.
    void EnsureKinds()
    {
        if (_kinds != null) return;
        ViralBuildAssets assets = ViralBuildAssets.Instance;
        GameObject[] prefabs = assets && assets.agentKinds != null ? assets.agentKinds : new GameObject[0];
        int kinds = Mathf.Min(prefabs.Length, MaxKinds);
        _kinds = new KindInfo[kinds];
        _wildKinds = _followKinds = _schoolKinds = _huntKinds = 0;
        for (int k = 0; k < kinds; k++)
        {
            GameObject p = prefabs[k];
            if (!p) continue;
            _kinds[k].key = p.name;
            if (p.TryGetComponent(out SchoolKind school))
            {
                _kinds[k].behaviour = Behaviour.School;
                _schoolKinds |= 1 << k;
                if (school.hunts) _huntKinds |= 1 << k;
                _kinds[k].school = float4(school.cruise, school.spacing, school.shy, school.partRadius);
            }
            else if (p.TryGetComponent(out RoundVirusAI wild)) { _kinds[k].behaviour = Behaviour.Wild; _kinds[k].strain = wild.strain; _wildKinds |= 1 << k; }
            else if (p.GetComponent<VirusAI>()) { _kinds[k].behaviour = Behaviour.Follow; _followKinds |= 1 << k; }
        }
    }

    void Allocate(int cap)
    {
        var a = Allocator.Persistent;
        Grow(ref _pos, cap); Grow(ref _vel, cap); Grow(ref _pos2, cap); Grow(ref _vel2, cap); Grow(ref _local, cap);
        Grow(ref _seed, cap); Grow(ref _kind, cap); Grow(ref _state, cap); Grow(ref _alive, cap); Grow(ref _group, cap);
        Grow(ref _key, cap); Grow(ref _sorted, cap); Grow(ref _cellSlot, cap); Grow(ref _cellGen, cap);
        Grow(ref _timer, cap); Grow(ref _readyAt, cap); Grow(ref _instances, cap);
        int buckets = ceilpow2(max(1024, cap * 2));
        _mask = buckets - 1;
        if (_start.IsCreated) { _start.Dispose(); _count.Dispose(); }
        _start = new NativeArray<int>(buckets, a); _count = new NativeArray<int>(buckets, a);
        _cap = cap;
        System.Array.Resize(ref _netId, cap); // network identity per row (Swarm.Net.cs): managed, the jobs never read it
        System.Array.Resize(ref _heard, cap);
        System.Array.Resize(ref _heardClock, cap);
        if (_stir.IsCreated) return;
        EnsureAnchors();
        _stir = new NativeArray<Vector4>(Stir.PulseCount * 2, a);
        _players = new NativeArray<Vector4>(Stir.MaxPlayers, a);
        _playerVels = new NativeArray<Vector4>(Stir.MaxPlayers, a);
        _kindParams = new NativeArray<float4>(MaxKinds, a);
        _spheres = new NativeList<float4>(2048, a);
        _sphereSlot = new NativeList<int>(2048, a);
        _obsHead = new NativeArray<int>(ObstacleMask + 1, a);
        _obsNext = new NativeList<int>(8192, a); _obsSphere = new NativeList<int>(8192, a);
        _events = new NativeQueue<Event>(a);
        _cells = new CellField();
        _noRadius = new NativeArray<float>(1, a);
        _legCandidates = new NativeList<long>(256, a);
        for (int b = 0; b < _obsHead.Length; b++) _obsHead[b] = -1;
    }

    // A bigger copy (rows kept). Growth doubles, so it's rare.
    static void Grow<T>(ref NativeArray<T> a, int cap) where T : struct
    {
        var bigger = new NativeArray<T>(cap, Allocator.Persistent);
        if (a.IsCreated)
        {
            NativeArray<T>.Copy(a, bigger, a.Length);
            a.Dispose();
        }
        a = bigger;
    }

    void Dispose()
    {
        if (!_pos.IsCreated) return;
        _pos.Dispose(); _vel.Dispose(); _pos2.Dispose(); _vel2.Dispose(); _local.Dispose();
        _seed.Dispose(); _kind.Dispose(); _state.Dispose(); _alive.Dispose(); _group.Dispose();
        _key.Dispose(); _sorted.Dispose(); _cellSlot.Dispose(); _cellGen.Dispose(); _timer.Dispose(); _readyAt.Dispose();
        _instances.Dispose(); _start.Dispose(); _count.Dispose(); _stir.Dispose(); _players.Dispose(); _playerVels.Dispose(); _kindParams.Dispose();
        _spheres.Dispose(); _sphereSlot.Dispose(); _obsHead.Dispose(); _obsNext.Dispose(); _obsSphere.Dispose();
        _events.Dispose(); _noRadius.Dispose(); _legCandidates.Dispose();
        DisposeAnchors();
        if (_flowTable.IsCreated) _flowTable.Dispose();
        if (_currentsTable.IsCreated) _currentsTable.Dispose();
        _legs?.Destroy();
        _legs = null;
        _legRows.Clear();
        _cells.Dispose();
        _cells = null;
        _free.Clear();
        _byNet.Clear();
        System.Array.Clear(_netId, 0, _netId.Length);
        _cap = _n = _live = 0;
        _buffer?.Release();
        _visible?.Release();
        _buffer = _visible = null;
    }

    // Deaths, then births (into freed rows first), then what the last tick asked for. Between ticks only.
    void ApplyChanges()
    {
        foreach (int i in _deaths)
        {
            if (i < 0 || i >= _n || _alive[i] == 0) continue;
            _alive[i] = 0;
            if (_netId[i] != 0) { _byNet.Remove(_netId[i]); _netId[i] = 0; }
            _pos[i] = float3(Nowhere);
            _vel[i] = 0f;
            Instance r = _instances[i];
            r.seedKind |= DeadBit;
            _instances[i] = r;
            _free.Push(i);
            _live--;
        }
        _deaths.Clear();
        foreach (Birth b in _births)
        {
            int i;
            if (_free.Count > 0) i = _free.Pop();
            else
            {
                if (_n >= _cap) Allocate(max(1024, _cap * 2));
                i = _n++;
            }
            _rng = hash(uint2(_rng, (uint)i)) | 1u;
            uint seed = _rng;
            _pos[i] = b.position; _vel[i] = b.velocity; _pos2[i] = b.position; _vel2[i] = b.velocity;
            _seed[i] = seed; _kind[i] = (byte)b.kind; _group[i] = (ushort)b.group; _alive[i] = 1;
            _state[i] = Fly; _cellSlot[i] = -1; _timer[i] = FlyTime * (0.2f + U(seed, 30)); _readyAt[i] = _time + b.readyIn;
            _instances[i] = new Instance { prev = b.position, cur = b.position, seedKind = (seed & ~7u) | (uint)b.kind, up = PackUp(float3(0f, 1f, 0f)) };
            _live++;
            NetBorn(i, b);
        }
        _births.Clear();
    }

    // The player nearest 'at' (this machine's or a session's other players): what a recruited antibody chases.
    static Organism NearestPlayer(Vector3 at)
    {
        VirusMovement me = VirusMovement.Local;
        Organism best = me ? me.Organism : null;
        float bestD = best ? (best.transform.position - at).sqrMagnitude : float.MaxValue;
        foreach (NetPlayer p in NetPlayer.All)
        {
            Organism o = p ? p.Organism : null;
            if (!o || o == best) continue;
            float d = (o.transform.position - at).sqrMagnitude;
            if (d < bestD) { bestD = d; best = o; }
        }
        return best;
    }

    // A wild agent at a cell, ready: in it goes if the cell and the population allow (RoundVirusAI's rules).
    void HandleEvents()
    {
        _recruits = Mathf.Min(RecruitBurst, _recruits + RecruitRate / TickRate);
        while (_events.TryDequeue(out Event e))
        {
            if (e.agent < 0 || e.agent >= _n || _alive[e.agent] == 0) continue;
            if (e.type == EventAbyss) { Kill(e.agent); continue; }
            if (e.type == EventRecruit)
            {
                // A hunting school's member reached a player: it peels off as a real antibody after that player (the
                // nearest: schools hunt every player), rate-limited, capped. A client makes none: the host recruits its
                // own copy of this member and the antibody comes mirrored, so here it just peels off (refused, it hung
                // on the player with the rest of its school).
                if (_recruits < 1f) continue;
                if (!NetIds.Authority) { _recruits -= 1f; Kill(e.agent); continue; }
                Organism prey = NearestPlayer(e.point);
                if (prey && ImmuneSystem.Recruit(e.point, _vel[e.agent], prey)) { _recruits -= 1f; Kill(e.agent); }
                continue;
            }
            if (!NetIds.Authority) continue; // a client: the host's wild viruses infect (WorldEvents brings it here)
            KindInfo kind = _kinds[_kind[e.agent]];
            Surface cell = _cells.SurfaceOf(e.slot);
            if (kind.strain == null || !cell || CellInfection.On(cell) || CellInfection.All.Count >= RoundVirusAI.MaxInfections) continue;
            int population = RoundVirusAI.All.Count + CellInfection.All.Count + CountOf(_kind[e.agent]);
            if (population >= kind.strain.maxPopulation) continue;
            if (CellInfection.Begin(cell, e.point, e.normal, kind.strain)) Kill(e.agent);
        }
    }

    // ------------------------------------------------------------------ tick

    void Update()
    {
        Keyboard k = CommandLine.Keys;
        if (k != null && k.f7Key.wasPressedThisFrame) { if (_live > 0) Clear(); else Spawn(10000); }
        if (_n == 0 && _births.Count == 0 && FollowerHere == null) return; // in a session: other players' followers may be due

        // A tick has its whole interval on the workers: it's landed only when the next one is due (one tick of display
        // delay). The main thread waits only if a tick takes longer than 1 / tickRate (Swarm.Wait > 0).
        float dt = 1f / TickRate;
        _acc = Mathf.Min(_acc + Time.deltaTime, dt * 2f); // at most one tick a frame: below tickRate fps the sim slows
        if (_acc >= dt || !_running)
        {
            if (_running)
            {
                using (WaitMarker.Auto()) _job.Complete();
                _running = false;
                (_pos, _pos2) = (_pos2, _pos);
                (_vel, _vel2) = (_vel2, _vel);
            }
            using var _ = ScheduleMarker.Auto();
            if (_pos.IsCreated) { HandleEvents(); SweepToStreamer(); }
            if (!_pos.IsCreated) Allocate(1024);
            ApplyNet();
            ApplyChanges();
            MatchMirrors();
            if (_n > 0)
            {
                using (UploadMarker.Auto()) { Upload(); PickLegs(); UpdateSquads(); }
                _acc = max(0f, _acc - dt);
                _time += dt;
                _cells.Sync();
                if (_time >= _nextObstacles) { GatherObstacles(); _nextObstacles = _time + 0.5f; }
                StepAnchors(dt);
                _job = Schedule(dt, _cells.ReadPoses(dt));
                _running = true;
                JobHandle.ScheduleBatchedJobs();
            }
        }
        if (_n > 0) using (DrawMarker.Auto()) { Draw(_acc / dt); PlaceLegs(_acc / dt); }
    }

    VirusMovement _player;

    // Per pinned anchor with members (followers, squads): a squad for command mode, boxed round its members (last tick's
    // pass); none when empty. Wandering anchors (schools) aren't commandable.
    void UpdateSquads()
    {
        EnsureAnchors();
        for (int g = 1; g < _anchors.Count && g < _groupCount.Length; g++)
        {
            AnchorSlot a = _anchors[g];
            if (a == null || a.mode != AnchorMode.Pinned || a.mirror) continue; // another player's: not ours to command
            int n = _groupCount[g];
            AgentSquad squad = a.squad;
            if (n == 0) { if (squad) { Destroy(squad.gameObject); a.squad = null; } continue; }
            if (!squad) squad = a.squad = AgentSquad.Make(transform, g);
            Vector3 lo = _groupMin[g], hi = _groupMax[g];
            squad.members = n;
            squad.bounds = new Bounds((lo + hi) * 0.5f, hi - lo + Vector3.one * 2f);
            squad.transform.position = squad.bounds.center;
        }
    }

    // Every live surface in CellField as a sphere (its pose from the last tick, its bounds' radius), every 0.5 s (they
    // drift slowly; the padding covers it).
    void GatherObstacles()
    {
        _spheres.Clear();
        _sphereSlot.Clear();
        NativeArray<CellField.Cell> cells = _cells.cells.AsArray();
        for (int slot = 0; slot < cells.Length; slot++)
        {
            CellField.Cell c = cells[slot];
            if (c.alive == 0) continue;
            _spheres.Add(float4(c.position, c.radius));
            _sphereSlot.Add(slot);
        }
        new ObstacleGridJob
        {
            spheres = _spheres.AsArray(), head = _obsHead, next = _obsNext, sphere = _obsSphere,
        }.Run();
    }
}
