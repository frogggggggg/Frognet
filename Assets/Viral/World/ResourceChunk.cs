using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

/// <summary>
/// A floating lump of a substance that crawlers can land on (Surface + MeshCollider over ChunkMesh.Walk) and a virus
/// can extract. The prefab is the type: substance, shape, size range, yield. Kinematic, moved only by <see cref="Step"/>
/// (ResourceField): bobs round its place, turns, settles still while stood on, nudged by dynamic bumps. (Dynamic and
/// feather-light, the rider's collider shoved it every step and interpolation fought the pose: camera jitter.) Its
/// renderer never draws (it's there for the Surface, command mode and the ripple settings): ResourceField draws every
/// chunk instanced. The transform's scale is its radius; draining shrinks it, so riders ride in.
/// Its drift is a formula (like a Glide cell): its rest place is (home0, t0, frame0) turned round the loop at its streamer
/// band's rate, exactly as a stored record drifts (WorldStreamer.Advance), so it's in the same place live or stored, on
/// every machine, however often it was stepped. (Integrating Vessel.FlowAt per step put it 200-300 m off between host and
/// client in a minute: its own depth's rate vs the band's, and far steps every 32 frames lost time past the 0.5 s cap.)
/// A bump re-bases the formula; the host shares it (INetSync; WorldEntity.Formula: the mirror sends state, not poses).
/// </summary>
[DefaultExecutionOrder(-50)] // mesh in place before the Surface's Awake bakes it
[RequireComponent(typeof(Rigidbody), typeof(MeshCollider), typeof(Surface))]
public class ResourceChunk : MonoBehaviour, IWorldState, INetSync
{
    public Substance substance = new Substance();
    public ChunkMesh.Shape shape = ChunkMesh.Shape.Lumpy;
    [Tooltip("Radius range (m), skewed small by Size Skew (the random pick raised to it).")]
    public Vector2 sizeRange = new Vector2(1.2f, 5f);
    [Min(1f)] public float sizeSkew = 2f;
    [Min(0f), Tooltip("Radius (m). 0: random in Size Range.")] public float radius;
    [Min(0.01f), Tooltip("Units held by a chunk of radius 1 (scales with volume).")] public float yieldAtUnitRadius = 1.5f;
    [Tooltip("How far it bobs round its place (m, one picked per chunk); the streamer keeps the sweep clear.")]
    public Vector2 bob = new Vector2(0.15f, 0.6f);

    // Same on every chunk prefab: tint spread; bob period (s) / spin (deg/s) ranges; settle time; bumps take
    // BumpResponse of the hit (x the bumper's mass share; mass = Density r³), capped MaxBump, dying at BumpDamping/s
    // (x4 while stood on); RippleReference / radius = its Surface's referenceSpeed (bigger chunks ripple more).
    const float TintVariation = 0.12f, Density = 0.02f, SettleTime = 1.5f, BumpResponse = 0.3f, MaxBump = 1f,
                BumpDamping = 0.6f, RippleReference = 100f;
    static readonly Vector2 BobPeriod = new Vector2(16f, 36f), Spin = new Vector2(0.5f, 3f);

    // Runtime state: [field: SerializeField] so a play-mode script reload keeps it.
    /// <summary>Units it started with, and units left.</summary>
    [field: SerializeField, HideInInspector] public float Amount { get; private set; }
    [field: SerializeField, HideInInspector] public float Remaining { get; internal set; }
    /// <summary>0..1, fixed per chunk: drives its wobble.</summary>
    [field: SerializeField, HideInInspector] public float Seed { get; private set; }
    [field: SerializeField, HideInInspector] public Color Tint { get; private set; }
    /// <summary>Who's extracting it, and the body doing it (it stops when that steps off).</summary>
    [field: SerializeField, HideInInspector] public VirusInventory Extractor { get; internal set; }
    [field: SerializeField, HideInInspector] public Organism ExtractorBody { get; internal set; }
    /// <summary>Extracting / its core pointed at, eased 0..1.</summary>
    [field: SerializeField, HideInInspector] public float Agitation { get; internal set; }
    [field: SerializeField, HideInInspector] public float Hover { get; internal set; }
    /// <summary>m/s, from its last step.</summary>
    [field: SerializeField, HideInInspector] public Vector3 Velocity { get; private set; }
    internal bool Blocked; // the last extraction step found no room in the inventory

    /// <summary>Share extracted, 0..1.</summary>
    public float Extracted => Amount > 0f ? 1f - Remaining / Amount : 0f;
    /// <summary>Its radius now: shrinks with the volume left, down to a third before it poofs.</summary>
    public float CurrentRadius => radius * Mathf.Lerp(0.33f, 1f, Mathf.Pow(Mathf.Clamp01(1f - Extracted), 0.6f));
    public Vector3 Centre => Pos;

    internal Transform T => _t ? _t : _t = transform;
    Transform _t;
    internal int occupiedFrame = -1; // frame something last stood on it (ResourceField)
    internal float Still; // settled still, 0..1
    internal float streamOwed; // dust puffs owed to the extraction stream (ResourceField)
    // Pose as of its last step (only Step moves it) and when: ResourceField reads these, not the transform.
    internal Vector3 Pos;
    internal Quaternion Rot;
    internal float Size, StepTime;

    Surface _surface;
    bool _ready, _placed;
    Vector3 _home0, _push, _bobA, _bobB, _spinAxis; // _home0: its rest place at (_t0, _frame0), on Vessel.Clock
    double _t0, _frame0;
    float _rate; // rad/s round the loop: its band's (WorldStreamer.DriftRate)
    Quaternion _baseRotation;
    float _bobAmount, _bobRate, _bobOffset, _spinRate, _phase;

    void Awake()
    {
        T.GetPositionAndRotation(out Pos, out Rot);
        Mesh walk = ChunkMesh.Walk(shape); // collide with exactly what's walked: touchdown, feet and sight lines agree
        GetComponent<MeshFilter>().sharedMesh = walk;
        var r = GetComponent<MeshRenderer>();
        r.forceRenderingOff = true;
        r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        r.sharedMaterial = ResourceField.SharedChunkMaterial(); // its _Ripple* values shape this chunk's ripples
        var col = GetComponent<MeshCollider>();
        col.convex = false;
        col.sharedMesh = walk;
        _surface = GetComponent<Surface>();
        _surface.isCell = false;
        var body = GetComponent<Rigidbody>();
        body.useGravity = false;
        body.isKinematic = true;
        body.interpolation = RigidbodyInterpolation.None; // moved in Update, before anyone rides it
        Init();
        if (!TryGetComponent(out Selectable _))
            Selectable.Add(gameObject, Selectable.Category.Target, Title(substance.name), CommandBoard.Jobs.Extract | CommandBoard.Jobs.MoveTo);
    }

    void OnEnable()
    {
        ResourceField.Register(this);
        if (TryGetComponent(out WorldEntity e)) e.Formula = true; // every machine poses it from the shared formula
    }

    void OnDisable()
    {
        ResourceField.Unregister(this);
        if (TryGetComponent(out WorldEntity e)) e.Formula = false;
    }

    void Init()
    {
        if (_ready) return;
        _ready = true;
        if (radius <= 0f) radius = Mathf.Lerp(Mathf.Min(sizeRange.x, sizeRange.y), Mathf.Max(sizeRange.x, sizeRange.y), Mathf.Pow(Random.value, sizeSkew));
        Seed = Random.value;
        if (SubstanceCatalog.Knows(substance.name))
        {
            // The catalog's colour and look, so a chunk matches the same substance inside cells and stores.
            Substance known = SubstanceCatalog.Find(substance.name);
            substance.color = known.color;
            substance.code = known.code;
            substance.look = known.look;
        }
        Color.RGBToHSV(substance.color, out float h, out float s, out float v);
        Tint = Color.HSVToRGB(Mathf.Repeat(h + Random.Range(-0.25f, 0.25f) * TintVariation, 1f),
                              Mathf.Clamp01(s * Random.Range(1f - TintVariation, 1f + TintVariation)),
                              Mathf.Clamp01(v * Random.Range(1f - TintVariation, 1f)));
        _bobA = Random.onUnitSphere;
        _bobB = Vector3.Cross(_bobA, Random.onUnitSphere).normalized;
        _bobAmount = Random.Range(bob.x, bob.y);
        _bobRate = Mathf.PI * 2f / Mathf.Max(1f, Random.Range(BobPeriod.x, BobPeriod.y));
        _bobOffset = Random.value * 20f;
        _spinAxis = Random.onUnitSphere;
        _spinRate = Random.Range(Spin.x, Spin.y);
        Resize(radius);
    }

    /// <summary>Moves it (the command line's teleport): it floats round its new place from the next step.</summary>
    public void Place(Vector3 at)
    {
        T.position = Pos = at;
        _placed = false;
    }

    /// <summary>Sets its radius (and so its yield, mass and ripple strength), before any of it is extracted.</summary>
    public void Resize(float r)
    {
        Init();
        radius = Mathf.Max(r, 0.05f);
        Amount = Remaining = yieldAtUnitRadius * radius * radius * radius;
        T.localScale = Vector3.one * radius;
        Size = T.lossyScale.x;
        if (_surface) _surface.referenceSpeed = RippleReference / radius;
    }

    /// <summary>The transform follows the volume left (while it drains).</summary>
    internal void Shrink()
    {
        T.localScale = Vector3.one * CurrentRadius;
        Size = T.lossyScale.x;
    }

    /// <summary>Moves it to where it floats at 'now', catching up the skipped time. Everything is a function of a
    /// phase that only advances while it isn't stood on, so settling and waking are smooth.</summary>
    internal void Step(float now, bool occupied)
    {
        float dt = Mathf.Min(now - StepTime, 0.5f);
        StepTime = now;
        if (!_placed) // its place is wherever it was put (spawned, dragged, resized)
        {
            _placed = true;
            T.GetPositionAndRotation(out Pos, out _baseRotation);
            Rot = _baseRotation;
            Rebase(Pos - Bob(0f));
            dt = 0f;
        }
        Still = Mathf.MoveTowards(Still, occupied ? 1f : 0f, dt / SettleTime);
        float moving = 1f - Still * Still * (3f - 2f * Still);
        _push *= Mathf.Exp(-BumpDamping * (1f + 3f * Still) * dt);
        Vector3 home = Home(); // it drifts with the blood, stood on or not
        if (_push.sqrMagnitude >= 1e-6f) Rebase(home += _push * dt);
        if (moving <= 0f && (home + Bob(_phase) - Pos).sqrMagnitude < 1e-10f)
        {
            Velocity = Vector3.zero;
            return; // at rest: no transform write, so physics has nothing to resync
        }
        _phase += dt * moving;
        Vector3 at = home + Bob(_phase);
        if (dt > 0f) Velocity = (at - Pos) / dt;
        Pos = at;
        Rot = Quaternion.AngleAxis(_spinRate * _phase, _spinAxis) * _baseRotation;
        T.SetPositionAndRotation(Pos, Rot);
    }

    // Its rest place now: home0 turned round the loop for the time since t0 (WorldStreamer.Advance's turn).
    Vector3 Home()
    {
        Vessel v = Vessel.Active;
        if (!v || _rate == 0f && Vessel.FrameAngle == _frame0) return _home0;
        float angle = (float)((_rate * (Vessel.Clock - _t0) - (Vessel.FrameAngle - _frame0)) % (2.0 * System.Math.PI));
        Vector3 p = _home0, vel = Vector3.zero;
        Quaternion q = Quaternion.identity;
        v.Turn(ref p, ref q, ref vel, angle);
        return p;
    }

    void Rebase(Vector3 home)
    {
        _home0 = home;
        _t0 = Vessel.Clock;
        _frame0 = Vessel.FrameAngle;
        WorldStreamer streamer = WorldStreamer.Instance;
        Vessel v = Vessel.Active;
        _rate = streamer ? streamer.DriftRate(home) : v ? v.AngularRate(v.ToTube(home).r) : 0f;
    }

    /// <summary>Bump this chunk (e.g. player/rope shove; host-synced via WorldEvents / NetMirror).</summary>
    public void Push(Vector3 impulse)
    {
        float mass = Mathf.Max(1e-3f, Density * radius * radius * radius);
        _push = Vector3.ClampMagnitude(_push + impulse / mass, MaxBump);
    }

    // Multiplayer: the host's formula + extraction state (NetMirror sends it when it changes).
    public void Sync(NetSync s)
    {
        if (!s.Reading && !_placed) Step(StepTime, false); // not stepped yet: place it first (else home0 = zero goes out)
        float rem = Remaining;
        s.Value(ref _home0); s.Value(ref _t0); s.Value(ref _frame0); s.Value(ref _rate);
        s.Value(ref rem); s.Value(ref _phase); s.Value(ref Still); s.Value(ref _push);
        if (!s.Reading) return;
        _placed = true;
        Remaining = Mathf.Clamp(rem, 0f, Amount);
        Shrink();
    }

    Vector3 Bob(float phase)
    {
        float a = phase * _bobRate + _bobOffset;
        return (_bobA * Mathf.Sin(a) + _bobB * (0.6f * Mathf.Sin(a * 0.73f + 1.7f))) * _bobAmount;
    }

    // Something dynamic ran into it: take some of the hit along the contact normal, by the masses (host/SP only).
    void OnCollisionEnter(Collision c)
    {
        if (!NetIds.Authority) return;
        Rigidbody other = c.rigidbody;
        if (!other || other.isKinematic || c.contactCount == 0) return;
        ContactPoint contact = c.GetContact(0);
        Vector3 n = contact.normal;
        if (Vector3.Dot(n, T.position - contact.point) < 0f) n = -n; // pointing into the chunk
        float mass = Mathf.Max(1e-3f, Density * radius * radius * radius);
        float speed = Mathf.Abs(Vector3.Dot(c.relativeVelocity, n)) * BumpResponse * other.mass / (other.mass + mass);
        _push = Vector3.ClampMagnitude(_push + n * speed, MaxBump);
    }

    // Streaming / saves: its full radius and what's left in it; pinned mid-extraction.
    string IWorldState.SaveState() =>
        radius.ToString("R", CultureInfo.InvariantCulture) + ";" + Remaining.ToString("R", CultureInfo.InvariantCulture);

    void IWorldState.LoadState(string state)
    {
        string[] parts = state.Split(';');
        if (float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float r)) Resize(r);
        if (parts.Length > 1 && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float left))
        {
            Remaining = Mathf.Clamp(left, 0f, Amount);
            Shrink();
        }
    }

    bool IWorldState.Pinned => Extractor;

    // Cached per substance name: built per spawned chunk it was five strings each.
    static readonly Dictionary<string, string> s_titles = new Dictionary<string, string>(); // static-ok: cache of constant strings

    static string Title(string s)
    {
        if (string.IsNullOrEmpty(s)) return "Resource";
        if (!s_titles.TryGetValue(s, out string title))
            s_titles[s] = title = s.Substring(0, 1).ToUpperInvariant() + s.Substring(1).ToLowerInvariant();
        return title;
    }
}
