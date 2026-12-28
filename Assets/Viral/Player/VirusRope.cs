using System.Collections;
using System.Collections.Generic;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// The player's ropes: XPBD particle chains with a spool at the virus's mouth. No input of its own: VirusMovement calls
/// PlaceAnchor / StartFromSpool / GrabEnd / ReleaseHeld / Tug and sets reel / feed; RopeRadialMenu edits a rope by base
/// handle (rope id * 2 + end; 0 = A, 1 = B). The held rope's player end is always B. Simulated after the physics step
/// on true Rigidbody poses, drawn interpolated. Tension is real (N): it snaps ropes, stalls the reel, tugs the player
/// and pulls anchored bodies. Still ropes sleep; off-screen ropes skip mesh work. Notes: Player/CLAUDE.md (Rope).
/// </summary>
[DefaultExecutionOrder(100)]
public class VirusRope : MonoBehaviour
{
    public Transform playerRopePoint;
    public Material ropeMaterial;
    [Tooltip("The ghost rope from a loose end in reach. Empty: the rope material.")] public Material phantomMaterial;
    [Tooltip("Custom/RopeBlood: the cauterize beads (their look too).")] public Material bloodMaterial;

    /// <summary>Set by a controller every frame. Both at once cancel out.</summary>
    [System.NonSerialized] public bool reel, feed;

    public bool HasRopeAttachedToPlayer => _active != null;

    /// <summary>Sound / FX hooks (RopeAudio). Anchored: an end pinned to a surface (point, normal). Spooled: rope run
    /// through the mouth this physics step, metres (+ paid out, - reeled in). Stowed: a held rope reeled all the way in.</summary>
    public event System.Action<Vector3, Vector3> Anchored;
    public event System.Action<float> Spooled;
    public event System.Action Stowed;

    // ---------------------------------------------------------------- tuning (Viral.unity's values)

    const int MaxRopes = 16, Substeps = 10, Sides = 6, WebStrands = 6, BeadStrands = 20, SkirtRings = 3;
    const float Spacing = 0.2f, Radius = 0.1f, Damping = 0.5f, Grip = 0.15f, Smoothness = 1f,
        AxialStiffness = 199.52623f, // EA (N) = 10^2.3: noticeably stretchy
        BreakForce = 250f, BreakDelay = 0.25f, ObjectForce = 0.55f,
        MaxLength = 400f, AutoPayout = 15f, RetractSpeed = 30f, FeedSpeed = 20f, ReelAccel = 15f, ReelStrength = 100f,
        GrabRadius = 3f, BaseGrabRadius = 1.5f, BodyRadius = 0.1f, Curl = 2f, TugSpeed = 5f, TugImpulse = 3f,
        SlurpSpeed = 40f, HoverScale = 1.6f, HoverTime = 0.12f, CoreSize = 2.2f, StraightenStrength = 0.1f,
        RodStrength = 4f, CauterizeSpeed = 3f, Swell = 6f, PumpFront = 0.7f, PumpBolus = 0.9f, PumpPulse = 0.5f,
        PumpSpacing = 2.5f, PumpSpeed = 4f, PumpBlend = 0.6f, SettleTime = 1.2f, BeadSize = 1.25f, BeatGlow = 0.6f,
        BaseFlare = 1f, WebSpread = 0.18f;

    // Derived and internal.
    const int Capacity = 2004, HardMax = 2048; // Capacity = MaxLength / Spacing + 4 segments
    const int Chunk = 16, MaxPairs = 8192, GatherInterval = 4; // broadphase: segments per query; steps a pair list lives
    const int CapRings = 2, StrandRings = 5, StrandSides = 3, PhantomSegments = 16, ProxySides = 12, SkirtSides = 20;
    const float Skin = Radius * 0.15f, ParticleMass = 0.05f * Spacing, MinLength = Spacing * 2f,
        GatherMargin = 0.2f, TensionFilter = 0.05f, BreakGrace = 0.12f, SleepDelay = 0.75f, SleepSpeed = 0.01f,
        GroundProbe = 3f, MaxTugSpeed = 30f, LeanLookAhead = 2f, BaseSightInterval = 0.15f;

    static readonly ProfilerMarker s_simMarker = new("VirusRope.Simulate"), s_meshMarker = new("VirusRope.Mesh"),
        s_gatherMarker = new("VirusRope.Gather"), s_solveMarker = new("VirusRope.Solve"),
        s_collideMarker = new("VirusRope.Collide"), s_sweepMarker = new("VirusRope.Sweep"),
        s_wakeMarker = new("VirusRope.WakeCheck");

    // ---------------------------------------------------------------- types
    // Anchor, Shape and Rope are [Serializable] and the rope fields [SerializeReference] (shared refs kept), so a
    // mid-play script reload keeps every rope as it was, visuals included. Mesh scratch is [NonSerialized], rebuilt.

    /// <summary>A rope end held to a point on a body / transform / nothing (world point).</summary>
    [System.Serializable]
    sealed class Anchor
    {
        public Transform support;
        public Rigidbody body;
        [System.NonSerialized] public Transform view;
        [SerializeField] bool _hadTarget, _hasNormal;
        [SerializeField] Vector3 _local, _localN, _world;

        public bool Lost => _hadTarget && !support && !body;
        public bool HasSurface => _hasNormal && !Lost;

        public void Set(Transform t, Rigidbody rb, Vector3 p, Vector3 normal)
        {
            support = t; body = rb; _world = p; _hadTarget = t || rb;
            Transform host = rb ? rb.transform : t;
            view = host && host.TryGetComponent(out NetPlayer np) ? np.View : null;
            _hasNormal = normal.sqrMagnitude > 1e-6f;
            normal = _hasNormal ? normal.normalized : Vector3.up;
            _local = ToLocal(p);
            _localN = rb ? Quaternion.Inverse(rb.rotation) * normal : t ? t.InverseTransformDirection(normal) : normal;
        }

        public void Clear() { support = null; body = null; view = null; _hadTarget = _hasNormal = false; }

        public SavedAnchor Save() => new SavedAnchor
        {
            on = SaveRef.Of(body ? body.transform : support), body = body, held = _hadTarget,
            point = SimPoint, normal = _hasNormal ? SimNormal : Vector3.zero,
        };

        // What it held may not be back (gone, or a scene object that's missing): then it's lost and the end comes loose.
        public void Load(SavedAnchor s)
        {
            Transform t = SaveRef.Resolve(s.on);
            Rigidbody rb = s.body && t ? t.GetComponentInParent<Rigidbody>() : null;
            Set(rb ? rb.transform : t, rb, s.point, s.normal);
            if (s.held && !t) _hadTarget = true;
        }

        // Sim = the true physics pose (solver); Render = the interpolated transform (drawing).
        public Vector3 ToLocal(Vector3 p) =>
            body ? Quaternion.Inverse(body.rotation) * (p - body.position) : support ? support.InverseTransformPoint(p) : p;
        public Vector3 SimFromLocal(Vector3 l) =>
            body ? body.position + body.rotation * l : support ? support.TransformPoint(l) : l;
        public Vector3 RenderFromLocal(Vector3 l) =>
            view ? view.position + view.rotation * l : body ? body.transform.position + body.transform.rotation * l : support ? support.TransformPoint(l) : l;
        public Vector3 SimPoint => body || support ? _world = SimFromLocal(_local) : _world;
        public Vector3 RenderPoint => body || support ? RenderFromLocal(_local) : _world;
        public Vector3 SimNormal => body ? body.rotation * _localN : support ? support.TransformDirection(_localN) : _localN;
        public Vector3 RenderNormal =>
            view ? view.rotation * _localN : body ? body.transform.rotation * _localN : support ? support.TransformDirection(_localN) : _localN;
    }

    enum Kind { Dead, Capsule, Generic }

    /// <summary>A collider near a rope, cached per gather. Spheres and capsules are solved analytically (a sphere is a
    /// capsule of no length), anything else with Physics.ComputePenetration. A new primitive = a case in Fill and Collide.</summary>
    [System.Serializable]
    struct Shape
    {
        public Collider col;
        public Rigidbody rb;
        public bool dynamic;
        public Kind kind;
        public Vector3 c, a, b, bmin, bmax; // c / rot: the generic collider's pose; a-b: the capsule's core
        public Quaternion rot;
        public float radius;

        public void Fill()
        {
            Transform t = col.transform;
            Bounds bb = col.bounds;
            bmin = bb.min;
            bmax = bb.max;
            Vector3 ls = t.lossyScale;
            ls = new Vector3(Mathf.Abs(ls.x), Mathf.Abs(ls.y), Mathf.Abs(ls.z));
            kind = Kind.Capsule;
            if (col is SphereCollider sc)
            {
                a = b = t.TransformPoint(sc.center);
                radius = sc.radius * Mathf.Max(ls.x, Mathf.Max(ls.y, ls.z));
            }
            else if (col is CapsuleCollider cc)
            {
                int d = cc.direction;
                Vector3 axis = Vector3.zero;
                axis[d] = 1f;
                Vector3 centre = t.TransformPoint(cc.center), ax = t.rotation * axis;
                radius = cc.radius * Mathf.Max(ls[(d + 1) % 3], ls[(d + 2) % 3]);
                float halfH = Mathf.Max(0f, cc.height * 0.5f * ls[d] - radius);
                a = centre - ax * halfH;
                b = centre + ax * halfH;
            }
            else
            {
                kind = Kind.Generic;
                c = t.position;
                rot = t.rotation;
            }
        }

        /// <summary>Segment p0-p1 of radius R against this shape: push-out normal and depth.</summary>
        public bool Collide(Vector3 p0, Vector3 p1, float R, CapsuleCollider probe, out Vector3 n, out float depth)
        {
            n = default;
            depth = 0f;
            if (kind == Kind.Capsule)
            {
                ClosestSegSeg(p0, p1, a, b, out Vector3 q1, out Vector3 q2);
                return Resolve(q1 - q2, R + radius, out n, out depth);
            }
            if (kind != Kind.Generic) return false;
            if (!col) { kind = Kind.Dead; return false; }
            Vector3 dir = p1 - p0;
            float len = dir.magnitude;
            probe.height = len + 2f * R;
            Quaternion pr = len > 1e-6f ? Quaternion.FromToRotation(Vector3.up, dir / len) : Quaternion.identity;
            return Physics.ComputePenetration(probe, (p0 + p1) * 0.5f, pr, col, c, rot, out n, out depth) && depth > 0f;
        }
    }

    [System.Serializable]
    sealed class Rope
    {
        public Anchor a = new Anchor(), b = new Anchor();
        public bool pinA, pinB, bIsPlayer, sleeping, topologyDirty = true, meshDirty = true;
        public bool straight;    // stands up off its bases
        public bool suspended;   // a base was pulled up: its settings wait until it's placed again
        public bool slurping;    // reeling itself in until gone (a tug on a loose rope)
        public bool isSealed;    // cauterized: frozen to A's body (sealedLocal), the bodies welded
        public float targetLength; // easing toward it (SetLength); 0 = none
        public int pumpFrom = -1;  // cauterizing from base 0 (A) or 1 (B); -1 = not
        public float pump, sealedAt; // metres the blood front has climbed; when it sealed
        public Vector3[] sealedLocal;
        public Joint weld;
        public GameObject go, bloodGo;
        public Mesh mesh, bloodMesh; // bloodMesh: the beads' see-through proxy, drawn by Custom/RopeBlood
        public MeshRenderer meshRenderer, bloodRenderer;
        [System.NonSerialized] public MaterialPropertyBlock bloodProps;
        public float[] scale = { 1f, 1f }; // drawn size of each base, eased toward hover
        public int id, n, capacity, meshKey;
        public float length, reelSpeed, peakTension, endTension, graceUntil, sleepTimer, drift;
        public Vector3 lastA, lastB, boundsMin, boundsMax, playerCorr, frameNormal;
        public bool frameSeeded;

        public Vector3[] x, prev, start, contactNormal, contactVel;
        public float[] rest, tension, contactDepth;
        public bool[] contact;

        public Shape[] shapes = new Shape[8];
        public int shapeCount, pairCount, stepsSinceGather = 1000;
        public int[] pairSeg = new int[64], pairShape = new int[64];

        [System.NonSerialized] public Vector3[] verts, norms; // mesh scratch: reallocated when null
        [System.NonSerialized] public Vector2[] uvs;
        [System.NonSerialized] public int[] tris;

        public bool Straight => straight && !suspended;
        public bool Cauterizing => pumpFrom >= 0;
        public bool BaseA => pinA; // an end anchored to a surface is a base
        public bool BaseB => pinB && !bIsPlayer;
        public bool IsBase(int end) => end == 0 ? BaseA : BaseB;
        public bool Pinned(int end) => end == 0 ? pinA : pinB;
        public Anchor End(int end) => end == 0 ? a : b;
        public Vector3 Tip(int end) => end == 0 ? x[0] : x[n - 1];
        public void Wake() { sleeping = false; sleepTimer = 0f; }

        // Woken, tension filters reset, briefly unbreakable, collision pairs and mesh rebuilt.
        public void Jolt(float grace)
        {
            Wake();
            peakTension = endTension = 0f;
            graceUntil = Time.time + grace;
            topologyDirty = meshDirty = true;
        }

        // Pull an anchored end off its surface. Suspended: its settings (straighten, length) wait until it's placed again.
        public void PullUp(int end)
        {
            if (end == 0) pinA = false; else pinB = false;
            End(end).Clear();
            scale[end] = 1f;
            suspended = true;
        }

        public Rope() { } // deserialization
        public Rope(int segments) => Grow(segments);

        public void Grow(int segments)
        {
            if (segments <= capacity) return;
            capacity = segments;
            int p = segments + 1;
            System.Array.Resize(ref x, p);
            System.Array.Resize(ref prev, p);
            System.Array.Resize(ref start, p);
            System.Array.Resize(ref contactNormal, p);
            System.Array.Resize(ref contactVel, p);
            System.Array.Resize(ref contactDepth, p);
            System.Array.Resize(ref contact, p);
            System.Array.Resize(ref rest, segments);
            System.Array.Resize(ref tension, segments);
        }

        // End for end: what was its start is now B (the held end).
        public void Reverse()
        {
            System.Array.Reverse(x, 0, n);
            System.Array.Reverse(prev, 0, n);
            System.Array.Reverse(start, 0, n);
            System.Array.Reverse(contactNormal, 0, n);
            System.Array.Reverse(contactVel, 0, n);
            System.Array.Reverse(contactDepth, 0, n);
            System.Array.Reverse(contact, 0, n);
            System.Array.Reverse(rest, 0, n - 1);
            System.Array.Reverse(tension, 0, n - 1);
            (a, b) = (b, a);
            (pinA, pinB) = (pinB, pinA);
            (scale[0], scale[1]) = (scale[1], scale[0]);
            (lastA, lastB) = (lastB, lastA);
            frameSeeded = false;
            topologyDirty = meshDirty = true;
        }

        public void SyncLength()
        {
            float total = 0f;
            for (int s = 0; s < n - 1; s++) total += Mathf.Max(1e-4f, rest[s]);
            length = total;
        }
    }

    // ---------------------------------------------------------------- state

    [SerializeReference, HideInInspector] List<Rope> _ropes = new List<Rope>();
    [SerializeReference, HideInInspector] Rope _active, _phantom; // _phantom: ghost from a loose end, drawn only
    readonly HashSet<Collider> _playerCols = new HashSet<Collider>();
    readonly Dictionary<Collider, int> _shapeLookup = new Dictionary<Collider, int>(64);
    readonly Collider[] _overlap = new Collider[256]; // concave cells are many pieces (Surface.Collider.cs)
    readonly RaycastHit[] _hits = new RaycastHit[16];
    int _nextId, _stepCounter;
    ISurfaceContact _contact;
    Rigidbody _playerBody, _standingOn; // _standingOn: the player is part of it while attached: rope forces on it are internal
    Vector3 _playerOffset, _mouthDir;  // body centre and mouth direction, in the player body's frame
    Transform _root;
    CapsuleCollider _probe;
    Coroutine _loop;
    bool _feedHeld, _reelHeld;

    bool IsGrounded => _contact != null && _contact.OnSurface;

    // ---------------------------------------------------------------- unity

    void Awake()
    {
        if (!playerRopePoint) playerRopePoint = transform;
        _root = new GameObject("__VirusRopes").transform;
        GameObject probe = PlayObjects.Make("__RopeProbe", HideFlags.HideAndDontSave);
        probe.layer = 2;
        probe.transform.position = Vector3.one * 1e5f;
        _probe = probe.AddComponent<CapsuleCollider>();
        _probe.isTrigger = true;
        _probe.direction = 1;
    }

    // Also after a mid-play script reload: the interface and collider set aren't serialized, the ropes are (regathered).
    void OnEnable()
    {
        _contact = GetComponentInParent<ISurfaceContact>();
        _playerBody = GetComponentInParent<Rigidbody>();
        _playerCols.Clear();
        foreach (Collider c in GetComponentsInChildren<Collider>(true)) _playerCols.Add(c);
        if (_playerBody) foreach (Collider c in _playerBody.GetComponentsInChildren<Collider>(true)) _playerCols.Add(c);
        foreach (Rope r in _ropes) r.stepsSinceGather = 1000;
        CachePlayerOffset();
        _loop = StartCoroutine(PostPhysicsLoop());
    }

    void OnDisable()
    {
        if (_loop != null) StopCoroutine(_loop);
        _loop = null;
        _coreBuffer?.Release();
        _coreBuffer = null;
    }

    void OnDestroy()
    {
        ClearAllRopes();
        if (_phantom != null) DestroyVisual(_phantom);
        if (_probe) Destroy(_probe.gameObject);
        if (_coreMat) Destroy(_coreMat);
        if (_root) Destroy(_root.gameObject);
    }

    void Update()
    {
        CachePlayerOffset();
        _feedHeld = feed && !reel;
        _reelHeld = reel && !feed;

        float grow = (HoverScale - 1f) * Time.deltaTime / HoverTime;
        foreach (Rope r in _ropes)
        {
            for (int end = 0; end < 2; end++)
            {
                float goal = HoveredBase == r.id * 2 + end && r.IsBase(end) ? HoverScale : 1f;
                if (r.scale[end] == goal) continue;
                r.scale[end] = Mathf.MoveTowards(r.scale[end], goal, Mathf.Max(grow, 1e-4f));
                r.meshDirty = true; // redraw even while the rope sleeps
            }
            // Blood climbing a cauterizing rope; the front runs on past the far base and off.
            if (!r.Cauterizing) continue;
            float top = r.length + PumpFront * 2f;
            if (r.pump < top) r.pump = Mathf.Min(top, r.pump + CauterizeSpeed * Time.deltaTime);
            if (!r.isSealed && r.pump >= r.length) Seal(r);
            r.sleeping = false; // sealed ropes follow their bodies every frame
            r.meshDirty = true;
        }

        if (_active != null)
            _active.reelSpeed = Mathf.MoveTowards(_active.reelSpeed, _reelHeld ? RetractSpeed : 0f,
                ReelAccel * (_reelHeld ? 1f : 1.25f) * Time.deltaTime);
    }

    IEnumerator PostPhysicsLoop()
    {
        var wait = new WaitForFixedUpdate();
        while (true)
        {
            yield return wait;
            _stepCounter++;
            _standingOn = IsGrounded && _contact.Surface ? _contact.Surface.GetComponentInParent<Rigidbody>() : null;
            using (s_simMarker.Auto())
                for (int i = _ropes.Count - 1; i >= 0; i--) StepRope(i, _ropes[i], Time.fixedDeltaTime);
        }
    }

    void LateUpdate()
    {
        float alpha = Time.fixedDeltaTime > 0f ? Mathf.Clamp01((Time.time - Time.fixedTime) / Time.fixedDeltaTime) : 1f;
        using (s_meshMarker.Auto())
        {
            foreach (Rope r in _ropes) BuildMesh(r, alpha, ropeMaterial);
            DrawPhantom(alpha);
        }
        DrawBaseCores();
    }

    // ---------------------------------------------------------------- base cores

    // Focus mode: a glowing core in each base (Custom/ResourceCore, like a chunk's), one instanced draw.
    // Hidden behind a cell (a raycast per base every BaseSightInterval) unless hovered.
    struct CoreInstance { public Vector4 positionScale, color, state, look; } // = ResourceCore.shader's Core (64 bytes; look unused here)
    CoreInstance[] _coreData = new CoreInstance[16];
    GraphicsBuffer _coreBuffer;
    Material _coreMat;
    MaterialPropertyBlock _coreProps;
    readonly Dictionary<int, Vector2> _baseSight = new Dictionary<int, Vector2>(); // handle -> next check, hidden (0/1)
    static readonly int CoresId = Shader.PropertyToID("_Cores");

    void DrawBaseCores()
    {
        if (!ShowBaseCores)
        {
            if (_baseSight.Count > 0) _baseSight.Clear();
            return;
        }
        if (!_coreMat)
        {
            Shader shader = Shader.Find("Custom/ResourceCore"); // in ViralBuildAssets
            if (!shader) return;
            _coreMat = new Material(shader) { name = "Rope Base Core", hideFlags = HideFlags.DontSave };
        }
        _coreData ??= new CoreInstance[16];
        _coreProps ??= new MaterialPropertyBlock();

        Vector3 eye = SimulationTicker.CameraPosition;
        float now = Time.time;
        int n = 0;
        var bounds = new Bounds();
        foreach (Rope r in _ropes)
            for (int end = 0; end < 2; end++)
            {
                if (!r.IsBase(end)) continue;
                Anchor an = r.End(end);
                int handle = r.id * 2 + end;
                float scale = r.scale[end], radius = Radius * CoreSize * scale;
                Vector3 p = an.RenderPoint;
                if (!SimulationTicker.OnScreen(p, radius)) continue;

                if (!_baseSight.TryGetValue(handle, out Vector2 sight) || now >= sight.x)
                    _baseSight[handle] = sight = new Vector2(now + BaseSightInterval * Random.Range(0.8f, 1.2f),
                                                             BaseHidden(eye, an) ? 1f : 0f);
                if (sight.y > 0.5f && HoveredBase != handle) continue;

                Color c = r.Cauterizing ? TerminalUI.Blood : r.straight ? TerminalUI.Live : TerminalUI.Line;
                if (n == _coreData.Length) System.Array.Resize(ref _coreData, n * 2);
                _coreData[n++] = new CoreInstance
                {
                    positionScale = new Vector4(p.x, p.y, p.z, radius),
                    color = new Vector4(c.r, c.g, c.b, Mathf.Clamp01((scale - 1f) / (HoverScale - 1f))), // a = hover
                    state = new Vector4(0f, r.straight ? 0.5f : 0f, r.id * 0.37f + end * 0.5f, 0f), // full, pulse speed, seed
                };
                var b = new Bounds(p, Vector3.one * (radius * 3f));
                if (n == 1) bounds = b; else bounds.Encapsulate(b);
            }
        if (n == 0) return;

        if (_coreBuffer == null || !_coreBuffer.IsValid() || _coreBuffer.count < n)
        {
            _coreBuffer?.Release();
            _coreBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _coreData.Length, 64);
        }
        _coreBuffer.SetData(_coreData, 0, 0, n);
        _coreProps.SetBuffer(CoresId, _coreBuffer);
        var rp = new RenderParams(_coreMat)
        {
            worldBounds = bounds, matProps = _coreProps, receiveShadows = false, shadowCastingMode = ShadowCastingMode.Off,
        };
        Graphics.RenderMeshPrimitives(rp, ChunkMesh.Ball(), 0, n);
    }

    // ---------------------------------------------------------------- controller API

    /// <summary>Standing: start a rope under the player, or pin the held rope's end to the ground.</summary>
    public bool PlaceAnchor() => IsGrounded && (_active == null ? StartNewRope() : FinishActiveRope());

    /// <summary>Have a rope in hand to pay out: the held one, else a new one, anchored under the player when standing,
    /// or trailing a loose end in the air.</summary>
    public bool StartFromSpool() => _active != null || (IsGrounded ? StartNewRope() : StartFreeRope());

    /// <summary>A big tug on the held rope: its far end tears off whatever it was on (which gets a jerk toward the
    /// player) and the rope whips in, fastest at the far end. Far end already loose: slurp it all in.</summary>
    public bool Tug()
    {
        Rope r = _active;
        if (r == null || r.n < 2) return false;
        Vector3 player = PlayerSimPoint;
        if (!r.pinA) r.slurping = true;
        else
        {
            Vector3 at = r.a.SimPoint;
            if (Pullable(r.a.body))
                if (!puppet) Bodies.Impulse(r.a.body, SafeDir(player - at, Vector3.zero) * TugImpulse, at);
            r.PullUp(0);
        }
        // Velocity is x - prev per step: set it toward the player.
        float dt = Mathf.Max(Time.fixedDeltaTime, 1e-4f);
        int last = r.n - 1;
        for (int i = 0; i < last; i++)
            r.prev[i] = r.x[i] - SafeDir(player - r.x[i], Vector3.zero) * (TugSpeed * (1f - (float)i / last) * dt);
        r.Jolt(BreakGrace * 3f); // the yank itself mustn't snap it
        return true;
    }

    /// <summary>Let go of the held rope: its player end stays where it is, loose (grabbable again).</summary>
    public bool ReleaseHeld()
    {
        Rope r = _active;
        if (r == null) return false;
        r.pinB = r.bIsPlayer = r.slurping = r.sleeping = false;
        r.b.Clear();
        r.reelSpeed = 0f;
        r.graceUntil = Time.time + BreakGrace;
        r.topologyDirty = r.meshDirty = true;
        _active = null;
        return true;
    }

    /// <summary>Handle of the loose end within GrabRadius of the player's body surface; -1 if none.</summary>
    public int LooseEndInReach() => NearestEnd(GrabRadius, false);

    /// <summary>Handle of the anchored (base) end within BaseGrabRadius of the player's body surface; -1 if none.</summary>
    public int BaseEndInReach() => NearestEnd(BaseGrabRadius, true);

    int NearestEnd(float reach, bool bases)
    {
        Vector3 centre = playerRopePoint.position;
        float bestSq = (reach + BodyRadius) * (reach + BodyRadius);
        int best = -1;
        foreach (Rope r in _ropes)
        {
            if (r == _active || (bases && r.Cauterizing)) continue;
            for (int end = 0; end < 2; end++)
            {
                if (bases ? !r.IsBase(end) : r.Pinned(end)) continue;
                float d = ((bases ? r.End(end).RenderPoint : r.Tip(end)) - centre).sqrMagnitude;
                if (d >= bestSq) continue;
                bestSq = d;
                best = r.id * 2 + end;
            }
        }
        return best;
    }

    /// <summary>Take a rope end in hand: the gap to the player becomes rope, and it's the held rope from then on.
    /// A loose end as it is; a base pulled off its surface first (its settings wait).</summary>
    public bool GrabEnd(int handle)
    {
        Rope r = _active == null ? ByHandle(handle) : null;
        if (r == null) return false;
        int end = handle & 1;
        if (!r.Pinned(end)) return Grab(r, end);
        if (!r.IsBase(end) || r.Cauterizing) return false;
        r.PullUp(end);
        if (Grab(r, end)) return true;
        r.topologyDirty = true; // too long to take: it just comes loose
        return false;
    }

    bool Grab(Rope r, int end)
    {
        Vector3 player = PlayerSimPoint;
        if (r.length + Vector3.Distance(r.Tip(end), player) > MaxLength) return false;
        if (end == 0) r.Reverse(); // the held end is always B
        Bridge(r, player);
        r.pinB = r.bIsPlayer = true;
        r.b.Clear();
        r.lastB = player;
        r.reelSpeed = 0f;
        r.Jolt(BreakGrace);
        _active = r;
        return true;
    }

    /// <summary>While the held rope is reeled, paid out or slurped: the mouth's direction, the way the rope runs off
    /// from it, and how strongly (0-1), for Organism.Lean. False when nothing's moving it.</summary>
    public bool LeanRequest(out Vector3 mouth, out Vector3 toward, out float strength)
    {
        mouth = toward = Vector3.zero;
        strength = 0f;
        Rope r = _active;
        if (r == null || r.n < 2) return false;
        strength = r.slurping || _feedHeld ? 1f : Mathf.Clamp01(r.reelSpeed / RetractSpeed);
        if (strength <= 0.01f) return false;
        int k = Mathf.Max(0, r.n - 1 - Mathf.Max(1, Mathf.RoundToInt(LeanLookAhead / Spacing)));
        Vector3 off = r.x[k] - PlayerRenderPoint;
        if (off.sqrMagnitude < 1e-6f) return false;
        mouth = MouthDirRender;
        toward = off;
        return true;
    }

    /// <summary>Loose end shown as a ghost rope reaching to the player; -1 for none. Hidden while a rope is held.</summary>
    public int PhantomEnd { get; set; } = -1;

    // ---------------------------------------------------------------- base handle API (RopeRadialMenu, focus clicks)

    /// <summary>Handle of the base nearest a screen point within radiusPx and not hidden behind something; -1 if none.</summary>
    public int BaseAt(Camera cam, Vector2 screenPoint, float radiusPx)
    {
        if (!cam) return -1;
        int best = -1;
        float bestSq = radiusPx * radiusPx;
        Vector3 eye = cam.transform.position;
        foreach (Rope r in _ropes)
            for (int end = 0; end < 2; end++)
            {
                if (!r.IsBase(end)) continue;
                Vector3 sp = cam.WorldToScreenPoint(r.End(end).RenderPoint);
                if (sp.z <= 0f) continue;
                float d = ((Vector2)sp - screenPoint).sqrMagnitude;
                if (d >= bestSq || BaseHidden(eye, r.End(end))) continue;
                bestSq = d;
                best = r.id * 2 + end;
            }
        return best;
    }

    /// <summary>Handle of the base shown enlarged; -1 for none.</summary>
    public int HoveredBase { get; set; } = -1;

    /// <summary>Show every base's core (VirusMovement: while bases are clickable, in focus mode).</summary>
    public bool ShowBaseCores { get; set; }

    /// <summary>Switch the rope a base belongs to between hanging and standing up. Returns the new state.</summary>
    public bool ToggleStraight(int handle)
    {
        Rope r = ByHandle(handle);
        if (r == null || !r.IsBase(handle & 1)) return false;
        if (r.Cauterizing) return r.straight;
        r.straight = !r.straight;
        r.Wake();
        return r.straight;
    }

    public bool IsStraight(int handle) => ByHandle(handle) is Rope r && r.straight;

    /// <summary>True while the handle still names an anchored end (its rope may have been cut, reeled in or pulled up).</summary>
    public bool IsBase(int handle) => ByHandle(handle) is Rope r && r.IsBase(handle & 1);

    /// <summary>Where a base sits (interpolated, for UI).</summary>
    public Vector3 BasePoint(int handle) => ByHandle(handle) is Rope r ? r.End(handle & 1).RenderPoint : Vector3.zero;

    /// <summary>Length of the handle's rope: where it's heading if it's being resized, else what it is. 0 if gone.</summary>
    public float LengthOf(int handle) => ByHandle(handle) is Rope r ? r.targetLength > 0f ? r.targetLength : r.length : 0f;

    /// <summary>Ease the handle's rope toward a new length, keeping its shape; a rod pushes and turns its bodies to fit.
    /// Paying out or reeling the held rope takes over again.</summary>
    public void SetLength(int handle, float meters)
    {
        Rope r = ByHandle(handle);
        if (r == null || r.Cauterizing) return;
        r.targetLength = Mathf.Clamp(meters, MinLength, MaxLength);
        r.Wake();
    }

    /// <summary>A straightened rope between two bases, not already cauterizing.</summary>
    public bool CanCauterize(int handle) => ByHandle(handle) is Rope r && !r.Cauterizing && r.Straight && r.BaseA && r.BaseB;

    /// <summary>Pump blood up a rod from this base: it swells as the front climbs to the other base, then freezes into a
    /// static strut welding the two bodies (a FixedJoint). Locks its straighten and length settings.</summary>
    public bool Cauterize(int handle)
    {
        if (!CanCauterize(handle)) return false;
        Rope r = ByHandle(handle);
        r.pumpFrom = handle & 1;
        r.pump = r.targetLength = 0f;
        r.meshKey = -1; // rebuild with the blood
        return true;
    }

    /// <summary>-1 not cauterized, 0..1 blood climbing, 1 sealed.</summary>
    public float CauterizeProgress(int handle)
    {
        Rope r = ByHandle(handle);
        if (r == null || !r.Cauterizing) return -1f;
        return r.isSealed ? 1f : Mathf.Clamp01(r.pump / Mathf.Max(r.length, 1e-4f));
    }

    // Filled: freeze the rope onto A's body and weld the bodies together as they are now.
    void Seal(Rope r)
    {
        r.isSealed = true;
        r.sealedAt = Time.time;
        if (r.sealedLocal == null || r.sealedLocal.Length < r.n) r.sealedLocal = new Vector3[r.n];
        for (int i = 0; i < r.n; i++) r.sealedLocal[i] = r.a.ToLocal(r.x[i]);
        if (puppet) return;
        Rigidbody ba = r.a.body, bb = r.b.body;
        Rigidbody host = ba == bb ? null : Pullable(ba) ? ba : Pullable(bb) ? bb : null;
        if (!host) return;
        var joint = host.gameObject.AddComponent<FixedJoint>();
        joint.connectedBody = host == ba ? bb : ba; // none: welded to the world (a static surface)
        joint.enableCollision = false;
        r.weld = joint;
    }

    // A cauterized rope lost a base: back to an ordinary rope.
    static void Unseal(Rope r)
    {
        if (r.weld) Destroy(r.weld);
        r.weld = null;
        r.pumpFrom = -1;
        r.pump = 0f;
        r.isSealed = r.sleeping = false;
        r.meshKey = -1;
        r.topologyDirty = true;
        if (r.bloodGo) r.bloodGo.SetActive(false);
    }

    Rope ByHandle(int handle) => handle < 0 ? null : Find(handle >> 1);

    Rope Find(int id)
    {
        foreach (Rope r in _ropes) if (r.id == id) return r;
        return null;
    }

    // Something other than the player between the eye and a point just off the base.
    bool BaseHidden(Vector3 eye, Anchor an)
    {
        Vector3 d = an.RenderPoint + an.RenderNormal * (Radius * 2f) - eye;
        float dist = d.magnitude;
        return dist >= 1e-4f && NearestHit(Physics.RaycastNonAlloc(eye, d / dist, _hits, dist, Physics.AllLayers,
            QueryTriggerInteraction.Ignore), false) >= 0;
    }

    // Index of the nearest of the first 'count' _hits that isn't the player (nor a Rigidbody, if staticOnly); -1 if none.
    int NearestHit(int count, bool staticOnly)
    {
        int best = -1;
        for (int k = 0; k < count; k++)
        {
            Collider c = _hits[k].collider;
            if (!c || (staticOnly && c.attachedRigidbody) || IsPlayerCollider(c)) continue;
            if (best < 0 || _hits[k].distance < _hits[best].distance) best = k;
        }
        return best;
    }

    // ---------------------------------------------------------------- saving

    [System.Serializable]
    public class SavedAnchor
    {
        public string on;   // SaveRef of what it's pinned to ("" = a point in space)
        public bool body;   // to that object's Rigidbody
        public bool held;   // it was pinned to something (gone on load = lost: the end comes loose)
        public Vector3 point, normal;
    }

    [System.Serializable]
    public class SavedRope
    {
        public Vector3[] x;
        public float[] rest;
        public bool pinA, pinB, held, straight, suspended, slurping, sealedUp;
        public SavedAnchor a, b;
        public float targetLength, pump;
        public int pumpFrom = -1;
    }

    [System.Serializable]
    public class Save { public List<SavedRope> ropes = new List<SavedRope>(); }

    /// <summary>Every rope as it is: particles, rest lengths, what its ends are pinned to, the held one, settings,
    /// cauterizing / sealed.</summary>
    public Save Capture()
    {
        var save = new Save();
        foreach (Rope r in _ropes)
        {
            if (r.n < 2) continue;
            var s = new SavedRope
            {
                x = new Vector3[r.n], rest = new float[r.n - 1],
                pinA = r.pinA, pinB = r.pinB, held = r == _active && r.bIsPlayer,
                straight = r.straight, suspended = r.suspended, slurping = r.slurping, sealedUp = r.isSealed,
                a = r.pinA ? r.a.Save() : null, b = r.BaseB ? r.b.Save() : null,
                targetLength = r.targetLength, pump = r.pump, pumpFrom = r.pumpFrom,
            };
            System.Array.Copy(r.x, s.x, r.n);
            System.Array.Copy(r.rest, s.rest, r.n - 1);
            save.ropes.Add(s);
        }
        return save;
    }

    /// <summary>Replaces every rope with the saved ones (once the player and the world are back: ends are pinned to what
    /// they were by SaveRef). A sealed rope is welded again as it lies.</summary>
    public void Restore(Save save)
    {
        ClearAllRopes();
        if (save?.ropes == null) return;
        foreach (SavedRope s in save.ropes)
        {
            if (s?.x == null || s.x.Length < 2) continue;
            int n = Mathf.Min(s.x.Length, HardMax + 1);
            Rope r = CreateRope(Mathf.Max(Capacity, n - 1));
            _ropes.Add(r);
            ApplySavedRope(r, s, reused: false);
        }
    }

    public void UpdatePuppet(Save save)
    {
        if (save?.ropes == null || save.ropes.Count == 0) { ClearAllRopes(); return; }
        _active = null;
        int idx = 0;
        foreach (SavedRope s in save.ropes)
        {
            if (s?.x == null || s.x.Length < 2) continue;
            int n = Mathf.Min(s.x.Length, HardMax + 1);
            Rope r;
            bool reused = false;
            if (idx < _ropes.Count)
            {
                if (_ropes[idx].x.Length < n)
                {
                    DestroyRopeAt(idx);
                    r = CreateRope(Mathf.Max(Capacity, n - 1));
                    _ropes.Insert(idx, r);
                }
                else
                {
                    r = _ropes[idx];
                    reused = true;
                }
            }
            else
            {
                r = CreateRope(Mathf.Max(Capacity, n - 1));
                _ropes.Add(r);
            }
            ApplySavedRope(r, s, reused);
            idx++;
        }
        while (_ropes.Count > idx) DestroyRopeAt(_ropes.Count - 1);
    }

    void ApplySavedRope(Rope r, SavedRope s, bool reused)
    {
        int n = Mathf.Min(s.x.Length, HardMax + 1);
        int oldN = reused ? r.n : -1;
        bool blend = reused && r.n == n && !r.sleeping
            && (r.x[0] - s.x[0]).sqrMagnitude < 4f && (r.x[n - 1] - s.x[n - 1]).sqrMagnitude < 4f;
        r.n = n;
        r.pinA = s.pinA && s.a != null;
        if (r.pinA) r.a.Load(s.a); else r.a.Clear();
        r.bIsPlayer = s.held && _active == null;
        r.pinB = r.bIsPlayer || (s.pinB && s.b != null);
        if (r.BaseB) r.b.Load(s.b); else r.b.Clear();
        for (int i = 0; i < n; i++)
        {
            if (!blend)
            {
                r.x[i] = r.prev[i] = r.start[i] = s.x[i];
                continue;
            }
            if (i == 0 && r.BaseA) r.x[0] = r.a.RenderPoint;
            else if (i == n - 1 && r.BaseB) r.x[i] = r.b.RenderPoint;
            else r.x[i] = Vector3.Lerp(r.x[i], s.x[i], 0.55f);
            r.prev[i] = r.x[i];
            r.start[i] = s.x[i];
        }
        for (int i = 0; i < n - 1; i++)
            r.rest[i] = s.rest != null && i < s.rest.Length ? s.rest[i] : Vector3.Distance(s.x[i], s.x[i + 1]);
        r.SyncLength();
        r.straight = s.straight;
        r.suspended = s.suspended;
        r.sleeping = false;
        r.slurping = s.slurping && r.bIsPlayer;
        r.targetLength = s.targetLength;
        r.lastA = r.x[0];
        r.lastB = r.x[n - 1];
        r.graceUntil = Time.time + BreakGrace;
        if (r.bIsPlayer) _active = r;
        if (!reused || oldN != n) { r.topologyDirty = true; r.meshKey = -1; }

        if (s.pumpFrom < 0 || !r.BaseA || !r.BaseB)
        {
            if (r.isSealed || r.pumpFrom >= 0 || (r.bloodGo && r.bloodGo.activeSelf)) Unseal(r);
            return;
        }
        if (!s.sealedUp && r.isSealed) Unseal(r);
        if (r.pumpFrom != s.pumpFrom) r.meshKey = -1;
        r.pumpFrom = s.pumpFrom;
        r.pump = s.pump;
        if (!s.sealedUp) return;
        bool wasSealed = r.isSealed;
        if (!wasSealed || r.sealedLocal == null || r.sealedLocal.Length < r.n || oldN != n) Seal(r);
        if (!wasSealed) r.sealedAt = Time.time - SettleTime; // the heartbeat had died down
    }

    /// <summary>Another player's rope shown here (Net: NetRopes): rebuilt from its owner's (Restore), simulated for the
    /// look, never pushing or pulling anything (its owner's machine does).</summary>
    [System.NonSerialized] public bool puppet;

    public void ClearAllRopes()
    {
        foreach (Rope r in _ropes) DestroyVisual(r);
        _ropes.Clear();
        _active = null;
    }

    // ---------------------------------------------------------------- rope lifecycle

    bool StartNewRope()
    {
        if (!TryGetGroundAnchor(out Transform support, out Rigidbody body, out Vector3 point, out Vector3 normal)) return false;
        Rope r = Lay(point, PlayerSimPoint, normal);
        r.a.Set(support, body, point, normal);
        r.pinA = true;
        Anchored?.Invoke(point, normal);
        return true;
    }

    // In the air: a short rope out of the mouth, its far end loose, trailing.
    bool StartFreeRope()
    {
        Vector3 b = PlayerSimPoint;
        Lay(b + MouthDirSim * MinLength, b, transform.up);
        return true;
    }

    // A new held rope from 'point' to the player at 'b' (past MaxRopes the oldest goes; nothing is held here).
    Rope Lay(Vector3 point, Vector3 b, Vector3 normal)
    {
        while (_ropes.Count >= MaxRopes) DestroyRopeAt(0);
        Rope r = CreateRope(Capacity);
        r.pinB = r.bIsPlayer = true;
        float len = Mathf.Clamp(Vector3.Distance(point, b), MinLength, MaxLength);
        int segs = Mathf.Clamp(Mathf.RoundToInt(len / Spacing), 2, r.capacity);
        // Slight bow so the initial slack isn't an unstable straight line.
        Vector3 bow = Perpendicular(SafeDir(b - point, normal)) * (Spacing * 0.25f);
        r.n = segs + 1;
        for (int i = 0; i < r.n; i++)
        {
            float t = (float)i / segs;
            r.x[i] = r.prev[i] = r.start[i] = Vector3.Lerp(point, b, t) + bow * Mathf.Sin(t * Mathf.PI);
        }
        for (int s = 0; s < segs; s++) r.rest[s] = len / segs;
        r.length = len;
        r.lastA = point;
        r.lastB = b;
        r.graceUntil = Time.time + BreakGrace;
        _ropes.Add(r);
        _active = r;
        return r;
    }

    // Extend the rope's end straight to 'to' with new particles: taking a loose end from a distance turns the gap into
    // rope instead of yanking the end across it.
    static void Bridge(Rope r, Vector3 to)
    {
        Vector3 from = r.x[r.n - 1];
        float dist = Vector3.Distance(from, to);
        int add = Mathf.CeilToInt(dist / Spacing - 0.25f);
        if (add <= 0) return;
        int need = r.n - 1 + add;
        if (need > r.capacity) r.Grow(Mathf.Min(HardMax, Mathf.Max(need, r.capacity * 2)));
        add = Mathf.Min(add, r.capacity - (r.n - 1));
        for (int k = 1; k <= add; k++, r.n++)
        {
            int i = r.n;
            r.x[i] = r.prev[i] = r.start[i] = Vector3.Lerp(from, to, (float)k / add);
            r.contact[i] = false;
            r.contactDepth[i] = 0f;
            r.rest[i - 1] = dist / add;
            r.tension[i - 1] = 0f;
        }
        r.SyncLength();
    }

    bool FinishActiveRope()
    {
        if (!TryGetGroundAnchor(out Transform support, out Rigidbody body, out Vector3 point, out Vector3 normal)) return false;
        Rope r = _active;
        r.b.Set(support, body, point, normal);
        r.bIsPlayer = r.suspended = false; // placed: its settings apply again
        r.reelSpeed = 0f;
        r.lastB = r.x[r.n - 1]; // glide onto the anchor over one step
        r.graceUntil = Time.time + BreakGrace;
        r.topologyDirty = true;
        _active = null;
        Anchored?.Invoke(point, normal);
        return true;
    }

    Rope CreateRope(int capacity)
    {
        var r = new Rope(capacity) { id = ++_nextId, go = new GameObject("Rope") };
        r.go.transform.SetParent(_root, false);
        r.go.AddComponent<MeshFilter>().sharedMesh = r.mesh = new Mesh { name = "Rope Mesh" };
        r.mesh.MarkDynamic();
        r.meshRenderer = r.go.AddComponent<MeshRenderer>();
        r.meshRenderer.sharedMaterial = ropeMaterial;
        return r;
    }

    void DestroyRopeAt(int index)
    {
        if (_ropes[index] == _active) _active = null;
        DestroyVisual(_ropes[index]);
        _ropes.RemoveAt(index);
    }

    static void DestroyVisual(Rope r)
    {
        if (r.weld) Destroy(r.weld);
        if (r.mesh) Destroy(r.mesh);
        if (r.go) Destroy(r.go);
        if (r.bloodMesh) Destroy(r.bloodMesh);
        if (r.bloodGo) Destroy(r.bloodGo);
    }

    // ---------------------------------------------------------------- step

    void StepRope(int index, Rope r, float dt)
    {
        if (r.pinA && r.a.Lost) { r.pinA = false; r.sleeping = false; }
        if (r.BaseB && r.b.Lost) { r.pinB = false; r.sleeping = false; }
        if (r.Cauterizing && !(r.BaseA && r.BaseB)) Unseal(r);

        if (r.isSealed) // a static strut riding A's body (the weld holds B in place)
        {
            for (int i = 0; i < r.n; i++) r.x[i] = r.prev[i] = r.start[i] = r.a.SimFromLocal(r.sealedLocal[i]);
            r.lastA = r.x[0];
            r.lastB = r.x[r.n - 1];
            return;
        }

        Vector3 a = r.pinA ? r.a.SimPoint : r.x[0];
        Vector3 b = r.pinB ? (r.bIsPlayer ? PlayerSimPoint : r.b.SimPoint) : r.x[r.n - 1];

        float lengthBefore = r.length;
        bool stowed = r == _active && UpdateSpool(r, b, dt); // fully reeled in
        if (stowed || (r == _active && r.length != lengthBefore)) Spooled?.Invoke(r.length - lengthBefore);
        if (stowed)
        {
            DestroyRopeAt(index);
            Stowed?.Invoke();
            return;
        }
        if (r.length != lengthBefore) r.targetLength = 0f; // reeled or paid out by hand: that's its length now
        if (r.targetLength > 0f && !r.suspended) AdjustLength(r, dt);

        float stillSq = SleepSpeed * dt * SleepSpeed * dt;
        bool endsMoved = (r.pinA && (a - r.lastA).sqrMagnitude > stillSq) || (r.pinB && (b - r.lastB).sqrMagnitude > stillSq);
        if (r.sleeping)
        {
            bool wake = endsMoved || r == _active;
            if (!wake && ((_stepCounter + index) & 3) == 0)
                using (s_wakeMarker.Auto()) wake = DynamicBodyNear(r);
            if (!wake) return;
            r.Wake();
        }

        int n = r.n, segs = n - 1;
        float h = dt / Substeps;
        System.Array.Copy(r.x, r.start, n);

        if (r.topologyDirty || r.stepsSinceGather >= GatherInterval || r.drift > GatherMargin)
        {
            using (s_gatherMarker.Auto()) GatherPairs(r, a, b);
            r.stepsSinceGather = 0;
            r.drift = 0f;
            r.topologyDirty = false;
        }
        else
        {
            r.stepsSinceGather++;
            for (int i = 0; i < r.shapeCount; i++) // moving bodies' shapes follow them
            {
                ref Shape sh = ref r.shapes[i];
                if (!sh.dynamic || sh.kind == Kind.Dead) continue;
                if (sh.col) sh.Fill(); else sh.kind = Kind.Dead;
            }
        }

        System.Array.Clear(r.tension, 0, segs);
        float retain = Mathf.Exp(-Damping * 4.5f * h);
        float bendK = 1f - Mathf.Exp(-Smoothness * Smoothness * 60f * h);
        float gripKeep = Mathf.Exp(-Grip * Grip * 30f * h);
        float invH2 = 1f / (h * h);
        float playerW = r.pinB && r.bIsPlayer && _playerBody && !_playerBody.isKinematic
            ? 1f / Mathf.Max(0.01f, _playerBody.mass) : 0f;
        r.playerCorr = Vector3.zero;

        bool upA = r.Straight && r.BaseA, upB = r.Straight && r.BaseB, rod = upA && upB;
        Vector3 dirA = upA ? SafeDir(r.a.SimNormal, Vector3.up) : Vector3.up;
        Vector3 dirB = upB ? SafeDir(r.b.SimNormal, Vector3.up) : Vector3.up;
        float uprightK = 1f - Mathf.Exp(-StraightenStrength * h);

        s_solveMarker.Begin();
        for (int s = 0; s < Substeps; s++)
        {
            float t = (s + 1f) / Substeps;
            Integrate(r, retain);
            if (r.pinA) { r.prev[0] = r.x[0]; r.x[0] = Vector3.Lerp(r.lastA, a, t); }
            if (r.pinB) { r.prev[segs] = r.x[segs]; r.x[segs] = Vector3.Lerp(r.lastB, b, t) + r.playerCorr; }
            if (upA || upB) PullUpright(r, upA, dirA, upB, dirB, uprightK);
            bool forward = (s & 1) == 0;
            SolveDistances(r, forward, 1f / ParticleMass, playerW, invH2);
            SolveBend(r, forward, bendK);
            if (r.pairCount == 0) continue;
            s_collideMarker.Begin();
            SolveCollisions(r, h);
            ApplyContactVelocity(r, h, gripKeep);
            s_collideMarker.End();
        }
        s_solveMarker.End();

        using (s_sweepMarker.Auto()) SweepFastParticles(r);

        // Tug the player: the overshoot the rope resisted becomes velocity. Not a position shift too: moving the body
        // skips collisions, so a rope running into the planet dragged the player into it and physics threw it out.
        if (playerW > 0f)
        {
            Vector3 c = Vector3.ClampMagnitude(r.playerCorr, MaxTugSpeed * dt);
            if (c.sqrMagnitude > 1e-12f && !puppet) Bodies.VelocityChange(_playerBody, c / dt); // predicted: as input
            r.x[segs] = b;
        }

        // Step-averaged tension. Break load averages over BreakDelay so jolts don't snap; reel stall stays responsive.
        float maxT = 0f;
        int maxSeg = -1;
        for (int s = 0; s < segs; s++)
        {
            float T = r.tension[s] /= Substeps;
            if (T > maxT) { maxT = T; maxSeg = s; }
        }
        r.peakTension += (maxT - r.peakTension) * (1f - Mathf.Exp(-dt / BreakDelay));
        r.endTension += (Mathf.Max(0f, r.tension[segs - 1]) - r.endTension) * (1f - Mathf.Exp(-dt / TensionFilter));

        r.lastA = r.pinA ? a : r.x[0];
        r.lastB = r.pinB ? b : r.x[segs];
        ApplyAnchorForces(r);
        if (rod) RodForces(r, a, b);

        // Sleep bookkeeping.
        float maxDispSq = 0f;
        for (int i = 0; i < n; i++) maxDispSq = Mathf.Max(maxDispSq, (r.x[i] - r.start[i]).sqrMagnitude);
        r.drift += Mathf.Sqrt(maxDispSq);
        r.meshDirty = true;
        if (r != _active && !endsMoved && maxDispSq < stillSq)
        {
            if ((r.sleepTimer += dt) > SleepDelay)
            {
                r.sleeping = true;
                for (int i = 0; i < n; i++) r.prev[i] = r.start[i] = r.x[i];
            }
        }
        else r.sleepTimer = 0f;

        if (!puppet && !rod && maxSeg >= 0 && Time.time >= r.graceUntil && r.peakTension > BreakForce) Split(index, r, maxSeg);
    }

    // ---------------------------------------------------------------- solver

    static void Integrate(Rope r, float retain)
    {
        Vector3[] x = r.x, pv = r.prev;
        int last = r.pinB ? r.n - 2 : r.n - 1;
        for (int i = r.pinA ? 1 : 0; i <= last; i++)
        {
            Vector3 p = x[i], q = pv[i];
            pv[i] = p;
            p.x += (p.x - q.x) * retain;
            p.y += (p.y - q.y) * retain;
            p.z += (p.z - q.z) * retain;
            x[i] = p;
        }
    }

    // Straighten: nudge each free particle toward its spot on a line straight out of its base, at its rest distance
    // along the rope; two bases: the straight line between them. Moving x without prev acts as a force; the distance
    // and collision passes still have the last word.
    static void PullUpright(Rope r, bool fromA, Vector3 upA, bool fromB, Vector3 upB, float k)
    {
        Vector3[] x = r.x;
        if (fromA && fromB)
        {
            Vector3 a = x[0], b = x[r.n - 1];
            float total = Mathf.Max(r.length, 1e-4f), at = 0f;
            for (int i = 1; i < r.n - 1; i++)
            {
                at += r.rest[i - 1];
                x[i] += (Vector3.LerpUnclamped(a, b, at / total) - x[i]) * k;
            }
            return;
        }
        int first = r.pinA ? 1 : 0, last = r.pinB ? r.n - 2 : r.n - 1;
        int split = fromA ? last : first - 1; // A owns first..split
        float along = 0f;
        if (fromA)
            for (int i = first; i <= split; i++) { along += r.rest[i - 1]; x[i] += (x[0] + upA * along - x[i]) * k; }
        along = 0f;
        if (fromB)
            for (int i = last; i > split; i--) { along += r.rest[i]; x[i] += (x[r.n - 1] + upB * along - x[i]) * k; }
    }

    // XPBD distance constraints. Tension (N) = -lambda / h^2.
    static void SolveDistances(Rope r, bool forward, float w, float wPlayer, float invH2)
    {
        Vector3[] x = r.x;
        float[] rest = r.rest, ten = r.tension;
        int segs = r.n - 1;
        float compliance = invH2 / AxialStiffness;
        float wFirst = r.pinA ? 0f : w, wLast = r.pinB ? (r.bIsPlayer ? wPlayer : 0f) : w;
        bool trackPlayer = r.bIsPlayer && wLast > 0f;
        for (int k = 0; k < segs; k++)
        {
            int i = forward ? k : segs - 1 - k, j = i + 1;
            float wi = i == 0 ? wFirst : w, wj = j == segs ? wLast : w;
            Vector3 xi = x[i], xj = x[j];
            float dx = xj.x - xi.x, dy = xj.y - xi.y, dz = xj.z - xi.z;
            float len2 = dx * dx + dy * dy + dz * dz;
            if (len2 < 1e-14f) continue;
            float len = Mathf.Sqrt(len2), L = rest[i], C = len - L;
            if (wi + wj <= 0f)
            {
                if (C > 0f) ten[i] += C * AxialStiffness / Mathf.Max(L, 1e-4f);
                continue;
            }
            float dl = -C / (wi + wj + L * compliance), f = dl / len;
            float cx = dx * f, cy = dy * f, cz = dz * f;
            if (wi > 0f) { xi.x -= cx * wi; xi.y -= cy * wi; xi.z -= cz * wi; x[i] = xi; }
            if (wj > 0f)
            {
                xj.x += cx * wj; xj.y += cy * wj; xj.z += cz * wj; x[j] = xj;
                if (trackPlayer && j == segs) r.playerCorr += new Vector3(cx, cy, cz) * wj;
            }
            ten[i] -= dl * invH2;
        }
    }

    // Momentum-conserving Laplacian bending.
    static void SolveBend(Rope r, bool forward, float k)
    {
        int last = r.n - 1;
        Vector3[] x = r.x;
        for (int q = 1; q < last; q++)
        {
            int i = forward ? q : last - q;
            if (r.contact[i]) continue; // keep wrap corners sharp
            float wa = i == 1 && r.pinA ? 0f : 1f, wc = i + 1 == last && r.pinB ? 0f : 1f;
            Vector3 xa = x[i - 1], xb = x[i], xc = x[i + 1];
            Vector3 d = Vector3.ClampMagnitude(((xa + xc) * 0.5f - xb) * (k / (1f + 0.25f * (wa + wc))), Spacing * 0.25f);
            x[i] = xb + d;
            if (wa > 0f) x[i - 1] = xa - d * 0.5f;
            if (wc > 0f) x[i + 1] = xc - d * 0.5f;
        }
    }

    // ---------------------------------------------------------------- collision

    // Broadphase: an overlap box per Chunk segments (padded by motion), pairs (segment, shape) reused GatherInterval steps.
    void GatherPairs(Rope r, Vector3 a, Vector3 b)
    {
        r.pairCount = r.shapeCount = 0;
        _shapeLookup.Clear();
        int segs = r.n - 1;
        Vector3 gMin = Vector3.one * float.MaxValue, gMax = Vector3.one * float.MinValue;

        for (int c0 = 0; c0 < segs; c0 += Chunk)
        {
            int c1 = Mathf.Min(segs, c0 + Chunk);
            Vector3 mn = r.x[c0], mx = mn;
            float motionSq = 0f;
            for (int i = c0; i <= c1; i++)
            {
                mn = Vector3.Min(mn, r.x[i]);
                mx = Vector3.Max(mx, r.x[i]);
                motionSq = Mathf.Max(motionSq, (r.x[i] - r.prev[i]).sqrMagnitude);
            }
            if (c0 == 0) { mn = Vector3.Min(mn, Vector3.Min(a, r.lastA)); mx = Vector3.Max(mx, Vector3.Max(a, r.lastA)); }
            if (c1 == segs) { mn = Vector3.Min(mn, Vector3.Min(b, r.lastB)); mx = Vector3.Max(mx, Vector3.Max(b, r.lastB)); }
            Vector3 pad = Vector3.one * (Radius + Skin + GatherMargin + Mathf.Sqrt(motionSq) * Substeps);
            mn -= pad;
            mx += pad;
            gMin = Vector3.Min(gMin, mn);
            gMax = Vector3.Max(gMax, mx);

            int count = Physics.OverlapBoxNonAlloc((mn + mx) * 0.5f, (mx - mn) * 0.5f, _overlap, Quaternion.identity,
                Physics.AllLayers, QueryTriggerInteraction.Ignore);
            for (int k = 0; k < count; k++)
            {
                Collider col = _overlap[k];
                if (!col || col is TerrainCollider || IsPlayerCollider(col)) continue;
                if (!_shapeLookup.TryGetValue(col, out int si)) _shapeLookup[col] = si = AddShape(r, col);
                Vector3 cmin = r.shapes[si].bmin - pad, cmax = r.shapes[si].bmax + pad;
                for (int s = c0; s < c1 && r.pairCount < MaxPairs; s++)
                {
                    if (s == 0 && r.pinA && BelongsToAnchor(col, r.a)) continue;
                    // The segment into the player: the mouth may sit in the ground, and pushing a segment pinned there
                    // out of it only fights.
                    if (s == segs - 1 && r.pinB && (r.bIsPlayer || BelongsToAnchor(col, r.b))) continue;
                    if (!SegmentOverlaps(r.x[s], r.x[s + 1], 0f, cmin, cmax)) continue;
                    if (r.pairCount == r.pairSeg.Length)
                    {
                        System.Array.Resize(ref r.pairSeg, r.pairCount * 2);
                        System.Array.Resize(ref r.pairShape, r.pairCount * 2);
                    }
                    r.pairSeg[r.pairCount] = s;
                    r.pairShape[r.pairCount++] = si;
                }
            }
        }
        r.boundsMin = gMin;
        r.boundsMax = gMax;
    }

    static bool SegmentOverlaps(Vector3 p0, Vector3 p1, float r, Vector3 mn, Vector3 mx) =>
        Mathf.Max(p0.x, p1.x) + r >= mn.x && Mathf.Min(p0.x, p1.x) - r <= mx.x &&
        Mathf.Max(p0.y, p1.y) + r >= mn.y && Mathf.Min(p0.y, p1.y) - r <= mx.y &&
        Mathf.Max(p0.z, p1.z) + r >= mn.z && Mathf.Min(p0.z, p1.z) - r <= mx.z;

    static int AddShape(Rope r, Collider col)
    {
        if (r.shapeCount == r.shapes.Length) System.Array.Resize(ref r.shapes, r.shapeCount * 2);
        int si = r.shapeCount++;
        r.shapes[si] = new Shape { col = col, rb = col.attachedRigidbody, dynamic = col.attachedRigidbody != null };
        r.shapes[si].Fill();
        return si;
    }

    void SolveCollisions(Rope r, float h)
    {
        int n = r.n, lastP = n - 1;
        System.Array.Clear(r.contact, 0, n);
        System.Array.Clear(r.contactNormal, 0, n);
        System.Array.Clear(r.contactDepth, 0, n);
        const float R = Radius + Skin, MaxCorr = Spacing * 0.5f;
        float impulseScale = ObjectForce * ParticleMass / h;
        _probe.radius = R;

        for (int p = 0; p < r.pairCount; p++)
        {
            int i = r.pairSeg[p], j = i + 1;
            if (j > lastP) continue;
            ref Shape sh = ref r.shapes[r.pairShape[p]];
            if (sh.kind == Kind.Dead) continue;
            bool freeI = !(i == 0 && r.pinA), freeJ = !(j == lastP && r.pinB);
            if (!freeI && !freeJ) continue;
            Vector3 p0 = r.x[i], p1 = r.x[j];
            if (!SegmentOverlaps(p0, p1, R, sh.bmin, sh.bmax) || !sh.Collide(p0, p1, R, _probe, out Vector3 nrm, out float depth))
                continue;

            float applied = Mathf.Min(depth, MaxCorr);
            Vector3 corr = nrm * applied, mid = (p0 + p1) * 0.5f;
            Rigidbody rb = sh.dynamic && sh.rb ? sh.rb : null;
            if (sh.dynamic && !rb) sh.dynamic = false; // its body was destroyed
            Vector3 surfVel = Bodies.VelocityAt(rb, mid);
            int moved = 0;
            if (freeI) { r.x[i] = p0 + corr; MarkContact(r, i, nrm, applied, surfVel); moved++; }
            if (freeJ) { r.x[j] = p1 + corr; MarkContact(r, j, nrm, applied, surfVel); moved++; }
            if (rb && rb != _standingOn && !rb.isKinematic && !puppet)
                Bodies.Impulse(rb, -corr * (moved * impulseScale), mid - nrm * Radius);
        }
    }

    static void MarkContact(Rope r, int i, Vector3 n, float depth, Vector3 surfVel)
    {
        r.contact[i] = true;
        r.contactNormal[i] += n;
        r.contactDepth[i] += depth;
        r.contactVel[i] = surfVel;
    }

    static bool Resolve(Vector3 d, float reach, out Vector3 n, out float depth)
    {
        float sq = d.sqrMagnitude;
        if (sq >= reach * reach) { n = default; depth = 0f; return false; }
        float dist = Mathf.Sqrt(sq);
        n = dist > 1e-6f ? d / dist : Vector3.up;
        depth = reach - dist;
        return true;
    }

    static void ClosestSegSeg(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2, out Vector3 c1, out Vector3 c2)
    {
        Vector3 d1 = q1 - p1, d2 = q2 - p2, rr = p1 - p2;
        float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, rr), s = 0f, t = 0f;
        if (a <= 1e-9f && e > 1e-9f) t = Mathf.Clamp01(f / e);
        else if (a > 1e-9f)
        {
            float c = Vector3.Dot(d1, rr);
            if (e <= 1e-9f) s = Mathf.Clamp01(-c / a);
            else
            {
                float bb = Vector3.Dot(d1, d2), denom = a * e - bb * bb;
                s = denom > 1e-9f ? Mathf.Clamp01((bb * f - c * e) / denom) : 0f;
                t = (bb * s + f) / e;
                if (t < 0f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                else if (t > 1f) { t = 1f; s = Mathf.Clamp01((bb - c) / a); }
            }
        }
        c1 = p1 + d1 * s;
        c2 = p2 + d2 * t;
    }

    // Inelastic contact + Coulomb friction (scales with press depth -> capstan grip).
    static void ApplyContactVelocity(Rope r, float h, float gripKeep)
    {
        float maxOut = 0.5f * h;
        for (int i = 0; i < r.n; i++)
        {
            if (!r.contact[i]) continue;
            Vector3 nrm = r.contactNormal[i].normalized;
            if (nrm == Vector3.zero) continue;
            Vector3 vs = r.contactVel[i] * h, rel = r.x[i] - r.prev[i] - vs;
            float vn = Vector3.Dot(rel, nrm);
            Vector3 vt = rel - nrm * vn;
            float vtLen = vt.magnitude;
            if (vtLen > 1e-9f) vt *= Mathf.Max(0f, 1f - Grip * r.contactDepth[i] / vtLen) * gripKeep;
            r.prev[i] = r.x[i] - (vs + nrm * Mathf.Clamp(vn, 0f, maxOut) + vt);
        }
    }

    // Anti-tunnelling for fast particles against static geometry.
    void SweepFastParticles(Rope r)
    {
        int last = r.pinB ? r.n - 2 : r.n - 1;
        for (int i = r.pinA ? 1 : 0; i <= last; i++)
        {
            Vector3 from = r.start[i], m = r.x[i] - from;
            float sq = m.sqrMagnitude;
            if (sq < Radius * Radius) continue;
            float dist = Mathf.Sqrt(sq);
            int best = NearestHit(Physics.RaycastNonAlloc(from, m / dist, _hits, dist + Radius, Physics.AllLayers,
                QueryTriggerInteraction.Ignore), true);
            if (best >= 0) r.x[i] = r.prev[i] = _hits[best].point + _hits[best].normal * (Radius + Skin);
        }
    }

    bool DynamicBodyNear(Rope r)
    {
        int count = Physics.OverlapBoxNonAlloc((r.boundsMin + r.boundsMax) * 0.5f, (r.boundsMax - r.boundsMin) * 0.5f,
            _overlap, Quaternion.identity, Physics.AllLayers, QueryTriggerInteraction.Ignore);
        for (int k = 0; k < count; k++)
        {
            Rigidbody rb = _overlap[k].attachedRigidbody;
            if (rb && !rb.IsSleeping() && !IsPlayerCollider(_overlap[k])) return true;
        }
        return false;
    }

    void ApplyAnchorForces(Rope r)
    {
        int l = r.n - 1;
        Rigidbody bodyB = r.bIsPlayer ? _standingOn : r.b.body; // a standing player is fixed to _standingOn: pull that
        if (r.pinA && bodyB == r.a.body) return; // both ends on one body: the forces cancel
        if (puppet) return; // another player's rope: its owner's machine pulls
        if (r.pinA && Pullable(r.a.body) && r.tension[0] > 0f)
            Bodies.Force(r.a.body, (r.x[1] - r.x[0]).normalized * (r.tension[0] * ObjectForce), r.x[0]);
        if (r.pinB && Pullable(bodyB) && r.tension[l - 1] > 0f)
            Bodies.Force(bodyB, (r.x[l - 1] - r.x[l]).normalized * (r.tension[l - 1] * ObjectForce), r.x[l]);
    }

    static bool Pullable(Rigidbody rb) => Bodies.Movable(rb); // dynamic, or a formula cell (Glide)

    // ---------------------------------------------------------------- spool and length

    /// <returns>True if a free-ended rope was reeled in completely.</returns>
    bool UpdateSpool(Rope r, Vector3 playerPoint, float dt)
    {
        if (!r.pinB || !r.bIsPlayer) return false;
        // Auto payout: exactly what the player pulled away since last step, capped per step (a yank can't flood rope).
        float autoBudget = AutoPayout - r.length;
        if (autoBudget > 0f && !_reelHeld && r.reelSpeed <= 0.01f)
        {
            float stretch = Vector3.Distance(r.x[r.n - 2], playerPoint) - r.rest[r.n - 2];
            if (stretch > 0.001f) Feed(r, Mathf.Min(Mathf.Min(stretch, autoBudget), FeedSpeed * dt), playerPoint);
        }
        if (r.slurping)
        {
            if (r.pinA || _feedHeld) r.slurping = false; // anchored again, or paying out: stop
            else
            {
                Retract(r, SlurpSpeed * dt);
                return r.length <= MinLength;
            }
        }
        if (_feedHeld) Feed(r, FeedSpeed * dt, playerPoint);
        else if (r.reelSpeed > 0f)
        {
            float stall = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(ReelStrength * 0.5f, ReelStrength, r.endTension));
            Retract(r, r.reelSpeed * dt * stall);
            if (!r.pinA && r.length <= MinLength) return true;
        }
        return false;
    }

    void Feed(Rope r, float amount, Vector3 playerPoint)
    {
        amount = Mathf.Min(amount, MaxLength - r.length);
        const float split = Spacing * 1.5f;
        for (int guard = 0; amount > 1e-6f && guard < 64; guard++)
        {
            int last = r.n - 2;
            float add = Mathf.Min(amount, Mathf.Max(0f, split - r.rest[last]));
            r.rest[last] += add;
            amount -= add;
            if (r.rest[last] < split - 1e-5f) break;
            if (r.n - 1 >= r.capacity)
            {
                if (r.capacity >= HardMax) break;
                r.Grow(Mathf.Min(HardMax, r.capacity * 2));
            }
            InsertAtSpool(r, playerPoint);
        }
        r.SyncLength();
    }

    // A new particle just inside the mouth, on the line the rope already runs into the player, so it stretches nothing.
    // Don't place it out of the mouth: the solver snapped it back, tugged the player, auto payout paid out more and the
    // loop flung the player off. (The mouth end is *drawn* head-on: CurlToMouth.) Not a coil either: it spilled round the body.
    void InsertAtSpool(Rope r, Vector3 playerPoint)
    {
        int pl = r.n - 1;
        float second = Mathf.Max(r.rest[pl - 1] - Spacing, Spacing * 0.2f);
        r.x[pl + 1] = r.x[pl];
        r.prev[pl + 1] = r.prev[pl];
        Vector3 toPlayer = playerPoint - r.x[pl - 1];
        float dist = toPlayer.magnitude;
        Vector3 dir = dist > 1e-6f ? toPlayer / dist : -MouthDirSim;
        Vector3 p = playerPoint - dir * Mathf.Min(second, dist * 0.5f);
        r.x[pl] = p;
        r.prev[pl] = p - (r.x[pl - 1] - r.prev[pl - 1]); // inherit neighbour velocity
        r.contact[pl] = false;
        r.rest[pl - 1] = Spacing;
        r.rest[pl] = second;
        r.tension[pl] = r.tension[pl - 1];
        r.n++;
        r.topologyDirty = true;
        r.graceUntil = Mathf.Max(r.graceUntil, Time.time + 0.04f);
    }

    static void Retract(Rope r, float amount)
    {
        const float minTail = Radius * 2.2f;
        for (int guard = 0; amount > 1e-6f && guard < 64; guard++)
        {
            int last = r.n - 2;
            float rem = Mathf.Min(amount, Mathf.Max(0f, r.rest[last] - minTail));
            r.rest[last] -= rem;
            amount -= rem;
            if (amount <= 1e-6f || r.n <= 2) break;
            int pl = r.n - 1; // merge the spool-side particle away
            r.rest[pl - 2] += r.rest[pl - 1];
            r.x[pl - 1] = r.x[pl];
            r.prev[pl - 1] = r.prev[pl];
            r.n--;
            r.topologyDirty = true;
            r.graceUntil = Mathf.Max(r.graceUntil, Time.time + 0.04f);
        }
        r.SyncLength();
    }

    // Toward targetLength: every segment scaled alike (keeps the shape), re-spaced when particles drift far from Spacing.
    void AdjustLength(Rope r, float dt)
    {
        if (r == _active && (_feedHeld || _reelHeld || r.slurping)) { r.targetLength = 0f; return; } // the spool has it
        float goal = r.targetLength, next = Mathf.MoveTowards(r.length, goal, RetractSpeed * dt);
        if (Mathf.Abs(next - goal) < 1e-4f) { next = goal; r.targetLength = 0f; }
        float k = next / Mathf.Max(r.length, 1e-5f);
        for (int s = 0; s < r.n - 1; s++) r.rest[s] *= k;
        r.SyncLength();
        float each = r.length / (r.n - 1);
        if (each > Spacing * 1.6f || each < Spacing * 0.6f) Resample(r);
        r.Wake();
    }

    static Vector3[] s_resampleX = new Vector3[64], s_resampleP = new Vector3[64]; // static-ok: scratch (grown on demand), written before every read

    // Same path, same ends, particles re-placed evenly at Spacing.
    static void Resample(Rope r)
    {
        int oldN = r.n;
        int segs = Mathf.Clamp(Mathf.RoundToInt(r.length / Spacing), 2, HardMax);
        if (segs > r.capacity) r.Grow(Mathf.Min(HardMax, Mathf.Max(segs, r.capacity * 2)));
        segs = Mathf.Min(segs, r.capacity);
        if (s_resampleX.Length < segs + 1)
        {
            s_resampleX = new Vector3[Mathf.NextPowerOfTwo(segs + 1)];
            s_resampleP = new Vector3[s_resampleX.Length];
        }
        float arc = 0f;
        for (int i = 0; i < oldN - 1; i++) arc += Vector3.Distance(r.x[i], r.x[i + 1]);
        int seg = 0;
        float segStart = 0f, segLen = Vector3.Distance(r.x[0], r.x[1]);
        for (int i = 0; i <= segs; i++)
        {
            float at = arc * i / segs;
            while (seg < oldN - 2 && at > segStart + segLen)
            {
                segStart += segLen;
                seg++;
                segLen = Vector3.Distance(r.x[seg], r.x[seg + 1]);
            }
            float t = segLen > 1e-6f ? Mathf.Clamp01((at - segStart) / segLen) : 0f;
            s_resampleX[i] = Vector3.Lerp(r.x[seg], r.x[seg + 1], t);
            s_resampleP[i] = Vector3.Lerp(r.prev[seg], r.prev[seg + 1], t);
        }
        s_resampleX[segs] = r.x[oldN - 1];
        s_resampleP[segs] = r.prev[oldN - 1];
        r.n = segs + 1;
        for (int i = 0; i < r.n; i++)
        {
            r.x[i] = r.start[i] = s_resampleX[i];
            r.prev[i] = s_resampleP[i];
            r.contact[i] = false;
            r.contactDepth[i] = 0f;
        }
        for (int s = 0; s < segs; s++) { r.rest[s] = r.length / segs; r.tension[s] = 0f; }
        r.topologyDirty = r.meshDirty = true;
    }

    // Rod: a rigid stick of the rope's length welded square to each surface. Two welds (A's stick tip onto B's anchor
    // and vice versa), each a critically damped spring applied equal and opposite (moves and turns the bodies, keeps
    // momentum). Effective mass at the points keeps the rate at RodStrength whatever the bodies or length: stable, and
    // many rods on one body add up.
    void RodForces(Rope r, Vector3 pa, Vector3 pb)
    {
        if (puppet) return; // another player's rope: its owner's machine moves the bodies
        Rigidbody ba = r.a.body, bb = r.b.body;
        if (ba == bb || (!Pullable(ba) && !Pullable(bb))) return;
        Weld(ba, pa + SafeDir(r.a.SimNormal, pb - pa) * r.length, bb, pb);
        Weld(bb, pb + SafeDir(r.b.SimNormal, pa - pb) * r.length, ba, pa);
    }

    // Pull point p (on body 'from') and point q (on body 'to') together.
    static void Weld(Rigidbody from, Vector3 p, Rigidbody to, Vector3 q)
    {
        Vector3 err = p - q, vRel = PointVelocity(to, q) - PointVelocity(from, p);
        Vector3 dir = err.sqrMagnitude > 1e-8f ? err.normalized : vRel.sqrMagnitude > 1e-8f ? vRel.normalized : Vector3.zero;
        if (dir == Vector3.zero) return;
        float inv = InvMassAt(from, p, dir) + InvMassAt(to, q, dir);
        if (inv <= 0f) return;
        Vector3 f = (err * (RodStrength * RodStrength) - vRel * (2f * RodStrength)) * (0.5f / inv); // half: two welds share it
        if (Pullable(to)) Bodies.Force(to, f, q);
        if (Pullable(from)) Bodies.Force(from, -f, p);
    }

    static Vector3 PointVelocity(Rigidbody rb, Vector3 p) => Pullable(rb) ? Bodies.VelocityAt(rb, p) : Vector3.zero;

    // 1 / (mass felt when pushing body rb at 'point' along 'dir'), rotation included.
    static float InvMassAt(Rigidbody rb, Vector3 point, Vector3 dir)
    {
        if (!Pullable(rb)) return 0f;
        Vector3 rn = Vector3.Cross(point - rb.worldCenterOfMass, dir);
        Quaternion q = rb.rotation * rb.inertiaTensorRotation;
        Vector3 l = Quaternion.Inverse(q) * rn, it = rb.inertiaTensor;
        l = new Vector3(it.x > 1e-8f ? l.x / it.x : 0f, it.y > 1e-8f ? l.y / it.y : 0f, it.z > 1e-8f ? l.z / it.z : 0f);
        return 1f / rb.mass + Vector3.Dot(rn, q * l);
    }

    // Snapped at segment 'seg': this rope keeps the start -> midpoint, a new one takes midpoint -> old end.
    void Split(int index, Rope r, int seg)
    {
        Vector3 mid = (r.x[seg] + r.x[seg + 1]) * 0.5f, midPrev = (r.prev[seg] + r.prev[seg + 1]) * 0.5f;
        float halfRest = r.rest[seg] * 0.5f;

        Rope right = CreateRope(r.capacity);
        right.n = r.n - seg;
        System.Array.Copy(r.x, seg, right.x, 0, right.n);
        System.Array.Copy(r.prev, seg, right.prev, 0, right.n);
        System.Array.Copy(r.start, seg, right.start, 0, right.n);
        System.Array.Copy(r.rest, seg, right.rest, 0, right.n - 1);
        right.x[0] = right.start[0] = mid;
        right.prev[0] = midPrev;
        right.rest[0] = halfRest;
        right.pinB = r.pinB;
        right.bIsPlayer = r.bIsPlayer;
        (right.b, r.b) = (r.b, right.b); // the old end's anchor moves over; this piece gets a fresh one
        right.straight = r.straight;
        right.suspended = r.suspended;
        right.scale[1] = r.scale[1];
        right.lastA = mid;
        right.lastB = r.lastB;
        right.graceUntil = Time.time + BreakGrace;
        right.SyncLength();

        r.n = seg + 2;
        r.x[seg + 1] = r.start[seg + 1] = mid;
        r.prev[seg + 1] = midPrev;
        r.rest[seg] = halfRest;
        r.pinB = r.bIsPlayer = false;
        r.scale[1] = 1f;
        r.lastB = mid;
        r.Jolt(BreakGrace);
        r.SyncLength();

        _ropes.Insert(index + 1, right);
        if (r == _active) _active = right.bIsPlayer ? right : null; // the player keeps the piece still attached to them
    }

    // ---------------------------------------------------------------- anchors and the player

    bool TryGetGroundAnchor(out Transform support, out Rigidbody body, out Vector3 point, out Vector3 normal)
    {
        support = null;
        body = null;
        point = transform.position;
        normal = transform.up;
        if (_contact == null) return false;
        if (_contact.SurfaceNormal.sqrMagnitude > 1e-6f) normal = _contact.SurfaceNormal.normalized;
        int best = NearestHit(Physics.RaycastNonAlloc(transform.position + normal * 0.1f, -normal, _hits,
            GroundProbe + 0.1f, Physics.AllLayers, QueryTriggerInteraction.Ignore), false);
        if (best >= 0)
        {
            RaycastHit hit = _hits[best];
            body = hit.collider.attachedRigidbody;
            support = body ? body.transform : hit.collider.transform;
            normal = hit.normal;
            point = hit.point + normal * Radius; // sit on the surface, not in it
            return true;
        }
        support = _contact.Surface; // no hit (no collider under us): pin to whatever we're standing on
        if (!support) return false;
        body = support.GetComponentInParent<Rigidbody>();
        return true;
    }

    void CachePlayerOffset()
    {
        if (!_playerBody || !playerRopePoint) return;
        Transform bt = _playerBody.transform;
        Quaternion inv = Quaternion.Inverse(bt.rotation);
        _playerOffset = inv * (playerRopePoint.position - bt.position);
        _mouthDir = inv * MouthDirRender;
    }

    // The held end comes out of the mouth: on the back of the rope point (its -forward), BodyRadius out.
    Vector3 MouthDirRender => -playerRopePoint.forward;
    Vector3 MouthDirSim => _playerBody ? _playerBody.rotation * _mouthDir : MouthDirRender;
    Vector3 PlayerSimPoint => // on the physics pose (solver)
        (_playerBody ? _playerBody.position + _playerBody.rotation * _playerOffset : playerRopePoint.position) + MouthDirSim * BodyRadius;
    Vector3 PlayerRenderPoint => playerRopePoint.position + MouthDirRender * BodyRadius;

    // Drawn only (keep it out of the solver: a body-wrap solver shoved the player and the planet): the stretch nearest
    // the mouth bends to come out of it head-on and nothing is drawn through the body.
    void CurlToMouth(Vector3[] p, int n)
    {
        const float reach = Curl * BodyRadius, clear = BodyRadius + Radius, clearSq = clear * clear;
        Vector3 centre = playerRopePoint.position, dir = MouthDirRender, mouth = p[n - 1], before = mouth;
        float s = 0f;
        for (int i = n - 2; i >= 0; i--)
        {
            s += Vector3.Distance(p[i], before); // along the simulated rope, before bending
            before = p[i];
            Vector3 q = p[i];
            if (s < reach)
            {
                float t = 1f - s / reach;
                q = Vector3.Lerp(q, mouth + dir * s, t * t * (3f - 2f * t));
            }
            Vector3 d = q - centre;
            float sq = d.sqrMagnitude;
            if (sq < clearSq) q = centre + (sq > 1e-10f ? d / Mathf.Sqrt(sq) : dir) * clear;
            p[i] = q;
            if (s >= reach && sq >= clearSq * 4f) break; // well clear of the body: the rest is as simulated
        }
    }

    bool IsPlayerCollider(Collider c) =>
        ((object)_playerBody != null && ReferenceEquals(c.attachedRigidbody, _playerBody)) || _playerCols.Contains(c);

    static bool BelongsToAnchor(Collider c, Anchor anchor) =>
        (anchor.body && c.attachedRigidbody == anchor.body) ||
        (anchor.support && (c.transform == anchor.support || c.transform.IsChildOf(anchor.support)));

    // ---------------------------------------------------------------- mesh
    // Every piece is a run of rings (+ an optional pole): the tube (rotation-minimising frame); at each end a half-sphere
    // cap, or where it's anchored to a surface a web (glue dome + tapered strands). Pieces record their runs as they're
    // written and the triangles are stitched from those: a new end style = its rings written + a run added.

    struct Run { public int start, rings, sides; public bool pole, flip; } // flip: rings advance against the frame's handedness
    static readonly Run[] s_runs = new Run[3 + 2 * WebStrands]; // static-ok: scratch, written before every read
    static int s_runCount; // static-ok: scratch count, reset at the top of every mesh build

    static void AddRun(int start, int rings, int sides, bool pole, bool flip) =>
        s_runs[s_runCount++] = new Run { start = start, rings = rings, sides = sides, pole = pole, flip = flip };

    static readonly float[] s_cos = Circle(false), s_sin = Circle(true); // static-ok: constant unit circle
    static float[] Circle(bool sin)
    {
        var c = new float[Sides];
        for (int i = 0; i < Sides; i++) c[i] = sin ? Mathf.Sin(Mathf.PI * 2f * i / Sides) : Mathf.Cos(Mathf.PI * 2f * i / Sides);
        return c;
    }

    // Per ring of the mesh being built: positions, frame and distance from end A (for the beads).
    static Vector3[] s_render = new Vector3[256], s_frameN = new Vector3[256], s_frameB = new Vector3[256], s_frameT = new Vector3[256]; // static-ok: scratch (grown on demand), written before every read
    static float[] s_arcAt = new float[256]; // static-ok: scratch (grown on demand), written before every read

    bool Web(Rope r, int end) => end == 0 ? r.pinA && r.a.HasSurface : r.BaseB && r.b.HasSurface;
    const int EndMaxVerts = (CapRings + 1) * Sides + 1 + WebStrands * StrandRings * StrandSides;

    void BuildMesh(Rope r, float alpha, Material mat)
    {
        int n = r.n;
        if (n < 2 || !r.mesh) return;
        bool webA = Web(r, 0), webB = Web(r, 1);
        int key = n * 4 + (webA ? 1 : 0) + (webB ? 2 : 0) + 1; // never 0 (unbuilt) or -1 (forced rebuild)
        if (r.sleeping && !r.meshDirty && r.meshKey == key) return;
        float margin = (webA || webB ? WebSpread + Radius * 3f : Radius * 2f) * Mathf.Max(1f, Mathf.Max(r.scale[0], r.scale[1]));

        if (r.meshKey != 0 && !r.meshRenderer.isVisible && !r.Cauterizing) // off screen: keep bounds current, skip the rest
        {
            Vector3 mn = r.x[0], mx = mn;
            for (int i = 1; i < n; i++) { mn = Vector3.Min(mn, r.x[i]); mx = Vector3.Max(mx, r.x[i]); }
            r.mesh.bounds = new Bounds((mn + mx) * 0.5f, mx - mn + Vector3.one * (margin * 2f));
            return;
        }

        int need = n * Sides + 2 * EndMaxVerts;
        if (r.verts == null || r.verts.Length < need)
        {
            int cap = Mathf.NextPowerOfTwo(need);
            r.verts = new Vector3[cap];
            r.norms = new Vector3[cap];
            r.uvs = new Vector2[cap];
        }
        if (s_arcAt.Length < n)
        {
            int cap = Mathf.NextPowerOfTwo(n);
            s_render = new Vector3[cap];
            s_frameN = new Vector3[cap];
            s_frameB = new Vector3[cap];
            s_frameT = new Vector3[cap];
            s_arcAt = new float[cap];
        }
        if (r.meshRenderer.sharedMaterial != mat) r.meshRenderer.sharedMaterial = mat;

        // Interpolated positions; pinned ends snap to their exact interpolated owners.
        Vector3[] p = s_render;
        if (r.isSealed) for (int i = 0; i < n; i++) p[i] = r.a.RenderFromLocal(r.sealedLocal[i]);
        else for (int i = 0; i < n; i++) p[i] = Vector3.LerpUnclamped(r.start[i], r.x[i], alpha);
        if (r.pinA) p[0] = r.a.RenderPoint;
        if (r.pinB) p[n - 1] = r.bIsPlayer ? PlayerRenderPoint : r.b.RenderPoint;
        if (r.pinB && r.bIsPlayer) CurlToMouth(p, n);

        // Frame seeded from last frame so it doesn't twist.
        Vector3 tangent = SafeDir(p[1] - p[0], Vector3.forward), nrm = r.frameSeeded ? r.frameNormal : playerRopePoint.up;
        Vector3 min = p[0], max = p[0];
        float v = 0f;
        s_runCount = 0;
        AddRun(0, n, Sides, false, false);
        for (int ring = 0; ring < n; ring++)
        {
            Vector3 c = p[ring];
            if (ring > 0) v += Vector3.Distance(p[ring - 1], c);
            tangent = SafeDir(p[Mathf.Min(ring + 1, n - 1)] - p[Mathf.Max(ring - 1, 0)], tangent);
            nrm = Vector3.ProjectOnPlane(nrm, tangent);
            nrm = nrm.sqrMagnitude < 1e-8f ? Perpendicular(tangent) : nrm.normalized;
            Vector3 bin = Vector3.Cross(tangent, nrm);
            s_frameN[ring] = nrm;
            s_frameT[ring] = tangent;
            s_frameB[ring] = bin;
            s_arcAt[ring] = v;
            min = Vector3.Min(min, c);
            max = Vector3.Max(max, c);
            for (int s = 0, bv = ring * Sides; s < Sides; s++)
            {
                Vector3 radial = nrm * s_cos[s] + bin * s_sin[s];
                r.verts[bv + s] = c + radial * Radius;
                r.norms[bv + s] = radial;
                r.uvs[bv + s] = new Vector2(s / (float)Sides, v);
            }
        }
        r.frameNormal = s_frameN[0];
        r.frameSeeded = true;
        if (r.Cauterizing) BuildBlood(r, p, n, v);

        int vi = n * Sides, l = n - 1;
        float sa = r.scale[0], sb = r.scale[1];
        vi = webA ? WriteWeb(r, vi, p[0], p[1], r.a.RenderNormal, sa) // the start cap points back: flipped
                  : WriteDome(r, vi, p[0], -s_frameT[0], s_frameN[0], s_frameB[0], Radius, Radius * sa, Radius * sa, 0f, true);
        vi = webB ? WriteWeb(r, vi, p[l], p[l - 1], r.b.RenderNormal, sb)
                  : WriteDome(r, vi, p[l], s_frameT[l], s_frameN[l], s_frameB[l], Radius, Radius * sb, Radius * sb, v, false);

        bool rebuild = r.meshKey != key;
        if (rebuild) r.mesh.Clear();
        r.mesh.SetVertices(r.verts, 0, vi);
        r.mesh.SetNormals(r.norms, 0, vi);
        r.mesh.SetUVs(0, r.uvs, 0, vi);
        if (rebuild)
        {
            int triCount = BuildTris(r); // (re)allocates r.tris: call first
            r.mesh.SetTriangles(r.tris, 0, triCount, 0, false);
            r.meshKey = key;
        }
        r.mesh.bounds = new Bounds((min + max) * 0.5f, max - min + Vector3.one * (margin * 2f));
        if (r.sleeping) r.meshDirty = false;
    }

    // Half-sphere / dome: a base ring (radius rx0: a cap's matches the tube) and rings toward the pole along 'axis'.
    static int WriteDome(Rope r, int v, Vector3 c, Vector3 axis, Vector3 nrm, Vector3 bin, float rx0, float rx, float ry, float uvV, bool flip)
    {
        AddRun(v, CapRings + 1, Sides, true, flip);
        for (int k = 0; k <= CapRings; k++)
        {
            float th = k / (CapRings + 1f) * Mathf.PI * 0.5f, cr = Mathf.Cos(th), sr = Mathf.Sin(th);
            for (int s = 0; s < Sides; s++, v++)
            {
                Vector3 radial = nrm * s_cos[s] + bin * s_sin[s];
                r.verts[v] = c + radial * ((k == 0 ? rx0 : rx) * cr) + axis * (ry * sr);
                r.norms[v] = (radial * (cr / rx) + axis * (sr / ry)).normalized;
                r.uvs[v] = new Vector2(s / (float)Sides, uvV);
            }
        }
        r.verts[v] = c + axis * ry;
        r.norms[v] = axis;
        r.uvs[v] = new Vector2(0.5f, uvV);
        return v + 1;
    }

    // Web anchor: flattened glue dome plus tapered strands splaying from the rope onto the surface.
    static int WriteWeb(Rope r, int v, Vector3 endP, Vector3 nextP, Vector3 surfaceNormal, float scale)
    {
        float rad = Radius * scale;
        Vector3 N = SafeDir(surfaceNormal, Vector3.up), dirIn = SafeDir(nextP - endP, N), surf = endP - N * rad;
        Vector3 u = Vector3.ProjectOnPlane(dirIn, N);
        u = u.sqrMagnitude < 1e-6f ? Perpendicular(N) : u.normalized;
        Vector3 w = Vector3.Cross(N, u);
        v = WriteDome(r, v, surf, N, u, w, rad * 2.2f, rad * 2.2f, rad * 1.6f, 0f, false);

        Vector3 S = endP + dirIn * Mathf.Min(rad * 4f, Vector3.Distance(nextP, endP) * 0.9f);
        const float step = Mathf.PI * 2f / WebStrands;
        for (int k = 0; k < WebStrands; k++)
        {
            float phi = (k + (Hash01(k) - 0.5f) * 0.5f) * step;
            float spread = WebSpread * scale * (0.75f + 0.5f * Hash01(k + 17));
            Vector3 E = surf + (u * Mathf.Cos(phi) + w * Mathf.Sin(phi)) * spread + N * (rad * 0.15f);
            Vector3 C = Vector3.Lerp(S, E, 0.55f) + N * (rad * 1.2f), sn = Vector3.zero;
            AddRun(v, StrandRings, StrandSides, false, false);
            for (int j = 0; j < StrandRings; j++)
            {
                float t = j / (StrandRings - 1f), it = 1f - t;
                Vector3 pos = S * (it * it) + C * (2f * it * t) + E * (t * t);
                Vector3 tan = SafeDir((C - S) * it + (E - C) * t, N);
                sn = j == 0 ? Perpendicular(tan) : Vector3.ProjectOnPlane(sn, tan);
                sn = sn.sqrMagnitude < 1e-8f ? Perpendicular(tan) : sn.normalized;
                Vector3 sb = Vector3.Cross(tan, sn);
                float sr = Mathf.Lerp(rad * 0.5f, rad * 0.15f, t);
                for (int s = 0; s < StrandSides; s++, v++)
                {
                    float ang = s * (Mathf.PI * 2f / StrandSides);
                    Vector3 radial = sn * Mathf.Cos(ang) + sb * Mathf.Sin(ang);
                    r.verts[v] = pos + radial * sr;
                    r.norms[v] = radial;
                    r.uvs[v] = new Vector2(s / (float)StrandSides, t);
                }
            }
        }
        return v;
    }

    static int BuildTris(Rope r)
    {
        int total = 0;
        for (int i = 0; i < s_runCount; i++) total += ((s_runs[i].rings - 1) * 6 + (s_runs[i].pole ? 3 : 0)) * s_runs[i].sides;
        if (r.tris == null || r.tris.Length < total) r.tris = new int[Mathf.NextPowerOfTwo(total)];
        int t = 0;
        for (int i = 0; i < s_runCount; i++)
        {
            Run u = s_runs[i];
            for (int k = 0, ring = u.start; k < u.rings - 1; k++, ring += u.sides)
                if (u.flip) Strip(r.tris, ref t, ring + u.sides, ring, u.sides); else Strip(r.tris, ref t, ring, ring + u.sides, u.sides);
            if (u.pole) Fan(r.tris, ref t, u.start + u.rings * u.sides, u.start + (u.rings - 1) * u.sides, u.sides, u.flip);
        }
        return t;
    }

    // Quad strip between two rings; ringB lies further along the tube.
    static void Strip(int[] tr, ref int t, int ringA, int ringB, int sides)
    {
        for (int s = 0; s < sides; s++)
        {
            int ns = s + 1 == sides ? 0 : s + 1;
            tr[t++] = ringA + s; tr[t++] = ringA + ns; tr[t++] = ringB + s;
            tr[t++] = ringA + ns; tr[t++] = ringB + ns; tr[t++] = ringB + s;
        }
    }

    // Triangle fan closing a ring to a pole. poleFirst = the pole lies before the ring along the tube.
    static void Fan(int[] tr, ref int t, int pole, int ring, int sides, bool poleFirst)
    {
        for (int s = 0; s < sides; s++)
        {
            int ns = s + 1 == sides ? 0 : s + 1;
            if (poleFirst) { tr[t++] = pole; tr[t++] = ring + ns; tr[t++] = ring + s; }
            else { tr[t++] = ring + s; tr[t++] = ring + ns; tr[t++] = pole; }
        }
    }

    // A ghost rope from PhantomEnd to the player, sagging and breathing, built as a held rope by the same tube builder.
    void DrawPhantom(float alpha)
    {
        Rope src = _active == null && PhantomEnd >= 0 ? Find(PhantomEnd >> 1) : null;
        int end = PhantomEnd & 1;
        if (src == null || (end == 1 && src.bIsPlayer))
        {
            if (_phantom != null && _phantom.go.activeSelf) _phantom.go.SetActive(false);
            return;
        }
        if (_phantom == null)
        {
            _phantom = CreateRope(PhantomSegments);
            _phantom.go.name = "Phantom Rope";
            _phantom.pinB = _phantom.bIsPlayer = true;
        }
        if (!_phantom.go.activeSelf) _phantom.go.SetActive(true);

        int e = end == 1 ? src.n - 1 : 0;
        Vector3 from = src.Pinned(end) ? src.End(end).RenderPoint : Vector3.LerpUnclamped(src.start[e], src.x[e], alpha);
        Vector3 to = PlayerRenderPoint;
        Vector3 sag = -playerRopePoint.up * (Vector3.Distance(from, to) * (0.1f + 0.03f * Mathf.Sin(Time.time * 3f)));
        _phantom.n = PhantomSegments + 1;
        for (int i = 0; i <= PhantomSegments; i++)
        {
            float t = (float)i / PhantomSegments;
            _phantom.x[i] = _phantom.start[i] = Vector3.Lerp(from, to, t) + sag * Mathf.Sin(t * Mathf.PI);
        }
        _phantom.meshDirty = true;
        BuildMesh(_phantom, 1f, phantomMaterial ? phantomMaterial : ropeMaterial);
    }

    // ---------------------------------------------------------------- blood beads
    // The filled stretch is a lattice of beads that don't exist: a see-through proxy (a tube just wider than the beads
    // can reach, a closed puck over each base) on its own renderer, and Custom/RopeBlood ray-traces the beads inside it
    // per pixel from the lattice rules and five per-rope _Bead* vectors. CPU per rope: a tiny proxy mesh + 5 vectors.

    static readonly int BeadPumpId = Shader.PropertyToID("_BeadPump"), BeadShapeId = Shader.PropertyToID("_BeadShape"),
        BeadHeartId = Shader.PropertyToID("_BeadHeart"), BeadLatticeId = Shader.PropertyToID("_BeadLattice"),
        BeadBaseId = Shader.PropertyToID("_BeadBase");
    static readonly List<Vector3> s_bPos = new List<Vector3>(), s_bNrm = new List<Vector3>(); // static-ok: scratch, cleared at the top of BuildBlood
    static readonly List<Vector4> s_bInfo = new List<Vector4>(), s_bAxis = new List<Vector4>(), // static-ok: scratch, cleared at the top of BuildBlood
        s_bDir = new List<Vector4>(), s_bRef = new List<Vector4>();
    static int[] s_bTris = new int[256]; // static-ok: scratch (grown on demand), written up to triCount before use

    // One proxy vertex: position, normal, uv0 info (mode 0 tube / 1 skirt, metres from the source, skirt order, proxy
    // radius), uv1 axis point / base surface point, uv2 along the rope / surface normal, uv3 ring frame reference.
    static void BloodVertex(Vector3 pos, Vector3 nrm, Vector4 info, Vector3 axis, Vector3 dir, Vector3 reference)
    {
        s_bPos.Add(pos); s_bNrm.Add(nrm); s_bInfo.Add(info); s_bAxis.Add(axis); s_bDir.Add(dir); s_bRef.Add(reference);
    }

    void BuildBlood(Rope r, Vector3[] p, int n, float arc)
    {
        if (!r.bloodGo)
        {
            r.bloodGo = new GameObject("Rope Blood");
            r.bloodGo.transform.SetParent(_root, false);
            r.bloodMesh = new Mesh { name = "Rope Blood Proxy", hideFlags = HideFlags.DontSave };
            r.bloodMesh.MarkDynamic();
            r.bloodGo.AddComponent<MeshFilter>().sharedMesh = r.bloodMesh;
            r.bloodRenderer = r.bloodGo.AddComponent<MeshRenderer>();
            r.bloodRenderer.shadowCastingMode = ShadowCastingMode.On;
        }
        if (!bloodMaterial) { r.bloodGo.SetActive(false); return; }
        if (!r.bloodGo.activeSelf) r.bloodGo.SetActive(true);
        if (r.bloodRenderer.sharedMaterial != bloodMaterial) r.bloodRenderer.sharedMaterial = bloodMaterial;

        bool fromA = r.pumpFrom == 0;
        const float shell = Radius * Swell, reach = Swell + PumpBolus + PumpPulse; // reach: widest swell, in radii
        const float perShell = Mathf.PI / BeadStrands * BeadSize, bead = shell * perShell, flareLength = shell * 5f;
        float widest = Radius * reach * (1f + perShell) / Mathf.Cos(Mathf.PI / ProxySides);
        const float ext = bead * 2f * (1f + BaseFlare);
        s_bPos.Clear(); s_bNrm.Clear(); s_bInfo.Clear(); s_bAxis.Clear(); s_bDir.Clear(); s_bRef.Clear();

        // Tube: a ring per rope ring, plus one past each end (the beads run into the bases).
        int rings = n + 2;
        for (int q = 0; q < rings; q++)
        {
            int i = Mathf.Clamp(q - 1, 0, n - 1);
            Vector3 T = s_frameT[i], N = s_frameN[i], B = Vector3.Cross(T, N);
            float at = q == 0 ? -ext : q == rings - 1 ? arc + ext : s_arcAt[i];
            Vector3 c = q == 0 ? p[0] - T * ext : q == rings - 1 ? p[n - 1] + T * ext : p[i];
            float s = fromA ? at : arc - at; // metres from the source base
            float f = Mathf.Clamp01(1f - Mathf.Min(s, arc - s) / flareLength), outer = widest * (1f + BaseFlare * f * f);
            for (int k = 0; k < ProxySides; k++)
            {
                float a = k * Mathf.PI * 2f / ProxySides;
                Vector3 radial = N * Mathf.Cos(a) + B * Mathf.Sin(a);
                BloodVertex(c + radial * outer, radial, new Vector4(0f, s, 0f, outer), c, fromA ? T : -T, N);
            }
        }

        // Skirts: a closed puck round each base (lid as high as its beads stand, a wall, a floor as deep as their
        // undersides: they're traced from low angles and from below too), sized for the tube at its widest.
        const float size = bead * (1f + BaseFlare * 0.8f) * reach / Swell;
        float skirtR = shell * (1f + BaseFlare) * reach / Swell;
        for (int i = 1; i < SkirtRings; i++) skirtR += size * (1f - 0.22f * i) * 1.7f;
        skirtR = (skirtR + size) / Mathf.Cos(Mathf.PI / SkirtSides);
        const float top = size * 1.4f, floor = size; // beads sit 0.35 up: they reach 1.35 above, 0.65 below
        int skirts = 0;
        for (int end = 0; end < 2; end++)
        {
            if (!r.IsBase(end)) continue;
            Vector3 N = SafeDir(r.End(end).RenderNormal, Vector3.up), u = Perpendicular(N), w = Vector3.Cross(N, u);
            Vector3 surface = (end == 0 ? p[0] : p[n - 1]) - N * Radius;
            bool source = (end == 0) == fromA;
            var info = new Vector4(1f, source ? 0f : arc, source ? -1f : 1f, skirtR);
            for (int k = -1; k <= SkirtSides * 2; k++) // lid centre, lid rim, wall foot, floor centre
            {
                float a = k % SkirtSides * Mathf.PI * 2f / SkirtSides;
                Vector3 radial = u * Mathf.Cos(a) + w * Mathf.Sin(a);
                Vector3 pos = k < 0 ? surface + N * top : k < SkirtSides ? surface + N * top + radial * skirtR
                            : k < SkirtSides * 2 ? surface - N * floor + radial * skirtR : surface - N * floor;
                BloodVertex(pos, k < 0 ? N : k < SkirtSides * 2 ? radial : -N, info, surface, N, u);
            }
            skirts++;
        }

        int triCount = (rings - 1) * ProxySides * 6 + skirts * SkirtSides * 12, tt = 0;
        if (s_bTris.Length < triCount) s_bTris = new int[Mathf.NextPowerOfTwo(triCount)];
        for (int q = 0; q < rings - 1; q++) Strip(s_bTris, ref tt, q * ProxySides, (q + 1) * ProxySides, ProxySides);
        for (int sk = 0, v0 = rings * ProxySides; sk < skirts; sk++, v0 += SkirtSides * 2 + 2)
            for (int k = 0; k < SkirtSides; k++)
            {
                int a = v0 + 1 + k, b = v0 + 1 + (k + 1) % SkirtSides; // lid rim
                int fa = a + SkirtSides, fb = b + SkirtSides, bottom = v0 + 1 + SkirtSides * 2; // wall foot, floor centre
                Vector3 up = s_bNrm[v0], outward = s_bNrm[a] + s_bNrm[b];
                ProxyTri(ref tt, v0, a, b, up);
                ProxyTri(ref tt, a, fa, b, outward);
                ProxyTri(ref tt, b, fa, fb, outward);
                ProxyTri(ref tt, bottom, fa, fb, -up);
            }

        Mesh m = r.bloodMesh;
        m.Clear();
        m.SetVertices(s_bPos);
        m.SetNormals(s_bNrm);
        m.SetUVs(0, s_bInfo);
        m.SetUVs(1, s_bAxis);
        m.SetUVs(2, s_bDir);
        m.SetUVs(3, s_bRef);
        m.SetTriangles(s_bTris, 0, triCount, 0, true);

        float front = arc * r.pump / Mathf.Max(r.length, 1e-4f);
        r.bloodProps ??= new MaterialPropertyBlock();
        r.bloodProps.SetVector(BeadPumpId, new Vector4(front, front - PumpFront * 0.5f, PumpBlend,
            r.isSealed ? 1f - Mathf.Clamp01((Time.time - r.sealedAt) / SettleTime) : 1f));
        r.bloodProps.SetVector(BeadShapeId, new Vector4(Radius, Swell, PumpFront, PumpBolus));
        r.bloodProps.SetVector(BeadHeartId, new Vector4(PumpPulse, PumpSpacing, PumpSpeed, BeatGlow));
        r.bloodProps.SetVector(BeadLatticeId, new Vector4(BeadStrands, perShell, arc, r.id));
        r.bloodProps.SetVector(BeadBaseId, new Vector4(BaseFlare, flareLength, SkirtRings, floor));
        r.bloodRenderer.SetPropertyBlock(r.bloodProps);
    }

    // One proxy triangle, wound to face 'facing' (Unity's front faces: cross(b - a, c - a) toward the viewer).
    static void ProxyTri(ref int tt, int a, int b, int c, Vector3 facing)
    {
        bool flip = Vector3.Dot(Vector3.Cross(s_bPos[b] - s_bPos[a], s_bPos[c] - s_bPos[a]), facing) < 0f;
        s_bTris[tt++] = a; s_bTris[tt++] = flip ? c : b; s_bTris[tt++] = flip ? b : c;
    }

    // ---------------------------------------------------------------- helpers

    static float Hash01(int k)
    {
        float h = Mathf.Sin(k * 12.9898f + 78.233f) * 43758.5453f;
        return h - Mathf.Floor(h);
    }

    static Vector3 SafeDir(Vector3 v, Vector3 fallback)
    {
        float sq = v.sqrMagnitude;
        return sq > 1e-12f ? v / Mathf.Sqrt(sq) : fallback;
    }

    static Vector3 Perpendicular(Vector3 v) => Vector3.Cross(v, Mathf.Abs(v.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
}
