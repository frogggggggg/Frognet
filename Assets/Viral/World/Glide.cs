using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Jobs;
using static Unity.Mathematics.math;

/// <summary>
/// A streamed cell moved by a formula, not physics (the user: cells on formulas, for multiplayer and prediction).
/// Its pose at any vessel clock time is closed form: the pose it had at its last push (t0, the world frame's angle
/// then), plus a glide through the blood from that push easing off (velocity v0, spin w0, each decaying at its drag),
/// turned round the loop with the blood at its depth (Vessel.AngularRate, minus the world frame's own turn). Every
/// machine computes the same pose from the same state; a push (a body hitting it, a rope, another cell crowding it)
/// re-bases the state at that clock time: applied late it still lands exactly where it would have. Kinematic: nothing
/// simulates it, so the physics scene holds only what's really moving (and PurrDiction's rollback never touches cells).
/// One Burst job poses every glide each frame. Cost: O(live glides) a frame (a few quaternion ops each), the host's
/// crowding pass O(glides) every 0.25 s through a hash. Notes: World/CLAUDE.md (Glide).
/// </summary>
[DisallowMultipleComponent]
public sealed class Glide : MonoBehaviour, INetSync
{
    // Tuning (the drags are GlideMath's).
    const float MaxPushSpeed = 6f, MaxSpin = 1.5f;   // m/s, rad/s a single push can add
    const float HitShare = 1f;                       // of a collision's impulse taken by the cell (1 = physical)
    const float CrowdEvery = 0.25f, CrowdReach = 0.8f, CrowdPush = 0.6f; // crowding: core radii overlap -> m/s per m
    const float ForceFlush = 0.1f;                   // s continuous forces (ropes) are gathered before a push

    /// <summary>A glide's formula state: what every machine shares (INetSync, records).</summary>
    public struct State
    {
        public float3 p0, v0, w0;     // pose at t0, glide velocity and spin then (world axes then, through the blood)
        public quaternion q0;
        public double t0, frame0;     // vessel clock and world frame angle at t0
        public float rate;            // turn rate round the loop at its depth (rad/s, Vessel.AngularRate)
    }

    [SerializeField, HideInInspector] State _state;  // serialized: a script reload keeps it
    [SerializeField, HideInInspector] float _mass = 1f, _core = 1f;
    [System.NonSerialized] double _lastPush = double.MinValue;
    [System.NonSerialized] Vector3 _force, _forceAt;  // gathered continuous force (ropes)
    [System.NonSerialized] float _forceTime;
    [System.NonSerialized] internal int index = -1;

    public State Formula => _state;
    public float Mass => _mass;
    /// <summary>Its rough body radius (crowding).</summary>
    public float Core => _core;

    // ---------------- registry + the pose job ----------------

    static readonly List<Glide> s_all = new List<Glide>();                 // static-ok: emptied in ResetStatics / OnDisable
    static TransformAccessArray s_transforms;                               // static-ok: disposed in ResetStatics / when empty
    static NativeList<State> s_states;                                      // static-ok: disposed in ResetStatics / when empty
    static GlideSystem s_system;                                            // static-ok: re-found in Ensure
    static readonly List<Glide> s_stepPosed = new List<Glide>();            // static-ok: cleared in RestoreStepPoses / ResetStatics
    static readonly HashSet<Glide> s_stepSet = new HashSet<Glide>();        // static-ok: cleared in RestoreStepPoses / ResetStatics
    static double s_stepClock = double.NaN;                                 // static-ok: reset in ResetStatics

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        s_all.Clear();
        s_stepPosed.Clear();
        s_stepSet.Clear();
        s_stepClock = double.NaN;
        DisposeNative();
        s_system = null;
    }

    static void DisposeNative()
    {
        if (s_transforms.isCreated) s_transforms.Dispose();
        if (s_states.IsCreated) s_states.Dispose();
    }

    public static IReadOnlyList<Glide> All => s_all;

    void OnEnable()
    {
        if (!s_transforms.isCreated) { s_transforms = new TransformAccessArray(1024); s_states = new NativeList<State>(1024, Allocator.Persistent); }
        index = s_all.Count;
        s_all.Add(this);
        s_transforms.Add(transform);
        s_states.Add(_state);
        GlideSystem.Ensure();
        if (TryGetComponent(out WorldEntity e)) e.Formula = true;
    }

    void OnDisable()
    {
        if (index < 0 || index >= s_all.Count || s_all[index] != this) { index = -1; return; }
        int last = s_all.Count - 1;
        s_all[index] = s_all[last];
        s_all[index].index = index;
        s_all.RemoveAt(last);
        s_transforms.RemoveAtSwapBack(index);
        s_states.RemoveAtSwapBack(index);
        index = -1;
        if (TryGetComponent(out WorldEntity e)) e.Formula = false;
        if (s_all.Count == 0) DisposeNative(); // a script reload must find nothing native left
    }

    /// <summary>Starts it on its formula from a pose and a velocity / spin relative to the blood (a spawn: its record;
    /// a load). The body goes kinematic: the formula moves it.</summary>
    public void Begin(Vector3 position, Quaternion rotation, Vector3 velocity, Vector3 spin)
    {
        if (TryGetComponent(out Rigidbody body))
        {
            _mass = Mathf.Max(body.mass, 1e-3f);
            body.isKinematic = true;
            body.interpolation = RigidbodyInterpolation.None;
        }
        _core = CoreRadius();
        Base(position, rotation, velocity, spin, Vessel.Clock);
        transform.SetPositionAndRotation(position, rotation);
    }

    // The body's rough radius: its mesh's mean extent, scaled.
    float CoreRadius()
    {
        Surface s = GetComponent<Surface>();
        Mesh m = s ? s.Mesh : null;
        Vector3 e = m ? Vector3.Scale(m.bounds.extents, transform.lossyScale) : transform.lossyScale * 0.5f;
        return Mathf.Max(0.1f, (e.x + e.y + e.z) / 3f);
    }

    void Base(Vector3 p, Quaternion q, Vector3 v, Vector3 w, double t)
    {
        Vessel vessel = Vessel.Active;
        _state = new State
        {
            p0 = p, q0 = q, v0 = v, w0 = w, t0 = t, frame0 = Vessel.FrameAngle,
            rate = vessel ? vessel.AngularRate(vessel.ToTube(p).r) : 0f,
        };
        if (index >= 0 && s_states.IsCreated && index < s_states.Length) s_states[index] = _state;
    }

    /// <summary>Pose, glide velocity and spin (relative to the blood) at clock time t.</summary>
    public void Evaluate(double t, out Vector3 position, out Quaternion rotation, out Vector3 velocity, out Vector3 spin)
    {
        Vessel v = Vessel.Active;
        float3 c = v ? (float3)v.Centre : 0f, axis = v ? (float3)v.Axis : float3(0f, 1f, 0f);
        GlideMath.Pose(_state, t, Vessel.FrameAngle, c, axis, out float3 p, out quaternion q, out float3 vel, out float3 w);
        position = p; rotation = q; velocity = vel; spin = w;
    }

    /// <summary>The cell's velocity at a world point now (the blood's + its glide + its spin): what ropes and riders
    /// read instead of a body's.</summary>
    public Vector3 VelocityAt(Vector3 point)
    {
        Evaluate(Vessel.Clock, out Vector3 p, out _, out Vector3 v, out Vector3 w);
        return Vessel.FlowAt(p) + v + Vector3.Cross(w, point - p);
    }

    /// <summary>An impulse (N s) at a world point, at clock time 'time' (default now): re-based there. Pushes older than
    /// the last one applied are dropped (a shared push coming back; the host's state corrects the rest).</summary>
    public void Push(Vector3 impulse, Vector3 at, double time = double.NaN)
    {
        if (double.IsNaN(time)) time = Vessel.Clock;
        if (time <= _lastPush) return;
        _lastPush = time;
        Evaluate(time, out Vector3 p, out Quaternion q, out Vector3 v, out Vector3 w);
        Vector3 dv = Vector3.ClampMagnitude(impulse / _mass, MaxPushSpeed);
        float inertia = 0.4f * _mass * _core * _core;
        Vector3 dw = Vector3.ClampMagnitude(Vector3.Cross(at - p, impulse) / Mathf.Max(inertia, 1e-3f), MaxSpin);
        Base(p, q, v + dv, w + dw, time);
    }

    /// <summary>A continuous force (N) at a point, each physics step (a rope): gathered and pushed every ForceFlush s.</summary>
    public void AddForce(Vector3 force, Vector3 at, float dt)
    {
        _force += force * dt;
        _forceAt = at;
        _forceTime += dt;
        if (_forceTime < ForceFlush) return;
        Shared(_force, _forceAt);
        _force = Vector3.zero;
        _forceTime = 0f;
    }

    /// <summary>A push from something this machine simulates: applied now and shared (WorldEvents: the host applies it
    /// too and its state reaches everyone).</summary>
    public void Shared(Vector3 impulse, Vector3 at)
    {
        double now = Vessel.Clock;
        Push(impulse, at, now);
        if (!TryGetComponent(out WorldEntity e) || e.uid == 0) return;
        WorldEvents.Share(new NetWorldEvent { kind = (byte)WorldEvents.Kind.Push, uid = e.uid, point = at, normal = impulse, time = now });
    }

    // A body this machine simulates hit it: its share of the impulse, into the cell from the contact.
    void OnCollisionEnter(Collision c)
    {
        Rigidbody other = c.rigidbody;
        if (!other || other.isKinematic || NetIds.Mirrored(other) || c.contactCount == 0) return;
        Vector3 at = c.GetContact(0).point;
        Vector3 into = transform.position - at;
        float j = c.impulse.magnitude * HitShare;
        if (j < 1e-3f || into.sqrMagnitude < 1e-6f) return;
        // A predicted player on a client: shown here at once only on live ticks, not shared: the host's own step of that
        // player makes the real push (its state reaches everyone).
        if (!NetIds.Authority)
        {
            if (other.TryGetComponent(out Organism o) && o.Driven && o.Live) Push(into.normalized * j, at);
            return;
        }
        Shared(into.normalized * j, at);
    }

    // ---------------- multiplayer: the host's formula state (NetMirror, when it changes) ----------------

    public void Sync(NetSync s)
    {
        State st = _state;
        s.Value(ref st.p0); s.Value(ref st.v0); s.Value(ref st.w0);
        Vector4 q = st.q0.value; s.Value(ref q); st.q0 = new quaternion(q);
        s.Value(ref st.t0); s.Value(ref st.frame0); s.Value(ref st.rate);
        if (!s.Reading) return;
        _state = st;
        _lastPush = st.t0;
        if (index >= 0 && s_states.IsCreated && index < s_states.Length) s_states[index] = _state;
    }

    /// <summary>Poses Glide cells near 'center' (plus 'extraSupport') at 'clock' for a predicted step/replay.
    /// Returns true if any cell transform moved (caller should SyncTransforms).</summary>
    public static bool PoseNearForStep(double clock, Vector3 center, float radius, Transform extraSupport)
    {
        Vessel v = Vessel.Active;
        if (!v || s_all.Count == 0) return false;
        float r2 = radius * radius;
        bool moved = false;
        bool clockChanged = s_stepClock != clock;
        if (clockChanged)
        {
            s_stepClock = clock;
            for (int i = 0; i < s_stepPosed.Count; i++)
            {
                Glide g = s_stepPosed[i];
                if (!g) continue;
                g.Evaluate(clock, out Vector3 p, out Quaternion q, out _, out _);
                g.transform.SetPositionAndRotation(p, q);
                moved = true;
            }
        }
        for (int i = 0; i < s_all.Count; i++)
        {
            Glide g = s_all[i];
            if (!g) continue;
            bool need = (extraSupport && g.transform == extraSupport) || (g.transform.position - center).sqrMagnitude <= r2;
            if (!need || !s_stepSet.Add(g)) continue;
            g.Evaluate(clock, out Vector3 p, out Quaternion q, out _, out _);
            g.transform.SetPositionAndRotation(p, q);
            s_stepPosed.Add(g);
            moved = true;
        }
        return moved;
    }

    /// <summary>Restores any cells posed during predicted steps/replays back to the render clock.</summary>
    public static void RestoreStepPoses()
    {
        s_stepClock = double.NaN;
        if (s_stepPosed.Count == 0) { s_stepSet.Clear(); return; }
        double clock = Vessel.Clock;
        for (int i = 0; i < s_stepPosed.Count; i++)
        {
            Glide g = s_stepPosed[i];
            if (!g) continue;
            g.Evaluate(clock, out Vector3 p, out Quaternion q, out _, out _);
            g.transform.SetPositionAndRotation(p, q);
        }
        s_stepPosed.Clear();
        s_stepSet.Clear();
    }

    /// <summary>Every glide to its pose now (GlideSystem, early each frame).</summary>
    internal static void PoseAll()
    {
        if (s_all.Count == 0 || !s_transforms.isCreated) return;
        Vessel v = Vessel.Active;
        if (!v) return;
        using var _ = PoseMarker.Auto();
        new GlideMath.PoseJob
        {
            states = s_states.AsArray(), now = Vessel.Clock, frame = Vessel.FrameAngle,
            centre = v.Centre, axis = v.Axis, camera = SimulationTicker.CameraPosition, frameIndex = Time.frameCount,
        }.Schedule(s_transforms).Complete();
    }

    static readonly Unity.Profiling.ProfilerMarker PoseMarker = new Unity.Profiling.ProfilerMarker("Glide.Pose"),
                                                    CrowdMarker = new Unity.Profiling.ProfilerMarker("Glide.Crowd");

    // ---------------- crowding (the host / single player) ----------------

    static readonly Dictionary<long, int> s_head = new Dictionary<long, int>(); // static-ok: scratch, cleared per pass
    static int[] s_next = new int[0];                                          // static-ok: scratch
    static Vector3[] s_pos = new Vector3[0];                                   // static-ok: scratch
    static float s_nextCrowd;                                                  // static-ok: timing only

    /// <summary>Cells whose cores overlap are pushed apart (gently): how formula cells still collide with each other.
    /// Only where the world is decided (NetIds.Authority); their new states reach clients through the mirror.</summary>
    internal static void Crowd()
    {
        if (!NetIds.Authority || Time.time < s_nextCrowd || s_all.Count < 2) return;
        s_nextCrowd = Time.time + CrowdEvery;
        using var _ = CrowdMarker.Auto();
        int n = s_all.Count;
        if (s_next.Length < n) { s_next = new int[n * 2]; s_pos = new Vector3[n * 2]; }
        float cell = 0f;
        for (int i = 0; i < n; i++) { s_pos[i] = s_all[i].transform.position; cell = Mathf.Max(cell, s_all[i]._core * 2f * CrowdReach); }
        if (cell <= 0f) return;
        s_head.Clear();
        for (int i = 0; i < n; i++)
        {
            long k = Key(s_pos[i], cell);
            s_next[i] = s_head.TryGetValue(k, out int h) ? h : -1;
            s_head[k] = i;
        }
        double now = Vessel.Clock;
        for (int i = 0; i < n; i++)
        {
            Glide a = s_all[i];
            Vector3 pa = s_pos[i];
            int cx = Mathf.FloorToInt(pa.x / cell), cy = Mathf.FloorToInt(pa.y / cell), cz = Mathf.FloorToInt(pa.z / cell);
            Vector3 push = Vector3.zero;
            for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            for (int dz = -1; dz <= 1; dz++)
            {
                if (!s_head.TryGetValue(Pack(cx + dx, cy + dy, cz + dz), out int j)) continue;
                for (; j >= 0; j = s_next[j])
                {
                    if (j == i) continue;
                    Vector3 d = pa - s_pos[j];
                    float reach = (a._core + s_all[j]._core) * CrowdReach, dist = d.magnitude;
                    if (dist >= reach || dist < 1e-4f) continue;
                    push += d / dist * ((reach - dist) * CrowdPush);
                }
            }
            if (push.sqrMagnitude > 1e-6f) a.Push(push * a._mass, pa, now); // its state syncs to clients (INetSync)
        }
    }

    static long Key(Vector3 p, float cell) => Pack(Mathf.FloorToInt(p.x / cell), Mathf.FloorToInt(p.y / cell), Mathf.FloorToInt(p.z / cell));
    static long Pack(int x, int y, int z) => ((long)(x & 0x1fffff) << 42) | ((long)(y & 0x1fffff) << 21) | (long)(z & 0x1fffff);
}

/// <summary>Glide's formula (C# and Burst share it).</summary>
public static class GlideMath
{
    internal const float Drag = 0.6f, SpinDrag = 0.8f;   // per second: a pushed cell's glide and spin ease off
    internal const float NearDistance = 120f;           // m: closer cells are posed every frame
    internal const int FarEvery = 4;

    // The formula and the job that applies it (no statics here: a Burst job must not pull in Glide's static constructor).

    internal static void Pose(in Glide.State s, double now, double frame, float3 centre, float3 axis,
                     out float3 p, out quaternion q, out float3 v, out float3 w)
    {
        float tau = (float)max(now - s.t0, 0.0);
        float decay = exp(-Drag * tau), spinDecay = exp(-SpinDrag * tau);
        float3 pos = s.p0 + s.v0 * ((1f - decay) / Drag);
        float wl = length(s.w0);
        quaternion rot = wl > 1e-6f ? mul(Unity.Mathematics.quaternion.AxisAngle(s.w0 / wl, wl * (1f - spinDecay) / SpinDrag), s.q0) : s.q0;
        float angle = (float)((s.rate * (now - s.t0) - (frame - s.frame0)) % (2.0 * PI_DBL));
        quaternion turn = Unity.Mathematics.quaternion.AxisAngle(axis, angle);
        p = centre + mul(turn, pos - centre);
        q = normalize(mul(turn, rot));
        v = mul(turn, s.v0 * decay);
        w = mul(turn, s.w0 * spinDecay);
    }

    [BurstCompile]
    internal struct PoseJob : IJobParallelForTransform
    {
        [ReadOnly] public NativeArray<Glide.State> states;
        public double now, frame;
        public float3 centre, axis, camera;
        public int frameIndex;

        public void Execute(int i, TransformAccess t)
        {
            Pose(states[i], now, frame, centre, axis, out float3 p, out quaternion q, out _, out _);
            // Far ones every FarEvery-th frame, staggered: each write is a collider sync for physics (~0.45 ms a frame
            // for ~720 cells written every frame); out there a quarter-frame step is a fraction of a pixel.
            if (distancesq(p, camera) > NearDistance * NearDistance && ((i + frameIndex) % FarEvery) != 0) return;
            t.SetPositionAndRotation(p, q);
        }
    }

}

/// <summary>Poses every Glide early each frame (after Vessel advances Clock, before creatures read the cells they stand on) and runs the crowding
/// pass. Made on demand.</summary>
[DefaultExecutionOrder(-35)]
public sealed class GlideSystem : MonoBehaviour
{
    static GlideSystem s_instance; // static-ok: re-found / remade in Ensure (a destroyed one reads null)

    internal static void Ensure()
    {
        if (s_instance) return;
        s_instance = FindAnyObjectByType<GlideSystem>();
        if (!s_instance && Application.isPlaying) s_instance = PlayObjects.Make("Glide System", HideFlags.DontSave).AddComponent<GlideSystem>();
    }

    void Update()
    {
        Glide.PoseAll();
        Glide.Crowd();
    }
}

/// <summary>
/// One way to push or pull any body (the user: systemized): a Glide (formula cell) takes it into its formula, a dynamic
/// body as physics. Ropes, bumps and anything new go through this, never AddForce on a body that may be a cell.
/// </summary>
public static class Bodies
{
    static Glide GlideOf(Rigidbody rb) => rb && rb.isKinematic && rb.TryGetComponent(out Glide g) ? g : null;

    /// <summary>Something pushes and pulls can move: a dynamic body or a formula cell.</summary>
    public static bool Movable(Rigidbody rb) => rb && (!rb.isKinematic || GlideOf(rb));

    /// <summary>An impulse (N s) at a point.</summary>
    public static void Impulse(Rigidbody rb, Vector3 impulse, Vector3 at)
    {
        if (!rb) return;
        Glide g = GlideOf(rb);
        if (g) { g.Shared(impulse, at); return; }
        if (rb.TryGetComponent(out ResourceChunk rc))
        {
            rc.Push(impulse);
            ForwardPush(rb, impulse, at);
            return;
        }
        if (!NetIds.Authority && ForwardPush(rb, impulse, at)) return;
        if (!rb.isKinematic) rb.AddForceAtPosition(impulse, at, ForceMode.Impulse);
    }

    /// <summary>A force (N) at a point for this physics step.</summary>
    public static void Force(Rigidbody rb, Vector3 force, Vector3 at)
    {
        if (!rb) return;
        Glide g = GlideOf(rb);
        if (g) g.AddForce(force, at, Time.fixedDeltaTime);
        else if (!rb.isKinematic) rb.AddForceAtPosition(force, at);
    }

    /// <summary>A velocity change: a formula cell takes it as a push, a predicted player as input (Organism.Tug: the
    /// host applies the same), a dynamic body as physics.</summary>
    public static void VelocityChange(Rigidbody rb, Vector3 dv)
    {
        if (!rb) return;
        Glide g = GlideOf(rb);
        if (g) { g.Shared(dv * g.Mass, rb.position); return; }
        if (rb.TryGetComponent(out ResourceChunk rc))
        {
            Vector3 impulse = dv * Mathf.Max(rb.mass, 0.01f);
            rc.Push(impulse);
            ForwardPush(rb, impulse, rb.position);
            return;
        }
        if (rb.TryGetComponent(out Organism o)) { o.Tug(dv); return; }
        if (!NetIds.Authority && ForwardPush(rb, dv * Mathf.Max(rb.mass, 0.01f), rb.position)) return;
        if (!rb.isKinematic) rb.AddForce(dv, ForceMode.VelocityChange);
    }

    static bool ForwardPush(Rigidbody rb, Vector3 impulse, Vector3 at)
    {
        if (!rb.TryGetComponent(out WorldEntity e) || e.uid == 0) return false;
        WorldEvents.Share(new NetWorldEvent { kind = (byte)WorldEvents.Kind.Push, uid = e.uid, point = at, normal = impulse, time = Vessel.Clock });
        return true;
    }

    /// <summary>The body's velocity at a world point (a formula cell's or vessel wall's from its formula).</summary>
    public static Vector3 VelocityAt(Rigidbody rb, Vector3 at)
    {
        if (!rb) return Vector3.zero;
        if (Vessel.Active && Vessel.Active.WallSurface && rb.transform == Vessel.Active.WallSurface.transform)
            return Vessel.Active.WallVelocityAt(at);
        Glide g = GlideOf(rb);
        if (g) return g.VelocityAt(at);
        return rb.isKinematic ? Vector3.zero : rb.GetPointVelocity(at);
    }
}
