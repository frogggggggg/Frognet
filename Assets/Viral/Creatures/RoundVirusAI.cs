using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// A wild round virus (its Organism's brain): drifts, rolls about on cells, now and then sinks into one to infect it
/// (CellInfection), and dashes about to shake antibodies off. Population bounded (<see cref="Ready"/>,
/// CellInfection.Yield). Notes and costs: Creatures/CLAUDE.md (Pathogens).
/// </summary>
[RequireComponent(typeof(Organism))]
public class RoundVirusAI : OrganismBrain, IWorldState
{
    [Tooltip("The child that rolls (holds the mesh). Turned in world space, so the body's own turning doesn't show on it.")]
    public Transform ball;
    public CellInfection.Strain strain = new CellInfection.Strain();

    // Tuning (RoundVirus.prefab). Ranges are random picks; times in seconds.
    const float Radius = 0.6f, AirSpin = 35f, RollOut = 1f;        // rolling radius (m), air tumble (deg/s), landing roll-on
    const float DriftThrottle = 0.3f, RoamThrottle = 0.6f, SenseRange = 45f, GiveUpTime = 20f;
    const float DecideInterval = 4f, RoamChance = 0.3f, InfectChance = 0.35f, EnterTime = 2.5f;
    internal const int MaxInfections = 3; // cells infected at once (around the player) past which none goes to infect
    static readonly Vector2 WanderTime = new Vector2(2f, 5f), RoamTime = new Vector2(4f, 10f), ShakeInterval = new Vector2(0.5f, 1.2f);
    static readonly Vector2 FirstCooldown = new Vector2(15f, 60f), BornCooldown = new Vector2(50f, 90f); // world-made / burst out

    protected override float ThinkInterval => 0.2f;

    /// <summary>Every live round virus (the population CellInfection.Yield counts).</summary>
    public static readonly List<RoundVirusAI> All = new List<RoundVirusAI>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { All.Clear(); }

    static readonly Collider[] s_hits = new Collider[256]; // static-ok: scratch, cleared after each use

    enum Mode { Drift, Roam, Infect, Enter, Shake }

    Mode _mode;
    [SerializeField, HideInInspector] double _readyAt; // CellInfection.Now when it may infect (0: unset; kept through a script reload)
    float _nextDecide, _nextWander, _nextShake, _modeUntil, _giveUpAt, _landedAt, _sink;
    Vector3 _wander = Vector3.forward, _airVelocity, _momentum; // momentum: the Move it landed with, fading over RollOut
    Surface _cell; // where it's going (Roam / Infect) / rolling (Roam)
    int _cellId;
    bool _wasGrounded;
    // The roll: the ball's world rotation, turned by the distance rolled over the cell under it (not by the cell's own
    // drift), kept spinning in the air.
    Quaternion _roll;
    Transform _rollOn;
    Vector3 _rollLocal, _spin, _tumble;

    protected override void Init()
    {
        base.Init();
        if (_readyAt == 0) _readyAt = CellInfection.Now + Random.Range(FirstCooldown.x, FirstCooldown.y);
        _nextDecide = Time.time + Random.Range(0.3f, 1f) * DecideInterval;
        _wander = Random.onUnitSphere;
        _tumble = Random.onUnitSphere;
        if (!TryGetComponent(out Selectable _)) // Try*: a missed GetComponent allocates an error in the editor
            Selectable.Add(gameObject, Selectable.Category.Target, "Round Virus", CommandBoard.Jobs.Attack | CommandBoard.Jobs.MoveTo);
    }

    protected override void OnEnable() { base.OnEnable(); All.Add(this); }

    protected override void OnDisable()
    {
        base.OnDisable();
        All.Remove(this);
        _o.Hold(Intent.Focus, 0f);
        _mode = Mode.Drift;
    }

    /// <summary>A new one (CellInfection's burst) at 'position' moving at 'velocity': streamed and saved if the
    /// WorldStreamer knows 'key', else a copy of ViralBuildAssets.pathogens' prefab of that name. Can't infect for a while.</summary>
    public static RoundVirusAI Spawn(string key, Vector3 position, Vector3 velocity)
    {
        GameObject go = WorldStreamer.Active ? WorldStreamer.Instance.SpawnNew(key, position) : null;
        ViralBuildAssets assets = ViralBuildAssets.Instance;
        if (!go && assets && assets.pathogens != null)
            foreach (GameObject p in assets.pathogens)
                if (p && p.name == key) { go = Instantiate(p, position, Random.rotationUniform); break; }
        if (!go || !go.TryGetComponent(out RoundVirusAI ai)) return null;

        ai._readyAt = CellInfection.Now + Random.Range(BornCooldown.x, BornCooldown.y);
        ai._nextDecide = Time.time + DecideInterval; // drift clear of the debris first
        ai._wander = velocity.sqrMagnitude > 1e-4f ? velocity.normalized : Random.onUnitSphere;
        ai._tumble = Random.onUnitSphere;
        ai._spin = ai._tumble * (AirSpin * 6f * Mathf.Deg2Rad); // flung out spinning
        if (ai._o.Rb && !ai._o.Rb.isKinematic) ai._o.Rb.linearVelocity = velocity;
        return ai;
    }

    /// <summary>May go and infect now: cooldown over, nothing stuck on it, room for another infection and its brood.</summary>
    public bool Ready =>
        CellInfection.Now >= _readyAt && AntibodyHold.CountOn(_o) == 0 &&
        CellInfection.All.Count < MaxInfections && All.Count + CellInfection.All.Count < strain.maxPopulation;

    public override void BrainTick(float dt)
    {
        Roll(dt);
        bool grounded = _o.OnSurface;
        if (grounded != _wasGrounded)
        {
            _wasGrounded = grounded;
            if (grounded) Landed();
            else _tumble = Random.onUnitSphere;
        }
        if (!grounded && _o.Rb && !_o.Rb.isKinematic) _airVelocity = _o.Rb.linearVelocity - _o.Fluid;
        if (ThinkDue()) Think(grounded);

        if (_mode == Mode.Enter) { Entering(dt); return; }
        // Ease toward the decision, plus what's left of the landing's momentum (a ball rolls on).
        Vector3 move = Steer(dt, 0.25f);
        float left = grounded ? 1f - (Time.time - _landedAt) / RollOut : 0f;
        if (left > 0f) move += _momentum * (left * left);
        _o.Move = move;
        if (_move.sqrMagnitude > 1e-4f) _o.aimForward = _move.normalized;
    }

    void Landed()
    {
        _landedAt = Time.time;
        float top = Mathf.Max(_o.grounded.moving.crawl.speed, 0.5f);
        _momentum = Vector3.ClampMagnitude(Vector3.ProjectOnPlane(_airVelocity, _o.up) / top, 1f);
        if (_mode != Mode.Roam && _mode != Mode.Drift) return;
        Go(_o.grounded.surface.nav.Surface, Mode.Roam); // wherever it came down, it rolls about there a while
        _modeUntil = Time.time + Random.Range(RoamTime.x, RoamTime.y);
    }

    void Think(bool grounded)
    {
        if (WhiteBloodCells.Gripped(_o) || WhiteBloodCells.Captured(_o))
        {
            if (_mode == Mode.Enter) StopEntering(false);
            _move = Vector3.zero;
            return;
        }
        bool coated = AntibodyHold.CountOn(_o) > 0;
        if (_mode == Mode.Enter)
        {
            if (coated) StopEntering(true); // an antibody stuck on: it can't get in like that
            return;
        }
        if (coated && _mode != Mode.Shake) Switch(Mode.Shake);

        Vector3 pos = transform.position;
        float now = Time.time;
        if (now >= _nextWander)
        {
            _nextWander = now + Random.Range(WanderTime.x, WanderTime.y);
            _wander = (_wander + Random.onUnitSphere * 1.2f).normalized;
        }
        Surface on = grounded ? _o.grounded.surface.nav.Surface : null;
        switch (_mode)
        {
            case Mode.Shake:
                if (!coated) { Switch(Mode.Drift); break; }
                if (grounded) { _o.Press(Intent.Jump); break; }
                _move = _wander;
                if (now < _nextShake) break;
                _nextShake = now + Random.Range(ShakeInterval.x, ShakeInterval.y);
                _wander = Vector3.Slerp(_wander, Random.onUnitSphere, 0.7f).normalized; // a jink, not a straight run
                _o.aimForward = _move = _wander;
                _o.Press(Intent.Charge);
                break;

            case Mode.Roam:
                if (!_cell) Switch(Mode.Drift);
                else if (!grounded) { if (now >= _giveUpAt) Switch(Mode.Drift); else _move = Fly(pos, SurfacePoint(_cell, pos), _cellId) * 0.7f; }
                else if (on != _cell || now >= _modeUntil) TakeOff();
                else
                {
                    _move = RollAbout() * RoamThrottle;
                    if (now >= _nextDecide) Decide(pos);
                }
                break;

            case Mode.Infect:
                if (!_cell || CellInfection.On(_cell) || CellBurst.Bursting(_cell.transform) || now >= _giveUpAt)
                {
                    if (grounded) TakeOff(); else Switch(Mode.Drift);
                }
                else if (!grounded) _move = Fly(pos, SurfacePoint(_cell, pos), _cellId);
                else if (on == _cell) StartEntering();
                else _o.Press(Intent.Jump); // came down on the wrong one
                break;

            default: // Drift
                if (grounded) { TakeOff(); break; }
                _move = Fly(pos, pos + _wander * 15f) * DriftThrottle;
                if (now >= _nextDecide) Decide(pos);
                break;
        }
    }

    void Switch(Mode mode)
    {
        _mode = mode;
        if (mode == Mode.Drift || mode == Mode.Shake) _cell = null;
        _giveUpAt = Time.time + GiveUpTime;
        _nextShake = Time.time;
    }

    void TakeOff()
    {
        _o.Press(Intent.Jump);
        Switch(Mode.Drift);
        _nextDecide = Time.time + DecideInterval; // off for a while before the next landing
    }

    // Roam a nearby cell, or go and infect one.
    void Decide(Vector3 pos)
    {
        _nextDecide = Time.time + DecideInterval * Random.Range(0.7f, 1.3f);
        float crowd = strain.maxPopulation > 0 ? Mathf.Clamp01((float)All.Count / strain.maxPopulation) : 1f;
        Surface target;
        if (Ready && Random.value < InfectChance * (1f - crowd) && (target = NearestCell(pos, true)))
        {
            Go(target, Mode.Infect);
            return;
        }
        if (_mode != Mode.Drift || Random.value >= RoamChance || !(target = NearestCell(pos, false))) return;
        bool onIt = _o.OnSurface && _o.grounded.surface.nav.Surface == target;
        Go(target, Mode.Roam);
        if (!onIt) _modeUntil = float.MaxValue; // the clock starts on landing
    }

    void Go(Surface cell, Mode mode)
    {
        Switch(mode);
        _cell = cell;
        _cellId = cell ? PathManager.Id(cell) : 0;
    }

    // A cell within SenseRange (one overlap; a cell's pieces count once): the nearest give or take a little, so a crowd
    // doesn't all pick the same one. 'infect': only ones nobody's in, not bursting, not yours.
    Surface NearestCell(Vector3 pos, bool infect)
    {
        int n = Physics.OverlapSphereNonAlloc(pos, SenseRange, s_hits, ~0, QueryTriggerInteraction.Ignore);
        Surface best = null, last = null;
        float bestScore = float.MaxValue;
        for (int i = 0; i < n; i++)
        {
            Surface s = s_hits[i].GetComponentInParent<Surface>();
            s_hits[i] = null;
            if (!s || s == last || !s.isCell) continue;
            last = s;
            if (infect && (CellInfection.On(s) || CellBurst.Bursting(s.transform) || s.TryGetComponent(out CellSignal signal) && signal.Converted)) continue;
            float score = (s.transform.position - pos).sqrMagnitude * Random.Range(1f, 2f);
            if (score < bestScore) { bestScore = score; best = s; }
        }
        return best;
    }

    // Wandering heading flattened onto the surface (what Crawl expects).
    Vector3 RollAbout()
    {
        NavSurface nav = _o.grounded.surface.nav;
        Vector3 flat = Vector3.ProjectOnPlane(_wander, nav.Normal);
        return flat.sqrMagnitude < 1e-4f ? nav.Heading : flat.normalized;
    }

    // ---------------- getting in: holds Focus (halts it; the immune system hears drilling), sinks, spinning ----------------

    void StartEntering()
    {
        _mode = Mode.Enter;
        _sink = 0f;
        _move = _steer = Vector3.zero;
        _o.Move = Vector3.zero;
        _o.Hold(Intent.Focus);
        _cell.Impact(transform.position - _o.up * _o.grounded.surface.nav.hoverHeight, 3f);
    }

    void Entering(float dt)
    {
        _o.Move = Vector3.zero;
        if (!_o.OnSurface || !_cell || _o.grounded.surface.nav.Surface != _cell || CellInfection.On(_cell))
        {
            StopEntering(false); // knocked off, plucked off, or someone else got in first
            return;
        }
        _sink = Mathf.Min(1f, _sink + dt / EnterTime);
        float s = _sink * _sink * (3f - 2f * _sink);
        float hover = _o.grounded.surface.nav.hoverHeight;
        _o.BodyOffset = -(Radius * 2.2f + hover) * s; // down past its own size
        _spin = _o.up * (Mathf.Lerp(60f, 400f, s) * Mathf.Deg2Rad);
        if (_sink < 1f) return;
        if (CellInfection.Begin(_cell, transform.position - _o.up * hover, _o.up, strain)) Destroy(gameObject); // gave itself up inside
        else StopEntering(false);
    }

    void StopEntering(bool coated)
    {
        _o.Hold(Intent.Focus, 0f);
        _sink = 0f;
        Switch(coated ? Mode.Shake : Mode.Drift);
        if (_o.OnSurface) _o.Press(Intent.Jump);
    }

    // ---------------- rolling ----------------

    void Roll(float dt)
    {
        if (!ball || dt <= 0f) return;
        if (_roll.x == 0f && _roll.y == 0f && _roll.z == 0f && _roll.w == 0f) _roll = ball.rotation; // new, or a script reload wiped it

        Vector3 pos = transform.position;
        Transform on = _o.OnSurface ? _o.Surface : null;
        float angle; // radians
        Vector3 axis;
        if (on && _mode != Mode.Enter)
        {
            // By how far it went over the cell under it, so the cell's own drift doesn't spin it.
            Vector3 flat = Vector3.ProjectOnPlane(on == _rollOn ? pos - on.TransformPoint(_rollLocal) : Vector3.zero, _o.up);
            float d = flat.magnitude;
            axis = d > 1e-5f ? Vector3.Cross(_o.up, flat / d) : Vector3.zero;
            angle = d / Radius;
            _spin = axis * (angle / dt); // carried into the air when it leaves
        }
        else
        {
            if (_mode != Mode.Enter) _spin = Vector3.Lerp(_spin, _tumble * (AirSpin * Mathf.Deg2Rad), 1f - Mathf.Exp(-0.8f * dt));
            float w = _spin.magnitude;
            axis = w > 1e-5f ? _spin / w : Vector3.zero;
            angle = w * dt;
        }
        _rollOn = on;
        if (on) _rollLocal = on.InverseTransformPoint(pos);
        if (angle > 1e-5f && axis != Vector3.zero) _roll = Quaternion.AngleAxis(angle * Mathf.Rad2Deg, axis) * _roll;
        ball.rotation = _roll = Quaternion.Normalize(_roll);
    }

    [System.Serializable] struct Saved { public double readyAt; }

    string IWorldState.SaveState() => JsonUtility.ToJson(new Saved { readyAt = _readyAt });
    void IWorldState.LoadState(string state) => _readyAt = JsonUtility.FromJson<Saved>(state).readyAt;
    bool IWorldState.Pinned => _mode == Mode.Enter; // half into a cell
}
