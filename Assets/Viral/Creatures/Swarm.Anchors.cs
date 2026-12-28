using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using static Unity.Mathematics.math;

/// <summary>Whether an anchor moves itself (a school: wanders, answers alarms, hunts) or is pinned to a transform (the
/// player's followers; a squad's ordered target).</summary>
public enum AnchorMode : byte { Wander, Pinned }

/// <summary>An anchor's state as data: what's saved, streamed and (later) sent over the network. Frame-independent
/// (each player's world frame turns with the blood round them): wall-frame S, distance and angle from the centreline;
/// its swim velocity is through the blood.</summary>
[System.Serializable]
public struct AnchorState
{
    public double S, clock;   // wall-frame position along the loop (m); Vessel.Clock this state is for
    public float r, theta;    // from the centreline (m), round it (rad)
    public Vector3 swim;      // velocity through the blood (world axes at the time: a direction hint, eased on restore)
    public float spread;      // formation radius (m)
    public uint seed;
    public int kind, count;   // agent kind of its members, how many
}

// Anchors (the user: shoals mustn't "desync", and "make sure we're not building specifically for the shoals"): a group
// of agents' shared pose, the one thing about a group worth keeping identical for everyone. Members flock round their
// own slot in it locally (SchoolStep: free detail). Every group is one: id 0 = none (loners), id 1 = the player's
// followers (pinned to the player), schools and shoals (wandering anchors made by SchoolSpawn), command-mode squads
// (pinned to their ordered target). A wandering anchor steps here on the main thread each tick: a smooth wander field,
// (hunting kinds) the loudest call in reach or the player in sight, carried by the blood + currents; members read its
// pose and velocity (SteerJob). Streamed and saved as one record (AnchorState), never its thousands of members; a host
// would simulate anchors and send their states (dozens, a few bytes each). Cost: O(anchors) a tick on the main thread.
public partial class Swarm
{
    sealed class AnchorSlot
    {
        public AnchorMode mode;
        public int kind, count;
        public uint seed;
        public float3 pos, swim, vel;  // world now; swim through the blood; vel = swim + blood + currents
        public float spread, born;
        public Transform pin;          // Pinned: what it sits on (null: the player)
        public string spawnKey;        // the streamer record a school comes back from (its SchoolSpawn prefab)
        public AgentSquad squad;
        public bool mirror;            // another player's followers (Net): members kept at 'want' per kind, not commandable / saved
        public ulong want;             // mirror: members wanted per kind, 16 bits each
        public float heard;            // a client: when the host last sent this wandering anchor (unheard: it goes)
        public bool hostCount;         // a client: members kept at the host's count ('want'), like a mirror
    }

    const int AnchorFollowers = 1;                  // the player's followers' anchor (ids from 2 are made as needed)
    const float SlotGain = 0.8f;                    // /s a school member eases toward its slot in the anchor
    const float AnchorEmptyGrace = 2f;              // s an empty wandering anchor lingers (births land a tick later)
    const float AnchorWallMargin = 60f;             // m wandering anchors keep from the vessel wall

    readonly List<AnchorSlot> _anchors = new List<AnchorSlot>();
    readonly Stack<int> _freeAnchors = new Stack<int>();
    NativeArray<float4> _goals;      // per anchor: Pinned -> xyz its position, w 1; else 0 (Follow kinds' FlyStep / WalkStep)
    NativeArray<float4> _anchorPose; // per anchor: xyz position, w spread
    NativeArray<float4> _anchorVel;  // per anchor: xyz velocity (world, blood + currents + swim), w 1 = wandering
    NativeArray<float3> _groupMin, _groupMax; // per anchor: members' bounds and count (GroupJob, last tick)
    NativeArray<int> _groupCount;

    int AnchorCapacity => _goals.IsCreated ? _goals.Length : 0;

    // The fixed anchors (none, the followers') and per-anchor arrays: made with the rows.
    void EnsureAnchors()
    {
        if (_anchors.Count == 0)
        {
            _anchors.Add(null);                                                      // 0: none
            _anchors.Add(new AnchorSlot { mode = AnchorMode.Pinned, kind = -1 });   // 1: the player's followers
        }
        if (!_goals.IsCreated) GrowAnchorArrays(64);
    }

    void GrowAnchorArrays(int cap)
    {
        Grow(ref _goals, cap); Grow(ref _anchorPose, cap); Grow(ref _anchorVel, cap);
        Grow(ref _groupMin, cap); Grow(ref _groupMax, cap); Grow(ref _groupCount, cap);
    }

    void DisposeAnchors()
    {
        if (_goals.IsCreated) { _goals.Dispose(); _anchorPose.Dispose(); _anchorVel.Dispose(); }
        if (_groupMin.IsCreated) { _groupMin.Dispose(); _groupMax.Dispose(); _groupCount.Dispose(); }
        foreach (AnchorSlot a in _anchors) if (a != null && a.squad) Destroy(a.squad.gameObject);
        _anchors.Clear();
        _freeAnchors.Clear();
    }

    int NewAnchor(AnchorSlot a)
    {
        EnsureAnchors();
        a.born = a.heard = _time;
        int id;
        if (_freeAnchors.Count > 0) { id = _freeAnchors.Pop(); _anchors[id] = a; }
        else { id = _anchors.Count; _anchors.Add(a); }
        if (id >= AnchorCapacity)
        {
            _job.Complete(); // the arrays are the jobs' inputs (the tick lands as usual: its rows are kept)
            GrowAnchorArrays(max(AnchorCapacity * 2, id + 1));
        }
        return id;
    }

    void FreeAnchor(int id)
    {
        if (id <= AnchorFollowers || id >= _anchors.Count || _anchors[id] == null) return;
        if (_anchors[id].squad) Destroy(_anchors[id].squad.gameObject);
        _anchors[id] = null;
        _freeAnchors.Push(id);
    }

    // A school's spread for its count: members spacing apart in a ball, a little loose.
    float SchoolSpread(int kind, int count) =>
        (_kinds[kind].school.y > 0f ? _kinds[kind].school.y : 1.5f) * pow(max(count, 1), 1f / 3f) * 0.7f;

    /// <summary>A whole school of 'kind' (SchoolSpawn) on a new wandering anchor: 'count' members round 'centre' in its
    /// formation, heading one way at the kind's cruise (seeded: the same seed makes the same school). 'spawnKey' = the
    /// streamer record it goes back as. 'state' (restored from a record): its swim and count, else fresh.</summary>
    public static void AddSchool(int kind, Vector3 centre, Vector3 velocity, int count, float radius, uint seed,
                                 string spawnKey = null, AnchorState? state = null)
    {
        if (!I) Bootstrap();
        I.EnsureKinds();
        if (kind < 0 || kind >= I._kinds.Length) return;
        if (!I._pos.IsCreated) I.Allocate(1024);
        var rng = new Unity.Mathematics.Random(seed | 1u);
        float cruise = (I._schoolKinds >> kind & 1) != 0 ? I._kinds[kind].school.x : 4f;
        float3 swim = state.HasValue ? (float3)state.Value.swim : rng.NextFloat3Direction() * cruise;
        if (state.HasValue) count = state.Value.count;
        int id = I.NewAnchor(new AnchorSlot
        {
            mode = AnchorMode.Wander, kind = kind, seed = seed, pos = centre, swim = swim, vel = swim, count = count,
            spread = I.SchoolSpread(kind, count), spawnKey = spawnKey,
        });
        float r = max(radius, I._anchors[id].spread);
        for (int i = 0; i < count; i++)
        {
            float3 at = (float3)centre + rng.NextFloat3Direction() * (r * pow(rng.NextFloat(), 1f / 3f));
            I._births.Add(new Birth { kind = kind, group = id, position = at, velocity = (float3)velocity + swim, readyIn = InfectDelay });
        }
    }

    /// <summary>A school of 'kind' that flocks round 'pin' wherever it goes (the menu's backdrop): a pinned anchor, its
    /// 'count' members born round it. Returns the anchor id.</summary>
    public static int Flock(int kind, int count, Transform pin)
    {
        if (!I) Make();
        I.EnsureKinds();
        if (kind < 0 || kind >= I._kinds.Length || !pin) return 0;
        if (!I._pos.IsCreated) I.Allocate(1024);
        int id = I.NewAnchor(new AnchorSlot { mode = AnchorMode.Pinned, kind = kind, pin = pin, pos = pin.position, spread = I.SchoolSpread(kind, count) });
        var rng = new Unity.Mathematics.Random((uint)id * 7919u + 13u);
        for (int i = 0; i < count; i++)
        {
            float3 at = (float3)pin.position + rng.NextFloat3Direction() * (I._anchors[id].spread * pow(rng.NextFloat(), 1f / 3f));
            I._births.Add(new Birth { kind = kind, group = id, position = at, velocity = 0f, readyIn = InfectDelay });
        }
        return id;
    }

    /// <summary>Anchor 'id' (a squad) is pinned to 'goal' (null: back with the player). Command mode's orders.</summary>
    public static void Order(int id, Transform goal)
    {
        if (I && id > 0 && id < I._anchors.Count && I._anchors[id] != null && I._anchors[id].mode == AnchorMode.Pinned)
            I._anchors[id].pin = goal;
    }

    /// <summary>A wandering anchor's state as data (saves, streaming, the network).</summary>
    AnchorState StateOf(AnchorSlot a)
    {
        var s = new AnchorState { swim = a.swim, spread = a.spread, seed = a.seed, kind = a.kind, count = a.count, clock = Vessel.Clock };
        Vessel v = Vessel.Active;
        if (v)
        {
            Vessel.Tube t = v.ToTube(a.pos);
            s.S = t.S; s.r = t.r; s.theta = t.theta;
        }
        return s;
    }

    // Each tick before the jobs: wandering anchors step (main thread), the per-anchor arrays the jobs read are filled.
    void StepAnchors(float dt)
    {
        EnsureAnchors();
        var player = VirusMovement.Local;
        bool hasPlayer = Stir.Player(out Vector3 playerPos, out Vector3 playerVel);
        Vessel vessel = Vessel.Active;
        for (int id = 1; id < _anchors.Count; id++)
        {
            AnchorSlot a = _anchors[id];
            if (a == null) { _goals[id] = 0f; _anchorPose[id] = 0f; _anchorVel[id] = 0f; continue; }
            int measured = id < _groupCount.Length ? _groupCount[id] : 0;
            if (a.mode == AnchorMode.Pinned && a.mirror) // another player's group: round its body, or where it was sent
            {
                if (a.pin) a.pos = a.pin.position;
                _goals[id] = float4(a.pos, 1f);
                _anchorPose[id] = float4(a.pos, 0f);
                _anchorVel[id] = 0f;
                continue;
            }
            if (a.mode == AnchorMode.Pinned)
            {
                Transform pin = a.pin ? a.pin : player ? player.transform : null;
                if (!a.pin) a.pin = null; // a destroyed target: back to the player
                a.pos = pin ? (float3)pin.position : a.pos;
                _goals[id] = pin ? float4(a.pos, 1f) : 0f;
                _anchorPose[id] = float4(a.pos, 0f);
                _anchorVel[id] = 0f;
                continue;
            }
            // A client: the host's school it stopped hearing of (gone there, or out of its reach) goes, members and all.
            if (!NetIds.Authority && _time - a.heard > AnchorUnheard)
            {
                for (int i = 0; i < _n; i++) if (_alive[i] != 0 && _group[i] == id) _deaths.Add(i);
                FreeAnchor(id); _goals[id] = 0f; _anchorPose[id] = 0f; _anchorVel[id] = 0f;
                continue;
            }
            // Wandering: gone once empty (after its births had time to land).
            if (measured == 0 && _time - a.born > AnchorEmptyGrace) { FreeAnchor(id); _goals[id] = 0f; _anchorPose[id] = 0f; _anchorVel[id] = 0f; continue; }
            if (measured > 0) { a.count = measured; a.spread = SchoolSpread(a.kind, measured); }
            float4 kp = _kinds[a.kind].school;
            float cruise = max(kp.x, 0.1f);
            float3 want = WanderDir(a.pos, a.seed) * cruise;
            if ((_huntKinds >> a.kind & 1) != 0) want = AnchorHunt(a, want, cruise, hasPlayer, playerPos);
            a.swim += (want - a.swim) * saturate(SchoolTurn * dt);
            float3 flow = vessel ? (float3)(Vessel.FlowAt(a.pos) + Vessel.CurrentAt(a.pos)) : 0f;
            a.vel = a.swim + flow;
            a.pos += a.vel * dt;
            if (vessel) // kept clear of the wall (the flow's wall push is for things right at it)
            {
                Vessel.Tube t = vessel.ToTube(a.pos);
                float over = t.r - (vessel.RadiusAt(t.S) - AnchorWallMargin);
                if (over > 0f) { a.pos -= (float3)t.outward * over; a.swim -= (float3)t.outward * max(dot(a.swim, (float3)t.outward), 0f); }
            }
            _goals[id] = 0f;
            _anchorPose[id] = float4(a.pos, a.spread);
            _anchorVel[id] = float4(a.vel, 1f);
        }
    }

    // The slow field a wandering anchor follows: smooth in space (~1 / CurrentScale m) and time, its own phase by seed.
    float3 WanderDir(float3 p, uint seed)
    {
        float ph = (seed & 1023u) * 0.0061f;
        float3 q = p * CurrentScale + float3(0.013f, 0.011f, 0.017f) * _time + ph;
        float3 d = float3(sin(q.y) + sin(q.z * 0.7f + 1.3f), sin(q.z) + sin(q.x * 0.8f + 2.1f), sin(q.x) + sin(q.y * 0.6f + 0.4f));
        return normalizesafe(d, float3(0f, 0f, 1f));
    }

    // A hunting school's anchor: the player in sight -> after it; else the loudest call in reach, circling its hotspot.
    float3 AnchorHunt(AnchorSlot a, float3 want, float cruise, bool hasPlayer, Vector3 playerPos)
    {
        if (hasPlayer && distance(a.pos, (float3)playerPos) < HuntSight + a.spread)
            return normalizesafe((float3)playerPos - a.pos) * cruise * HuntSpeed;
        float best = 0f;
        float3 spot = 0f;
        foreach (CellSignal c in ImmuneSystem.Loud)
        {
            if (!c) continue;
            float3 at = c.Hotspot;
            float d = distance(a.pos, at);
            if (d > AlarmReach) continue;
            float f = d / AlarmFalloff, pull = c.Signal / (1f + f * f);
            if (pull > best) { best = pull; spot = at; }
        }
        if (best <= 0f) return want;
        float3 to = spot - a.pos;
        float dist = length(to);
        float3 inward = dist > 1e-3f ? to / dist : 0f;
        float3 go = dist > PatrolRadius * 1.5f ? inward
                  : normalizesafe(cross(inward, float3(0f, 1f, 0f)), float3(1f, 0f, 0f)) + inward * ((dist - PatrolRadius) / PatrolRadius);
        return lerp(want, normalizesafe(go) * cruise, saturate(best / AlarmFull) * 0.8f);
    }

    // Wandering anchors whose spot the streamer has unloaded, out of sight: back to it as one record (AnchorState),
    // their members gone. Members of a wandering anchor are never stashed one by one (SweepToStreamer).
    void StashAnchors(WorldStreamer streamer)
    {
        if (!NetIds.Authority) return; // a client's schools are the host's: they go when unheard, never into its records
        for (int id = AnchorFollowers + 1; id < _anchors.Count; id++)
        {
            AnchorSlot a = _anchors[id];
            if (a == null || a.mode != AnchorMode.Wander || string.IsNullOrEmpty(a.spawnKey)) continue;
            Vector3 p = a.pos;
            if (streamer.IsLoaded(p) || (p - SimulationTicker.CameraPosition).sqrMagnitude < SchoolKeep * SchoolKeep) continue;
            streamer.Stash(a.spawnKey, (int)a.seed, p, a.swim, AnchorStateKey, JsonUtility.ToJson(StateOf(a)));
            for (int i = 0; i < _n; i++) if (_alive[i] != 0 && _group[i] == id) _deaths.Add(i);
            FreeAnchor(id);
        }
    }

    /// <summary>The state key an anchor's record carries (WorldStreamer records: stateKeys / states).</summary>
    public const string AnchorStateKey = "Anchor";

    /// <summary>Every wandering anchor that came from a record, as (spawn key, seed, position, swim, state JSON): saves.</summary>
    public static void CaptureAnchors(System.Action<string, int, Vector3, Vector3, string> each)
    {
        if (!I) return;
        foreach (AnchorSlot a in I._anchors)
            if (a != null && a.mode == AnchorMode.Wander && !string.IsNullOrEmpty(a.spawnKey))
                each(a.spawnKey, (int)a.seed, a.pos, a.swim, JsonUtility.ToJson(I.StateOf(a)));
    }

    /// <summary>Every wandering anchor as a NetAnchor (the host sends them: NetSession).</summary>
    public static void WanderingAnchors(List<NetAnchor> into)
    {
        if (!I) return;
        foreach (AnchorSlot a in I._anchors)
        {
            if (a == null || a.mode != AnchorMode.Wander) continue;
            AnchorState s = I.StateOf(a);
            into.Add(new NetAnchor { seed = a.seed, S = s.S, r = s.r, theta = s.theta, swim = a.swim, count = a.count, clock = s.clock, kind = a.kind, spawnKey = a.spawnKey });
        }
    }

    /// <summary>A client (NetSession): the host's wandering anchor. The host's schools are the only ones (a client makes
    /// none from its records, SchoolSpawn): the local copy is pulled to it (snapped when far, eased when close) and takes
    /// its swim; none yet -> made here, members round it; one the host stops sending goes (StepAnchors).</summary>
    public static void ApplyAnchor(NetAnchor n)
    {
        Vessel v = Vessel.Active;
        if (!v) return;
        if (!I) Bootstrap();
        var state = new AnchorState { S = n.S, r = n.r, theta = n.theta, swim = n.swim, count = n.count, clock = n.clock, seed = n.seed, kind = n.kind };
        foreach (AnchorSlot a in I._anchors)
        {
            if (a == null || a.mode != AnchorMode.Wander || a.seed != n.seed) continue;
            float3 target = v.WallPoint(state.S, state.r, state.theta) + (Vector3)(a.vel * (float)(Vessel.Clock - state.clock));
            float off = distance(a.pos, target);
            a.pos = off > a.spread ? target : lerp(a.pos, target, 0.3f);
            a.swim = state.swim;
            a.heard = I._time;
            a.want = (ulong)Mathf.Clamp(n.count, 0, 0xffff) << (a.kind * 16); // members matched to the host's (MatchMirrors)
            a.mirror = false;
            a.hostCount = true;
            return;
        }
        if (n.count <= 0) return;
        Vector3 at = v.WallPoint(state.S, state.r, state.theta);
        AddSchool(n.kind, at, Vector3.zero, n.count, 0f, n.seed, n.spawnKey, state);
    }

    const float AnchorUnheard = 3f; // s a client keeps a host's wandering anchor it stopped hearing of

    // ---------------- followers across the network ----------------

    /// <summary>The local player's agents per kind (16 bits each, every group it owns), counted every 0.5 s in a session.</summary>
    public static ulong FollowerCounts => I ? I._followerCounts : 0;

    /// <summary>The local player's agent groups (its followers and every squad it commanded): id, members per kind, where
    /// they gather. Others show each as a mirror group there (MirrorGroup). Counts as of the last 0.5 s pass.</summary>
    public static NetGroup[] OwnGroups()
    {
        if (!I || I._anchors.Count == 0) return System.Array.Empty<NetGroup>();
        I._ownGroups.Clear();
        for (int id = AnchorFollowers; id < I._anchors.Count; id++)
        {
            AnchorSlot a = I._anchors[id];
            if (a == null || a.mode != AnchorMode.Pinned || a.mirror) continue;
            ulong counts = MembersOf(id);
            if (counts == 0) continue;
            I._ownGroups.Add(new NetGroup { id = id, counts = counts, at = a.pos, withPlayer = !a.pin });
        }
        return I._ownGroups.ToArray();
    }

    readonly List<NetGroup> _ownGroups = new List<NetGroup>();

    /// <summary>May a follower born at 'at' join this machine's player? Net sets it in a session: no when another player
    /// is nearer (that player's machine makes it, and it shows here as theirs). Null: always.</summary>
    public static System.Func<Vector3, bool> FollowerHere; // static-ok: reset in ResetStatics, set by NetSession

    /// <summary>One of another player's agent groups shown here: a pinned anchor round 'pin' (its body: the group is with
    /// it) or at 'at' (a commanded place), members kept at 'counts' per kind (16 bits each). 'id' = what it returned
    /// last time (0: make one). Returns the anchor id. (One count round the body for all of them: commanded agents
    /// stayed round the player here while they went elsewhere there, and vanished / reappeared as groups changed.)</summary>
    public static int MirrorGroup(int id, Transform pin, Vector3 at, ulong counts)
    {
        if (!I) { if (counts == 0) return 0; Bootstrap(); }
        I.EnsureKinds();
        if (!I._pos.IsCreated) I.Allocate(1024);
        AnchorSlot a = id > AnchorFollowers && id < I._anchors.Count ? I._anchors[id] : null;
        if (a == null || !a.mirror)
        {
            if (counts == 0) return 0;
            id = I.NewAnchor(a = new AnchorSlot { mode = AnchorMode.Pinned, kind = -1, mirror = true });
        }
        a.pin = pin;
        a.want = counts;
        a.pos = pin ? (float3)pin.position : (float3)at;
        return id;
    }

    /// <summary>A mirrored followers' anchor gone (the player left): its members die.</summary>
    public static void DropMirror(int id)
    {
        if (!I || id <= AnchorFollowers || id >= I._anchors.Count || I._anchors[id] == null || !I._anchors[id].mirror) return;
        I._job.Complete();
        for (int i = 0; i < I._n; i++) if (I._alive[i] != 0 && I._group[i] == id) I._deaths.Add(i);
        I.FreeAnchor(id);
    }

    ulong _followerCounts;
    float _nextCount;
    int[] _groupKinds = new int[0];

    /// <summary>Members of anchor 'id' per kind (16 bits each, last count): the audit.</summary>
    public static ulong MembersOf(int id)
    {
        if (!I || id <= 0 || (id + 1) * MaxKinds > I._groupKinds.Length) return 0;
        ulong c = 0;
        for (int k = 0; k < MaxKinds; k++) c |= (ulong)min(I._groupKinds[id * MaxKinds + k], 0xffff) << (k * 16);
        return c;
    }

    // Between ticks, every 0.5 s in a session: the local followers counted per kind, and each mirrored anchor's members
    // brought to what its player reports (born round the avatar, extras die). O(rows).
    void MatchMirrors()
    {
        if (FollowerHere == null || _time < _nextCount) return;
        _nextCount = _time + 0.5f;
        int na = _anchors.Count;
        if (_groupKinds.Length < na * MaxKinds) _groupKinds = new int[na * MaxKinds * 2];
        System.Array.Clear(_groupKinds, 0, _groupKinds.Length);
        for (int i = 0; i < _n; i++)
            if (_alive[i] != 0 && _group[i] < na) _groupKinds[_group[i] * MaxKinds + _kind[i]]++;
        _followerCounts = 0;
        for (int id = AnchorFollowers; id < na; id++)
        {
            AnchorSlot own = _anchors[id];
            if (own != null && own.mode == AnchorMode.Pinned && !own.mirror) _followerCounts += MembersOf(id); // every group of ours
        }
        for (int id = AnchorFollowers + 1; id < na; id++)
        {
            AnchorSlot a = _anchors[id];
            if (a == null || !(a.mirror || a.hostCount)) continue;
            Vector3 home = a.pin ? a.pin.position : (Vector3)a.pos;
            for (int k = 0; k < _kinds.Length; k++)
            {
                int want = (int)(a.want >> (k * 16) & 0xffff), have = _groupKinds[id * MaxKinds + k];
                for (int b = have; b < want && b < have + 256; b++) // born round its avatar, a few hundred a pass at most
                {
                    float3 at = (float3)home + (float3)UnityEngine.Random.insideUnitSphere * (a.mirror ? 6f : max(a.spread, 2f));
                    _births.Add(new Birth { kind = k, group = id, position = at, velocity = 0f, readyIn = InfectDelay });
                }
                for (int i = 0, extra = have - want; i < _n && extra > 0; i++)
                    if (_alive[i] != 0 && _group[i] == id && _kind[i] == k) { _deaths.Add(i); extra--; }
            }
        }
    }

    /// <summary>Live agents of each kind within 'range' of 'centre' (the audit), loners and school members alike.</summary>
    public static void CountNear(Vector3 centre, float range, int[] perKind)
    {
        System.Array.Clear(perKind, 0, perKind.Length);
        if (!I || !I._alive.IsCreated) return;
        I._job.Complete();
        float r2 = range * range;
        float3 c = centre;
        for (int i = 0; i < I._n; i++)
            if (I._alive[i] != 0 && I._kind[i] < perKind.Length && distancesq(I._pos[i], c) < r2) perKind[I._kind[i]]++;
    }

    /// <summary>The swarm's kinds' names (the audit), in kind order.</summary>
    public static string KindName(int kind) => I && I._kinds != null && kind >= 0 && kind < I._kinds.Length ? I._kinds[kind].key : null;

    // Is this agent shown for another player (their follower)?
    bool InMirror(int i)
    {
        int g = _group[i];
        return g > AnchorFollowers && g < _anchors.Count && _anchors[g] != null && _anchors[g].mirror;
    }

    // Is this agent a member of a wandering anchor (the anchor is its saved / streamed form, not the agent)?
    bool InWanderingAnchor(int i)
    {
        int g = _group[i];
        return g > AnchorFollowers && g < _anchors.Count && _anchors[g] != null && _anchors[g].mode == AnchorMode.Wander;
    }
}
