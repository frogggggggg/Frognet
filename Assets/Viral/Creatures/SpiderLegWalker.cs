using UnityEngine;

/// <summary>
/// Procedural fluid legs for any body: reads its motion (Rigidbody or transform deltas) and ground (its ISurfaceContact), keeps the per-walker state (ring heading / phase, smoothed velocity and turn, flight pose, landing
/// spot) and hands LegRenderer one record a frame; the legs themselves live on the GPU. One ring layout for every mode
/// (each leg a fixed slot): no transition swaps sides or pops. Ticked by SimulationTicker. Notes: Creatures/CLAUDE.md (Legs).
/// </summary>
public class SpiderLegWalker : MonoBehaviour
{
    // What changed this frame, for the GPU (LegSimulation.compute F_*).
    [System.Flags]
    enum Flag
    {
        Init = 1, EnterGround = 2, FromAir = 4, EnterAir = 8, Air = 16, SnapKnees = 32, Carry = 64,
        SupportChanged = 128, HasLand = 256, HasSupport = 512, WiggleStart = 1024,
    }

    [Tooltip("Root/body the legs grow from. Empty: this transform.")] public Transform body;
    [Tooltip("Look of the legs (a Custom/BloodCellTriplanar material); copied onto Custom/BloodCellLegs.")] public Material legMaterial;

    [Header("Shape (most distances scale from footDistance: hub to resting foot)")]
    [Range(1, 32)] public int legCount = 6;
    [Range(3, 24)] public int lengthSegments = 12;
    [Range(3, 16)] public int radialSegments = 8;
    [Min(0f)] public float legRootRadius, footDistance = 1.5f, baseRadius = 0.15f, tipRadius = 0.05f, curveHeight = 1f;
    [Range(0f, 1f), Tooltip("1: each foot stands straight up from the ground, the leg pivots round it. 0: one curve.")]
    public float uprightFeet = 1f;

    [Header("Walking")]
    [Min(0.01f)] public float stepDistance = 0.4f, stepDuration = 0.2f, stepHeight = 0.4f;
    [Min(0.1f), Tooltip("Ground speed the step timing is authored for; faster steps faster.")] public float walkSpeed = 8f;
    [Range(0f, 1f), Tooltip("0 = regular robot, 1 = loose and creature-like.")] public float organic = 1f;

    [Header("Air")]
    [Min(0f), Tooltip("Spin rate (deg/s) past which the legs stretch out all around and grab (fully at twice it). 0 = never.")]
    public float rotationWiggle = 150f;
    [Min(0f), Tooltip("Leg spin (deg/s) at full flight speed; slower hovering and landing.")] public float airSpin = 999f;
    [Range(0f, 2f), Tooltip("How far legs sweep back behind the flight.")] public float airSweep = 1f;
    [Range(0f, 1f), Tooltip("How much the legs drift and undulate in flight.")] public float airFlow = 0.4f;
    [Min(0.1f), Tooltip("How far ahead a surface is spotted and reached for.")] public float landingDistance = 10f;

    const float CullDistance = 90f, LodDistance = 35f; // m: neither drawn nor simulated past; lighter tube past
    // Past LodDistance the landing raycast runs every CastEvery frames (staggered by walker), its result kept between:
    // one RaycastNonAlloc per airborne walker per frame was 0.5 ms with 1000 creatures.
    const int CastEvery = 4;
    const float OffscreenMargin = 4f; // m off screen the legs keep walking (one coming into view is mid-stride)
    const float WobbleSpeed = 3.5f, FrameFollow = 3f, VelocitySmoothing = 12f;
    const float SwingFraction = 0.45f; // share of the gait cycle a foot is in the air
    const float MaxStride = 1.2f;      // body travel per cycle (x footDistance) before cadence speeds up instead
    const float MaxSpan = 2f, SpanMargin = 0.4f; // hub-to-foot distance (x footDistance) that forces a catch-up step
    const float FullTurnRate = 140f, MinGait = 0.35f, MaxGait = 3f, HoldSpeed = 0.2f;
    const float BodyTurnDeadZone = 25f; // deg/s of body turn ignored (aim jitter; at 12 it flickered the turn and the legs frenzied)

    static readonly RaycastHit[] Hits = new RaycastHit[16]; // static-ok: scratch
    static Shader s_shader;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { s_shader = null; }

    static Shader LegShader => s_shader ? s_shader : s_shader = Shader.Find("Custom/BloodCellLegs");

    [System.NonSerialized] internal int tickIndex = -1; // SimulationTicker's

    Transform _b, _self, _shown; // _shown: the drawn body (a predicted player's smoothed View, else _self)
    Organism _emoteOf;           // its owner's emotes (the dance's leg lifts)
    Rigidbody _rb;
    /// <summary>A fixed velocity through the blood instead of its body's (the menu's preview: flying in place on a
    /// turntable, whose spin would otherwise drag the legs round the pivot). Null: its body's.</summary>
    [System.NonSerialized] public Vector3? cruise;
    /// <summary>Its last swim velocity in the air (through the blood): diagnostics (NetPlayer.Describe).</summary>
    public Vector3 LastSwim { get; private set; }
    /// <summary>The body's up (the legs' ring axis runs along it).</summary>
    public Vector3 Up => _b ? BodyUp(_b.position) : Vector3.up;
    ISurfaceContact _source;
    int _rings, _sides;

    // GPU slot (LegRenderer): walker state + a block of leg states.
    int _walker = -1, _legBase, _slotLegs, _slotGeneration;
    Flag _pending;
    Transform _gpuSupport;
    bool _hadSupport;

    Vector3 _ringFwd = Vector3.forward, _ringFwdLocal; // shared ring: heading + phase + handedness
    float _spin, _mirror = 1f;
    bool _seeded, _velSeeded, _modeReady, _air, _supportSeeded, _prevMoveValid, _hasLand, _culled;
    Vector3 _lastPos, _vel, _smoothVel, _relVel, _normal, _groundNormal = Vector3.up, _supportLocal, _prevMove;
    Transform _support, _frameSupport;
    float _turn, _gait = 1f, _wobblePhase, _lastShapeTime = -999f;

    float _wiggle, _turnRate; // rotation wiggle: 0 composed .. 1 fully loose
    Vector3 _grabAxis = Vector3.down, _grabRef = Vector3.right;
    Quaternion _prevRot = Quaternion.identity;
    bool _wiggleSeeded;

    Transform _carrySupport; // support rotation last frame: the legs' world-space shape turns with it (on the GPU)
    Quaternion _carryRot = Quaternion.identity;

    // Air: _airAxis runs from the hub into the body; the legs orbit it.
    Vector3 _flightDir = Vector3.forward, _airAxis = Vector3.up, _orbitRef = Vector3.right, _landNormal, _landLocal, _landWorld;
    Transform _landSupport;
    float _landing, _airTurn, _airSpeed01, _airTime, _camDist, _want;

    // This frame's derived values for the GPU record.
    Vector3 _right, _fwd, _planar, _trail, _landCentre, _landUp;
    float _rate, _swingTime, _stanceTime, _maxSpan, _spread, _away, _maxLen;
    Quaternion _toLand = Quaternion.identity;
    LegRenderer.Walker _frame;

    void OnEnable()
    {
        _culled = _seeded = _velSeeded = _modeReady = false;
        SimulationTicker.Register(this);
    }

    void OnDisable()
    {
        SimulationTicker.Unregister(this);
        Release();
    }

    void Release()
    {
        if (_walker >= 0 && _slotGeneration == LegRenderer.Generation) LegRenderer.Free(_walker, _legBase, _slotLegs);
        _walker = -1;
    }

    /// <summary>A foot planted (from LegRenderer, a frame or two after the GPU did it).</summary>
    // No surface ripple per footstep: each is a full ripple every cell vertex (tessellated) and every rider loops over,
    // a step every ~0.1 s piled them up and lagged; the feet sinking in (LegSimulation StickDepth) sells the contact.
    public void Planted(Vector3 at) => CreatureAudio.Step(at, footDistance, _source);

    // Called by SimulationTicker every frame, after every Organism's late tick.
    public void Tick()
    {
        if (_walker < 0 || _slotGeneration != LegRenderer.Generation || _slotLegs != legCount ||
            _rings != lengthSegments + 1 || _sides != radialSegments)
            Build();
        float dt = Time.deltaTime;
        if (dt <= 0f) return;

        // Far from the camera or well off screen: not drawn or simulated; re-planted from scratch when back.
        Vector3 pos = _b.position;
        float camDist = _camDist = SimulationTicker.HasCamera ? Vector3.Distance(SimulationTicker.CameraPosition, pos) : 0f;
        if (camDist > CullDistance || !LegRenderer.Visible(LegBounds(pos), OffscreenMargin)) { _culled = true; return; }
        if (_culled) _culled = _seeded = _velSeeded = _modeReady = false;

        // Rigidbody velocity when available: transform deltas of a non-interpolated body flicker between 0 and full
        // speed whenever FixedUpdate is skipped. The hub jumped (respawn, warp): just re-plant.
        // World velocity: UpdateAir takes the blood out itself (swim = vel - flow - current); taking it out here too sent
        // the flight direction off by the whole flow (tens of m/s in a session's shared frame).
        Vector3 rawVel = cruise.HasValue ? cruise.Value + Vessel.FlowAt(pos) + Vessel.CurrentAt(pos)
                       : _rb && !_rb.isKinematic ? _rb.linearVelocity : _seeded ? (pos - _lastPos) / dt : Vector3.zero;
        bool jumped = _seeded && (pos - _lastPos).sqrMagnitude > 4f * footDistance * footDistance;
        if (_emoteOf && _emoteOf.Driven && !cruise.HasValue)
        {
            _smoothVel = !_velSeeded || jumped ? rawVel : Vector3.Lerp(_smoothVel, rawVel, 1f - Mathf.Exp(-30f * dt));
            _velSeeded = true;
            _vel = _smoothVel;
        }
        else
        {
            _velSeeded = false;
            _vel = rawVel;
        }
        _lastPos = pos;
        _seeded = true;

        Flag flags = _pending;
        _pending = 0;
        // Standing on something: its ISurfaceContact says (none: always in the air).
        bool air = _source == null || !_source.OnSurface;
        _normal = _source == null ? _groundNormal : _source.SurfaceNormal.sqrMagnitude > 1e-6f ? _source.SurfaceNormal.normalized : _b.up;
        if (!_modeReady || air != _air)
        {
            if (air) { EnterAir(); flags |= Flag.EnterAir; }
            else { EnterGround(_modeReady); flags |= Flag.EnterGround | (_modeReady ? Flag.FromAir : 0); }
            _air = air;
            _modeReady = true;
        }
        if (jumped && !air) { EnterGround(false); flags = (flags & ~Flag.FromAir) | Flag.EnterGround; }

        Transform support = air ? null : _source.Surface;
        if (support != _gpuSupport || (support == null) == _hadSupport) flags |= Flag.SupportChanged;
        _gpuSupport = support;
        _hadSupport = support;
        if (Carry(support, out Quaternion carry)) flags |= Flag.Carry;

        if (air) UpdateAir(pos, dt, ref flags);
        else UpdateGround(pos, dt, carry);
        if (UpdateWiggle(pos, air, dt)) flags |= Flag.WiggleStart;
        _wobblePhase += dt * WobbleSpeed * (air ? 1f : _gait);

        // On screen (padded for the frame-late view): drawn, with a lighter tube far away. Within the margin off screen
        // the legs keep walking but aren't drawn. Knees snap to their pose after a gap in drawing.
        Bounds bounds = LegBounds(pos);
        bool draw = legMaterial && LegRenderer.Visible(bounds, footDistance);
        float shapeDt = Mathf.Min(Time.time - _lastShapeTime, 0.1f);
        if (draw)
        {
            if (Time.time - _lastShapeTime > 0.1f) flags |= Flag.SnapKnees;
            _lastShapeTime = Time.time;
        }
        if (air) flags |= Flag.Air;
        if (support) flags |= Flag.HasSupport;

        Fill(pos, dt, support, carry, shapeDt, flags);
        bool far = camDist > LodDistance;
        int rings = far ? Mathf.Min(_rings, Mathf.Max(4, lengthSegments / 2 + 1)) : _rings;
        int sides = far ? Mathf.Min(_sides, Mathf.Max(5, radialSegments * 2 / 3)) : _sides;
        LegRenderer.Submit(this, _frame, draw ? legMaterial : null, LegShader, rings, sides, bounds);
    }

    // Spinning in the air: the legs stretch out all around and grab (on the GPU); here only how much (the filtered
    // turn rate). Air only: on the ground the body only turns to new headings, which must not set this off. True on the
    // frame it starts (grab directions then hang in the world, not spinning with the body).
    bool UpdateWiggle(Vector3 pos, bool air, float dt)
    {
        Quaternion rot = _b.rotation;
        float rate = air && _wiggleSeeded ? Quaternion.Angle(_prevRot, rot) / dt : 0f;
        _prevRot = rot;
        _wiggleSeeded = air;
        _turnRate = Mathf.Lerp(_turnRate, rate, 1f - Mathf.Exp(-10f * dt));
        float goal = rotationWiggle > 0f ? Mathf.Clamp01((_turnRate - rotationWiggle) / rotationWiggle) : 0f;
        bool starting = _wiggle <= 0f;
        _wiggle = Mathf.Lerp(_wiggle, goal, 1f - Mathf.Exp(-(goal > _wiggle ? 8f : 4f) * dt));
        if (_wiggle < 1e-3f) { _wiggle = 0f; return false; }
        if (starting)
        {
            _grabAxis = -BodyUp(pos);
            _grabRef = Organism.AnyPerpendicular(_grabAxis);
        }
        return starting;
    }

    // The support's turn since last frame (the GPU turns the legs' smoothed shape with it, or they lag and bend off).
    bool Carry(Transform sup, out Quaternion d)
    {
        d = Quaternion.identity;
        bool turned = false;
        if (sup && sup == _carrySupport)
        {
            d = sup.rotation * Quaternion.Inverse(_carryRot);
            turned = Quaternion.Angle(d, Quaternion.identity) > 1e-3f;
        }
        _carrySupport = sup;
        _carryRot = sup ? sup.rotation : Quaternion.identity;
        return turned;
    }

    // From the leg hub into the owner's body: the side legs must never grow toward.
    Vector3 BodyUp(Vector3 hub)
    {
        // The drawn body, not the physics root: in a session the View trails the root by ~a tick (a metre in flight), so
        // hub -> root pointed along the flight and the legs' ring tipped over (legs swung round the pivot when flying).
        Vector3 d = _shown.position - hub;
        return d.sqrMagnitude > 1e-4f ? d.normalized : _shown.up;
    }

    // Ring basis on a plane, from the shared heading. Never uses the body's rotation.
    void Basis(Vector3 n, out Vector3 right, out Vector3 fwd)
    {
        fwd = Vector3.ProjectOnPlane(_ringFwd, n);
        fwd = fwd.sqrMagnitude > 1e-6f ? fwd.normalized : Organism.AnyPerpendicular(n);
        right = Vector3.Cross(n, fwd);
    }

    // Closest hit that isn't part of the owner (landing spotting).
    bool Cast(Vector3 origin, Vector3 dir, float dist, out RaycastHit best)
    {
        int count = Physics.RaycastNonAlloc(origin, dir, Hits, dist, ~0, QueryTriggerInteraction.Ignore);
        best = default;
        bool found = false;
        for (int i = 0; i < count; i++)
        {
            RaycastHit h = Hits[i];
            if (h.distance <= 0f || (found && h.distance >= best.distance) || h.collider.transform.IsChildOf(_self)) continue;
            best = h;
            found = true;
        }
        return found;
    }

    // ---------------- ground ----------------

    void EnterGround(bool fromAir)
    {
        if (fromAir)
        {
            // Map the spinning air ring onto the surface so the walking layout matches where the legs reached; landing
            // "upside down" relative to the air ring mirrors the slot order.
            bool flip = Vector3.Dot(_airAxis, _normal) < 0f;
            _ringFwd = Quaternion.FromToRotation(_airAxis, flip ? -_normal : _normal) * Vector3.Cross(_orbitRef, _airAxis);
            if (flip) { _mirror = -_mirror; _spin = Mathf.PI - _spin; }
        }
        _groundNormal = _normal;
        _support = _frameSupport = null;
        _supportSeeded = _prevMoveValid = _hasLand = false;
        _relVel = Vector3.zero; // attaching stops the body dead; flight velocity here aimed landing steps ahead
        _turn = _landing = 0f;
    }

    // The ring's heading, velocity relative to the support, turn and cadence. The legs follow on the GPU.
    void UpdateGround(Vector3 pos, float dt, Quaternion carry)
    {
        Vector3 n = _groundNormal = _normal;
        Transform s = _source?.Surface; // velocity RELATIVE to what we stand on: a moving platform is not walking
        if (s != _support) { _support = s; _supportSeeded = false; }
        Vector3 rawVel = _vel;
        if (s)
        {
            Vector3 local = s.InverseTransformPoint(pos);
            rawVel = _supportSeeded ? s.TransformVector(local - _supportLocal) / dt : _relVel;
            _supportLocal = local;
            _supportSeeded = true;
        }
        _relVel = Vector3.Lerp(_relVel, rawVel, 1f - Mathf.Exp(-VelocitySmoothing * dt)); // frame deltas are noisy
        _planar = Vector3.ProjectOnPlane(_relVel, n);
        float speed = _planar.magnitude;
        Vector3 moveDir = speed > 1e-3f ? _planar / speed : Vector3.zero;

        // The body's own turn round the normal (aim, turning on the spot), relative to the support (its spin is carried
        // already): it turns the ring too, so the feet step round to follow it instead of standing while the body
        // swivels. A dead zone keeps aim jitter out; a cap keeps a gap in ticking (culled, re-planted) from spiking.
        Vector3 was = Vector3.ProjectOnPlane(carry * (_prevRot * Vector3.forward), n), now = Vector3.ProjectOnPlane(_b.forward, n);
        float yaw = was.sqrMagnitude > 1e-4f && now.sqrMagnitude > 1e-4f ? Vector3.SignedAngle(was, now, n) / dt : 0f;
        // Soft dead zone: the response grows from 0 past it (a hard on / off edge gave different reactions to nearly the
        // same turn: "not consistent").
        yaw = Mathf.Clamp(Mathf.Sign(yaw) * Mathf.Max(0f, Mathf.Abs(yaw) - BodyTurnDeadZone), -FullTurnRate * 2f, FullTurnRate * 2f);

        // Ring heading rides the support like a child, then eases toward travel (never flips 180 on reverse); still, it
        // turns with the body.
        if (s && s == _frameSupport) _ringFwd = s.TransformDirection(_ringFwdLocal);
        Basis(n, out Vector3 right, out Vector3 fwd);
        if (speed <= 0.1f && yaw != 0f)
        {
            fwd = Quaternion.AngleAxis(yaw * dt, n) * fwd;
            right = Vector3.Cross(n, fwd).normalized;
        }
        if (speed > 0.1f)
        {
            fwd = Vector3.Slerp(fwd, Vector3.Dot(moveDir, fwd) < 0f ? -moveDir : moveDir, 1f - Mathf.Exp(-FrameFollow * dt)).normalized;
            right = Vector3.Cross(n, fwd).normalized;
            fwd = Vector3.Cross(right, n);
        }
        _ringFwd = _fwd = fwd;
        _right = right;
        _frameSupport = s;
        if (s) _ringFwdLocal = s.InverseTransformDirection(fwd);

        float turnRate = 0f; // from the change in travel direction
        if (speed > walkSpeed * 0.15f)
        {
            // Only a real turn: crossing onto a new face, last frame's travel can lie mostly along the new normal, its
            // projection shrinks to nothing and its angle is noise (a fake full turn that flung the legs out on edges).
            Vector3 prev = Vector3.ProjectOnPlane(_prevMove, n);
            if (_prevMoveValid && prev.sqrMagnitude > 0.5f) turnRate = Vector3.SignedAngle(prev, moveDir, n) / dt;
            _prevMove = moveDir;
            _prevMoveValid = true;
        }
        else _prevMoveValid = false;
        if (Mathf.Abs(yaw) > Mathf.Abs(turnRate)) turnRate = yaw; // turning on the spot reads as a turn too

        _gait = Mathf.Clamp(Mathf.Max(speed / walkSpeed, Mathf.Lerp(MinGait, 1f, Mathf.Abs(_turn))), MinGait, MaxGait);
        float targetTurn = Mathf.Clamp(turnRate / FullTurnRate, -1f, 1f);
        _turn = Mathf.Lerp(_turn, targetTurn, 1f - Mathf.Exp(-(Mathf.Abs(targetTurn) > Mathf.Abs(_turn) ? 7f : 3f) * _gait * dt));

        // One shared rhythm: a fixed cadence at low speed; once strides reach MaxStride the cadence rises instead. Past
        // the farthest a foot is ever planned (rest reach + the lead at this speed) plus a margin, it steps out of turn.
        _rate = Mathf.Max(SwingFraction / stepDuration, speed / (footDistance * MaxStride)); // cycles/s
        _swingTime = SwingFraction / _rate;
        _stanceTime = (1f - SwingFraction) / _rate;
        _maxSpan = Mathf.Min(footDistance * (1f + SpanMargin) + speed * (_swingTime + _stanceTime * 0.5f), footDistance * MaxSpan);
    }

    // ---------------- air ----------------

    void EnterAir()
    {
        _airAxis = _groundNormal; // the air ring starts exactly on the ground ring: same axis, same slots
        Basis(_groundNormal, out _orbitRef, out _);
        Vector3 swim = _vel - Vessel.FlowAt(_lastPos) - Vessel.CurrentAt(_lastPos);
        float speed = swim.magnitude;
        _flightDir = speed > HoldSpeed ? swim / speed : _ringFwd;
        _airSpeed01 = _airTime = _landing = _airTurn = 0f;
        _hasLand = false;
    }

    // The ring's axis and spin, the trail behind the flight, and the landing spot ahead.
    void UpdateAir(Vector3 pos, float dt, ref Flag flags)
    {
        // Through the blood, not the world: the body faces the way it swims (thrust is relative to the flow), so legs
        // trailing the world velocity sat off its axis by the current's angle (the user: "off by like 10 degrees").
        Vector3 swim = _vel - Vessel.FlowAt(pos) - Vessel.CurrentAt(pos);
        float speed = swim.magnitude;
        LastSwim = swim;
        Vector3 prevDir = _flightDir;
        if (speed > HoldSpeed) // persistent flight direction: follows velocity, holds when nearly stopped
        {
            Vector3 d = swim / speed;
            float k = 1f - Mathf.Exp(-9f * dt);
            _flightDir = (Vector3.Dot(_flightDir, d) < -0.995f ? Quaternion.AngleAxis(180f * k, _orbitRef) * _flightDir : Vector3.Slerp(_flightDir, d, k)).normalized;
        }
        float turn = Mathf.Clamp01(Vector3.Angle(prevDir, _flightDir) / dt / 150f);
        _airTurn = Mathf.Lerp(_airTurn, turn, 1f - Mathf.Exp(-(turn > _airTurn ? 6f : 2.5f) * dt));

        // The ring stays on the body: its axis runs from the hub into the body, so legs always grow out of the hub and
        // away from the owner whichever way it faces. Speed only sweeps them back. The reference is carried along.
        Vector3 bodyUp = BodyUp(pos);
        _airSpeed01 = Mathf.Lerp(_airSpeed01, Mathf.Clamp01(speed / (walkSpeed * 1.5f)), 1f - Mathf.Exp(-4f * dt));
        _airAxis = Vector3.Slerp(_airAxis, bodyUp, 1f - Mathf.Exp(-12f * dt)).normalized;
        _orbitRef = Vector3.ProjectOnPlane(_orbitRef, _airAxis);
        _orbitRef = _orbitRef.sqrMagnitude > 1e-6f ? _orbitRef.normalized : Organism.AnyPerpendicular(_airAxis);

        // Spot the surface we're heading into (or hovering over).
        // Along the real (world) motion: that's where it will touch down.
        float worldSpeed = _vel.magnitude;
        float cast = landingDistance + worldSpeed * 0.3f, want = _want;
        bool fresh = _camDist < LodDistance || (Time.frameCount + _walker) % CastEvery == 0;
        if (fresh) want = 0f;
        if (fresh && Cast(pos, worldSpeed > HoldSpeed ? _vel / worldSpeed : -bodyUp, cast, out RaycastHit hit))
        {
            want = 1f - hit.distance / cast;
            _landSupport = hit.collider.transform;
            _landLocal = _landSupport.InverseTransformPoint(hit.point);
            _landWorld = hit.point;
            _landNormal = hit.normal;
            _hasLand = true;
        }
        _want = want;
        // Eased in gently: spotting a surface jumps 'want' (at 12/s the legs' flare and reach each snapped out).
        _landing = Mathf.Lerp(_landing, want, 1f - Mathf.Exp(-(want > _landing ? 3.5f : 4f) * dt));
        if (want == 0f && _landing < 0.02f) { _landing = 0f; _hasLand = false; }

        // Spin: full at speed, gentle while hovering, winds down while landing.
        _spin = Mathf.Repeat(_spin + airSpin * Mathf.Deg2Rad * Mathf.Lerp(0.25f, 1f, _airSpeed01) * (1f - _landing) * dt, Mathf.PI * 2f);
        _airTime += dt;

        // Landing map: the air ring rotated onto the surface, centred under the body on the landing plane (not on the
        // ray hit: the body touches down well before it on an angled approach, which shifted every foot one way).
        if (_hasLand)
        {
            Vector3 landPoint = _landSupport ? _landSupport.TransformPoint(_landLocal) : _landWorld;
            _landUp = _landNormal;
            _toLand = Quaternion.FromToRotation(_airAxis, Vector3.Dot(_airAxis, _landUp) < 0f ? -_landUp : _landUp);
            _landCentre = pos - _landUp * Vector3.Dot(pos - landPoint, _landUp);
            flags |= Flag.HasLand;
        }
        _spread = Mathf.Lerp(1f, 0.65f, _airSpeed01);
        _away = Mathf.Lerp(0.35f, 0.5f, _airSpeed01); // angle out and away from the body
        _trail = -_flightDir; // behind the flight, never back toward the body
        if (Vector3.Dot(_trail, bodyUp) > 0f) _trail = Vector3.ProjectOnPlane(_trail, bodyUp);
        _trail *= 0.7f * airSweep * _airSpeed01;
        _maxLen = legRootRadius + footDistance * 1.5f;
    }

    // ---------------- the GPU's record ----------------

    void Build()
    {
        Release();
        _b = body ? body : transform;
        _rb = _b.GetComponentInParent<Rigidbody>();
        _source = _b.GetComponentInParent<ISurfaceContact>();
        _self = _rb ? _rb.transform : _source is Component sc ? sc.transform : _b; // colliders under this are the owner's, never ground (AgentLegs: the proxy root above hub)
        _emoteOf = _b.GetComponentInParent<Organism>();
        var smoothed = _b.GetComponentInParent<PurrNet.Prediction.PredictedTransform>();
        _shown = smoothed && smoothed.graphics && _b.IsChildOf(smoothed.graphics) ? smoothed.graphics : _self;
        _rings = lengthSegments + 1;
        _sides = radialSegments;
        LegRenderer.Allocate(legCount, out _walker, out _legBase);
        _slotLegs = legCount;
        _slotGeneration = LegRenderer.Generation;
        _pending |= Flag.Init;
        _gpuSupport = _frameSupport = null;
        _hadSupport = false;
        _groundNormal = _normal = _b.up;
        _ringFwd = Vector3.ProjectOnPlane(_b.forward, _b.up).normalized;
        Basis(_b.up, out _right, out _fwd);
        _spin = 0f;
        _mirror = 1f;
        _modeReady = false;
    }

    void Fill(Vector3 pos, float dt, Transform support, Quaternion carry, float shapeDt, Flag flags)
    {
        Matrix4x4 m = support ? support.localToWorldMatrix : Matrix4x4.identity, inv = support ? support.worldToLocalMatrix : Matrix4x4.identity;
        Surface surf = support ? Surface.Of(support) : null;
        SurfaceMap sm = surf ? surf.Map : null;
        _frame.pos = V(pos, dt);
        _frame.normal = V(_normal, _turn);
        _frame.right = V(_right, _rate);
        _frame.fwd = V(_fwd, _swingTime);
        _frame.planar = V(_planar, _stanceTime);
        _frame.bodyUp = V(BodyUp(pos), _maxSpan);
        _frame.m0 = m.GetRow(0); _frame.m1 = m.GetRow(1); _frame.m2 = m.GetRow(2);
        _frame.i0 = inv.GetRow(0); _frame.i1 = inv.GetRow(1); _frame.i2 = inv.GetRow(2);
        _frame.carry = new Vector4(carry.x, carry.y, carry.z, carry.w);
        _frame.shape0 = new Vector4(footDistance, legRootRadius, stepDistance, stepHeight);
        _frame.shape1 = new Vector4(curveHeight, uprightFeet, baseRadius, tipRadius);
        _frame.gait = new Vector4(organic, _spin, _mirror, _wobblePhase);
        _frame.airAxis = V(_airAxis, _spread);
        _frame.orbitRef = V(_orbitRef, _away);
        _frame.trail = V(_trail, _landing);
        _frame.land = V(_landCentre, _maxLen);
        _frame.landUp = V(_landUp, _airTime);
        _frame.toLand = new Vector4(_toLand.x, _toLand.y, _toLand.z, _toLand.w);
        _frame.grabAxis = V(_grabAxis, _wiggle);
        _frame.grabRef = V(_grabRef, airFlow);
        float airWave = _air ? airFlow * footDistance * 0.1f * (0.3f + 0.7f * _airTurn) : 0f;
        _frame.look = new Vector4(footDistance * 0.012f * organic, airWave, 0.06f * organic, shapeDt);
        _frame.legBase = _legBase;
        _frame.legCount = legCount;
        _frame.outBase = -1;
        // An emote's dance (Organism.EmoteLegs): amount and phase, 8 bits each, in the flags' high bits (the GPU lifts
        // alternate planted legs half a cycle apart). The flag bits stop at 1024.
        int dance = 0;
        if (_emoteOf && !_air && _emoteOf.EmoteLegs(out float amount, out float phase))
            dance = (Mathf.RoundToInt(Mathf.Clamp01(amount) * 255f) << 16) | (Mathf.RoundToInt(Mathf.Repeat(phase, 1f) * 255f) << 24);
        _frame.flags = (int)flags | dance;
        if (surf && surf.isVesselWall && Vessel.Active)
        {
            float hover = Mathf.Clamp(Vessel.Active.HeightAboveWall(pos), 0.05f, 5f);
            _frame.map = -2 - Mathf.RoundToInt(hover * 1000f);
        }
        else
            _frame.map = sm != null && sm.Ready ? sm.GpuIndex : -1;
        _frame.seed = GetInstanceID() * 7919; // every instance gets its own rhythm
        _frame.walkerState = _walker;
        // The air ring's spin rate (rad/s; the same formula that turns _spin), as float bits in the spare int: the leg
        // shader smears spinning legs back along their motion.
        float spinRate = _air ? airSpin * Mathf.Deg2Rad * Mathf.Lerp(0.25f, 1f, _airSpeed01) * (1f - _landing) : 0f;
        _frame.pad = System.BitConverter.SingleToInt32Bits(spinRate);
    }

    static Vector4 V(Vector3 v, float w) => new Vector4(v.x, v.y, v.z, w);

    // Conservative: everything a leg can reach (feet up to MaxSpan out, 1.5 reaches when wiggling), for culling.
    Bounds LegBounds(Vector3 pos)
    {
        float e = footDistance * MaxSpan + legRootRadius * 2f + curveHeight + stepHeight + baseRadius * 1.5f + footDistance * 0.2f + 0.25f;
        return new Bounds(pos, Vector3.one * (2f * e));
    }
}
