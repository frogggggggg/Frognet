using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// A white blood cell (a phagocyte, eats only pathogens): a walkable ball crawling like an amoeba, with one absorbing
/// spot at the tip of a sprung pseudopod (<see cref="Spot"/>); whatever the mouth touches is swallowed.
/// Patrol -> Examine a cell -> Hunt a sensed virus -> Grip (reeled in by forces, <see cref="Pull"/>; can tear free)
/// -> Engulf (merged into the body) -> Digest. Ticked and drawn by WhiteBloodCells; this keeps what the shader needs.
/// Moved kinematically and never turns (nothing standing on it spins); its MeshRenderer is never drawn.
/// Cost per think: an organism-hash query (ImmuneSystem.Near) + one overlap query.
/// </summary>
[RequireComponent(typeof(Rigidbody))]
public class WhiteBloodCell : MonoBehaviour, IWorldState, IBurstable, INetSync
{
    public enum State { Patrol, Examine, Hunt, Grip, Engulf, Digest }

    // Values from the WhiteBloodCell prefab.
    const float Speed = 2.5f, HuntSpeed = 4.5f, Acceleration = 2f;
    const float PatrolRange = 70f;  // looks this far for the next cell to examine
    const float Gap = 2f;           // kept between it and other cells
    const float ExamineMin = 4f, ExamineMax = 9f, SignalWeight = 0.15f; // a louder cell is a likelier pick
    const float SenseRange = 14f, AntibodyRange = 10f; // from its surface, + per antibody stuck on the virus
    const int AntibodyCap = 5;
    const float LoseTime = 3f, ThinkInterval = 0.15f;
    const float CommitTime = 1.5f;  // stays on a new prey this long before switching
    const float SwitchMargin = 0.35f; // ... and then only for one this much better (sense-range fractions)
    const float SharePenalty = 0.4f;  // per other cell already after a virus: a group spreads over a crowd
    const float MaxReach = 10f;     // farthest the pseudopod stretches past the surface
    const float SpotSpeed = 4f, ExtendSpeed = 5f;  // m/s: swing, stretch
    const float SpotSpring = 0.7f, SpotDamping = 0.5f; // Hz; under 1 overshoots (floppy)
    const float MouthSize = 0.28f;  // mouth radius in body radii (the shader draws it this size)
    const float TouchMargin = 0.5f; // swallowed within the mouth's width and this far (past its size) in front
    const float GripStrength = 130f, GripStiffness = 40f; // m/s² cap on top of the catch's own swimming; 1/s²
    const float ReelSpeed = 3f, BreakStretch = 4f, RegrabDelay = 1.2f; // a Burst can tear free, swimming can't
    const float GripTurn = 25f;     // degrees the catch can turn from how it was bitten (relative to the arm)
    const float SwallowTime = 2.2f, MergeSpring = 1.4f;
    const float GapeRange = 4f, WrapTime = 1.8f; // mouth gapes for a catch this close; skin creeps over it this long
    const float CoverSpring = 1.4f, CoverDamping = 0.35f; // Hz / damping ratio of the wrap's flop over the catch
    const float LipSpring = 2.2f, LipDamping = 0.3f, BiteSqueeze = 1.2f, GulpInterval = 0.9f, DigestTime = 4f;

    [field: SerializeField, HideInInspector] public State Current { get; private set; } // serialized: survives a script reload
    /// <summary>What it's hunting or swallowing. Setting it keeps the hunter counts (O(1) per query).</summary>
    public Organism Prey
    {
        get => _prey;
        private set { if (ReferenceEquals(_prey, value)) return; Claim(_prey, -1); _prey = value; Claim(value, 1); }
    }
    [SerializeField, HideInInspector] Organism _prey;
    /// <summary>While bursting (CellBurst), else 0: the entry point in body radii from the centre (world axes), start time.</summary>
    [field: SerializeField, HideInInspector] public Vector4 BurstState { get; private set; }
    public bool Bursting => BurstState.w > 0f;
    public float LastTick { get; set; } // when WhiteBloodCells last ticked it (far ones tick every few frames)
    public float Radius => transform.lossyScale.x * 0.5f; // the walkable mesh and collider are radius 0.5
    /// <summary>The absorbing spot (world): the pseudopod's tip.</summary>
    public Vector3 Spot => transform.position + _reachDir * (Radius + _reach);
    public float Stretch => _reach / Mathf.Max(Radius, 1e-3f); // the arm, in radii
    public float PreySize => _preySize;
    public float Tension => _tension; // how hard the arm pulls on its catch (0..1)

    /// <summary>Its shader instance (WhiteBloodCell.hlsl): reach = spot direction + stretch; motion = crawl velocity /
    /// HuntSpeed + seed; state = hunger, lip wrap (melts away over a merge's first quarter), mouth + prey radius; sway =
    /// spot velocity (the arm bows behind it) + tension; extra = LOD fade, gape, squeeze, wrap slot; merge = blob
    /// radius, its distance along the reach, neck softness, height squash; side = the reach frame's x axis (all
    /// lengths in body radii).</summary>
    public WhiteBloodCells.Instance Instance(float lodFade, int wrapSlot)
    {
        Vector3 p = transform.position;
        Quaternion q = transform.rotation;
        // The skin's coverage follows the creep over the catch (eased, monotonic): driven by the bouncy lip spring, the
        // latch kick and every gulp yanked it shut and open again (the skin teleported round the catch, glitchy). The
        // gulps still show, as squeezes (_clench).
        float coverage = Mathf.Clamp01(_cover);
        float R = Mathf.Max(Radius, 1e-3f), wrap = coverage * (Current == State.Engulf ? 1f - Mathf.SmoothStep(0f, 1f, _swallow / 0.25f) : 1f);
        return new WhiteBloodCells.Instance
        {
            positionRadius = new Vector4(p.x, p.y, p.z, Radius), rotation = new Vector4(q.x, q.y, q.z, q.w),
            reach = new Vector4(_reachDir.x, _reachDir.y, _reachDir.z, _reach / R),
            motion = new Vector4(_velocity.x / HuntSpeed, _velocity.y / HuntSpeed, _velocity.z / HuntSpeed, _seed),
            state = new Vector4(_hunger, wrap, MouthSize, _preySize / R), sway = new Vector4(_tipVel.x, _tipVel.y, _tipVel.z, _tension),
            extra = new Vector4(lodFade, _gape, _clench, wrapSlot), merge = _mergeShape, side = _side, burst = BurstState,
        };
    }

    Rigidbody _rb;
    Vector3 _velocity, _drift, _avoid, _bodyGoal;       // crawl; the flow it was carried by (on top)
    Vector3 _reachDir = Vector3.forward, _spin;          // arm direction and angular velocity (rad/s)
    Vector3 _tipVel, _lastTip;                           // spot velocity for the shader (radii/s)
    Vector3 _side = Vector3.right, _sideDir = Vector3.forward; // the reach frame's x axis, and the reach it was carried to
    [System.NonSerialized] float _cover, _coverVel; // the wrap's coverage on an underdamped spring (surges, overshoots, settles)
    float _reach, _reachVel, _seed, _hunger = 0.25f, _nextThink, _stateUntil, _lastSensed, _huntSince, _lastCarry = -1f;
    float _reel, _tension, _regrabAt, _wrapping;          // grip: reel length, pull, when it may grab again, skin over the catch
    float _gulp, _gulpVel, _gape, _clench, _clenchVel, _nextGulp; // bite: lip spring, gape, squeeze spring
    float _swallow, _preySize, _squash, _squashVel;      // merge; _squash: catch flattened (0 round, + flat, - tall)
    Vector4 _mergeShape;
    Vector3 _held, _heldVel;  // merging: the catch's offset from the centre and its velocity (cell's rotation frame)
    Vector3 _aimSlack;        // the mouth's offset from the catch's middle, eased away (it never jumps onto it)
    Quaternion _gripHold;     // the catch's rotation in the arm's frame when bitten (it's held that way)
    Transform _examined, _lastExamined;
    float _examinedRadius;
    bool _preyOnMe;

    static readonly Dictionary<Organism, int> s_hunters = new Dictionary<Organism, int>();
    static readonly Dictionary<Organism, float> s_size = new Dictionary<Organism, float>();
    static readonly List<(Object body, Vector3 push)> s_pushes = new List<(Object, Vector3)>();
    static readonly HashSet<Object> s_seen = new HashSet<Object>();
    static readonly List<Organism> s_near = new List<Organism>();
    static readonly Collider[] s_hits = new Collider[256]; // a concave cell is many pieces (Surface.Collider.cs)
    static readonly RaycastHit[] s_rayHits = new RaycastHit[64];

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        s_hunters.Clear();
        s_size.Clear();
        s_pushes.Clear();
        s_seen.Clear();
        s_near.Clear();
    }

    static void Claim(Organism o, int d)
    {
        if (ReferenceEquals(o, null)) return; // a destroyed one still counts down
        s_hunters.TryGetValue(o, out int n);
        if ((n += d) <= 0) s_hunters.Remove(o); else s_hunters[o] = n;
    }

    /// <summary>Drops a creature's cached size (it's destroyed).</summary>
    public static void Forget(Organism o) => s_size.Remove(o);

    // How far a creature's outside is from its middle (its colliders, else a guess).
    static float Size(Organism o)
    {
        if (s_size.TryGetValue(o, out float r)) return r;
        Collider c = o.GetComponentInChildren<Collider>();
        return s_size[o] = c ? Mathf.Max(c.bounds.extents.x, Mathf.Max(c.bounds.extents.y, c.bounds.extents.z)) : 0.8f;
    }

    void Awake()
    {
        _rb = GetComponent<Rigidbody>();
        _rb.isKinematic = true;
        _rb.useGravity = false;
        _rb.interpolation = RigidbodyInterpolation.None;
        if (TryGetComponent(out MeshRenderer r)) r.forceRenderingOff = true; // drawn by WhiteBloodCells
        if (TryGetComponent(out Surface s)) s.isCell = false; // walkable, but no signal and not a "Cell" target
        _seed = Random.value * 100f;
        _reachDir = _sideDir = Random.onUnitSphere;
        _side = Organism.AnyPerpendicular(_reachDir);
    }

    void Start()
    {
        if (!TryGetComponent(out Selectable _)) Selectable.Add(gameObject, Selectable.Category.Target, "White Cell", CommandBoard.Jobs.MoveTo); // Try*: no editor error object
        _bodyGoal = transform.position;
    }

    void OnEnable()
    {
        WhiteBloodCells.Register(this);
        if (_prey) Claim(_prey, 1); // back from a script reload (the counts are static); else it has none
    }

    void OnDisable()
    {
        WhiteBloodCells.Unregister(this);
        if (ScriptReload.Pending) return; // keeps its catch (WhiteBloodCells carries it over)
        if (Current == State.Engulf && Prey) WhiteBloodCells.Finish(this, Prey); // don't leave it half swallowed
        if (Current == State.Grip && Prey) WhiteBloodCells.Release(Prey);
        Prey = null;
    }

    // Streaming (WorldStreamer): the pose is all it keeps; it isn't streamed out while it holds something.
    string IWorldState.SaveState() => "";
    void IWorldState.LoadState(string state) { }
    bool IWorldState.Pinned => Current == State.Grip || Current == State.Engulf || Current == State.Digest || Bursting;

    void IBurstable.BurstShape(out Mesh mesh, out Matrix4x4 pose, out Material look, out float seed)
    {
        mesh = null; // a sphere of its radius (the arm isn't among the pieces)
        pose = Matrix4x4.TRS(transform.position, Quaternion.identity, Vector3.one * Radius);
        look = WhiteBloodCells.Look;
        seed = _seed; // Motion.w: its shader's BurstSwell seed
    }

    Vector3 IBurstable.BurstVelocity => _velocity + _drift;

    // Lets go of whatever it holds (a catch half swallowed bursts out with it) and stops acting.
    void IBurstable.Burst(Vector3 entry, float start)
    {
        if (Prey && WhiteBloodCells.Captured(Prey) && Current == State.Engulf) WhiteBloodCells.Free(Prey, Prey.transform.position);
        else if (Prey && WhiteBloodCells.Gripped(Prey)) WhiteBloodCells.Release(Prey);
        Prey = null;
        Current = State.Patrol;
        _mergeShape = Vector4.zero;
        Vector3 q = (entry - transform.position) / Mathf.Max(Radius, 1e-3f);
        BurstState = new Vector4(q.x, q.y, q.z, start);
    }

    /// <summary>Debug (ShotRequest "grab"): grab 'o' now, wherever it is, as if the mouth had just touched it.</summary>
    public void DebugGrab(Organism o)
    {
        if (!o) return;
        Vector3 to = o.transform.position - transform.position;
        if (to.sqrMagnitude > 1e-6f) _reachDir = to.normalized;
        _side = Organism.AnyPerpendicular(_reachDir);
        _regrabAt = 0f;
        if (!StartGrip(o, Time.time)) return;
        // Seat the mouth on the catch's near side, as a real grab has it (else the wrap formed round empty space).
        _reach = Mathf.Max(0f, to.magnitude - Radius - _preySize * 0.6f);
        _reachVel = 0f;
        _aimSlack = Vector3.zero;
    }

    /// <summary>Multiplayer: the host simulates white cells; a client shows the host's (NetMirror) from these.</summary>
    public void Sync(NetSync s)
    {
        State state = Current;
        Vector4 burst = BurstState;
        s.Enum(ref state);
        s.Value(ref burst);
        s.Value(ref _reachDir); s.Value(ref _reach); s.Value(ref _velocity); s.Value(ref _hunger); s.Value(ref _cover);
        s.Value(ref _preySize); s.Value(ref _tension); s.Value(ref _gape); s.Value(ref _clench); s.Value(ref _mergeShape);
        if (!s.Reading) return;
        Current = state;
        BurstState = burst;
    }

    /// <summary>A client showing the host's cell (NetIds.Mirrored): only the arm's derived look follows (side, spot speed).</summary>
    public void Shown(float dt) { if (dt > 0f) Track(Radius, dt); }

    public void Tick(float dt, float now)
    {
        if (Bursting) { _velocity = Vector3.MoveTowards(_velocity, Vector3.zero, Acceleration * dt); return; } // just drifts
        // The wrap's coverage chases its goal on an underdamped spring, every tick: it surges over a catch, overshoots a
        // little and settles (gulps kick it on); swallowed, it stays shut; let go, it peels back off. (Only stepped while
        // gripping, a released grip snapped to the lip spring's value: the skin twisted into ribbons.) 60 Hz sub-steps.
        {
            float goal = Current == State.Grip ? Mathf.SmoothStep(0f, 1f, _wrapping) : Current == State.Engulf ? 1f : 0f;
            int steps = Mathf.Max(1, Mathf.CeilToInt(dt * 60f));
            for (int i = 0; i < steps; i++) Spring.Step(ref _cover, ref _coverVel, goal, 2f * Mathf.PI * CoverSpring, CoverDamping, dt / steps);
            _cover = Mathf.Clamp(_cover, 0f, 1.08f);
            if (goal == 0f && _cover < 0.01f) _cover = _coverVel = 0f;
        }
        Vector3 c = transform.position;
        float R = Radius;
        if (now >= _nextThink)
        {
            _nextThink = now + ThinkInterval * Random.Range(0.8f, 1.2f); // staggered
            Think(c, R, now);
        }

        // Holding something: the body moves first, so the arm is aimed from where it's drawn this frame (else the
        // mouth and the merging blob trail the catch by the body's velocity x dt).
        if (Current == State.Engulf || Current == State.Grip)
        {
            bool engulfing = Current == State.Engulf;
            Crawl(c, c, 0f, dt);
            if (engulfing) Engulfing(transform.position, R, dt);
            else Gripping(transform.position, R, dt, now);
            Track(R, dt);
            if (Current == State.Grip) Held(now);
            // The lips follow the creeping wrap (eased, so it starts and ends softly); swallowing: shut.
            Bite(engulfing || Current == State.Engulf ? 1f : Current == State.Grip ? 0.8f * Mathf.SmoothStep(0f, 1f, _wrapping) : 0f, 0f, dt);
            return;
        }
        Vector3 spotGoal;
        float crawl = Speed, hunger, gape = 0f;
        if (Current == State.Hunt && (!Prey || !Prey.isActiveAndEnabled || WhiteBloodCells.Gripped(Prey)))
        {
            Current = State.Patrol; // gone, or another cell has it (can't be grabbed twice): look again next think
            Prey = null;
        }
        switch (Current)
        {
            case State.Hunt:
                spotGoal = Prey.transform.position;
                crawl = HuntSpeed;
                hunger = 1f;
                _preySize = Size(Prey);
                // Gapes open as the catch comes close: the lips peel back, ready to snap.
                gape = Mathf.Clamp01(1f - ((spotGoal - Spot).magnitude - _preySize - MouthSize * R) / GapeRange);
                if (Touching(Prey) && StartGrip(Prey, now)) return;
                break;
            case State.Examine: spotGoal = Probe(c, now); hunger = 0.55f; crawl = Speed * 0.4f; break;
            case State.Digest: spotGoal = c + Lead(now) * R; hunger = 0.05f; crawl = Speed * 0.5f; break;
            default: spotGoal = c + Lead(now) * (R + 0.4f); hunger = 0.25f; break; // patrol
        }
        _hunger = Mathf.MoveTowards(_hunger, hunger, dt * 1.5f);
        _tension = Mathf.MoveTowards(_tension, 0f, dt * 2f);
        Bite(0f, gape, dt);
        Crawl(c, _bodyGoal, crawl, dt);
        MoveSpot(transform.position, R, spotGoal, dt);
        Track(R, dt);
    }

    // ---------------- deciding (every ThinkInterval) ----------------

    void Think(Vector3 c, float R, float now)
    {
        Avoidance(c, R);
        if (Current == State.Engulf || Current == State.Grip) return;
        if (Current == State.Digest)
        {
            if (now >= _stateUntil) { Current = State.Patrol; _examined = null; }
            return;
        }

        // Anything the mouth touches is swallowed, prey or not.
        ImmuneSystem.Near(Spot, MouthSize * R + TouchMargin + 3f, s_near);
        foreach (Organism o in s_near)
            if (Touching(o) && StartGrip(o, now)) return;
        Sense(c, R, now);
        if (Current == State.Hunt) { HuntGoal(c, R); return; }
        if (Current == State.Examine)
        {
            if (now >= _stateUntil || !_examined) { Current = State.Patrol; _lastExamined = _examined; _examined = null; }
            return;
        }

        // Patrol: head for a cell to examine; close enough, start.
        if (!_examined) PickCell(c);
        if (!_examined) { _bodyGoal = c + Lead(now) * 5f; return; }
        Vector3 cc = CellCentre(_examined, out _examinedRadius), away = c - cc;
        away = away.sqrMagnitude > 1e-4f ? away.normalized : Random.onUnitSphere;
        _bodyGoal = cc + away * (_examinedRadius + R + Gap);
        if ((c - _bodyGoal).magnitude < R * 0.5f + Gap)
        {
            Current = State.Examine;
            _stateUntil = now + Random.Range(ExamineMin, ExamineMax);
        }
    }

    // The nearest virus it can sense (much further with antibodies on it), fewer other cells after it the better.
    // It commits: the prey is kept for CommitTime, then only given up for one SwitchMargin better (or one touching it),
    // so a crowd doesn't make it flip between targets (and swing the arm back and forth) every think.
    void Sense(Vector3 c, float R, float now)
    {
        ImmuneSystem.Near(c, R + SenseRange + AntibodyRange * AntibodyCap, s_near);
        Organism best = null;
        float bestScore = float.MaxValue, preyScore = float.MaxValue;
        bool hunting = Current == State.Hunt && Prey;
        foreach (Organism o in s_near)
        {
            if (WhiteBloodCells.Gripped(o)) continue; // another cell has it
            float d = (o.transform.position - c).magnitude - R;
            float range = SenseRange + AntibodyRange * Mathf.Min(AntibodyHold.CountOn(o), AntibodyCap);
            bool touching = o.OnSurface && o.Surface == transform, mine = hunting && o == Prey;
            if (d > range && !touching) continue;
            s_hunters.TryGetValue(o, out int hunters);
            float score = touching ? -1f : d / range + SharePenalty * (hunters - (mine ? 1 : 0));
            if (mine) preyScore = score;
            else if (score < bestScore) { bestScore = score; best = o; }
        }
        if (preyScore < float.MaxValue)
        {
            bool overridden = bestScore <= -1f && preyScore > -1f; // one crawling on it beats one that isn't
            if (!best || !overridden && (now - _huntSince < CommitTime || bestScore > preyScore - SwitchMargin)) best = Prey;
        }
        if (best)
        {
            _lastSensed = now;
            if (Current == State.Hunt && best == Prey) return;
            Prey = best;
            Current = State.Hunt;
            _huntSince = now;
            WhiteBloodCells.RaiseNoticed(this, best); // a new hunt, or it turned on someone else
        }
        else if (Current == State.Hunt && now - _lastSensed > LoseTime)
        {
            Current = State.Patrol;
            Prey = null;
        }
    }

    // Where the body goes while hunting: close enough for the arm to reach, over the prey's surface if it stands on
    // one (so it comes round a cell instead of reaching through it).
    void HuntGoal(Vector3 c, float R)
    {
        Vector3 p = Prey.transform.position, to = p - c;
        _preyOnMe = Prey.OnSurface && Prey.Surface == transform;
        float hold = R + MaxReach * 0.4f;
        _bodyGoal = _preyOnMe ? c : Prey.OnSurface ? p + Prey.SurfaceNormal * hold : to.magnitude > 1e-3f ? p - to.normalized * hold : c;
    }

    // A cell nearby to examine, likelier the louder it is; not the one just examined (reservoir pick).
    void PickCell(Vector3 c)
    {
        int n = Physics.OverlapSphereNonAlloc(c, PatrolRange, s_hits, ~0, QueryTriggerInteraction.Ignore);
        float total = 0f;
        _examined = null;
        s_seen.Clear();
        for (int i = 0; i < n; i++)
        {
            Surface s = s_hits[i].GetComponentInParent<Surface>();
            if (!s || !s.isCell || s.transform == transform || s.transform == _lastExamined || !s_seen.Add(s)) continue;
            CellSignal signal = CellSignal.For(s.transform);
            float weight = 1f + (signal ? signal.Signal * SignalWeight : 0f);
            total += weight;
            if (Random.value * total <= weight) _examined = s.transform;
        }
    }

    // Other colliders it's closing on (cells, rocks; not creatures): pushed off softly, one push per body (its nearest
    // collider), so a cell made of pieces isn't pushed off many times over.
    void Avoidance(Vector3 c, float R)
    {
        const float Reach = Gap + 3f;
        int n = Physics.OverlapSphereNonAlloc(c, R + Reach, s_hits, ~0, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < n; i++)
        {
            Collider col = s_hits[i];
            if (col.transform.IsChildOf(transform)) continue;
            Rigidbody body = col.attachedRigidbody;
            if (body && body.TryGetComponent(out Organism _)) continue;
            // ClosestPoint only takes primitives and convex meshes; a concave mesh uses its bounds.
            Vector3 away = c - (col is MeshCollider mc && !mc.convex ? col.bounds.ClosestPoint(c) : col.ClosestPoint(c));
            float d = away.magnitude;
            if (d < 1e-3f) { away = c - col.bounds.center; d = Mathf.Max(away.magnitude, 1e-3f); }
            if (d - R >= Reach) continue;
            Vector3 push = away / d * (1.5f * (1f - Mathf.Clamp01((d - R) / Reach)));
            Object key = body ? body : col;
            int j = s_pushes.Count - 1;
            while (j >= 0 && s_pushes[j].body != key) j--;
            if (j < 0) s_pushes.Add((key, push));
            else if (push.sqrMagnitude > s_pushes[j].push.sqrMagnitude) s_pushes[j] = (key, push);
        }
        _avoid = Vector3.zero;
        foreach (var p in s_pushes) _avoid += p.push;
        s_pushes.Clear();
    }

    // ---------------- moving ----------------

    // Amoeboid crawl: surges forward and eases, steering round other cells.
    void Crawl(Vector3 c, Vector3 goal, float top, float dt)
    {
        Vector3 to = goal - c;
        float d = to.magnitude, pulse = Mathf.Sin(Time.time * 1.7f + _seed);
        Vector3 desire = Vector3.ClampMagnitude((d > 1e-3f ? to / d * Mathf.Clamp01(d / Mathf.Max(Radius, 1f)) : Vector3.zero) + _avoid, 1f);
        _velocity = Vector3.MoveTowards(_velocity, desire * top * (0.55f + 0.45f * pulse * pulse), Acceleration * dt);
        Carry(Time.time);
    }

    /// <summary>Moves the body by its crawl + the blood's flow since the last call. Every frame on screen, apart from
    /// the LOD'd Tick (stepped with the tick, drifting ones juddered against the camera).</summary>
    public void Carry(float now)
    {
        float dt = _lastCarry < 0f ? 0f : Mathf.Min(now - _lastCarry, 0.25f);
        _lastCarry = now;
        Vector3 c = transform.position;
        _drift = Vessel.FlowAt(c); // crawls through the blood, carried by it
        Vector3 step = _velocity + _drift;
        if (dt > 0f && step.sqrMagnitude >= 1e-8f) transform.position = c + step * dt;
    }

    // The spot swings toward its goal and the arm stretches to reach it, each a damped spring capped at SpotSpeed /
    // ExtendSpeed, sub-stepped at 30 Hz (far cells tick with long dts). It pulls the arm in to swing round far.
    void MoveSpot(Vector3 c, float R, Vector3 goal, float dt)
    {
        Vector3 to = goal - c;
        float d = to.magnitude;
        if (d < 1e-3f) return;
        Vector3 dir = to / d;
        float want = Mathf.Clamp(d - R, 0f, MaxReach) * (1f - Mathf.InverseLerp(12f, 40f, Vector3.Angle(_reachDir, dir)));
        if (Current == State.Hunt && !_preyOnMe && Blocked(c, R)) want = Mathf.Min(want, _reach); // don't push through a cell
        int steps = Mathf.Max(1, Mathf.CeilToInt(dt * 30f));
        float h = dt / steps, w = 2f * Mathf.PI * SpotSpring;
        for (int i = 0; i < steps; i++)
        {
            // Swing: an angular spring toward the goal's direction, with no twist about the arm itself.
            Vector3 axis = Vector3.Cross(_reachDir, dir);
            float sin = axis.magnitude, theta = Mathf.Atan2(sin, Vector3.Dot(_reachDir, dir));
            if (sin > 1e-5f) axis /= sin;
            else axis = theta > 1f ? (_spin.sqrMagnitude > 1e-8f ? _spin.normalized : Organism.AnyPerpendicular(_reachDir)) : Vector3.zero;
            _spin += (axis * (w * w * theta) - _spin * (2f * SpotDamping * w)) * h;
            _spin = Vector3.ClampMagnitude(_spin - _reachDir * Vector3.Dot(_spin, _reachDir), SpotSpeed / (R + _reach));
            float turn = _spin.magnitude * h;
            if (turn > 1e-6f) _reachDir = (Quaternion.AngleAxis(turn * Mathf.Rad2Deg, _spin) * _reachDir).normalized;
            // Stretch: a slightly stiffer spring on the length.
            Spring.Step(ref _reach, ref _reachVel, want, w * 1.4f, SpotDamping, h, ExtendSpeed);
            if (_reach < 0f) { _reach = 0f; _reachVel = Mathf.Max(_reachVel, 0f); }
        }
    }

    // The lips fly toward 'wrap' and bounce back off 1 (shut on the catch); the squeeze jiggles back to 0 after each
    // kick; gape eases. Sub-stepped at 60 Hz.
    void Bite(float wrap, float gape, float dt)
    {
        _gape = Mathf.MoveTowards(_gape, gape, dt * (gape > _gape ? 2.5f : 6f));
        int steps = Mathf.Max(1, Mathf.CeilToInt(dt * 60f));
        float h = dt / steps, w = 2f * Mathf.PI * LipSpring;
        for (int i = 0; i < steps; i++)
        {
            Spring.Step(ref _gulp, ref _gulpVel, wrap, w, LipDamping, h);
            if (_gulp > 1f) { _gulp = 1f; _gulpVel = -Mathf.Abs(_gulpVel) * 0.35f; } // lips meet: bounce
            if (_gulp < 0f) { _gulp = 0f; _gulpVel = Mathf.Max(_gulpVel, 0f); }
            Spring.Step(ref _clench, ref _clenchVel, 0f, w * 1.6f, LipDamping, h);
        }
    }

    // Spot velocity for the shader, eased so a jerk doesn't snap it; and the reach frame's side carried along with the
    // arm by the smallest turn (parallel transport): from a fixed body axis it flipped and every arm feature jumped.
    void Track(float R, float dt)
    {
        _side = Quaternion.FromToRotation(_sideDir, _reachDir) * _side;
        _side -= _reachDir * Vector3.Dot(_side, _reachDir);
        _side = _side.sqrMagnitude > 1e-8f ? _side.normalized : Organism.AnyPerpendicular(_reachDir);
        _sideDir = _reachDir;
        Vector3 tip = _reachDir * (R + _reach);
        if (dt > 1e-5f)
            _tipVel = Vector3.Lerp(_tipVel, Vector3.ClampMagnitude((tip - _lastTip) / (dt * Mathf.Max(R, 1e-3f)), 3f), 1f - Mathf.Exp(-8f * dt));
        _lastTip = tip;
    }

    // The arm's frame (forward along the reach, up = the carried side): what a catch's hold turns with.
    Quaternion ArmFrame => Quaternion.LookRotation(_reachDir, _side);

    // The mouth on the catch: aimed at its middle plus a slack that eases away (it never jumps onto it), keeping the
    // springs' velocities in step so the arm carries on smoothly when let go.
    void AimAt(Vector3 to, float R, float dt)
    {
        _aimSlack *= Mathf.Exp(-dt / 0.15f);
        Vector3 offset = to + _aimSlack;
        float d = offset.magnitude;
        if (d < 1e-4f) return;
        Vector3 dir = offset / d;
        float reach = Mathf.Max(d - R, 0f);
        if (dt > 1e-5f)
        {
            Vector3 axis = Vector3.Cross(_reachDir, dir);
            float sin = axis.magnitude;
            _spin = sin > 1e-6f ? axis / sin * (Mathf.Atan2(sin, Vector3.Dot(_reachDir, dir)) / dt) : Vector3.zero;
            _reachVel = (reach - _reach) / dt;
        }
        _reachDir = dir;
        _reach = reach;
    }

    // Something solid between the body and the spot's next stretch (another cell).
    bool Blocked(Vector3 c, float R)
    {
        if (!Physics.Raycast(c + _reachDir * (R + 0.2f), _reachDir, out RaycastHit hit, _reach + 1f, ~0, QueryTriggerInteraction.Ignore)) return false;
        Transform t = hit.collider.transform;
        return !t.IsChildOf(transform) && !(Prey && t.IsChildOf(Prey.transform));
    }

    // Idle spot: toward where it crawls, drifting about.
    Vector3 Lead(float now)
    {
        float t = now * 0.2f + _seed;
        var wander = new Vector3(Mathf.PerlinNoise(t, _seed) - 0.5f, Mathf.PerlinNoise(_seed, t) - 0.5f, Mathf.PerlinNoise(t + 17.3f, _seed + 5.1f) - 0.5f);
        return (_velocity.normalized * 0.8f + wander * 1.6f + _reachDir * 0.5f).normalized;
    }

    // Examining: the spot presses on the cell and feels slowly across the side facing it.
    Vector3 Probe(Vector3 c, float now)
    {
        if (!_examined) return c + Lead(now) * Radius;
        Vector3 cc = CellCentre(_examined, out float r), toUs = (c - cc).normalized;
        Vector3 a = Vector3.Cross(toUs, Vector3.up);
        if (a.sqrMagnitude < 1e-4f) a = Vector3.Cross(toUs, Vector3.right);
        a.Normalize();
        float t = now + _seed;
        return cc + Quaternion.AngleAxis(Mathf.Sin(t * 0.37f) * 30f, a) * Quaternion.AngleAxis(Mathf.Sin(t * 0.29f) * 30f, Vector3.Cross(toUs, a)) * toUs * r;
    }

    static Vector3 CellCentre(Transform cell, out float radius)
    {
        CellSignal signal = CellSignal.For(cell);
        if (signal) return signal.Centre(out radius);
        radius = cell.lossyScale.x * 0.5f;
        return cell.position;
    }

    // ---------------- swallowing ----------------

    // The mouth is on it: within the mouth's width across, and touching its face (a little behind the tip, in the cup,
    // up to the prey's size + TouchMargin in front of it).
    bool Touching(Organism o)
    {
        if (!o || !o.isActiveAndEnabled) return false;
        float s = Size(o), m = MouthSize * Radius;
        Vector3 off = o.transform.position - Spot;
        float along = Vector3.Dot(off, _reachDir), across = (off - _reachDir * along).magnitude;
        return across <= m * 0.85f + s * 0.5f && along <= s + TouchMargin && along >= -m - s;
    }

    // Nothing solid on the arm's path (straight from the centre): no grabbing through a cell, a chunk or a wall.
    // Creatures don't block; hits within the catch's size of it are the ground it stands on.
    bool InReach(Organism o)
    {
        Vector3 c = transform.position, to = o.transform.position - c;
        float d = to.magnitude, end = d - Size(o);
        if (d < 1e-3f) return true;
        int n = Physics.RaycastNonAlloc(c, to / d, s_rayHits, d, ~0, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < n; i++)
        {
            Collider col = s_rayHits[i].collider;
            if (s_rayHits[i].distance >= end || col.transform.IsChildOf(transform) || col.transform.IsChildOf(o.transform)) continue;
            if (!(col.attachedRigidbody && col.attachedRigidbody.TryGetComponent(out Organism _))) return false;
        }
        return true;
    }

    // The mouth closes on it: from here it's held by forces (Pull), not carried.
    bool StartGrip(Organism o, float now)
    {
        if (now < _regrabAt || !InReach(o) || !WhiteBloodCells.Grip(this, o)) return false;
        Prey = o;
        Current = State.Grip;
        _preySize = Size(o);
        _reel = Mathf.Max((o.transform.position - transform.position).magnitude - Radius, 0f);
        _aimSlack = Spot - o.transform.position;
        _gripHold = Quaternion.Inverse(ArmFrame) * o.RotTarget.rotation;
        // The latch: the lips catch hold (a small kick, a squeeze), then creep over it (_wrapping).
        _wrapping = _cover = _coverVel = 0f;
        _gulpVel += 1.2f;
        _clenchVel += BiteSqueeze * 5f;
        _nextGulp = now + GulpInterval;
        return true;
    }

    // The arm reels in like a winch that can't pull harder than GripStrength: the reel only advances while the catch
    // keeps up. The mouth stays on the catch, so the arm stretches after it wherever it swims.
    void Gripping(Vector3 c, float R, float dt, float now)
    {
        if (!Prey || !Prey.isActiveAndEnabled || !WhiteBloodCells.Gripped(Prey)) { LetGo(now); return; }
        Vector3 to = Prey.transform.position - c;
        float stretch = to.magnitude - R, lag = Mathf.Max(stretch - _reel, 0f);
        if (lag > BreakStretch || stretch > MaxReach + BreakStretch) // torn free
        {
            WhiteBloodCells.RaiseTornFree(this, Prey);
            LetGo(now);
            return;
        }
        // The skin creeps over the catch in surges (faster just after each gulp and the latch); the reel picks up as
        // the wrap closes, and nothing is swallowed before it has.
        float surge = 0.35f + 1.3f * Mathf.PerlinNoise(now * 1.6f, _seed) + 0.9f * Mathf.Exp(-3f * Mathf.Max(now - (_nextGulp - GulpInterval), 0f));
        _wrapping = Mathf.Min(1f, _wrapping + dt / WrapTime * surge);
        float reeling = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.4f, 1f, _wrapping));
        _reel = Mathf.MoveTowards(_reel, 0f, ReelSpeed * reeling * dt * Mathf.Clamp01(1f - lag / 2.5f));
        _tension = Mathf.MoveTowards(_tension, Mathf.Clamp01(0.45f + lag / 2.5f), dt * 3f);
        _hunger = Mathf.MoveTowards(_hunger, 1f, dt * 2f);
        AimAt(to, R, dt);
        if (_wrapping >= 1f && _reel <= 0.05f && stretch <= _preySize + 0.6f) StartSwallow();
    }

    // Still held after this tick's reel and the arm's frame update: held the way it was bitten, gulping.
    void Held(float now)
    {
        Prey.Restrain(ArmFrame * _gripHold, GripTurn);
        if (now < _nextGulp) return;
        _nextGulp = now + GulpInterval * Random.Range(0.85f, 1.15f);
        _clenchVel += BiteSqueeze * 4f; // a gulp: squeeze, jiggle
        _coverVel += 0.35f; // a gulp: the slime lurches on
        _gulpVel += 0.8f;
        WhiteBloodCells.RaiseGulped(this, Prey);
    }

    /// <summary>Physics step (WhiteBloodCells.FixedUpdate): pulls the catch toward where the arm is reeling it, as an
    /// acceleration capped at GripStrength (its own swimming still counts); mostly along the arm, sideways only damped
    /// a little, so it can thrash about.</summary>
    public void Pull()
    {
        if (Current != State.Grip || !Prey) return;
        Rigidbody rb = Prey.Rb;
        if (!rb || rb.isKinematic) return;
        Vector3 c = transform.position, to = rb.position - c;
        float d = to.magnitude;
        if (d < 1e-3f) return;
        Vector3 dir = to / d, rel = rb.linearVelocity - _velocity - _drift;
        float along = Vector3.Dot(rel, dir), damp = 2f * Mathf.Sqrt(GripStiffness);
        Vector3 a = (c + dir * (Radius + _reel) - rb.position) * GripStiffness - dir * (along * damp * 0.7f) - (rel - dir * along) * (damp * 0.2f);
        rb.AddForce(Vector3.ClampMagnitude(a, GripStrength), ForceMode.Acceleration);
    }

    // Lost it (torn free, or gone): back to hunting it if it's still about, the arm snapping back. _preySize is kept:
    // the lips spring open off the catch's size (zeroing it collapsed the wrap to a point).
    void LetGo(float now)
    {
        if (Prey) WhiteBloodCells.Release(Prey);
        _regrabAt = now + RegrabDelay;
        _reachVel = -ExtendSpeed;
        _lastSensed = now;
        if (Prey && Prey.isActiveAndEnabled) Current = State.Hunt;
        else { Current = State.Patrol; Prey = null; }
    }

    void StartSwallow()
    {
        WhiteBloodCells.Release(Prey);
        // Picked up where and as fast as it is (Capture stops its physics), in the cell's frame: no jump.
        Vector3 velocity = Prey.Rb && !Prey.Rb.isKinematic ? Prey.Rb.linearVelocity : Vector3.zero;
        if (!WhiteBloodCells.Capture(this, Prey)) { LetGo(Time.time); return; }
        Current = State.Engulf;
        _swallow = 0f;
        Quaternion toCell = Quaternion.Inverse(transform.rotation);
        _held = toCell * (Prey.transform.position - transform.position);
        _heldVel = toCell * (velocity - _velocity - _drift);
        // Coming in fast, it splats: the squash is kicked by how hard it hit.
        float inward = -Vector3.Dot(_heldVel, _held.normalized);
        _squash = 0f;
        _squashVel = Mathf.Clamp(inward / Mathf.Max(_preySize, 0.05f), 0f, 8f) * 0.8f + 1.5f;
        _gulpVel += 3f;
        _clenchVel += BiteSqueeze * 6f; // the final gulp
        WhiteBloodCells.RaiseMerging(this, Prey, Mathf.Max(inward, 0f));
    }

    // Merging, like a drop into a pool: it settles onto the surface where it touched on a spring (keeping the speed it
    // came in with), splats and jiggles (a squash spring through a pivot, so its own mesh flattens), and sinks and
    // shrinks while the body's surface flows up round it (the shader's blob, MergeShape, its neck widening).
    void Engulfing(Vector3 c, float R, float dt)
    {
        _swallow += dt / SwallowTime;
        _hunger = Mathf.MoveTowards(_hunger, 1f, dt * 2f);
        _tension = Mathf.MoveTowards(_tension, 0f, dt * 2f);
        if (!Prey) { EndEngulf(); return; }
        float m = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(_swallow)), size = Mathf.Max(_preySize, 0.05f), d = _held.magnitude;
        Vector3 dir = d > 1e-4f ? _held / d : Vector3.up;
        Vector3 goal = dir * (R + size * (0.5f - 1.9f * m)); // half out of the surface, then down until all of it is under
        float w = MergeSpring * 2f * Mathf.PI;
        int steps = Mathf.Clamp(Mathf.CeilToInt(dt * 60f), 1, 8);
        for (int i = 0; i < steps; i++)
        {
            float h = dt / steps;
            Spring.Step(ref _held, ref _heldVel, goal, w, 0.8f, h);
            // Flattens as it melts in; squashes while pushing in, stretches pulling back out.
            float squashGoal = 0.45f * m + Mathf.Clamp(-Vector3.Dot(_heldVel, dir) / size * 0.12f, -0.15f, 0.25f);
            Spring.Step(ref _squash, ref _squashVel, squashGoal, w * 2.2f, 0.3f, h);
            _squash = Mathf.Clamp(_squash, -0.35f, 0.7f);
        }
        Vector3 at = c + transform.rotation * _held;
        float scale = Mathf.Lerp(1f, 0.5f, Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.4f, 1f, _swallow))), height = 1f - _squash;
        WhiteBloodCells.Hold(Prey, at, scale, transform.rotation * dir, height);
        AimAt(at - c, R, dt);

        // The blob the body flows round: a little inside the catch (so it shows) once the lips have melted, covering it
        // at first as they did; the neck softens from a crease to a wide smooth slope.
        float rho = size * scale, coat = rho * Mathf.Lerp(1.05f, 0.8f, Mathf.SmoothStep(0f, 1f, _swallow / 0.3f));
        _mergeShape = new Vector4(coat / R, _held.magnitude / R, rho * Mathf.Lerp(0.25f, 1.1f, m) / R, height);
        if (_swallow < 1f) return;
        WhiteBloodCells.Finish(this, Prey);
        EndEngulf();
    }

    void EndEngulf()
    {
        Prey = null;
        _gulp = _preySize = 0f;
        _mergeShape = Vector4.zero;
        _aimSlack = Vector3.zero;
        Current = State.Digest;
        _stateUntil = Time.time + DigestTime;
        _examined = null;
    }
}

/// <summary>Damped springs (explicit Euler; callers sub-step long dts): toward 'goal' at 'w' rad/s with damping ratio
/// 'zeta' (under 1 overshoots), velocity optionally capped at 'maxSpeed'.</summary>
public static class Spring
{
    public static void Step(ref float x, ref float v, float goal, float w, float zeta, float h, float maxSpeed = float.PositiveInfinity)
    {
        v = Mathf.Clamp(v + (w * w * (goal - x) - 2f * zeta * w * v) * h, -maxSpeed, maxSpeed);
        x += v * h;
    }

    public static void Step(ref Vector3 x, ref Vector3 v, Vector3 goal, float w, float zeta, float h)
    {
        v += (w * w * (goal - x) - 2f * zeta * w * v) * h;
        x += v * h;
    }
}
