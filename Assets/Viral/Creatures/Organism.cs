using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

/// <summary>Anything that can stand on a surface (legs, footstep audio, rope, AI read it; GetComponentInParent).</summary>
public interface ISurfaceContact
{
    bool OnSurface { get; }
    Vector3 SurfaceNormal { get; }
    Transform Surface { get; } // what is being stood on; null while airborne
}

/// <summary>Controller ticked by SimulationTicker just before its Organism, at the same rate.</summary>
public interface IOrganismBrain
{
    void BrainTick(float dt);
}

/// <summary>
/// A living thing: a body (Rigidbody, rotation, visual offset), intent, and a state tree. Behaviour lives in states
/// (OrganismStates.cs) built from effects (OrganismEffects.cs); controllers (player, AI) only write intent. Ticked by
/// SimulationTicker (Tick / LateTick / FixedTick with the dt given). Notes: Creatures/CLAUDE.md (Organism).
/// </summary>
[RequireComponent(typeof(Rigidbody))]
public class Organism : MonoBehaviour, ISurfaceContact, IWorldState, INetSync
{
    [Tooltip("Optional visual child that turns. Empty: the whole object turns.")] public Transform body;
    [Tooltip("Child moved by BodyOffset. Never the root; falls back to Body.")] public Transform visual;

    public Flying flying = new Flying();
    public Grounded grounded = new Grounded();
    public Jumping jumping = new Jumping();

    const float RotationSharpness = 8f;  // turn rate: ~6 floaty, ~20 sharp
    const float OffsetReturnSpeed = 10f; // how fast BodyOffset returns to 0 when nothing drives it
    const float MaxLean = 30f, LeanSpeed = 6f; // degrees another system may turn the body (Lean), eased at 1/s
    static readonly Vector3 LeadAxis = Vector3.down; // leads while flying: the body travels underside-first

    /// <summary>(previous, current). Either may be null: no valid state = passive physics.</summary>
    public event Action<OrganismState, OrganismState> StateChanged;

    public OrganismState Current { get; private set; }
    public Rigidbody Rb { get; private set; }
    /// <summary>The blood's velocity where the body is (Vessel.FlowAt, each physics step): flight is relative to it.</summary>
    public Vector3 Fluid { get; private set; }
    [System.NonSerialized] Vector3 _lastCurrent; // the currents' part of Fluid last step
    /// <summary>Speed the currents gave and it kept as one fell away (the slingshot), easing back (SlingDecay of itself
    /// a second + CarryBleed m/s²: from 100 m/s about half in 2 s, normal again by ~7 s; a flat 7 m/s² felt like it never
    /// came back). Only
    /// this is kept above a thrust's own speed (Thrust) and added to a dash (Burst): a dash's own extra never carries,
    /// so dashes don't stack (the user: boost should add onto the currents, not keep getting faster).</summary>
    [field: System.NonSerialized] public float SlingSpeed { get; private set; }
    public const float SlingDecay = 0.3f, CarryBleed = 3f, MaxCarry = 140f;
    /// <summary>Only 'kept' of the carried speed survives (a dash turned away from the motion spends the rest).</summary>
    public void SpendSling(float kept) => SlingSpeed = Mathf.Clamp(kept, 0f, SlingSpeed);
    /// <summary>Where the body was before the last physics step (outside anything it then hit).</summary>
    public Vector3 StepStart { get; private set; }
    /// <summary>Optional controller ticked just before this organism (VirusAI); having one marks it as crowd (LOD ticks).</summary>
    public IOrganismBrain Brain { get; set; }
    /// <summary>Actual speed: Rigidbody speed, or what a surface effect moved it.</summary>
    public float speed { get; set; }
    /// <summary>Top speed of the active effects, kept while coasting in the same family.</summary>
    public float totalSpeed { get; private set; }

    /// <summary>Surface normal while attached; the last one after leaving. Serialized (hidden) so a script reload keeps it.</summary>
    [HideInInspector] public Vector3 up = Vector3.up;

    public bool InState(OrganismState s) => Current != null && Current.Is(s);

    // ---------------- prediction (Net/OrganismPrediction drives it in a session) ----------------

    [NonSerialized] IOrganismDriver _driver;
    /// <summary>A scene-placed creature's network identity in a session (NetIds.RegisterScene), else null.</summary>
    [NonSerialized] public NetObject net;
    /// <summary>A client is showing the host's (streamed or scene-placed): not simulated here.</summary>
    public bool MirroredHere => net && net.mirrored;
    [NonSerialized] float _simTime;
    [NonSerialized] bool _stepping;
    [NonSerialized] uint _pressBits;
    [NonSerialized] Vector3 _tug;
    [NonSerialized] readonly List<OrganismState> _allStates = new List<OrganismState>();

    /// <summary>Driven by PurrDiction (a session's player): ticked only by its predicted steps.</summary>
    public bool Driven => _driver != null;
    /// <summary>Simulation time: Time.time, or the predicted tick time while driven (rollback-safe: states and
    /// effects time themselves with it).</summary>
    public float Now => _driver != null ? _simTime : Time.time;
    /// <summary>Presentation runs (sounds, ripples, alarms): not while PurrDiction replays past ticks.</summary>
    public bool Live => _driver == null || !_driver.Replaying;
    /// <summary>This machine's own player, live: the camera, the stir, the smear feel it.</summary>
    /// <summary>This machine makes this organism's world effects for everyone (ripples: Surface.Impact): a predicted
    /// player's owner, live; anything else where it's simulated (not a client's mirror).</summary>
    public bool Emits => Live && (_driver != null ? _driver.LocalOwner : !MirroredHere);
    public bool Feels => IsPlayer && Live && (_driver == null || _driver.LocalOwner);

    public void Drive(IOrganismDriver driver)
    {
        _driver = driver;
        if (driver == null) return;
        _simTime = Time.time;
        if (Rb) Rb.interpolation = RigidbodyInterpolation.None; // stepped by the prediction manager; its view is smoothed (PredictedTransform)
        var smoothed = GetComponent<PurrNet.Prediction.PredictedTransform>();
        _view = smoothed && smoothed.graphics && smoothed.graphics != transform ? smoothed.graphics : null;
    }

    // The drawn body of a driven organism (PredictedTransform's graphics), the cell it stood on at the last steps, and
    // its pose in that cell's space at the last two steps (when the newest was taken, and the step's length).
    [NonSerialized] Transform _view, _stepSupport, _preRbSupport;
    [NonSerialized] Vector3 _rideFrom, _rideTo;
    [NonSerialized] Quaternion _rideFromRot = Quaternion.identity, _rideToRot = Quaternion.identity;
    [NonSerialized] float _rideAt, _rideDt, _preRbRideAt, _preRbRideDt;
    [NonSerialized] public Action OnResetViewInterpolation;
    [NonSerialized] bool _wasRidingView, _hasLastShown;
    [NonSerialized] Vector3 _viewPosError, _lastShownWorldPos, _preRbWorldPos, _preRbLocalDelta;
    [NonSerialized] Quaternion _viewRotError = Quaternion.identity, _lastShownWorldRot = Quaternion.identity;
    [NonSerialized] Quaternion _preRbWorldRot = Quaternion.identity, _preRbLocalRotDelta = Quaternion.identity;

    public Transform RideSupport =>
        OnSurface && grounded.surface.nav.Surface ? grounded.surface.nav.Surface.Space
        : InState(jumping) ? jumping.launch.RideSpace : null;

    bool TrySampleRide(out Vector3 pos, out Quaternion rot)
    {
        Transform support = RideSupport;
        if (_stepSupport && support && support == _stepSupport)
        {
            float f = _rideDt > 0f ? Mathf.Clamp01((Time.unscaledTime - _rideAt) / _rideDt) : 1f;
            pos = _stepSupport.TransformPoint(Vector3.LerpUnclamped(_rideFrom, _rideTo, f));
            rot = _stepSupport.rotation * Quaternion.Slerp(_rideFromRot, _rideToRot, f);
            return true;
        }
        pos = Vector3.zero;
        rot = Quaternion.identity;
        return false;
    }

    // On a cell, per frame: the view between its last two steps' poses in the cell's space (by the time since the newer),
    // placed on the cell as it is this frame. Smooths transitions when attaching to or detaching from a moving cell.
    void RideView(float dt)
    {
        if (!_view) return;
        bool riding = TrySampleRide(out Vector3 targetPos, out Quaternion targetRot);
        if (!riding)
        {
            if (_wasRidingView) OnResetViewInterpolation?.Invoke();
            targetPos = _view.position;
            targetRot = _view.rotation;
        }

        if (riding != _wasRidingView && _hasLastShown)
        {
            Vector3 delta = _lastShownWorldPos - targetPos;
            if (delta.sqrMagnitude > 36f)
            {
                _viewPosError = Vector3.zero;
                _viewRotError = Quaternion.identity;
            }
            else
            {
                _viewPosError = Vector3.ClampMagnitude(delta, 3f);
                _viewRotError = _lastShownWorldRot * Quaternion.Inverse(targetRot);
            }
        }

        float decay = 1f - Mathf.Exp(-22f * Mathf.Max(dt, 0f));
        _viewPosError = _viewPosError.sqrMagnitude < 1e-8f ? Vector3.zero : Vector3.Lerp(_viewPosError, Vector3.zero, decay);
        _viewRotError = Quaternion.Angle(_viewRotError, Quaternion.identity) < 0.05f
            ? Quaternion.identity
            : Quaternion.Slerp(_viewRotError, Quaternion.identity, decay);

        bool adjusting = _viewPosError != Vector3.zero || _viewRotError != Quaternion.identity;
        if (riding || adjusting)
            _view.SetPositionAndRotation(targetPos + _viewPosError, _viewRotError * targetRot);

        _lastShownWorldPos = _view.position;
        _lastShownWorldRot = _view.rotation;
        _hasLastShown = true;
        _wasRidingView = riding;
    }

    // After each step: its pose in the cell's space as the newest (the one before kept, if on the same cell).
    void RecordRide(float dt)
    {
        Transform support = RideSupport;
        if (support)
        {
            Vector3 local = support.InverseTransformPoint(transform.position);
            Quaternion turn = Quaternion.Inverse(support.rotation) * transform.rotation;
            if (support == _stepSupport) { _rideFrom = _rideTo; _rideFromRot = _rideToRot; }
            else { _rideFrom = local; _rideFromRot = turn; }
            _rideTo = local;
            _rideToRot = turn;
            _rideAt = Time.unscaledTime;
            _rideDt = dt;
        }
        _stepSupport = support;
    }

    public void BeforeRollback()
    {
        _preRbSupport = _stepSupport;
        _preRbRideAt = _rideAt;
        _preRbRideDt = _rideDt;
        _preRbLocalDelta = _rideTo - _rideFrom;
        _preRbLocalRotDelta = Quaternion.Inverse(_rideFromRot) * _rideToRot;
        if (_hasLastShown)
        {
            _preRbWorldPos = _lastShownWorldPos;
            _preRbWorldRot = _lastShownWorldRot;
        }
        else if (_view)
        {
            _preRbWorldPos = _view.position;
            _preRbWorldRot = _view.rotation;
        }
        else
        {
            _preRbWorldPos = transform.position;
            _preRbWorldRot = transform.rotation;
        }
    }

    public void AfterRollback()
    {
        if (!_view) return;
        Transform support = RideSupport;
        if (support)
        {
            Vector3 local = support.InverseTransformPoint(transform.position);
            Quaternion turn = Quaternion.Inverse(support.rotation) * transform.rotation;
            _stepSupport = support;
            _rideTo = local;
            _rideToRot = turn;
            if (support == _preRbSupport)
            {
                _rideFrom = local - _preRbLocalDelta;
                _rideFromRot = turn * Quaternion.Inverse(_preRbLocalRotDelta);
                _rideAt = _preRbRideAt;
                _rideDt = _preRbRideDt;
            }
            else
            {
                _rideFrom = local;
                _rideFromRot = turn;
                _rideAt = Time.unscaledTime;
                _rideDt = Time.fixedDeltaTime;
            }
            TrySampleRide(out Vector3 newTargetPos, out Quaternion newTargetRot);
            Vector3 delta = _preRbWorldPos - newTargetPos;
            bool bigJump = delta.sqrMagnitude > 36f;
            _viewPosError = bigJump ? Vector3.zero : Vector3.ClampMagnitude(delta, 3f);
            _viewRotError = bigJump ? Quaternion.identity : _preRbWorldRot * Quaternion.Inverse(newTargetRot);
            _wasRidingView = true;
        }
        else
        {
            _stepSupport = null;
            if (_preRbSupport) OnResetViewInterpolation?.Invoke();
        }
    }

    /// <summary>One predicted step: the input as intents, then a tick, the physics side and the late side (the physics
    /// pass itself is the prediction manager's, after every step).</summary>
    public void Step(in OrganismInput input, float dt, float time)
    {
        _simTime = time; // the tick's time, the same on every machine (a per-machine clock made every snapshot differ)
        if (!enabled) return; // out of play (being swallowed: the host's capture poses it)
        _stepping = true;
        try
        {
            ApplyInput(input);
            Tick(dt);
            FixedTick(dt);
            Run(1, dt);
            PostStep(dt);
        }
        finally { _stepping = false; }
    }

    public void PostStep(float dt)
    {
        if (!enabled) return;
        // PurrDiction's PredictedTransform snapshots, smooths and restores the *Rigidbody's* pose. Kinematic (on a
        // cell) we pose the transform, which the body only takes at the next physics sync: it saved a stale
        // rotation, the View eased toward it and every rollback wrote it back (the body swung loose round its
        // pivot, the legs with it). Handed over here, at the end of every step and after physics pass.
        if (Rb && Rb.isKinematic) { Rb.position = transform.position; Rb.rotation = transform.rotation; }
        if (Live) RecordRide(dt);
    }

    // Intents a player's input carries (bit = index). Others (Seized: a white cell's) are the world's, untouched.
    static readonly string[] InputIntents = { Intent.Jump, Intent.Charge, Intent.Tether, Intent.Drill, Intent.Focus, Intent.Inject };

    static uint BitOf(string intent)
    {
        for (int i = 0; i < InputIntents.Length; i++) if (InputIntents[i] == intent) return 1u << i;
        return 0u;
    }

    /// <summary>A velocity change from outside (a rope pulling, a shove): straight onto the body, or, driven by its own
    /// machine, sent with the next input so the host applies the same in the same tick (Bodies.VelocityChange).</summary>
    public void Tug(Vector3 dv)
    {
        if (Driven && _driver.LocalOwner) { _tug += dv; return; }
        if (Rb && !Rb.isKinematic) Rb.AddForce(dv, ForceMode.VelocityChange);
    }

    void ApplyInput(in OrganismInput input)
    {
        if (input.tug.sqrMagnitude > 1e-10f && !Rb.isKinematic) Rb.linearVelocity += input.tug;
        if (input.emote != 0) StartEmote(input.emote);
        _move = Vector3.ClampMagnitude(input.move, 1f);
        if (input.aimForward.sqrMagnitude > 1e-6f) aimForward = input.aimForward;
        if (input.aimUp.sqrMagnitude > 1e-6f) aimUp = input.aimUp;
        for (int i = 0; i < InputIntents.Length; i++)
        {
            string intent = InputIntents[i];
            if (intent == Intent.Focus)
            {
                // Focus is the simulation's (the slam holds it, the snapshot carries it): input only presses it, to go
                // in, or, while held, to come out. Blocked while airborne so a stale/early tap never latches into landing.
                if (!OnSurface) { _held.Remove(intent); continue; }
                if ((input.pressed >> i & 1u) == 0) continue;
                if (_held.ContainsKey(intent)) _held.Remove(intent);
                else _pressed.Add(intent);
                continue;
            }
            if ((input.pressed >> i & 1u) != 0) _pressed.Add(intent);
            if ((input.held >> i & 1u) != 0) _held[intent] = intent == Intent.Drill ? Mathf.Max(input.drill, 1e-4f) : 1f;
            else _held.Remove(intent);
        }
    }

    /// <summary>The owner's input now: what its controller has asked of it (move, aim, holds; presses since the last).</summary>
    public void ReadInput(ref OrganismInput input)
    {
        input.move = _move;
        input.aimForward = aimForward;
        input.aimUp = aimUp;
        input.pressed |= TakePresses();
        input.held = 0;
        for (int i = 0; i < InputIntents.Length; i++)
            if (InputIntents[i] != Intent.Focus && _held.ContainsKey(InputIntents[i])) input.held |= 1u << i; // Focus: the sim's
        input.drill = Value(Intent.Drill);
        input.tug = _tug;
        _tug = Vector3.zero;
        byte emote = TakeEmote();
        if (emote != 0) input.emote = emote;
    }

    /// <summary>Presses made since the last call (a driven organism keeps them for the next input).</summary>
    public uint TakePresses() { uint b = _pressBits; _pressBits = 0; return b; }

    /// <summary>Its whole simulation state, both ways: body, rotation, sling, the state tree's place and times, every
    /// effect's state (Effect.Sync). Prediction snapshots it after each step and restores it to replay.</summary>
    public void SyncSim(NetSync s)
    {
        s.Value(ref _simTime);
        bool kinematic = Rb.isKinematic;
        // Kinematic: the transform is the truth (carried by a cell's mouth, parented: the body's pose lags it).
        Vector3 position = kinematic ? transform.position : Rb.position, velocity = kinematic ? Vector3.zero : Rb.linearVelocity;
        Quaternion rotation = kinematic ? transform.rotation : Rb.rotation, target = TargetRotation;
        s.Value(ref kinematic); s.Value(ref position); s.Value(ref velocity); s.Value(ref rotation); s.Value(ref target);
        s.Value(ref _base); s.Value(ref _lean); s.Value(ref _shown); s.Value(ref _baseValid);
        s.Value(ref up); s.Value(ref keepUpright); s.Value(ref _lastCurrent); s.Value(ref _offset);
        float sling = SlingSpeed, top = totalSpeed, sp = speed;
        Vector3 fluid = Fluid;
        s.Value(ref sling); s.Value(ref top); s.Value(ref sp); s.Value(ref fluid);
        int current = Current == null ? -1 : _allStates.IndexOf(Current);
        s.Value(ref current);
        s.Value(ref _emote); s.Value(ref _emoteAt);
        bool seized = Holding(Intent.Seized), focus = Holding(Intent.Focus);
        s.Value(ref seized); s.Value(ref focus);
        if (s.Reading)
        {
            if (seized) _held[Intent.Seized] = 1f; else _held.Remove(Intent.Seized);
            if (focus) _held[Intent.Focus] = 1f; else _held.Remove(Intent.Focus);
        }
        // Being swallowed (the host's white cell): which cell, and how small it's been squeezed.
        WhiteBloodCell captor = WhiteBloodCells.CaptorOf(this);
        bool captured = WhiteBloodCells.Captured(this);
        long captorUid = captor ? NetIds.Of(captor) : 0;
        float size = transform.lossyScale.x;
        s.Value(ref captured); s.Value(ref captorUid); s.Value(ref size);
        if (s.Reading && !NetIds.Authority)
        {
            if (captured && !WhiteBloodCells.Captured(this))
            {
                Transform t = NetIds.Find(captorUid);
                WhiteBloodCells.ShowCaptured(this, t ? t.GetComponentInChildren<WhiteBloodCell>() : null);
            }
            else if (!captured && WhiteBloodCells.Captured(this)) WhiteBloodCells.ShowFreed(this);
            if (!transform.parent && size > 1e-4f) transform.localScale = Vector3.one * size;
        }
        foreach (OrganismState st in _allStates) st.SyncTimes(s);
        foreach (Effect e in _effects) e.Sync(s);
        if (!s.Reading) return;
        Rb.isKinematic = kinematic;
        Rb.position = position;
        Rb.rotation = rotation;
        transform.SetPositionAndRotation(position, rotation);
        if (!kinematic) Rb.linearVelocity = velocity;
        TargetRotation = target;
        SlingSpeed = sling; totalSpeed = top; speed = sp; Fluid = fluid;
        Current = current >= 0 && current < _allStates.Count ? _allStates[current] : null;
        if (OnSurface) grounded.surface.Pose();
        else if (InState(jumping)) jumping.launch.PoseCrouch();
    }

    // ISurfaceContact
    [NonSerialized] WorldEntity _worldEntity;
    [NonSerialized] bool _mirroredSurfaceValid, _mirroredOnSurface;
    [NonSerialized] Vector3 _mirroredNormal = Vector3.up;
    [NonSerialized] Transform _mirroredSurface;

    bool IsMirroredEntity => MirroredHere || (_worldEntity && _worldEntity.Mirrored);

    public bool OnSurface => _mirroredSurfaceValid && IsMirroredEntity ? _mirroredOnSurface : InState(grounded);
    public Vector3 SurfaceNormal => _mirroredSurfaceValid && IsMirroredEntity ? _mirroredNormal : up;
    public Transform Surface => _mirroredSurfaceValid && IsMirroredEntity
        ? _mirroredSurface
        : OnSurface && grounded.surface.nav.Surface ? grounded.surface.nav.Surface.Space : null;

    /// <summary>Non-driven AI organism visual + surface contact state synced by NetMirror.</summary>
    public void Sync(NetSync s)
    {
        if (Driven) return;
        if (!_ready) Init();
        int current = Current == null ? -1 : _allStates.IndexOf(Current);
        bool onSurf = InState(grounded);
        Surface gSurf = onSurf ? grounded.surface.nav.Surface : null;
        long surfUid = gSurf ? NetIds.Of(gSurf) : 0;
        Transform space = gSurf ? gSurf.Space : null;
        Vector3 surfNormal = space ? space.InverseTransformDirection(up) : up;

        float sp = speed;
        s.Value(ref current);
        s.Value(ref up);
        s.Value(ref sp);
        s.Value(ref _offset);
        s.Value(ref _squash.x);
        s.Value(ref _squash.y);
        s.Value(ref onSurf);
        s.Value(ref surfUid);
        s.Value(ref surfNormal);
        if (!s.Reading) return;

        speed = sp;

        Current = current >= 0 && current < _allStates.Count ? _allStates[current] : null;
        _mirroredSurfaceValid = true;
        _mirroredOnSurface = onSurf;
        Transform found = surfUid != 0 ? NetIds.Find(surfUid) : null;
        Surface resolved = found ? found.GetComponentInChildren<Surface>() : null;
        _mirroredSurface = resolved ? resolved.Space : found;
        Vector3 worldN = _mirroredSurface ? _mirroredSurface.TransformDirection(surfNormal) : surfNormal;
        _mirroredNormal = worldN.sqrMagnitude > 1e-6f ? worldN.normalized : transform.up;
    }

    /// <summary>Every enabled organism (for systems that watch creatures, e.g. ImmuneSystem).</summary>
    public static readonly List<Organism> All = new List<Organism>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { All.Clear(); }

    [NonSerialized] internal object tickEntry; // SimulationTicker's

    // ---------------- intent ----------------

    Vector3 _move;
    readonly Dictionary<string, float> _held = new Dictionary<string, float>();
    readonly HashSet<string> _pressed = new HashSet<string>();

    /// <summary>Desired world direction, magnitude 0-1.</summary>
    public Vector3 Move { get => _move; set => _move = Vector3.ClampMagnitude(value, 1f); }
    [NonSerialized] public Vector3 aimForward = Vector3.forward, aimUp = Vector3.up;

    /// <summary>One-shot. Lives until the next state pick has seen it.</summary>
    public void Press(string intent)
    {
        uint bit = Driven && !_stepping ? BitOf(intent) : 0u; // a driven player's press goes out with its next input
        if (bit != 0) _pressBits |= bit;
        else _pressed.Add(intent);
    }
    /// <summary>Held with a value (e.g. hold progress). 0 releases.</summary>
    public void Hold(string intent, float value = 1f) { if (value > 0f) _held[intent] = value; else _held.Remove(intent); }
    public bool Pressed(string intent) => _pressed.Contains(intent);
    public bool Holding(string intent) => _held.ContainsKey(intent);
    public float Value(string intent) => _held.TryGetValue(intent, out float v) ? v : 0f;

    /// <summary>Drop move intent and momentum now. Every effect gets OnHalt.</summary>
    public void Halt()
    {
        _move = Vector3.zero;
        speed = 0f;
        foreach (Effect e in _effects) e.OnHalt();
        if (!Rb.isKinematic) Rb.linearVelocity = Rb.angularVelocity = Vector3.zero;
    }

    // ---------------- state tree ----------------

    readonly List<OrganismState> _roots = new List<OrganismState>();
    readonly List<Effect> _effects = new List<Effect>();

    /// <summary>Register a state under parent (null = root). Its Effect fields become its effects, its state fields its children.</summary>
    public void Add(OrganismState state, OrganismState parent = null)
    {
        List<OrganismState> siblings = parent != null ? parent.children : _roots;
        state.Bind(this, parent, siblings.Count);
        siblings.Add(state);
        _allStates.Add(state);
        foreach (FieldInfo field in state.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
            switch (field.GetValue(state))
            {
                case Effect e: e.Bind(state); state.effects.Add(e); _effects.Add(e); break;
                case OrganismState child: Add(child, state); break;
            }
    }

    /// <summary>Re-pick now; exit/enter only the levels that change.</summary>
    public void Refresh()
    {
        OrganismState next = Pick(_roots);
        if (next == Current) return;

        OrganismState prev = Current, common = prev;
        while (common != null && (next == null || !next.Is(common))) common = common.Parent;
        if (common == null) totalSpeed = 0f; // new family

        for (OrganismState s = prev; s != common; s = s.Parent) s.Exit();
        Current = next;
        if (next != null)
            for (int i = common != null ? common.Chain.Length : 0; i < next.Chain.Length; i++) next.Chain[i].Enter();
        if (_driver == null) ShowState(); // driven: Present shows the net change once a frame
    }

    // StateChanged is presentation (the player's camera, focus sweep, head view, button): once per change of what's
    // shown. A driven organism's replays re-run its transitions (a rollback restores the state silently, the replay
    // enters it again, a mispredicted one leaves it): fired from SetState they flipped focus on and off, the sweep
    // showed or not by whichever came last and the head view / injection got cancelled. Driven, it's the per-frame net
    // change (Present).
    [NonSerialized] OrganismState _shownState;

    void ShowState()
    {
        if (Current == _shownState) return;
        OrganismState was = _shownState;
        _shownState = Current;
        StateChanged?.Invoke(was, Current);
    }

    // Highest-weight valid option (ties go to the later one), then descend into its children.
    static OrganismState Pick(List<OrganismState> options)
    {
        OrganismState best = null;
        foreach (OrganismState s in options)
            if (s.Valid && (best == null || s.Weight >= best.Weight)) best = s;
        return best == null ? null : Pick(best.children) ?? best;
    }

    // Root first. Stops if anything switched the state.
    void Run(int phase, float dt)
    {
        OrganismState leaf = Current;
        if (leaf == null) return;
        foreach (OrganismState s in leaf.Chain)
            foreach (Effect e in s.effects)
            {
                if (Current != leaf) return;
                if (phase == 0) e.Tick(dt); else if (phase == 1) e.LateTick(dt); else e.FixedTick(dt);
            }
    }

    // ---------------- lifecycle and ticks ----------------

    [NonSerialized] bool _ready;

    void Awake() => Init();

    // Awake's setup. A mid-play script reload doesn't re-run Awake: OnEnable calls this then (plain C# state).
    void Init()
    {
        _ready = true;
        TryGetComponent(out _worldEntity);
        Rb = GetComponent<Rigidbody>();
        Rb.constraints = RigidbodyConstraints.FreezeRotation;
        Rb.useGravity = false;
        Rb.interpolation = RigidbodyInterpolation.Interpolate;
        // A dash moves ~0.6 m a step, past a thin part of a cell. Continuous / ContinuousDynamic only sweep against
        // static (or CCD) bodies and cells are dynamic; speculative covers everything and allows kinematic.
        Rb.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
        TargetRotation = RotTarget.rotation;
        Add(flying);
        Add(grounded);
        Add(jumping);
    }

    void OnEnable()
    {
        if (!_ready) // after a script reload: land again where it stood, holding what it held
        {
            Init();
            if (_carriedHeld != null)
                for (int i = 0; i < _carriedHeld.Length; i++)
                    if (_carriedHeld[i] != Intent.Seized) // the white cell asserts it again, or it could never land again
                        _held[_carriedHeld[i]] = _carriedValues[i];
            _carriedHeld = null;
            _carriedValues = null;
            Reland();
        }
        SimulationTicker.Register(this);
        All.Add(this);
    }

    void OnDisable()
    {
        if (ScriptReload.Pending) Carry();
        SimulationTicker.Unregister(this);
        All.Remove(this);
        if (_visual) _visual.localPosition = _visualHome;
        _offset = 0f;
    }

    public void Tick(float dt)
    {
        if (_relandUntil > 0f && !Reland()) return; // frozen (no state) until it stands where it stood
        Refresh();
        speed = Rb.isKinematic ? 0f : Rb.linearVelocity.magnitude;
        Run(0, dt);
        _pressed.Clear(); // presses made later this frame wait for the next pick

        float top = 0f;
        if (Current != null)
            foreach (OrganismState s in Current.Chain)
                foreach (Effect e in s.effects) top = Mathf.Max(top, e.TopSpeed);
        if (top > 0f) totalSpeed = top;

        UpdateLean(dt);
        Rotate(RotationWeight(dt));
    }

    public void LateTick(float dt)
    {
        Run(1, dt);
        ApplyBodyOffset(dt);
    }

    public void FixedTick(float dt)
    {
        StepStart = Rb.position;
        // The blood + the currents (streams, whirlpools: Vessel.Currents). Caught by a strengthening current (riding into
        // a stream, round a whirlpool) the body takes its change at once; as one weakens (steering out) it keeps the
        // speed it had: the slingshot (Thrust then bleeds the extra off slowly).
        Vector3 current = Vessel.CurrentAt(Rb.position);
        if (!Rb.isKinematic)
        {
            if (current.sqrMagnitude >= _lastCurrent.sqrMagnitude - 1f) Rb.linearVelocity += current - _lastCurrent; // caught
            else SlingSpeed = Mathf.Min(MaxCarry, SlingSpeed + (_lastCurrent.magnitude - current.magnitude));             // kept
        }
        SlingSpeed = Rb.isKinematic ? 0f : Mathf.Max(0f, SlingSpeed - (SlingSpeed * SlingDecay + CarryBleed) * dt);
        _lastCurrent = Rb.isKinematic ? Vector3.zero : current;
        Fluid = Vessel.FlowAt(Rb.position) + current;
        Run(2, dt);
        if (Driven && Vessel.Active) Vessel.Active.StepOrganismWall(this, dt);
        // Dynamic root (no separate body child): rotate through physics so interpolation doesn't fight it.
        if (RotatesRoot && !Rb.isKinematic) Rb.MoveRotation(Quaternion.Slerp(Rb.rotation, _lean * Wanted, RotationWeight(dt)));
    }

    void OnCollisionEnter(Collision c) { foreach (Effect e in _effects) e.OnCollision(c); }

    // A touchdown refused on contact (still Jumping, seized...) would wait for a fresh contact: resting on the cell it
    // stayed "flying" for seconds. Retry while touching (returns at once when attached; grounded = kinematic, no contacts).
    void OnCollisionStay(Collision c)
    {
        if (!grounded.surface.Attached) grounded.surface.OnCollision(c);
    }

    /// <summary>Dynamic again (Kinematic's exit, or a re-landing that gave up).</summary>
    internal void Unfreeze(RigidbodyInterpolation interpolation = RigidbodyInterpolation.Interpolate)
    {
        Rb.isKinematic = false;
        Rb.useGravity = false;
        Rb.interpolation = Driven ? RigidbodyInterpolation.None : interpolation;
    }

    // ---------------- footing: landing again after a load (IWorldState) or a script reload ----------------
    // The surface it stood on (SaveRef) and where, in that surface's space. Re-landed once that surface exists (it
    // may spawn after this one), frozen meanwhile; after 3 s it gives up and floats.

    [Serializable] struct Footing { public string on; public Vector3 point; }

    [SerializeField, HideInInspector] Footing _footing;
    [SerializeField, HideInInspector] string[] _carriedHeld; // intents held at a script reload
    [SerializeField, HideInInspector] float[] _carriedValues;
    [NonSerialized] float _relandUntil;

    Footing Here()
    {
        Surface s = OnSurface ? grounded.surface.nav.Surface : null;
        string on = SaveRef.Of(s);
        if (on.Length == 0) return default;
        Transform t = s.transform;
        Vector3 at = transform.position - up * grounded.surface.nav.hoverHeight;
        return new Footing { on = on, point = t.InverseTransformPoint(at) };
    }

    void Carry()
    {
        _footing = Here();
        _carriedHeld = new string[_held.Count];
        _carriedValues = new float[_held.Count];
        _held.Keys.CopyTo(_carriedHeld, 0);
        _held.Values.CopyTo(_carriedValues, 0);
    }

    string IWorldState.SaveState() { Footing f = Here(); return f.on == null ? "" : JsonUtility.ToJson(f); }
    void IWorldState.LoadState(string state) { _footing = JsonUtility.FromJson<Footing>(state); Reland(); }
    bool IWorldState.Pinned => false;

    // Lands where _footing says (into Grounded and whichever child its held intents pick). False while waiting.
    bool Reland()
    {
        if (string.IsNullOrEmpty(_footing.on)) { _relandUntil = 0f; Unfreeze(Rb.interpolation); return true; }
        if (_relandUntil <= 0f) _relandUntil = Time.time + 3f;
        Surface s = SaveRef.Resolve<Surface>(_footing.on);
        if (s && !OnSurface)
            grounded.surface.Land(s.transform.TransformPoint(_footing.point), s);
        if (!OnSurface && Time.time < _relandUntil) return false;
        if (!OnSurface) Unfreeze(); // gone: it floats
        _footing = default;
        _relandUntil = 0f;
        return true;
    }

    // ---------------- body offset ----------------

    float _offset;
    bool _offsetDriven;
    Transform _visual;
    Vector3 _visualHome;
    Quaternion _visualHomeRotation = Quaternion.identity;
    [NonSerialized] bool _emoteTurned;

    /// <summary>Visual lift along up. Eases back to 0 on frames nothing sets it.</summary>
    public float BodyOffset { get => _offset; set { _offset = value; _offsetDriven = true; } }

    /// <summary>The player's own creature (no brain): the one whose hits the camera feels.</summary>
    public bool IsPlayer => Brain == null;

    // Squash & stretch: the visual's scale on springs, volume kept. x along up (its local y), y along its facing (local z).
    Vector2 _squash, _squashVelocity;
    Vector3 _visualScaleHome = Vector3.one;
    const float SquashSpring = 13f, SquashDamping = 0.3f; // wobbles once or twice, settles in ~0.4 s

    /// <summary>Kick the body's shape: 'alongUp' + stretches it tall, - squashes it flat; 'alongForward' + stretches it
    /// along its facing. Volume is kept; it springs back.</summary>
    public void Squash(float alongUp, float alongForward = 0f)
    {
        if (Live) _squashVelocity += new Vector2(alongUp, alongForward) * (SquashSpring * 1.6f);
    }

    // ---------------- emotes (Emotes.cs): an id and its start, simulation state (synced, so everyone sees it) ----------------

    [NonSerialized] int _emote;
    [NonSerialized] float _emoteAt;
    [NonSerialized] byte _emotePress;

    /// <summary>Plays emote 'id' (Emotes.All). Driven: it goes out with the next input, so every machine starts it on
    /// the same tick.</summary>
    public void PlayEmote(int id)
    {
        if (Emotes.Get(id) == null) return;
        if (Driven && !_stepping) _emotePress = (byte)id;
        else StartEmote(id);
    }

    public byte TakeEmote() { byte e = _emotePress; _emotePress = 0; return e; }

    void StartEmote(int id)
    {
        _emote = Emotes.Get(id) != null ? id : 0;
        _emoteAt = Now;
    }

    // The emote playing and how far in (null: none, or over).
    Emote PlayingEmote(out float t)
    {
        t = Now - _emoteAt;
        Emote e = _emote != 0 ? Emotes.Get(_emote) : null;
        if (e == null || t < 0f || t > e.Duration) return null;
        return e;
    }

    // Moving ends one (from the move it simulates with, so the same on every machine).
    void EndEmoteIfMoving()
    {
        if (_emote != 0 && _move.sqrMagnitude > 0.04f) _emote = 0;
    }

    /// <summary>The legs' part of the emote playing (SpiderLegWalker -> the GPU): false when none.</summary>
    public bool EmoteLegs(out float amount, out float phase)
    {
        amount = _legAmount;
        phase = _legPhase;
        return amount > 0.002f;
    }

    // ---- the emote as shown: blended, so nothing snaps (the user: "it should kind of be a transition") ----
    // The playing one eases in over BlendTime; one that ends, is cut short by moving or is replaced keeps playing on its
    // own clock while it eases out. Presentation only: the sim's emote state is exact; this is what's drawn.
    const float EmoteBlend = 0.25f;
    [NonSerialized] int _shownEmote, _fadeEmote;
    [NonSerialized] float _shownEmoteAt, _fadeEmoteAt, _emoteWeight, _fadeWeight, _legAmount, _legPhase;

    // This frame's emote pose (bob, spin, legs), blended; true if any is showing.
    bool BlendEmotes(float dt, out float bob, out float spin)
    {
        Emote now = PlayingEmote(out _);
        int id = now != null ? _emote : 0;
        if (id != _shownEmote || (id != 0 && _emoteAt != _shownEmoteAt))
        {
            if (_shownEmote != 0 && _emoteWeight > _fadeWeight) { _fadeEmote = _shownEmote; _fadeEmoteAt = _shownEmoteAt; _fadeWeight = _emoteWeight; }
            _shownEmote = id;
            _shownEmoteAt = _emoteAt;
            _emoteWeight = 0f;
        }
        float step = dt / EmoteBlend;
        _emoteWeight = Mathf.MoveTowards(_emoteWeight, id != 0 ? 1f : 0f, step);
        _fadeWeight = Mathf.MoveTowards(_fadeWeight, 0f, step);
        if (_fadeWeight <= 0f) _fadeEmote = 0;
        bob = spin = 0f;
        _legAmount = _legPhase = 0f;
        Pose(_shownEmote, _shownEmoteAt, _emoteWeight, ref bob, ref spin);
        Pose(_fadeEmote, _fadeEmoteAt, _fadeWeight, ref bob, ref spin);
        return _emoteWeight > 0f || _fadeWeight > 0f;
    }

    // One emote's pose at its own time (held at its end once past it), weighted in.
    void Pose(int id, float startedAt, float weight, ref float bob, ref float spin)
    {
        Emote e = weight > 0f ? Emotes.Get(id) : null;
        if (e == null) return;
        float t = Mathf.Clamp(Now - startedAt, 0f, e.Duration);
        e.Body(t, out float b, out float s);
        bob += b * weight;
        spin += Mathf.DeltaAngle(0f, s) * weight; // the short way round (a spin cut short turns back, not unwinds)
        if (e.Legs(t, out float amount, out float phase) && amount * weight > _legAmount) { _legAmount = amount * weight; _legPhase = phase; }
    }

    /// <summary>A driven organism's per-frame look (its steps run at the tick rate): the body offset and squash.</summary>
    public void Present(float dt)
    {
        ShowState();
        RideView(dt);
        ApplyBodyOffset(dt);
    }

    /// <summary>Client mirror: updates display state and body offset each frame before SpiderLegWalker runs.</summary>
    public void PresentMirrored(float dt)
    {
        ShowState();
        ApplyBodyOffset(dt);
    }

    void ApplyBodyOffset(float dt)
    {
        Transform target = visual && visual != transform ? visual : body && body != transform ? body : null;
        if (target != _visual)
        {
            if (_visual) { _visual.localPosition = _visualHome; _visual.localScale = _visualScaleHome; if (_emoteTurned) _visual.localRotation = _visualHomeRotation; }
            _visual = target;
            if (target) { _visualHome = target.localPosition; _visualScaleHome = target.localScale; _visualHomeRotation = target.localRotation; }
        }
        EndEmoteIfMoving();
        if (!_offsetDriven) _offset = Mathf.Abs(_offset) < 5e-4f ? 0f : Mathf.Lerp(_offset, 0f, 1f - Mathf.Exp(-OffsetReturnSpeed * dt));
        _offsetDriven = false;
        if (!_visual || (Driven && _visual == _view)) return;
        Vector3 world = up * _offset;
        // An emote's body: a bob along up, a turn round it (the drawn model only: the legs' ring never uses its turn).
        // Written only while one shows (and once after, back home): other creatures' visuals are turned by their own code.
        if (BlendEmotes(dt, out float bob, out float spin))
        {
            world += up * bob;
            Vector3 axis = _visual.parent ? _visual.parent.InverseTransformDirection(up) : up;
            _visual.localRotation = Quaternion.AngleAxis(spin, axis) * _visualHomeRotation;
            _emoteTurned = true;
        }
        else if (_emoteTurned) { _visual.localRotation = _visualHomeRotation; _emoteTurned = false; }
        _visual.localPosition = _visualHome + (_visual.parent ? _visual.parent.InverseTransformVector(world) : world);

        float h = Mathf.Min(dt, 0.05f);
        _squashVelocity += (-SquashSpring * SquashSpring * _squash - 2f * SquashDamping * SquashSpring * _squashVelocity) * h;
        _squash += _squashVelocity * h;
        if (_squash.sqrMagnitude < 1e-8f && _squashVelocity.sqrMagnitude < 1e-6f) _squash = _squashVelocity = Vector2.zero;
        float tall = Mathf.Max(0.3f, 1f + _squash.x), along = Mathf.Max(0.3f, 1f + _squash.y);
        _visual.localScale = Vector3.Scale(_visualScaleHome, new Vector3(1f / Mathf.Sqrt(tall * along), tall / Mathf.Sqrt(along), along / Mathf.Sqrt(tall)));
    }

    // ---------------- rotation: states aim TargetRotation; a restraint caps it; a lean goes on top ----------------

    public Quaternion TargetRotation { get; set; } = Quaternion.identity;
    public Transform RotTarget => body ? body : transform;

    /// <summary>The transform that carries the body as seen: turned, leaned and lifted by BodyOffset (the visual child
    /// if it sits under the turning one). Things riding the body follow this.</summary>
    public Transform Shown => visual && visual != transform && visual.IsChildOf(RotTarget) ? visual : RotTarget;

    /// <summary>Hold the up axis exactly on the target's; only the heading around it eases (easing the whole rotation
    /// tilts on curved surfaces).</summary>
    [NonSerialized] public bool keepUpright;

    // Body unset, or the Rigidbody's own object: rotation belongs to physics while dynamic. Writing the transform of an
    // interpolated Rigidbody every frame fights interpolation (sticks / jitters with frame timing). Real bug.
    bool RotatesRoot => !body || body == transform;

    /// <summary>Aim the flying lead axis (down) along a direction, rolled by aimUp.</summary>
    public void Face(Vector3 direction)
    {
        if (direction.sqrMagnitude < 1e-6f) return;
        TargetRotation = SafeLookRotation(direction.normalized, aimUp) * Quaternion.Inverse(Quaternion.LookRotation(LeadAxis, AnyPerpendicular(LeadAxis)));
    }

    Quaternion _base = Quaternion.identity, _shown = Quaternion.identity, _lean = Quaternion.identity;
    bool _baseValid;

    /// <summary>Ease toward TargetRotation. t = 1 snaps. The lean, if any, goes on top.</summary>
    public void Rotate(float t)
    {
        // Ease the un-leaned rotation, so the lean never feeds back into what the states want. Something else turned
        // the body since we last did (physics, a snap): start from there.
        Quaternion current = RotTarget.rotation;
        if (!_baseValid || Quaternion.Angle(current, _shown) > 0.05f) _base = Quaternion.Inverse(_lean) * current;
        _base = keepUpright ? Upright(_base, t) : Quaternion.Slerp(_base, Wanted, t);
        _baseValid = true;
        _shown = _lean * _base;
        if (!RotatesRoot) body.rotation = _shown;
        else if (Rb.isKinematic) transform.rotation = _shown; // dynamic: MoveRotation owns it
    }

    // Wanted's up taken whole, the heading turned only part of the way to it.
    Quaternion Upright(Quaternion from, float t)
    {
        Quaternion target = Wanted;
        Vector3 axis = target * Vector3.up;
        Vector3 want = Vector3.ProjectOnPlane(target * Vector3.forward, axis);
        Vector3 have = Vector3.ProjectOnPlane(from * Vector3.forward, axis);
        if (have.sqrMagnitude < 1e-6f) have = Vector3.ProjectOnPlane(from * Vector3.up, axis); // nose along the axis
        if (have.sqrMagnitude < 1e-6f || want.sqrMagnitude < 1e-6f) return target;
        have.Normalize();
        want.Normalize();
        return Quaternion.LookRotation(Vector3.RotateTowards(have, want, Vector3.Angle(have, want) * Mathf.Deg2Rad * t, 0f), axis);
    }

    public float RotationWeight(float dt) => 1f - Mathf.Exp(-RotationSharpness * dt);

    Quaternion _restraint = Quaternion.identity;
    float _restraintAngle = -1f; // < 0: free

    /// <summary>Something holds the body (a white cell's mouth): it turns at most maxAngle (degrees) from 'rotation'.
    /// Update it as the hold moves; ClearRestraint lets go.</summary>
    public void Restrain(Quaternion rotation, float maxAngle) { _restraint = rotation; _restraintAngle = Mathf.Max(maxAngle, 0f); }
    public void ClearRestraint() => _restraintAngle = -1f;
    Quaternion Wanted => _restraintAngle < 0f ? TargetRotation : Quaternion.RotateTowards(_restraint, TargetRotation, _restraintAngle);

    bool _leanAsked;
    Vector3 _leanAxis, _leanToward; // axis in the body's frame; direction in world
    float _leanStrength;

    /// <summary>Ask for the body to turn so 'axis' (world, on the body now) points more toward 'toward', strength 0-1 of
    /// the max lean (30°), on top of the states' rotation. Ask every frame it applies; unasked it eases back (a rope
    /// turning the body to follow it).</summary>
    public void Lean(Vector3 axis, Vector3 toward, float strength)
    {
        if (axis.sqrMagnitude < 1e-8f || toward.sqrMagnitude < 1e-8f) return;
        _leanAxis = Quaternion.Inverse(RotTarget.rotation) * axis.normalized;
        _leanToward = toward.normalized;
        _leanStrength = Mathf.Clamp01(strength);
        _leanAsked = true;
    }

    void UpdateLean(float dt)
    {
        Quaternion goal = Quaternion.identity;
        if (_leanAsked && _leanStrength > 0f)
            goal = Quaternion.RotateTowards(Quaternion.identity, Quaternion.FromToRotation(_base * _leanAxis, _leanToward), MaxLean * _leanStrength);
        _leanAsked = false;
        _lean = Quaternion.Slerp(_lean, goal, 1f - Mathf.Exp(-LeanSpeed * dt));
    }

    // ---------------- math ----------------

    public static Quaternion SafeLookRotation(Vector3 forward, Vector3 up) =>
        Quaternion.LookRotation(forward, up.sqrMagnitude < 1e-6f || Mathf.Abs(Vector3.Dot(forward, up.normalized)) > 0.999f ? AnyPerpendicular(forward) : up);

    public static Vector3 AnyPerpendicular(Vector3 v) => Vector3.Cross(v, Mathf.Abs(v.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
}

/// <summary>
/// Base for AI controllers (VirusAI, RoundVirusAI; a new creature's AI derives from it): binds as its Organism's Brain,
/// thinks on a staggered timer, eases Move toward each decision, flies through PathManager's field. Init is Awake's
/// work, run from OnEnable when missing (a script reload re-runs only OnEnable).
/// </summary>
[RequireComponent(typeof(Organism))]
public abstract class OrganismBrain : MonoBehaviour, IOrganismBrain
{
    [NonSerialized] protected Organism _o;
    [NonSerialized] protected int _selfId;
    [NonSerialized] float _nextThink;
    protected Vector3 _move, _steer; // this think's decision; eased toward it every tick

    public Organism Organism => _o;
    protected abstract float ThinkInterval { get; }
    public abstract void BrainTick(float dt);

    protected virtual void Init()
    {
        _o = GetComponent<Organism>();
        _selfId = PathManager.Id(this);
        _nextThink = Time.time + UnityEngine.Random.value * ThinkInterval; // stagger
    }

    protected virtual void OnEnable()
    {
        if (!_o) Init();
        _o.Brain = this;
    }

    protected virtual void OnDisable()
    {
        if (_o.Brain == (IOrganismBrain)this) _o.Brain = null;
        _move = _steer = Vector3.zero;
    }

    protected bool ThinkDue()
    {
        if (Time.time < _nextThink) return false;
        _nextThink = Time.time + ThinkInterval;
        return true;
    }

    protected void ThinkNow() => _nextThink = 0f;

    // Eased toward the decision: a snap every think turned crowd pushes into a shiver.
    protected Vector3 Steer(float dt, float seconds) => _steer = Vector3.Lerp(_steer, _move, 1f - Mathf.Exp(-dt / seconds));

    /// <summary>Unit direction through PathManager's flow field toward 'goal' (ignore / ignore2: bodies that aren't
    /// obstacles, e.g. the cell it lands on), relative to the blood; straight at it without one.</summary>
    protected Vector3 Fly(Vector3 pos, Vector3 goal, int ignore = 0, int ignore2 = 0)
    {
        Vector3 to = goal - pos;
        if (to.sqrMagnitude < 1e-6f) return Vector3.zero;
        return PathManager.I ? PathManager.I.GetDirection(pos, goal, _selfId, ignore, ignore2, _o.Fluid) : to.normalized;
    }

    /// <summary>The point on a cell's surface nearest 'near' (any shape: its convex pieces), else its middle.</summary>
    protected static Vector3 SurfacePoint(Surface cell, Vector3 near) =>
        cell.Colliders.Length > 0 ? cell.ClosestPoint(near) : cell.transform.position;
}
