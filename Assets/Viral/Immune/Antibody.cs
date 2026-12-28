using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// One antibody (a Y: the arms grab). Ticked and drawn by ImmuneSystem (no Update of its own).
/// Drift along the signal field -> Patrol over a loud cell's activity -> Chase a virus it sees (StickChance)
/// -> Stuck in an AntibodyHold slot until the virus is gone or shakes it off.
/// Cost per tick: O(loud cells) + one organism-hash look every ~0.25 s + one cell-hash bucket.
/// </summary>
public class Antibody : MonoBehaviour, INetSync, INetParent
{
    public enum State { Drift, Patrol, Chase, Stuck }

    const float Speed = 4f, Acceleration = 6f;
    const float ChaseBoost = 3.5f, ChaseAcceleration = 25f; // chasing: 14 m/s, darting
    const float ChaseLead = 0.6f;     // s ahead (capped) it aims along the virus's motion
    const float DiveDistance = 5f;    // this close it stops keeping clear of cells and dives in
    const float PullFalloff = 40f, PullFull = 8f; // signal field fades past this; field strength that's flat out
    const float PatrolRange = 14f, PatrolHeight = 3f;
    const float SightRange = 14f, DriftSight = 0.35f; // patrolling; drifting sees only this share of it
    const float StickChance = 0.85f, IgnoreTime = 2f, StickDistance = 0.6f, LookInterval = 0.25f;
    const float SettleTime = 0.35f;   // climb from where it touched onto its slot
    const float Regrip = 0.25f;       // grip won back per second while not shaken
    const float FlingSpeed = 5f, ShakenIgnore = 3f;
    static readonly Vector2 GripHealth = new Vector2(2.5f, 6f); // seconds of full shaking it holds on through

    // Serialized so a mid-play script reload keeps them (the slot it held is re-claimed on the next Tick).
    [field: SerializeField, HideInInspector] public State Current { get; private set; }
    [field: SerializeField, HideInInspector] public Organism Prey { get; private set; }
    /// <summary>When ImmuneSystem last ticked it (it ticks far ones every few frames).</summary>
    public float LastTick { get; set; }
    /// <summary>Shader data: seed, agitation, grip (arms round the body), wrap (hinge to centre in antibody sizes).</summary>
    public Vector4 Wiggle => new Vector4(_seed, _agitation, _grip, _wrap);

    Vector3 _velocity, _preyLast, _preyVelocity; // chase: where the prey was, how it moves (smoothed)
    float _seed, _nextLook, _spin, _ignoredUntil, _agitation = 0.5f, _grip, _lastCarry = -1f;
    Organism _ignored;
    // Stuck: the slot it holds, where it climbed on from (hold frame), its grip.
    AntibodyHold _hold;
    int _slot = -1;
    Vector3 _fromLocal;
    Quaternion _fromRotation;
    float _settle, _health, _healthMax, _wrap;

    static readonly List<Organism> s_near = new List<Organism>(); // static-ok: scratch, cleared per use

    void Awake() => _seed = Random.value * 100f;

    /// <summary>Multiplayer: the host's antibodies are shown on clients (NetObject "Antibody"; NetMirror).</summary>
    public void Sync(NetSync s)
    {
        State state = Current;
        long preyUid = !s.Reading && Prey && (state == State.Stuck || state == State.Chase) ? NetIds.Of(Prey) : 0;
        s.Enum(ref state);
        s.Value(ref preyUid);
        s.Value(ref _slot);
        s.Value(ref _seed); s.Value(ref _agitation); s.Value(ref _grip); s.Value(ref _wrap);
        if (s.Reading)
        {
            Current = state;
            Transform pt = preyUid != 0 ? NetIds.Find(preyUid) : null;
            Organism nextPrey = pt ? pt.GetComponentInParent<Organism>() : null;
            if (state == State.Stuck && nextPrey)
                AttachMirrored(nextPrey, _slot);
            else
            {
                if (_hold != null) Unstick();
                Prey = nextPrey;
            }
        }
    }

    /// <summary>Stuck: posed on its virus (it rides its shown visual on every machine).</summary>
    public Transform NetParent => Current == State.Stuck && Prey ? Prey.Shown : null;
    void OnDisable() => Unstick();

    /// <summary>Moves it by velocity + the blood's flow since the last call: every frame on screen, apart from the
    /// LOD'd Tick (stepped with the tick, drifting ones juddered against the camera).</summary>
    public void Carry(float now)
    {
        float dt = _lastCarry < 0f ? 0f : Mathf.Min(now - _lastCarry, 0.25f);
        _lastCarry = now;
        if (dt <= 0f || Current == State.Stuck) return; // stuck: posed by Follow
        Vector3 step = (_velocity + Vessel.FlowAt(transform.position) + Vessel.CurrentAt(transform.position)) * dt; // small: rides the currents
        if (step.sqrMagnitude > 1e-10f) transform.position += step;
    }

    public void Tick(float dt, float now)
    {
        float agitation = Current switch { State.Patrol => 0.8f, State.Chase => 1.6f, State.Stuck => 1f, _ => 0.5f };
        _agitation = Mathf.MoveTowards(_agitation, agitation, dt * 1.5f);
        if (Current == State.Stuck)
        {
            _lastCarry = now; // posed by Follow meanwhile: shaken off, it swims on from here
            if (!Prey || !Prey.isActiveAndEnabled) { Unstick(); Current = State.Drift; }
            else if (_hold == null) Regrab(_health, _healthMax); // slot lost to a script reload: take one where it sits
            return;
        }
        _grip = Mathf.MoveTowards(_grip, 0f, dt * 4f);
        Vector3 pos = transform.position;
        if (now >= _nextLook)
        {
            _nextLook = now + LookInterval * Random.Range(0.7f, 1.3f); // staggered
            Look(pos, now);
        }
        Vector3 desire;
        float speed = Speed, accel = Acceleration;
        bool dive = false;
        if (Current == State.Chase && (!Prey || !Prey.isActiveAndEnabled || (Prey.transform.position - pos).magnitude > SightRange * 2f))
        {
            Current = State.Drift;
            Prey = null;
            desire = Vector3.zero;
        }
        else if (Current == State.Chase)
        {
            Vector3 at = Prey.transform.position, to = at - pos;
            float dist = to.magnitude;
            BodyHull hull = BodyHull.For(Prey);
            if ((pos - hull.Centre).magnitude <= hull.RadiusToward(pos) + StickDistance) { Stick(); return; }
            // Aim where it's going (a virus crawling kinematic on a cell has no Rigidbody velocity: measured).
            if (dt > 1e-4f) _preyVelocity = Vector3.Lerp(_preyVelocity, (at - _preyLast) / dt, 1f - Mathf.Exp(-6f * dt));
            _preyLast = at;
            speed *= ChaseBoost;
            desire = (to + _preyVelocity * Mathf.Min(ChaseLead, dist / speed)).normalized;
            accel = ChaseAcceleration;
            dive = dist < DiveDistance; // close: straight in, however near the cell (else it hovered over a crawler)
        }
        else desire = Wander(pos, now);
        if (!dive) desire += Avoid(pos);
        _velocity = Vector3.MoveTowards(_velocity, Vector3.ClampMagnitude(desire, 1f) * speed, accel * dt);
        Carry(now);

        // Tumble along, turning to face where it's going.
        _spin += dt * (Current == State.Chase ? 150f : 30f);
        Quaternion face = _velocity.sqrMagnitude > 1e-4f ? Quaternion.LookRotation(_velocity) : transform.rotation;
        transform.rotation = Quaternion.Slerp(transform.rotation, face * Quaternion.Euler(90f, _spin, 0f), dt * 3f);
    }

    // Drifting: wander, pulled toward loud cells (gravity: strength / (1 + (d/falloff)^2)). Near one's activity:
    // circle over it (the loudest in PatrolRange).
    Vector3 Wander(Vector3 pos, float now)
    {
        float t = now * 0.15f + _seed;
        Vector3 wander = new Vector3(Mathf.PerlinNoise(t, _seed) - 0.5f, Mathf.PerlinNoise(_seed, t) - 0.5f,
                                     Mathf.PerlinNoise(t + 31.7f, _seed + 7.1f) - 0.5f) * 2f;
        CellSignal patrol = null;
        Vector3 pull = Vector3.zero;
        foreach (CellSignal c in ImmuneSystem.Loud)
        {
            if (!c || c.Signal < ImmuneSystem.CallThreshold) continue;
            Vector3 to = c.Hotspot - pos;
            float d = to.magnitude, f = d / PullFalloff;
            if (d < PatrolRange && (!patrol || c.Signal > patrol.Signal)) patrol = c;
            if (d >= 1e-3f) pull += to / d * (c.Signal / (1f + f * f));
        }
        Current = patrol ? State.Patrol : State.Drift;
        if (patrol)
        {
            // Hover over the hotspot, swirling round it.
            Vector3 spot = patrol.Hotspot, up = (spot - patrol.Centre(out float _)).normalized;
            Vector3 to = spot + up * PatrolHeight - pos;
            return to.normalized * Mathf.Clamp01(to.magnitude / PatrolHeight) + Vector3.Cross(up, to).normalized * 0.5f + wander * 0.3f;
        }
        float strength = Mathf.Clamp01(pull.magnitude / PullFull);
        return (strength > 0f ? pull.normalized * strength : Vector3.zero) + wander * Mathf.Lerp(0.5f, 0.25f, strength);
    }

    // Looking round for a virus: patrolling, anything in sight; drifting, only what's right by it.
    void Look(Vector3 pos, float now)
    {
        if (Current == State.Chase) return;
        float range = Current == State.Patrol ? SightRange : SightRange * DriftSight;
        ImmuneSystem.Near(pos, range, s_near);
        Organism seen = null;
        float best = range * range;
        foreach (Organism o in s_near)
        {
            if (o == _ignored && now < _ignoredUntil) continue;
            float d = (o.transform.position - pos).sqrMagnitude;
            if (d < best) { best = d; seen = o; }
        }
        if (!seen) return;
        if (Random.value <= StickChance) Chase(seen);
        else Ignore(seen, now + IgnoreTime);
    }

    /// <summary>A schooling antibody (a swarm agent) that reached a virus becomes this one: its velocity (relative to the
    /// blood), straight into the chase.</summary>
    public void Recruited(Vector3 velocity, Organism prey)
    {
        _velocity = velocity;
        if (prey) Chase(prey);
    }

    void Chase(Organism o)
    {
        Current = State.Chase;
        Prey = o;
        _preyLast = o.transform.position;
        _preyVelocity = Vector3.zero;
    }

    // Keep out of the cells (their inner sphere; a little closer while chasing, to reach viruses on them).
    Vector3 Avoid(Vector3 pos)
    {
        Vector3 push = Vector3.zero;
        float margin = Current == State.Chase ? ImmuneSystem.CellMargin * 0.4f : ImmuneSystem.CellMargin;
        foreach (Vector4 c in ImmuneSystem.CellsAt(pos))
        {
            Vector3 away = pos - (Vector3)c;
            float d = away.magnitude;
            if (d >= c.w + margin || d < 1e-4f) continue;
            push += away / d * (2f * (1f - Mathf.Max(0f, d - c.w) / margin));
        }
        return push;
    }

    // Grab on: the free slot nearest where it touched. A creature covered all round is left alone for a while.
    void Stick()
    {
        AntibodyHold hold = AntibodyHold.For(Prey, ImmuneSystem.AntibodySize);
        int slot = hold.Claim(transform.position);
        if (slot < 0)
        {
            Ignore(Prey, Time.time + IgnoreTime);
            Current = State.Drift;
            Prey = null;
            return;
        }
        _hold = hold;
        _slot = slot;
        _fromLocal = hold.ToLocal(transform.position);
        _fromRotation = Quaternion.Inverse(hold.Frame.rotation) * transform.rotation;
        _settle = 0f;
        _wrap = hold.Wrap(slot);
        _healthMax = _health = Random.Range(GripHealth.x, GripHealth.y);
        Current = State.Stuck;
        _velocity = Vector3.zero;
    }

    /// <summary>Stuck: ride the creature (ImmuneSystem.LateUpdate, once it has moved), climb onto the slot, lose grip
    /// while shaken (held still it slowly takes hold again); flung off when the grip is gone.</summary>
    public void Follow(float dt)
    {
        if (_hold == null || !_hold.Frame) return;
        float shake = _hold.Shake;
        _health = shake > 0.02f ? _health - shake * dt : Mathf.Min(_healthMax, _health + Regrip * dt);
        if (_health <= 0f) { ShakeOff(); return; }

        // Loosening: arms open, it lifts off and rattles as the grip goes (so you can see it working).
        float hold = Mathf.Clamp01(_health / Mathf.Max(_healthMax, 1e-3f)), shaken = Mathf.Min(shake, 1f);
        _grip = Mathf.MoveTowards(_grip, Mathf.Lerp(0.35f, 1f, hold), dt * 4f);
        _agitation = Mathf.Max(_agitation, 1f + 1.5f * shaken);
        float lift = transform.lossyScale.x * (1f - hold) * (0.3f * Mathf.Min(shake * 2f, 1f) + 0.06f * shaken * Mathf.Sin(Time.time * 40f + _seed));
        _hold.Pose(_slot, lift, out Vector3 pos, out Quaternion rot);
        if (_settle < 1f)
        {
            // Climb from where it touched round to its slot (an arc round the centre, not through it).
            _settle = Mathf.Min(1f, _settle + dt / SettleTime);
            float k = _settle * _settle * (3f - 2f * _settle);
            pos = _hold.ToWorld(Vector3.Slerp(_fromLocal, _hold.SlotLocal(_slot, lift), k));
            rot = Quaternion.Slerp(_hold.Frame.rotation * _fromRotation, rot, k);
        }
        transform.SetPositionAndRotation(pos, rot);
    }

    /// <summary>Client mirror: rides its stuck slot directly on Prey.Shown in ImmuneSystem.LateUpdate.</summary>
    public void FollowMirrored(float dt)
    {
        if (Current != State.Stuck || !Prey || !Prey.isActiveAndEnabled) { Unstick(); return; }
        if (_hold == null || !_hold.Frame) AttachMirrored(Prey, _slot);
        if (_hold == null || !_hold.Frame) return;
        float shake = _hold.Shake, shaken = Mathf.Clamp01(shake);
        float lift = transform.lossyScale.x * Mathf.Max(0f, 1f - _grip) * (0.3f * Mathf.Min(shake * 2f, 1f) + 0.06f * shaken * Mathf.Sin(Time.time * 40f + _seed));
        _hold.Pose(_slot, lift, out Vector3 pos, out Quaternion rot);
        if (_settle < 1f)
        {
            _settle = Mathf.Min(1f, _settle + dt / SettleTime);
            float k = _settle * _settle * (3f - 2f * _settle);
            pos = _hold.ToWorld(Vector3.Slerp(_fromLocal, _hold.SlotLocal(_slot, lift), k));
            rot = Quaternion.Slerp(_hold.Frame.rotation * _fromRotation, rot, k);
        }
        transform.SetPositionAndRotation(pos, rot);
    }

    void AttachMirrored(Organism prey, int preferredSlot)
    {
        if (_hold != null && Prey == prey && _slot == preferredSlot && preferredSlot >= 0) return;
        if (_hold != null && Prey != prey) Unstick();
        Prey = prey;
        AntibodyHold hold = AntibodyHold.For(prey, ImmuneSystem.AntibodySize);
        int claimed = hold.ClaimExactOrNearest(preferredSlot, transform.position);
        if (claimed < 0) { _hold = null; _slot = -1; return; }
        if (_hold != null && _slot != claimed) _hold.Release(_slot);
        _hold = hold;
        _slot = claimed;
        if (_settle <= 0f)
        {
            if ((transform.position - hold.Frame.position).sqrMagnitude > 16f) _settle = 1f;
            else
            {
                _fromLocal = hold.ToLocal(transform.position);
                _fromRotation = Quaternion.Inverse(hold.Frame.rotation) * transform.rotation;
            }
        }
        _wrap = hold.Wrap(claimed);
    }

    // Grip gone: flung off the way the body was going; it leaves that creature be for a while.
    void ShakeOff()
    {
        Organism prey = Prey;
        Vector3 away = transform.position - (prey ? prey.transform.position : transform.position);
        away = away.sqrMagnitude > 1e-6f ? away.normalized : Random.onUnitSphere;
        Vector3 carried = _hold.Velocity;
        Unstick();
        Current = State.Drift;
        Prey = null;
        Ignore(prey, Time.time + ShakenIgnore);
        _velocity = carried + (away + Random.insideUnitSphere * 0.4f) * FlingSpeed;
        _agitation = 2f;
    }

    void Ignore(Organism o, float until)
    {
        _ignored = o;
        _ignoredUntil = until;
    }

    void Unstick()
    {
        _hold?.Release(_slot);
        _hold = null;
        _slot = -1; // _wrap stays: it unbends as the grip eases off
        _settle = 0f;
    }

    // Back onto the slot nearest where it sits, settled, keeping the grip it had.
    void Regrab(float health, float max)
    {
        Stick();
        if (Current != State.Stuck) return;
        _settle = 1f;
        _healthMax = Mathf.Max(max, 0.01f);
        _health = Mathf.Clamp(health, 0f, _healthMax);
    }

    // ---------------- saving (ImmuneSystem.Capture / Restore) ----------------

    [System.Serializable]
    public class Saved
    {
        public Vector3 position, velocity;
        public Quaternion rotation = Quaternion.identity;
        public State state;
        public string prey; // SaveRef of what it chases / holds
        public float seed, agitation, grip, wrap, health, healthMax;
    }

    public Saved Capture() => new Saved
    {
        position = transform.position, rotation = transform.rotation, velocity = _velocity, state = Current,
        prey = Current == State.Chase || Current == State.Stuck ? SaveRef.Of(Prey) : "",
        seed = _seed, agitation = _agitation, grip = _grip, wrap = _wrap, health = _health, healthMax = _healthMax,
    };

    /// <summary>Back as saved (once the creatures are back: its prey is looked up). A stuck one takes the slot
    /// nearest where it sat, settled, with the grip it had left.</summary>
    public void Restore(Saved s)
    {
        transform.SetPositionAndRotation(s.position, s.rotation);
        _velocity = s.velocity;
        _seed = s.seed;
        _agitation = s.agitation;
        _grip = s.grip;
        _wrap = s.wrap;
        Current = s.state == State.Patrol ? State.Patrol : State.Drift;
        Organism prey = SaveRef.Resolve<Organism>(s.prey);
        if (!prey || !prey.isActiveAndEnabled || (s.state != State.Chase && s.state != State.Stuck)) return;
        Prey = prey;
        if (s.state == State.Chase) Chase(prey);
        else Regrab(s.health, s.healthMax);
    }
}

/// <summary>
/// The antibody's shape, built once per detail level, shared by all. ~1.3 across, hinge at the origin, arms up (+y)
/// in the XY plane: arms = closed chain loops, stem = two twisted chains, a blob at the hinge; beaded, vertex-coloured
/// (blue, magenta folds, teal patches; alpha = fold occlusion). uv0 = (part: 0 hinge, 1 stem, 2 left arm, 3 right
/// arm; 0 hinge .. 1 tip) for Custom/Antibody's wiggle.
/// </summary>
public static class AntibodyMesh
{
    /// <summary>Arms lean this far off the stem's axis (Custom/Antibody's arm axes must match).</summary>
    public const float ArmAngle = 46f;

    /// <param name="detail">1 = close-up (~3k vertices, beads resolved), ~0.35 = far (~500).</param>
    public static Mesh Build(float detail)
    {
        var v = new List<Vector3>();
        var n = new List<Vector3>();
        var uv = new List<Vector2>();
        var tris = new List<int>();
        var spine = new List<Vector3>();
        var radius = new List<float>();
        int Sides(int k) => Mathf.Max(5, Mathf.RoundToInt(k * detail));
        int Rings(int k) => Mathf.Max(6, Mathf.RoundToInt(k * detail));
        void Tube(bool closed, int sides, Vector3 normal, float part, System.Func<Vector3, float> along) =>
            AddTube(v, n, uv, tris, spine, radius, closed, sides, normal, part, along);

        // Hinge: a lumpy ball (a tube with a round profile).
        for (int i = 0, hr = Rings(10); i <= hr; i++)
        {
            float y = Mathf.Lerp(-0.13f, 0.13f, i / (float)hr);
            spine.Add(new Vector3(0f, y, 0f));
            radius.Add(Mathf.Sqrt(Mathf.Max(1e-4f, 0.0169f - y * y)));
        }
        Tube(false, Sides(16), Vector3.right, 0f, _ => 0f);

        // Stem: two chains twisted round each other, rounded ends.
        for (int chain = 0, sr = Rings(30); chain < 2; chain++)
        {
            spine.Clear(); radius.Clear();
            for (int i = 0; i <= sr; i++)
            {
                float t = i / (float)sr, a = chain * Mathf.PI + t * Mathf.PI * 1.2f;
                spine.Add(new Vector3(Mathf.Cos(a) * 0.065f, Mathf.Lerp(-0.05f, -0.62f, t), Mathf.Sin(a) * 0.065f));
                float x = Mathf.Clamp01(Mathf.Min(t, 1f - t) / 0.12f); // ends rounded like a sphere
                radius.Add(Mathf.Lerp(0.085f, 0.075f, t) * Mathf.Max(0.15f, Mathf.Sqrt(1f - (1f - x) * (1f - x))));
            }
            Tube(false, Sides(12), Vector3.forward, 1f, p => Mathf.Clamp01(-p.y / 0.62f));
        }

        // Arms: a loop each, long along the arm, thicker toward the tip, the tips curled in a touch.
        for (int side = 0, ar = Rings(72); side < 2; side++)
        {
            float sign = side == 0 ? 1f : -1f; // left arm (part 2) leans -x
            Vector3 axis = Quaternion.Euler(0f, 0f, sign * ArmAngle) * Vector3.up, across = Vector3.Cross(Vector3.forward, axis);
            spine.Clear(); radius.Clear();
            for (int i = 0; i < ar; i++)
            {
                float a = i / (float)ar * Mathf.PI * 2f, s = Mathf.Sin(a);
                float along = 0.37f - Mathf.Cos(a) * 0.3f;                         // 0.07 .. 0.67 out from the hinge
                float wide = s * 0.1f + sign * 0.03f * s * s - sign * along * along * 0.25f; // outer chain bulges; tips curl in
                spine.Add(axis * along + across * wide);
                radius.Add(Mathf.Lerp(0.07f, 0.095f, Mathf.Clamp01(along / 0.67f)));
            }
            Tube(true, Sides(16), Vector3.forward, 2f + side, p => Mathf.Clamp01(Vector3.Dot(p, axis) / 0.67f));
        }

        // Beads (out where a bead sits, sunk in the folds; far meshes too coarse for them keep colours + broad lumps).
        bool beads = detail >= 0.7f;
        var colors = new Color[v.Count];
        Color blue = new Color(0.22f, 0.36f, 1f), fold = new Color(0.85f, 0.12f, 0.62f), teal = new Color(0.2f, 0.78f, 0.72f);
        for (int i = 0; i < v.Count; i++)
        {
            float bead = Beads(v[i]), patch = Mathf.PerlinNoise(v[i].x * 5f + 11.3f, v[i].y * 5f + v[i].z * 3f + 4.1f);
            v[i] += n[i] * ((beads ? (bead - 0.35f) * 0.035f : 0f) + (patch - 0.5f) * 0.02f);
            Color c = Color.Lerp(Color.Lerp(fold, blue, Mathf.SmoothStep(0.05f, 0.65f, bead)), teal, Mathf.SmoothStep(0.55f, 0.8f, patch) * 0.7f);
            c.a = Mathf.Lerp(0.45f, 1f, bead);
            colors[i] = c;
        }
        var mesh = new Mesh { name = "Antibody", hideFlags = HideFlags.DontSave };
        mesh.SetVertices(v);
        mesh.SetUVs(0, uv);
        mesh.SetColors(colors);
        mesh.SetTriangles(tris, 0);
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        mesh.UploadMeshData(false); // kept readable: Selectable fits its boxes to the far mesh
        return mesh;
    }

    // A tube swept along the spine (frames parallel-transported from 'normal'). Open tubes end in a pole vertex each;
    // closed ones wrap (planar loops with 'normal' off the plane wrap seamlessly).
    static void AddTube(List<Vector3> v, List<Vector3> n, List<Vector2> uv, List<int> tris, List<Vector3> spine, List<float> radius,
                        bool closed, int sides, Vector3 frame, float part, System.Func<Vector3, float> along)
    {
        int rings = spine.Count, start = v.Count;
        void Add(Vector3 p, Vector3 dir) { v.Add(p); n.Add(dir); uv.Add(new Vector2(part, along(p))); }
        for (int i = 0; i < rings; i++)
        {
            Vector3 prev = spine[closed ? (i - 1 + rings) % rings : Mathf.Max(i - 1, 0)];
            Vector3 next = spine[closed ? (i + 1) % rings : Mathf.Min(i + 1, rings - 1)];
            Vector3 tangent = (next - prev).normalized;
            frame = Vector3.ProjectOnPlane(frame, tangent).normalized;
            Vector3 bi = Vector3.Cross(tangent, frame);
            for (int j = 0; j < sides; j++)
            {
                float a = j / (float)sides * Mathf.PI * 2f;
                Vector3 dir = frame * Mathf.Cos(a) + bi * Mathf.Sin(a);
                Add(spine[i] + dir * radius[i], dir);
            }
        }
        for (int i = 0, segs = closed ? rings : rings - 1; i < segs; i++)
        {
            int r0 = start + i * sides, r1 = start + (i + 1) % rings * sides;
            for (int j = 0; j < sides; j++)
            {
                int j1 = (j + 1) % sides;
                tris.AddRange(new[] { r0 + j, r1 + j1, r1 + j, r0 + j, r0 + j1, r1 + j1 });
            }
        }
        if (closed) return;
        for (int end = 0; end < 2; end++)
        {
            int ring = end == 0 ? 0 : rings - 1, pole = v.Count, r = start + ring * sides;
            Vector3 out_ = (end == 0 ? spine[0] - spine[1] : spine[rings - 1] - spine[rings - 2]).normalized;
            Add(spine[ring] + out_ * radius[ring] * 0.6f, out_);
            for (int j = 0; j < sides; j++)
            {
                int j1 = (j + 1) % sides;
                if (end == 0) tris.AddRange(new[] { pole, r + j1, r + j });
                else tris.AddRange(new[] { pole, r + j, r + j1 });
            }
        }
    }

    // Worley bumps: one bead per cell of a jittered grid, 1 on top of a bead, 0 between them.
    static float Beads(Vector3 p)
    {
        const float cell = 0.06f, r = 0.05f;
        Vector3 q = p / cell;
        int cx = Mathf.FloorToInt(q.x), cy = Mathf.FloorToInt(q.y), cz = Mathf.FloorToInt(q.z);
        float best = 0f;
        for (int x = cx - 1; x <= cx + 1; x++)
        for (int y = cy - 1; y <= cy + 1; y++)
        for (int z = cz - 1; z <= cz + 1; z++)
        {
            var f = new Vector3(x + Hash(x, y, z, 1), y + Hash(x, y, z, 2), z + Hash(x, y, z, 3)) * cell;
            float size = r * (0.7f + 0.5f * Hash(x, y, z, 4));
            best = Mathf.Max(best, 1f - (p - f).sqrMagnitude / (size * size));
        }
        return Mathf.Clamp01(best);
    }

    static float Hash(int x, int y, int z, int k)
    {
        uint h = unchecked((uint)(x * 73856093) ^ (uint)(y * 19349663) ^ (uint)(z * 83492791) ^ (uint)k * 2654435761u);
        h ^= h >> 13; h *= 0x5bd1e995; h ^= h >> 15;
        return (h & 0xffffff) / 16777216f;
    }
}

/// <summary>
/// Where antibodies sit on one creature (made on the first stick), and how hard it's shaking them.
/// Slots: latitude rings round the drawn body (BodyHull) in its shown frame, top down to BottomCap off its underside;
/// arms along the ring, rings an antibody's width apart, slots an arm span apart, alternate rings staggered (no
/// overlaps); full -> the next shell out, up to Layers. Shake: the shown body's turn rate and acceleration past
/// thresholds, low-passed. Cost: layout once per creature; a claim walks the slots; per frame O(1) per creature.
/// </summary>
public class AntibodyHold
{
    const int Layers = 3;
    const float BottomCap = 55f; // no slots within this many degrees of straight down (the ground side)
    static readonly Vector2 ShakeTurn = new Vector2(300f, 1000f), ShakeJolt = new Vector2(30f, 120f); // start, full: deg/s, m/s^2

    struct Slot
    {
        public Vector3 dir;    // out from the centre, in the shown frame
        public Quaternion rot; // antibody pose in the shown frame: +y in, arms along the ring
        public float radius;   // hinge distance from the centre (world)
        public int layer;
        public bool taken;
    }

    readonly Organism _organism;
    readonly Slot[] _slots;
    readonly Vector3 _centre; // in the frame
    readonly float _size;
    Vector3 _lastPos;
    Quaternion _lastRot;
    float _turning, _accel; // low-passed
    bool _primed;

    /// <summary>Antibodies holding on.</summary>
    public int Count { get; private set; }
    /// <summary>How hard it's being shaken: 0 still .. ~1 thrashing (1.5 at most).</summary>
    public float Shake { get; private set; }
    /// <summary>Velocity of the body (world), for flinging off what lets go.</summary>
    public Vector3 Velocity { get; private set; }
    /// <summary>Frame the slots live in (rotation only; slots are in world units).</summary>
    public Transform Frame { get; private set; }

    static readonly Dictionary<Organism, AntibodyHold> s_all = new Dictionary<Organism, AntibodyHold>();
    static readonly List<Organism> s_drop = new List<Organism>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        s_all.Clear();
        s_drop.Clear();
    }

    public static int CountOn(Organism o) => o && s_all.TryGetValue(o, out AntibodyHold h) ? h.Count : 0;

    /// <summary>The hold on 'o', laid out for antibodies of world size 'size' the first time.</summary>
    public static AntibodyHold For(Organism o, float size)
    {
        if (!s_all.TryGetValue(o, out AntibodyHold h)) s_all[o] = h = new AntibodyHold(o, size);
        return h;
    }

    /// <summary>Once a frame, after creatures have moved (ImmuneSystem.LateUpdate). Drops empty holds.</summary>
    public static void UpdateAll(float dt)
    {
        s_drop.Clear();
        foreach (KeyValuePair<Organism, AntibodyHold> kv in s_all)
            if (!kv.Key || kv.Value.Count <= 0) s_drop.Add(kv.Key);
            else kv.Value.Measure(dt);
        foreach (Organism o in s_drop) s_all.Remove(o);
    }

    // Slots follow the drawn body (BodyHull), not a sphere: each hinge just off the farthest surface under the
    // antibody's footprint, rings stepped by the local radius.
    AntibodyHold(Organism o, float size)
    {
        _organism = o;
        _size = size;
        BodyHull hull = BodyHull.For(o);
        Frame = hull.Frame;
        Quaternion toFrame = Quaternion.Inverse(Frame.rotation);
        _centre = toFrame * (hull.Centre - Frame.position);
        Vector3 up = (toFrame * (o.up.sqrMagnitude > 0.5f ? o.up : Frame.up)).normalized;
        Vector3 e1 = Vector3.Cross(up, Mathf.Abs(up.y) < 0.9f ? Vector3.up : Vector3.right).normalized, e2 = Vector3.Cross(up, e1);
        float maxPolar = (180f - BottomCap) * Mathf.Deg2Rad, span = size * 1.5f; // arm tip to arm tip along the ring
        var slots = new List<Slot>();
        for (int layer = 0; layer < Layers; layer++)
        {
            float lift = size * (0.22f + 0.45f * layer); // hinge just off the shell below
            float polar = 0f;
            for (int ring = 0; polar <= maxPolar; ring++)
            {
                // The ring's mean hinge radius sets its slot count and the step to the next ring.
                float mean = 0f;
                for (int k = 0; k < 12; k++)
                {
                    float a = k * Mathf.PI * 2f / 12f;
                    mean += hull.Radius(up * Mathf.Cos(polar) + (e1 * Mathf.Cos(a) + e2 * Mathf.Sin(a)) * Mathf.Sin(polar));
                }
                mean = mean / 12f + lift;
                int count = ring == 0 ? 1 : Mathf.Max(1, Mathf.FloorToInt(2f * Mathf.PI * mean * Mathf.Sin(polar) / span));
                float stagger = (ring % 2) * 0.5f + layer * 0.25f;
                for (int k = 0; k < count; k++)
                {
                    float around = (k + stagger) / count * Mathf.PI * 2f;
                    Vector3 side = e1 * Mathf.Cos(around) + e2 * Mathf.Sin(around);
                    Vector3 dir = up * Mathf.Cos(polar) + side * Mathf.Sin(polar);
                    Vector3 along = ring == 0 ? side : Vector3.Cross(up, dir).normalized; // round the ring
                    slots.Add(new Slot
                    {
                        dir = dir, layer = layer,
                        rot = Quaternion.LookRotation(Vector3.Cross(along, -dir), -dir),
                        radius = hull.Radius(dir, size * 0.5f / Mathf.Max(mean, size)) + lift,
                    });
                }
                polar += size * 0.5f / mean; // an antibody's width between rings
            }
        }
        _slots = slots.ToArray();
    }

    Vector3 Centre => Frame.position + Frame.rotation * _centre;

    /// <summary>Claim the exact synced slot if valid and free (client mirror), else the nearest free slot.</summary>
    public int ClaimExactOrNearest(int preferredSlot, Vector3 from)
    {
        if (preferredSlot >= 0 && preferredSlot < _slots.Length && !_slots[preferredSlot].taken)
        {
            _slots[preferredSlot].taken = true;
            Count++;
            return preferredSlot;
        }
        return Claim(from);
    }

    /// <summary>Take the free slot nearest where an antibody touched (world), innermost shell first; -1 when full.</summary>
    public int Claim(Vector3 from)
    {
        Vector3 local = ToLocal(from);
        local = local.sqrMagnitude > 1e-8f ? local.normalized : Vector3.up;
        for (int layer = 0; layer < Layers; layer++)
        {
            int best = -1;
            float bestDot = -2f;
            for (int i = 0; i < _slots.Length; i++)
            {
                float d = Vector3.Dot(_slots[i].dir, local);
                if (_slots[i].layer == layer && !_slots[i].taken && d > bestDot) { bestDot = d; best = i; }
            }
            if (best < 0) continue;
            _slots[best].taken = true;
            Count++;
            return best;
        }
        return -1;
    }

    public void Release(int slot)
    {
        if (slot < 0 || slot >= _slots.Length || !_slots[slot].taken) return;
        _slots[slot].taken = false;
        Count--;
    }

    /// <summary>World pose of a slot, lifted 'lift' metres off it (loosening).</summary>
    public void Pose(int slot, float lift, out Vector3 position, out Quaternion rotation)
    {
        position = ToWorld(SlotLocal(slot, lift));
        rotation = Frame.rotation * _slots[slot].rot;
    }

    /// <summary>Hinge-to-centre distance in antibody sizes: what the shader wraps the antibody round.</summary>
    public float Wrap(int slot) => _slots[slot].radius / _size;
    public Vector3 ToLocal(Vector3 world) => Quaternion.Inverse(Frame.rotation) * (world - Centre);
    public Vector3 ToWorld(Vector3 local) => Centre + Frame.rotation * local;
    public Vector3 SlotLocal(int slot, float lift) => _slots[slot].dir * (_slots[slot].radius + lift);

    // Turn rate and acceleration of the shown body, each past its threshold as a share of its full value; low-passed
    // (~0.1 s) so jitter, a single footstep or one turned frame barely register: it takes sustained whipping about.
    void Measure(float dt)
    {
        if (!Frame) Frame = _organism.Shown;
        Vector3 pos = _organism.transform.position;
        Quaternion rot = Frame.rotation;
        if (!_primed || dt < 1e-5f || (pos - _lastPos).sqrMagnitude > 400f) // first frame, or a teleport
        {
            _primed = true;
            Velocity = Vector3.zero;
            Shake = _turning = _accel = 0f;
        }
        else
        {
            float k = 1f - Mathf.Exp(-10f * dt);
            _turning = Mathf.Lerp(_turning, Quaternion.Angle(_lastRot, rot) / dt, k);
            Vector3 v = Vector3.Lerp(Velocity, (pos - _lastPos) / dt, 1f - Mathf.Exp(-20f * dt));
            _accel = Mathf.Lerp(_accel, (v - Velocity).magnitude / dt, k);
            Velocity = v;
            float raw = Mathf.Min(1.5f, Excess(_turning, ShakeTurn) + Excess(_accel, ShakeJolt));
            Shake = Mathf.Lerp(Shake, raw, 1f - Mathf.Exp(-(raw > Shake ? 8f : 5f) * dt));
        }
        _lastPos = pos;
        _lastRot = rot;
    }

    static float Excess(float value, Vector2 range) => Mathf.Max(0f, value - range.x) / (range.y - range.x);
}
