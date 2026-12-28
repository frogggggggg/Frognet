using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

/// <summary>
/// The world is the inside of one blood vessel bent into a torus: its shape, the flow, regions, atmosphere and wall.
/// The world frame turns with the blood round the player, so their surroundings are nearly at rest. Flow as a turn
/// rate round the loop's axis: relative to the centreline blood -(v0 / R)(r/a)^n (<see cref="AngularRate"/>), minus
/// the frame's turn. s = arc along the centreline (world), S = s + S0 (wall frame). Notes: World/CLAUDE.md (Vessel).
/// Cost: FlowAt O(1); drag at most DragPerStep bodies per physics step; regions once a second; the wall one draw.
/// </summary>
[DefaultExecutionOrder(-40)] // clock and globals before the streamer (-30), chunks (-20) and the ticker
public partial class Vessel : MonoBehaviour
{
    [Min(1000f), Tooltip("Loop length along its centreline (m). Lap time = this / Centre Speed.")]
    public float circumference = 24000f;
    [Min(50f), Tooltip("Nominal tube radius (m).")] public float radius = 1500f;
    [Min(0f), Tooltip("Centre speed relative to the wall (m/s).")] public float centreSpeed = 60f;
    [Range(0.5f, 4f), Tooltip("Blood lags the centre by (r/a)^this. 1 = even shear (2, laminar, moved the middle as one).")]
    public float profileExponent = 1f;
    [Tooltip("Custom/VesselWall look; shape stays here.")] public Material wallMaterial;
    [Tooltip("Off: the sky shows past the fog again.")] public bool drawWall = true;

    // Loop shape
    const float WidthVariation = 0.12f, NarrowDepth = 0.5f, NarrowLength = 1600f;
    const int Narrows = 3, Samples = 2048;
    // Flow: loose bodies take the blood's velocity at Drag (1/s), DragPerStep per physics step round-robin; within
    // InterpolateWithin of the camera they're interpolated (all ~1000 was ~0.5 ms). Past the margin the wall pushes back.
    const float Drag = 1.2f, InterpolateWithin = 200f, FrameEase = 1f, WallMargin = 40f, WallPush = 3f, MaxWallPush = 45f;
    const int DragPerStep = 256;
    // Regions
    const float RegionLength = 1600f, RegionBlend = 300f, AlertHalfLife = 120f, AlertPerSignal = 0.0015f, MaxDensity = 4f;
    // Atmosphere: exp² fog gone by ~1.9 / density (= FarField.distance); perspective 40..700 m (StreamFade.hlsl).
    const float FogDensity = 0.0012f, GlowDistance = 600f, PerspectiveStart = 40f, PerspectiveEnd = 700f,
                PerspectiveDesaturate = 0.45f, PerspectiveStrength = 0.85f;
    static readonly Color DeepColor = new Color(0.29f, 0.126f, 0.045f, 1f), WallGlowColor = new Color(0.5f, 0.2f, 0.2f, 1f),
                          AlertColor = new Color(0.65f, 0.28f, 0.1f, 1f);
    // Wall: endothelial cell size (along, around), relief + folds (m, real geometry), grid resolution.
    static readonly Vector2 TileSize = new Vector2(320f, 110f);
    const float WallRelief = 35f, WallFolds = 70f;
    const int WallSegments = 384, WallSides = 768;

    struct RegionType
    {
        public float weight, cells, resources, immune, restAlert;
        public Color tint; // fog / wall tint (alpha = strength)
        public RegionType(float w, Color t, float c, float r, float i, float rest = 0f)
        { weight = w; tint = t; cells = c; resources = r; immune = i; restAlert = rest; }
    }

    // Plasma (always the start), Rich, Inflamed, Crowded, Sparse.
    static readonly RegionType[] Types =
    {
        new RegionType(3f, new Color(1f, 1f, 1f, 0f), 1f, 1f, 1f),
        new RegionType(1.2f, new Color(1f, 0.85f, 0.45f, 0.35f), 0.8f, 2.2f, 0.8f),
        new RegionType(1f, new Color(1f, 0.55f, 0.35f, 0.5f), 1.1f, 0.7f, 2.2f, 0.5f),
        new RegionType(1f, new Color(0.8f, 0.4f, 0.45f, 0.35f), 2.2f, 1f, 1.2f),
        new RegionType(1f, new Color(0.55f, 0.75f, 1f, 0.35f), 0.35f, 0.6f, 0.4f),
    };

    static Vessel s_active;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        s_active = null;
        HidesSky = false;
        TickClock = null;
        StepClock = null;
    }

    /// <summary>In a session: the clock as the prediction ticks have it (NetSession: a shared base + tick time), so every
    /// machine has the same world (cells, flow, currents, wall) at the same tick. Null: the clock runs on frame time.
    /// (On frame time a client, predicting ticks ahead of the host, posed the world a few ticks behind its own player and
    /// was corrected every tick: choppy walking on cells, rubber-banding flight.)</summary>
    public static System.Func<double> TickClock; // static-ok: reset in ResetStatics, set / cleared by NetSession

    /// <summary>While a predicted step runs (OrganismPrediction): that tick's clock exactly, also when replaying it.</summary>
    public static double? StepClock; // static-ok: reset in ResetStatics, set around each step

    public static Vessel Active => s_active && s_active.isActiveAndEnabled ? s_active : null;
    /// <summary>The blood's velocity at a world point (zero without a vessel).</summary>
    public static Vector3 FlowAt(Vector3 p) => s_active ? s_active.Flow(p) : Vector3.zero;
    /// <summary>Whether a loose body at p should be interpolated (near the camera; always without a vessel).</summary>
    public static bool Interpolates(Vector3 p) =>
        !s_active || (p - SimulationTicker.CameraPosition).sqrMagnitude < InterpolateWithin * InterpolateWithin;
    /// <summary>World time (seconds, saved): what drift and the wall's position are measured by.</summary>
    public static double Clock => StepClock ?? (s_active ? s_active._clock : 0.0);
    /// <summary>The world frame's turn round the loop's axis relative to the centreline blood (radians).</summary>
    public static double FrameAngle => s_active ? s_active._frameAngle : 0.0;
    /// <summary>The wall covers every view, so the sky isn't drawn (SkyboxCache stops baking).</summary>
    public static bool HidesSky { get; private set; }

    /// <summary>Something noisy happened at p (ImmuneSystem.Alarm): its region's alert rises.</summary>
    public static void Alert(Vector3 p, float signal)
    {
        if (!s_active || signal <= 0f || s_active._alert == null) return;
        int i = s_active.RegionIndex(s_active.ToTube(p).S);
        s_active._alert[i] = Mathf.Clamp01(s_active._alert[i] + signal * AlertPerSignal);
    }

    public struct Tube
    {
        public float phi;   // angle round the loop's axis, world frame (-pi..pi)
        public float s;     // arc along the centreline, world frame (0..circumference)
        public float S;     // the same in the wall's frame
        public float r;     // distance from the centreline
        public float theta; // angle round the centreline
        public float rho;   // distance from the loop's axis
        public Vector3 along, outward; // unit: downstream, and away from the centreline
    }

    Vector3 _centre, _e1, _e2, _axis;
    float _R;
    // Serialized (hidden) so a play-mode script reload keeps them; the layout below survives as private fields.
    [SerializeField, HideInInspector] double _clock;
    [SerializeField, HideInInspector] double _wallS;      // S0 (S = s + S0), metres
    [SerializeField, HideInInspector] double _frameAngle; // world frame's turn relative to the centreline blood
    [SerializeField, HideInInspector] float _frameRate;   // ... and its rate (rad/s)
    bool _reframing, _built;
    [NonSerialized] double _anchorClock, _anchorWallS;
    int _dragCursor, _seed = 1;
    float[] _radius, _alert;
    int[] _regions;
    float _nextRegionTick, _nextFind, _focus, _wallStretch;
    Texture2D _radiusTex;
    Mesh _wallMesh;
    [NonSerialized] MaterialPropertyBlock _props;
    VirusMovement _player;
    Camera _camera;
    Volume _sharpVolume;
    VolumeProfile _sharpProfile;

    public float LoopRadius => _R;
    public Vector3 Axis => _axis;
    /// <summary>The loop's centre (what everything drifting turns round, with Axis).</summary>
    public Vector3 Centre => _centre;
    public Vector3 LoopCentre => _centre;
    /// <summary>The loop's in-plane frame: phi = 0 along E1, pi / 2 along E2.</summary>
    public Vector3 E1 => _e1;
    public Vector3 E2 => _e2;
    public float WallOffset => (float)_wallS;
    /// <summary>Per S sample: r = tube radius, g = da/dS, b = the wall pattern's warp.</summary>
    public Texture RadiusTexture => _radiusTex;
    public float MaxRadius => radius * (1f + WidthVariation);
    /// <summary>How far in from the nominal wall the flow pushes back and nothing is generated.</summary>
    public float InnerMargin => WallMargin + WallFolds + WallRelief * 1.2f;
    public bool PlayerInFocus => _player && _player.IsFocusMode;

    static readonly int CentreId = Shader.PropertyToID("_VesselCentre"), E1Id = Shader.PropertyToID("_VesselE1"),
                        E2Id = Shader.PropertyToID("_VesselE2"), AxisId = Shader.PropertyToID("_VesselAxis"),
                        RadiusTexId = Shader.PropertyToID("_VesselRadiusTex"), WallPhiId = Shader.PropertyToID("_WallPhi"),
                        WallHalfId = Shader.PropertyToID("_WallHalf"), WallVId = Shader.PropertyToID("_WallV"),
                        WallFocusId = Shader.PropertyToID("_WallFocus"), TilesId = Shader.PropertyToID("_WallTiles"),
                        WallReliefId = Shader.PropertyToID("_WallRelief"), WallFoldsId = Shader.PropertyToID("_WallFolds"),
                        AtmosphereId = Shader.PropertyToID("_Atmosphere");

    void OnEnable()
    {
        if (s_active && s_active != this && s_active.isActiveAndEnabled) { enabled = false; return; } // one per scene
        s_active = this;
        if (!_built) Build(WorldStreamer.Instance ? WorldStreamer.Instance.Seed : _seed);
    }

    // Fog, the camera's clear and far plane are left as driven: play mode's scene changes revert when it ends.
    void OnDisable()
    {
        if (s_active == this) s_active = null;
        Shader.SetGlobalVector(AtmosphereId, Vector4.zero); // globals outlive play mode
        HidesSky = false;
        if (_sharpVolume) _sharpVolume.weight = 0f;
        DisableWall();
    }

    void OnDestroy()
    {
        if (_radiusTex) Destroy(_radiusTex);
        if (_wallMesh) Destroy(_wallMesh);
        if (_sharpVolume) Destroy(_sharpVolume.gameObject);
        if (_sharpProfile) Destroy(_sharpProfile);
        CleanupWall();
        CleanupCurrents();
    }

    /// <summary>Lays the loop out from a seed: this object is on the centreline, forward downstream, up the loop's
    /// axis; width profile, narrows, regions. The streamer calls it again after loading a save.</summary>
    public void Build(int seed)
    {
        _built = true;
        _seed = seed;
        _R = circumference / (2f * Mathf.PI);
        _axis = transform.up;
        _e2 = transform.forward;
        _e1 = Vector3.Cross(_e2, _axis).normalized; // from the loop's centre out to this object
        _centre = transform.position - _e1 * _R;

        var rng = new System.Random(seed ^ 0x5ea1ed);
        _radius ??= new float[Samples];
        float p1 = (float)rng.NextDouble() * 6.283f, p2 = (float)rng.NextDouble() * 6.283f, p3 = (float)rng.NextDouble() * 6.283f;
        var pinch = new float[Narrows];
        for (int i = 0; i < Narrows; i++) pinch[i] = ((i + 0.2f + 0.6f * (float)rng.NextDouble()) / Narrows) * circumference;
        for (int i = 0; i < Samples; i++)
        {
            float S = (i + 0.5f) / Samples * circumference, x = S / circumference * 2f * Mathf.PI;
            // Whole numbers of waves round the loop: no seam.
            float wave = 0.55f * Mathf.Sin(3f * x + p1) + 0.3f * Mathf.Sin(7f * x + p2) + 0.15f * Mathf.Sin(13f * x + p3);
            float a = radius * (1f + WidthVariation * wave);
            foreach (float at in pinch)
            {
                float d = Mathf.Abs(Mathf.Repeat(S - at + circumference * 0.5f, circumference) - circumference * 0.5f) / (NarrowLength * 0.5f);
                if (d < 1f) a *= 1f - NarrowDepth * (0.5f + 0.5f * Mathf.Cos(d * Mathf.PI));
            }
            _radius[i] = a;
        }

        int n = Mathf.Max(1, Mathf.RoundToInt(circumference / RegionLength));
        _regions = new int[n];
        _alert = new float[n];
        float total = 0f;
        foreach (RegionType r in Types) total += r.weight;
        for (int i = 0; i < n; i++)
        {
            int pick = 0;
            float w = (float)rng.NextDouble() * total;
            for (int k = 0; k < Types.Length; k++)
                if ((w -= Types[k].weight) <= 0f) { pick = k; break; }
            _regions[i] = i == 0 ? 0 : pick; // the start is always plasma
            _alert[i] = Type(i).restAlert;
        }
        BuildCurrents(rng);
        UploadRadius();
        InitBreaches(rng);
        _anchorClock = _clock;
        _anchorWallS = _wallS;
    }

    /// <summary>Wall-frame offset S0 at 'clock' (closed-form from the anchor in SharedFrame so replays and machines agree).</summary>
    public double WallSAt(double clock) => SharedFrame ? Repeat(_anchorWallS + centreSpeed * (clock - _anchorClock), circumference) : _wallS;

    RegionType Type(int region) => Types[Mathf.Clamp(_regions[region], 0, Types.Length - 1)];

    void Update()
    {
        if (!_built) Build(_seed);
        double before = _clock;
        _clock = TickClock != null ? TickClock() : _clock + Time.deltaTime;
        double dt = _clock - before; // the frame's step of world time (ticks in a session)
        _frameAngle += _frameRate * dt;
        // The wall turns at -(v0 / R) - w in world space, so S0 grows at v0 + w R.
        _wallS = SharedFrame ? WallSAt(_clock) : Repeat(_wallS + (centreSpeed + _frameRate * _R) * dt, circumference);

        if (Time.time >= _nextRegionTick)
        {
            float step = Mathf.Max(1f, Time.time - _nextRegionTick + 1f);
            _nextRegionTick = Time.time + 1f;
            float keep = Mathf.Pow(0.5f, step / AlertHalfLife);
            for (int i = 0; i < _alert.Length; i++)
            {
                float rest = Type(i).restAlert;
                _alert[i] = rest + (_alert[i] - rest) * keep;
            }
        }
        if ((!_player || !_camera) && Time.unscaledTime >= _nextFind)
        {
            _nextFind = Time.unscaledTime + 1f;
            _player = VirusMovement.Local;
            if (!_camera) _camera = Camera.main;
        }

        Shader.SetGlobalVector(CentreId, new Vector4(_centre.x, _centre.y, _centre.z, _R));
        Shader.SetGlobalVector(E1Id, new Vector4(_e1.x, _e1.y, _e1.z, circumference));
        Shader.SetGlobalVector(E2Id, new Vector4(_e2.x, _e2.y, _e2.z, (float)_wallS));
        Shader.SetGlobalVector(AxisId, new Vector4(_axis.x, _axis.y, _axis.z, radius));
        Shader.SetGlobalTexture(RadiusTexId, _radiusTex);

        Tube cam = ToTube(SimulationTicker.HasCamera ? SimulationTicker.CameraPosition : transform.position);
        Atmosphere(Time.deltaTime, cam); // easing: frame time
        StepWall((float)dt);
        DrawWall(cam);
        DrawCurrents(cam);
    }

    void FixedUpdate()
    {
        float dt = Time.fixedDeltaTime;
        FollowPlayer(dt);
        FixedStepWall(dt);

        // Loose dynamic bodies take the blood's velocity, round-robin, each given the time since its last turn (every
        // body every step was thousands of native calls x a slow frame's catch-up steps: 100-260 ms frames).
        IReadOnlyList<WorldEntity> live = WorldStreamer.Live;
        int n = live.Count, count = Mathf.Min(n, DragPerStep);
        if (count == 0) return;
        float span = dt * n / count, k = 1f - Mathf.Exp(-Drag * span);
        Vector3 cam = SimulationTicker.CameraPosition;
        const float smoothIn = InterpolateWithin * InterpolateWithin, smoothOut = smoothIn * 1.21f;
        for (int i = 0; i < count; i++)
        {
            if (_dragCursor >= n) _dragCursor = 0;
            WorldEntity e = live[_dragCursor++];
            if (!e || !e.Drifts) continue;
            Rigidbody b = e.Body;
            if (b.isKinematic) continue;
            Vector3 p = b.position;
            float d2 = (p - cam).sqrMagnitude;
            bool smooth = b.interpolation != RigidbodyInterpolation.None;
            if (smooth ? d2 > smoothOut : d2 < smoothIn)
                b.interpolation = smooth ? RigidbodyInterpolation.None : RigidbodyInterpolation.Interpolate;
            Vector3 u = Flow(p), v = b.linearVelocity;
            if (b.IsSleeping() && u.sqrMagnitude < 0.04f) continue; // calm centre: let it sleep (a write wakes it)
            // Plus what its own damping takes back until its next turn.
            b.linearVelocity = v + (u - v) * k + u * (b.linearDamping * span);
        }
    }

    // The frame turns with the blood where the player is (near the wall everything moved at ~v0: rubber banding). A
    // rate change is a change of reference only: every free body gets the same velocity change.
    /// <summary>The world frame turns with the centreline blood at a fixed rate (0), the same on every machine (a network
    /// session: NetSession). Off: it follows the player's own blood (single player: surroundings nearly at rest, bodies
    /// can sleep). Cells creeping relative to a fixed frame stay awake (physics cost) until cells move by formula.</summary>
    public static bool SharedFrame { get; private set; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetSharedFrame() => SharedFrame = false;

    /// <summary>Switches to the shared frame now: every body re-based at once (no easing: machines must agree).</summary>
    public static void EnterSharedFrame()
    {
        SharedFrame = true;
        Vessel v = Active;
        if (!v) return;
        v._anchorClock = v._clock;
        v._anchorWallS = v._wallS;
        if (v._frameRate == 0f) return;
        float change = -v._frameRate;
        v._frameRate = 0f;
        v._reframing = false;
        IReadOnlyList<WorldEntity> live = WorldStreamer.Live;
        for (int i = 0; i < live.Count; i++)
        {
            WorldEntity e = live[i];
            if (e && e.Drifts && e.Body && !e.Body.isKinematic) v.Reframe(e.Body, change);
        }
        foreach (Organism o in Organism.All)
            if (o && o.Rb && !o.Rb.isKinematic) v.Reframe(o.Rb, change);
    }

    public static void LeaveSharedFrame() => SharedFrame = false;

    /// <summary>The host's clock (NetWorld, every few seconds): taken as it is (drift between machines is small).</summary>
    public static void SyncClock(double clock, double wallS, double frameAngle)
    {
        Vessel v = Active;
        if (!v) return;
        v._clock = clock;
        v._wallS = wallS;
        v._frameAngle = frameAngle;
        v._anchorClock = clock;
        v._anchorWallS = wallS;
    }

    /// <summary>Updates the wall's closed-form anchor without stepping the local render clock.</summary>
    public static void AnchorWall(double clock, double wallS)
    {
        Vessel v = Active;
        if (!v) return;
        v._anchorClock = clock;
        v._anchorWallS = wallS;
    }

    /// <summary>The world point at wall-frame position S, distance r and angle theta from the centreline.</summary>
    public Vector3 WallPoint(double S, float r, float theta) =>
        FromTube((float)(Repeat(S - WallSAt(Clock), circumference) / _R), r, theta);

    void FollowPlayer(float dt)
    {
        if (SharedFrame) return; // rate 0, the same everywhere
        float target = 0f;
        if (_player)
        {
            Tube t = ToTube(_player.transform.position);
            target = -centreSpeed * Lag(Mathf.Clamp01(t.r / Mathf.Max(RadiusAt(t.S), 1f))) / _R;
        }
        // Dead zone (~1.2 m/s at the centreline), snapping the last bit: creeping kept every body awake (physics 0.8 -> 3.4 ms).
        float gap = target - _frameRate, dead = 0.02f * centreSpeed / _R;
        if (!_reframing && Mathf.Abs(gap) < dead * 4f) return;
        _reframing = true;
        float next = Mathf.Abs(gap) < dead ? target : Mathf.Lerp(_frameRate, target, 1f - Mathf.Exp(-dt / FrameEase));
        if (next == target) _reframing = false;
        float change = next - _frameRate;
        _frameRate = next;
        if (change == 0f) return;

        IReadOnlyList<WorldEntity> live = WorldStreamer.Live;
        for (int i = 0; i < live.Count; i++) // index loop: foreach over the interface boxes an enumerator
        {
            WorldEntity e = live[i];
            if (e && e.Drifts && !e.Body.isKinematic) Reframe(e.Body, change);
        }
        foreach (Organism o in Organism.All)
            if (o && o.Rb && !o.Rb.isKinematic) Reframe(o.Rb, change);
    }

    // A turn at rate w is the velocity field along * rho * (-w). Sleepers stay asleep (the drag loop wakes them).
    void Reframe(Rigidbody b, float change)
    {
        if (b.IsSleeping()) return;
        Tube t = ToTube(b.position);
        b.linearVelocity -= t.along * (t.rho * change);
    }

    // ---------------- geometry ----------------

    public Tube ToTube(Vector3 p)
    {
        Tube t;
        Vector3 q = p - _centre;
        float h = Vector3.Dot(q, _axis);
        Vector3 plane = q - _axis * h;
        float x = Vector3.Dot(plane, _e1), y = Vector3.Dot(plane, _e2);
        t.rho = Mathf.Sqrt(x * x + y * y);
        t.phi = t.rho > 1e-4f ? Mathf.Atan2(y, x) : 0f;
        Vector3 radial = t.rho > 1e-4f ? (_e1 * x + _e2 * y) / t.rho : _e1;
        t.along = Vector3.Cross(_axis, radial);
        float d = t.rho - _R;
        t.r = Mathf.Sqrt(d * d + h * h);
        t.theta = t.r > 1e-4f ? Mathf.Atan2(h, d) : 0f;
        t.outward = t.r > 1e-4f ? (radial * d + _axis * h) / t.r : radial;
        t.s = Mathf.Repeat(t.phi * _R, circumference);
        t.S = (float)Repeat(t.s + WallSAt(Clock), circumference);
        return t;
    }

    /// <summary>World point at loop angle phi (world frame), distance r and angle theta round the centreline.</summary>
    public Vector3 FromTube(float phi, float r, float theta)
    {
        Vector3 radial = _e1 * Mathf.Cos(phi) + _e2 * Mathf.Sin(phi);
        return _centre + radial * (_R + r * Mathf.Cos(theta)) + _axis * (r * Mathf.Sin(theta));
    }

    /// <summary>Tube radius at wall-frame position S.</summary>
    public float RadiusAt(float S)
    {
        if (_radius == null) return radius;
        float f = Mathf.Repeat(S / circumference, 1f) * Samples - 0.5f;
        int i = Mathf.FloorToInt(f);
        return Mathf.Lerp(_radius[(i % Samples + Samples) % Samples], _radius[((i + 1) % Samples + Samples) % Samples], f - i);
    }

    float SlopeAt(float S)
    {
        float h = circumference / Samples;
        return (RadiusAt(S + h) - RadiusAt(S - h)) / (2f * h);
    }

    /// <summary>The blood's velocity at p, in world space.</summary>
    public Vector3 Flow(Vector3 p)
    {
        Tube t = ToTube(p);
        float a = RadiusAt(t.S), x = Mathf.Clamp01(t.r / a);
        // A turn rate, not linear speeds (those minus the wall's rigid turn left ~4 m/s shear 300 m off the centre).
        Vector3 v = t.along * (t.rho * (-centreSpeed * Lag(x) / _R - _frameRate));
        // Narrows squeeze the whole cross-section evenly (with only the margin push the outer half piled up on the wall).
        v += t.outward * (x * SlopeAt(t.S) * centreSpeed * (1f - Lag(x)));
        v += BreachSuctionAt(p);
        if (!InOpenBreach(p, 4f))
        {
            float over = t.r - (a + 6f);
            if (over > 0f) v -= t.outward * Mathf.Min(over * WallPush, MaxWallPush);
        }
        return v;
    }

    // ---------------- the flow for Burst jobs ----------------

    /// <summary><see cref="Flow"/> as plain data for Burst jobs (swarm agents): take a copy each tick
    /// (<see cref="FlowData"/>), call <see cref="Sample"/> on the workers. Same maths as Flow (keep them alike).</summary>
    public struct FlowField
    {
        public float3 centre, e1, e2, axis;
        public float R, circumference, wallS, centreSpeed, frameRate, exponent, innerMargin;
        [ReadOnly] public NativeArray<float> radius; // Samples entries round the loop (wall frame S)
        // The currents (Vessel.CurrentsData: streams, whirlpools, then breaches as pos+openR, norm+suction01).
        [ReadOnly] public NativeArray<float4> currents;
        public int streams, vortices, breaches;

        public bool Valid => radius.IsCreated;

        public bool SwallowedByBreach(float3 p)
        {
            int bStart = streams + vortices * 2;
            for (int k = 0; k < breaches; k++)
                if (BreachMath.Swallowed(currents[bStart + k * 2], currents[bStart + k * 2 + 1], p)) return true;
            return false;
        }

        public float3 Sample(float3 p)
        {
            float3 q = p - centre;
            float h = math.dot(q, axis);
            float3 plane = q - axis * h;
            float x = math.dot(plane, e1), y = math.dot(plane, e2);
            float rho = math.sqrt(x * x + y * y);
            float3 radial = rho > 1e-4f ? (e1 * x + e2 * y) / rho : e1;
            float3 along = math.cross(axis, radial);
            float d = rho - R, r = math.sqrt(d * d + h * h);
            float3 outward = r > 1e-4f ? (radial * d + axis * h) / r : radial;
            float phi = rho > 1e-4f ? math.atan2(y, x) : 0f;
            float S = Repeat(Repeat(phi * R, circumference) + wallS, circumference);
            float a = RadiusAt(S), xr = math.saturate(r / a);
            float lag = exponent == 1f ? xr : math.pow(xr, exponent);
            float3 v = along * (rho * (-centreSpeed * lag / R - frameRate));
            float hS = circumference / Samples;
            v += outward * (xr * (RadiusAt(S + hS) - RadiusAt(S - hS)) / (2f * hS) * centreSpeed * (1f - lag));
            // The currents + open breach suction (the agents are small things).
            if (streams + vortices > 0)
            {
                float theta = r > 1e-4f ? math.atan2(h, d) : 0f;
                for (int k = 0; k < streams; k++) v += CurrentsMath.Stream(currents[k], S, r, theta, along, outward, a);
                for (int k = 0; k < vortices; k++) v += CurrentsMath.Vortex(currents[streams + k * 2], currents[streams + k * 2 + 1], p);
            }
            bool inBreach = false;
            int bStart = streams + vortices * 2;
            for (int k = 0; k < breaches; k++)
            {
                float4 bp = currents[bStart + k * 2], bn = currents[bStart + k * 2 + 1];
                v += BreachMath.Suction(bp, bn, p);
                if (bp.w > 2f && math.distancesq(p, bp.xyz) < (bp.w + 4f) * (bp.w + 4f)) inBreach = true;
            }
            if (!inBreach)
            {
                float over = r - (a + 6f);
                if (over > 0f) v -= outward * math.min(over * WallPush, MaxWallPush);
            }
            return v;
        }

        float RadiusAt(float S)
        {
            float f = Repeat(S / circumference, 1f) * Samples - 0.5f;
            int i = (int)math.floor(f);
            return math.lerp(radius[(i % Samples + Samples) % Samples], radius[((i + 1) % Samples + Samples) % Samples], f - i);
        }

        static float Repeat(float t, float length) => t - math.floor(t / length) * length;
    }

    /// <summary>A copy of the flow for jobs. The radius table goes into the caller's own array ('table', made or resized
    /// here; the caller disposes it): a job must never read memory another object can free (the vessel's own native
    /// copy, freed in its OnDisable while a swarm job read it, threw on leaving play). 8 KB a call. False without a
    /// built vessel.</summary>
    public bool FlowData(ref NativeArray<float> table, out FlowField flow)
    {
        NativeArray<float4> none = default;
        return FlowData(ref table, ref none, false, out flow);
    }

    /// <summary>The flow + the currents (into 'currents', the caller's: refreshed here each call).</summary>
    public bool FlowData(ref NativeArray<float> table, ref NativeArray<float4> currents, out FlowField flow) =>
        FlowData(ref table, ref currents, true, out flow);

    bool FlowData(ref NativeArray<float> table, ref NativeArray<float4> currents, bool withCurrents, out FlowField flow)
    {
        flow = default;
        if (_radius == null) return false;
        if (!table.IsCreated || table.Length != Samples)
        {
            if (table.IsCreated) table.Dispose();
            table = new NativeArray<float>(Samples, Allocator.Persistent);
        }
        table.CopyFrom(_radius);
        flow = new FlowField
        {
            centre = _centre, e1 = _e1, e2 = _e2, axis = _axis, R = _R, circumference = circumference,
            wallS = (float)WallSAt(Clock), centreSpeed = centreSpeed, frameRate = _frameRate, exponent = profileExponent,
            innerMargin = InnerMargin, radius = table,
        };
        if (withCurrents && _built)
        {
            CurrentsData(ref currents);
            flow.currents = currents;
            flow.streams = StreamCount;
            flow.vortices = VortexCount;
            flow.breaches = Mathf.Min(_breaches.Count, BreachSlots);
        }
        return true;
    }

    /// <summary>How fast a stored record at distance r from the centreline turns round the loop's axis (rad/s,
    /// relative to the centreline blood).</summary>
    public float AngularRate(float r) => -centreSpeed * Lag(Mathf.Clamp01(r / radius)) / _R;

    // How far the blood at x = r / a lags the centre (0 middle .. 1 wall).
    float Lag(float x) => profileExponent == 1f ? x : Mathf.Pow(x, profileExponent);

    /// <summary>Turns a pose round the loop's axis by an angle (radians): how drifting records move.</summary>
    public void Turn(ref Vector3 position, ref Quaternion rotation, ref Vector3 velocity, float angle)
    {
        if (angle == 0f) return;
        Quaternion q = Quaternion.AngleAxis(angle * Mathf.Rad2Deg, _axis);
        position = _centre + q * (position - _centre);
        rotation = q * rotation;
        velocity = q * velocity;
    }

    internal static double Repeat(double x, double length) => x - Math.Floor(x / length) * length;

    // ---------------- regions ----------------

    int RegionIndex(float S)
    {
        int n = _regions.Length;
        return Mathf.Clamp(Mathf.FloorToInt(Mathf.Repeat(S, circumference) / circumference * n), 0, n - 1);
    }

    // The region at S, its neighbour toward the nearer border, the blend (0 = all this one) and the blended alert.
    void Regions(float S, out int a, out int b, out float blend, out float alert)
    {
        int n = _regions.Length;
        float len = circumference / n, f = Mathf.Repeat(S, circumference) / len;
        a = Mathf.Clamp(Mathf.FloorToInt(f), 0, n - 1);
        float into = (f - a) * len, half = Mathf.Min(RegionBlend, len) * 0.5f;
        if (into < half) { b = (a - 1 + n) % n; blend = 0.5f * (1f - into / half); }
        else if (len - into < half) { b = (a + 1) % n; blend = 0.5f * (1f - (len - into) / half); }
        else { b = a; blend = 0f; }
        blend = blend * blend * (3f - 2f * blend);
        alert = Mathf.Lerp(_alert[a], _alert[b], blend);
    }

    /// <summary>How much a streamer layer of this role is generated at p (region, alert, place in the tube); 0
    /// outside the tube.</summary>
    public float Density(Vector3 p, WorldStreamer.Role role, float room) => Density(p, role, room, _wallS);

    /// <summary>Density with the wall at offset 'wallS': generation passes 0 (where the wall stood at clock 0, as its
    /// records are posed), so it's the same on every machine whenever it runs. With the wall now, the narrows and
    /// regions fell elsewhere on each machine: the same uid placed apart, different counts per sector.</summary>
    public float Density(Vector3 p, WorldStreamer.Role role, float room, double wallS)
    {
        if (_regions == null) return 1f;
        Tube t = ToTube(p);
        t.S = (float)Repeat(t.s + wallS, circumference);
        float a = RadiusAt(t.S);
        if (t.r + room > a - InnerMargin) return 0f;
        Regions(t.S, out int ia, out int ib, out float blend, out float alert);
        static float Of(RegionType r, WorldStreamer.Role role) => role switch
        {
            WorldStreamer.Role.Cells => r.cells,
            WorldStreamer.Role.Resources => r.resources,
            WorldStreamer.Role.Immune => r.immune,
            _ => 1f,
        };
        float d = Mathf.Lerp(Of(Type(ia), role), Of(Type(ib), role), blend);
        if (role == WorldStreamer.Role.Immune)
        {
            float x = t.r / a;
            // The region's resting alert, not the live one: generation must be the same on every machine (the live
            // alert is raised by what happens on each).
            float rest = Mathf.Lerp(Type(ia).restAlert, Type(ib).restAlert, blend);
            d *= Mathf.Lerp(0.35f, 1.8f, x * x) * (1f + rest); // white cells hug the wall (margination)
        }
        return Mathf.Min(d, MaxDensity);
    }

    // ---------------- saving ----------------

    [Serializable]
    public class Save
    {
        public double clock, wallS, frameAngle;
        public float[] alert;
        public float frameRate;
        public BreachSave[] breaches;
    }

    public Save Capture() => new Save
    {
        clock = _clock, alert = (float[])_alert?.Clone(), wallS = _wallS, frameAngle = _frameAngle, frameRate = _frameRate,
        breaches = CaptureBreachSaves(),
    };

    public void Restore(Save save, int seed)
    {
        Build(seed);
        if (save == null) return;
        _clock = save.clock;
        _wallS = save.wallS;
        _frameAngle = save.frameAngle;
        _frameRate = save.frameRate;
        _anchorClock = _clock;
        _anchorWallS = _wallS;
        if (save.alert != null)
            for (int i = 0; i < _alert.Length && i < save.alert.Length; i++) _alert[i] = save.alert[i];
        RestoreBreachSaves(save.breaches);
    }

    // ---------------- atmosphere ----------------

    // URP fog (exp²): deep orange in the middle, glowing toward the wall, region tint, alert; faded in focus mode.
    void Atmosphere(float dt, Tube t)
    {
        _focus = Mathf.MoveTowards(_focus, PlayerInFocus ? 1f : 0f, dt * 2f);

        Regions(t.S, out int ia, out int ib, out float blend, out float alert);
        Color tint = Color.Lerp(Type(ia).tint, Type(ib).tint, blend);
        float glow = Mathf.Clamp01(1f - (RadiusAt(t.S) - t.r) / GlowDistance);
        Color c = Color.Lerp(DeepColor, WallGlowColor, glow * glow);
        c = Color.Lerp(c, new Color(c.r * tint.r, c.g * tint.g, c.b * tint.b) * 1.6f, tint.a);
        c = Color.Lerp(c, AlertColor, alert * 0.6f);
        c.a = 1f;

        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.ExponentialSquared;
        RenderSettings.fogColor = c;
        RenderSettings.fogDensity = FogDensity * (1f - _focus); // focus mode: no fog (its ortho camera sits far back)
        Shader.SetGlobalVector(AtmosphereId, new Vector4(PerspectiveStart, 1f / (PerspectiveEnd - PerspectiveStart),
                                                         PerspectiveDesaturate, PerspectiveStrength * (1f - _focus)));
    }

    // ---------------- wall ----------------

    // Per S sample: r = tube radius a, g = da/dS, b = the pattern's warp along the loop (tile fraction minus S / L).
    // Conformal (cells change size, never shape): along the loop at sqrt(1 + slope^2) sqrt(R^2 - a^2) / a, round the
    // tube by the isothermal angle (shader). By centreline length + plain angle cells were 2.3x longer outside.
    void UploadRadius()
    {
        if (!_radiusTex)
            _radiusTex = new Texture2D(Samples, 1, TextureFormat.RGBAFloat, false, true)
            {
                name = "Vessel Radius", wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.DontSave,
            };
        float dS = circumference / Samples;
        var px = new float[Samples * 4];
        var w = new float[Samples];
        double total = 0.0, x = 0.0;
        for (int i = 0; i < Samples; i++)
        {
            float a = _radius[i];
            float g = (_radius[(i + 1) % Samples] - _radius[(i + Samples - 1) % Samples]) / (2f * dS);
            w[i] = Mathf.Sqrt(1f + g * g) * Mathf.Sqrt(Mathf.Max(_R * _R - a * a, 1f)) / Mathf.Max(a, 1f);
            px[i * 4] = a;
            px[i * 4 + 1] = g;
            total += w[i] * dS;
        }
        for (int i = 0; i < Samples; i++)
        {
            px[i * 4 + 2] = (float)((x + w[i] * dS * 0.5) / total - (i + 0.5) / Samples);
            x += w[i] * dS;
        }
        _wallStretch = (float)total;
        _wallTexData = px;
        _radiusTex.SetPixelData(px, 0);
        _radiusTex.Apply(false, false);
    }

    void DrawWall(Tube t)
    {
        if (!wallMaterial) return;
        _props ??= new MaterialPropertyBlock();
        if (_wallStretch <= 0f) UploadRadius();
        if (!_wallMesh) BuildWallMesh();

        // The longest line inside the tube (a chord of the outer wall grazing the inner) is 4 sqrt(R a): keep it in view.
        float need = 4f * Mathf.Sqrt(_R * MaxRadius) + 100f;
        if (_camera && _camera.farClipPlane < need) _camera.farClipPlane = need;

        // Not in focus mode: its sweep outlines from depth + normals, and the wall has no normals pass.
        bool draw = drawWall && _focus <= 0.99f;
        HideSky(draw);
        SharpWall(draw);
        if (!draw) return;

        // The whole loop, centred on the camera (the shader packs rings toward it and around the camera's wall v when close).
        float aCam = RadiusAt(t.S);
        float qCam = Mathf.Sqrt(Mathf.Max((_R - aCam) / Mathf.Max(_R + aCam, 1f), 1e-6f));
        float thCam = t.theta < 0f ? t.theta + 2f * Mathf.PI : t.theta;
        float halfCam = Mathf.Atan2(qCam * Mathf.Sin(thCam * 0.5f), Mathf.Cos(thCam * 0.5f));
        if (halfCam < 0f) halfCam += Mathf.PI;
        float camV = Mathf.Repeat(halfCam / Mathf.PI, 1f);
        float wallDist = Mathf.Max(0f, aCam - t.r);
        float wallFocus = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((600f - wallDist) / 450f));
        _props.SetFloat(WallPhiId, t.phi);
        _props.SetFloat(WallHalfId, Mathf.PI);
        _props.SetFloat(WallVId, camV);
        _props.SetFloat(WallFocusId, wallFocus);
        _props.SetFloat(WallReliefId, WallRelief);
        _props.SetFloat(WallFoldsId, WallFolds);
        // Whole numbers of wall cells both ways (no seam), keeping the tile's aspect (z = the aspect after rounding).
        _props.SetVector(TilesId, WallTiles());

        float extent = _R + MaxRadius;
        var rp = new RenderParams(wallMaterial)
        {
            matProps = _props, worldBounds = new Bounds(_centre, Vector3.one * (extent * 2f)),
            shadowCastingMode = ShadowCastingMode.Off, receiveShadows = true,
        };
        Graphics.RenderMesh(rp, _wallMesh, 0, Matrix4x4.identity);
    }

    // While the wall is drawn the sky (a costly shader + SkyboxCache's bakes) is never seen: clear to the fog colour.
    void HideSky(bool hide)
    {
        HidesSky = hide && _camera;
        if (!_camera) return;
        if (!hide) { _camera.clearFlags = CameraClearFlags.Skybox; return; }
        _camera.clearFlags = CameraClearFlags.SolidColor;
        _camera.backgroundColor = RenderSettings.fogColor;
    }

    // DOF's far blur (Gaussian, past 60 m) would always smear the wall: a global volume above the scene's pushes it
    // out and stops Bokeh down. Off in focus mode, where FocusSweep fades the scene's own DOF.
    void SharpWall(bool on)
    {
        if (!_sharpVolume)
        {
            if (!on) return;
            _sharpProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            _sharpProfile.hideFlags = HideFlags.DontSave;
            var dof = _sharpProfile.Add<DepthOfField>();
            dof.gaussianStart.Override(1e5f);
            dof.gaussianEnd.Override(2e5f);
            dof.aperture.Override(32f);
            var go = PlayObjects.Make("Vessel Sharp Wall", HideFlags.DontSave);
            go.transform.SetParent(transform, false);
            _sharpVolume = go.AddComponent<Volume>();
            _sharpVolume.isGlobal = true;
            _sharpVolume.priority = 1000f;
            _sharpVolume.sharedProfile = _sharpProfile;
        }
        _sharpVolume.weight = on ? 1f : 0f;
    }

    // A (segments x sides) grid of uvs (along the loop, round the tube); the shader places it. Rings nearest the camera
    // (u = 0.5) first, so far stretches behind the near wall fail the depth test (unordered ~4 ms).
    void BuildWallMesh()
    {
        _wallMesh = new Mesh { name = "Vessel Wall", hideFlags = HideFlags.DontSave, indexFormat = IndexFormat.UInt32 };
        const int nv = WallSides + 1;
        var uv = new Vector2[(WallSegments + 1) * nv];
        for (int i = 0; i <= WallSegments; i++)
        for (int j = 0; j < nv; j++)
            uv[i * nv + j] = new Vector2(i / (float)WallSegments, j / (float)WallSides);
        var rings = new int[WallSegments];
        for (int i = 0; i < WallSegments; i++) rings[i] = i;
        Array.Sort(rings, (x, y) => Mathf.Abs(x + 0.5f - WallSegments * 0.5f).CompareTo(Mathf.Abs(y + 0.5f - WallSegments * 0.5f)));
        var tris = new int[WallSegments * WallSides * 6];
        int n = 0;
        foreach (int i in rings)
        for (int j = 0; j < WallSides; j++)
        {
            int a = i * nv + j, b = a + nv;
            tris[n++] = a; tris[n++] = a + 1; tris[n++] = b;
            tris[n++] = b; tris[n++] = a + 1; tris[n++] = b + 1;
        }
        _wallMesh.SetVertices(new Vector3[uv.Length]);
        _wallMesh.SetUVs(0, uv);
        _wallMesh.SetTriangles(tris, 0, false);
        _wallMesh.bounds = new Bounds(Vector3.zero, Vector3.one * 1e6f); // placed in the vertex stage
    }
}
