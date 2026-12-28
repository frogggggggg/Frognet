using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Every white blood cell (placed by the WorldStreamer): ticks them in one loop (idle far / off-screen ones every few frames; hunting
/// and swallowing ones every frame, so anything standing on them rides smoothly), draws them in one instanced call per
/// LOD from one buffer. Also gripping (<see cref="Grip"/> / <see cref="Release"/>: the catch stays a live, seized body)
/// and swallowing (<see cref="Capture"/> / <see cref="Hold"/> / <see cref="Finish"/>), with events for sound / UI.
/// With none in the scene, the prefab (ViralBuildAssets) is added on play.
/// </summary>
public class WhiteBloodCells : MonoBehaviour
{
    [Tooltip("Custom/WhiteBloodCell material (reads the instance buffer). Edit it live.")]
    public Material material;
    [Tooltip("WhiteBloodCellBake.compute (else ViralBuildAssets'); without it near cells are shaped in every pass.")]
    public ComputeShader bake;

    // Values from the WhiteBloodCells prefab.
    const float RespawnDelay = 1.5f; // a swallowed player is back where it started after this
    const float LodDistance = 70f, DrawDistance = 700f, TickDistance = 60f;

    /// <summary>A cell started hunting something.</summary>
    public static event Action<WhiteBloodCell, Organism> Noticed;
    /// <summary>A cell's mouth caught something and is pulling it in (it may still tear free).</summary>
    public static event Action<WhiteBloodCell, Organism> Engulfing;
    /// <summary>A gripping cell gulped (every gulpInterval while it reels its catch in).</summary>
    public static event Action<WhiteBloodCell, Organism> Gulped;
    /// <summary>The catch tore itself out of the mouth.</summary>
    public static event Action<WhiteBloodCell, Organism> TornFree;
    /// <summary>The catch reached the body and starts merging in; the float is how fast it came in (m/s).</summary>
    public static event Action<WhiteBloodCell, Organism, float> Merging;
    /// <summary>Swallowed for good (an AI virus is destroyed right after; the player respawns).</summary>
    public static event Action<WhiteBloodCell, Organism> Absorbed;
    /// <summary>A swallowed player is back, at its start.</summary>
    public static event Action<Organism> Respawned;

    static readonly List<WhiteBloodCell> s_cells = new List<WhiteBloodCell>();
    public static IReadOnlyList<WhiteBloodCell> All => s_cells;
    static WhiteBloodCells s_instance;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        Noticed = Engulfing = Gulped = TornFree = Absorbed = null;
        Merging = null;
        Respawned = null;
        s_cells.Clear();
        s_instance = null;
    }

    public static void RaiseNoticed(WhiteBloodCell by, Organism o) => Noticed?.Invoke(by, o);
    public static void RaiseGulped(WhiteBloodCell by, Organism o) => Gulped?.Invoke(by, o);
    public static void RaiseTornFree(WhiteBloodCell by, Organism o) => TornFree?.Invoke(by, o);
    public static void RaiseMerging(WhiteBloodCell by, Organism o, float speed) => Merging?.Invoke(by, o, speed);

    // Every cell in one buffer (near first), one instanced draw per LOD. Instance = 10 float4s (WhiteBloodCell.hlsl).
    public struct Instance { public Vector4 positionRadius, rotation, reach, motion, state, sway, extra, merge, side, burst; }
    readonly LodBatch<Instance> _batch = new LodBatch<Instance>();
    Mesh _nearMesh, _farMesh;
    ShrinkWrap _wrap;
    GraphicsBuffer _baked, _directions; // near shapes baked this frame; the near mesh's vertex directions
    int _nearVerts, _rowLength;
    const int BakedStride = 64; // WhiteBloodCellBake.compute Baked: 4 float4s
    // The shape's own settings, copied from the material to the bake each frame (compute can't read materials).
    static readonly int[] ShapeIds = Array.ConvertAll(new[]
    {
        "_Lumps", "_LumpScale", "_Wobble", "_Flow", "_Lobes", "_Spikes", "_SpikeScale", "_SpikeWidth", "_SpikeSharpness",
        "_SpikeFlow", "_Pull", "_Flare", "_Lag", "_Peristalsis", "_Cup", "_Lip", "_Tendrils", "_TendrilLength", "_Speed",
    }, Shader.PropertyToID);
    static readonly int BakedId = Shader.PropertyToID("_Baked"), BakedOutId = Shader.PropertyToID("_BakedOut"),
                        UseBakedId = Shader.PropertyToID("_UseBaked"), BakedStrideId = Shader.PropertyToID("_BakedStride"),
                        DirectionsId = Shader.PropertyToID("_Directions"), TimeId = Shader.PropertyToID("_WbcTime"),
                        VertexCountId = Shader.PropertyToID("_VertexCount"), RowLengthId = Shader.PropertyToID("_RowLength"),
                        RowsId = Shader.PropertyToID("_Rows"), CountId = Shader.PropertyToID("_Count"),
                        CellsId = Shader.PropertyToID("_Cells"), DetailId = Shader.PropertyToID("_LodDetail"),
                        WrapMapsId = Shader.PropertyToID("_WrapMaps");

    // ---------------- lifecycle ----------------

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (FindAnyObjectByType<WhiteBloodCells>(FindObjectsInactive.Include) || !FindAnyObjectByType<Surface>()) return;
        ViralBuildAssets assets = ViralBuildAssets.Instance;
        if (!assets || !ViralBuildAssets.Spawn<WhiteBloodCells>(assets.whiteBloodCells, "White Blood Cells"))
            Debug.LogWarning("WhiteBloodCells: no prefab in Resources/ViralBuildAssets, so there are no white cells.");
    }

    public static void Register(WhiteBloodCell c)
    {
        if (!s_cells.Contains(c)) s_cells.Add(c);
        c.LastTick = Time.time;
    }

    public static void Unregister(WhiteBloodCell c) => s_cells.Remove(c);

    // The captives and grips are serialized lists, so a script reload keeps them; holds and the camera's stand-in pin
    // are statics elsewhere, put back here.
    void OnEnable()
    {
        if (!s_instance) s_instance = this;
        if (s_instance != this) return;
        foreach (Captive c in _captives) if (c.organism && c.pin) UniversalCamera.StandIn(c.organism.transform, c.pin);
        foreach (Grab g in _gripped) if (g.organism) g.organism.Hold(Intent.Seized);
    }

    void OnDisable()
    {
        _batch.Release();
        _wrap?.Dispose();
        _wrap = null;
        _baked?.Release();
        _baked = null;
        _directions?.Release();
        _directions = null;
    }

    void OnDestroy()
    {
        if (s_instance == this) s_instance = null;
        if (_nearMesh) Destroy(_nearMesh);
        if (_farMesh) Destroy(_farMesh);
    }

    IEnumerator Start()
    {
        if (s_instance != this) yield break;
        yield return null; // after every Start, so the scene's cells and players are placed
        foreach (VirusMovement v in FindObjectsByType<VirusMovement>(FindObjectsSortMode.None))
            if (v.TryGetComponent(out Organism o)) _spawns.Add(new SpawnPoint { organism = o, at = o.transform.position });
    }

    /// <summary>A white cell made by something else (WorldStreamer): its hidden renderer gets the material, whose
    /// ripple settings Surface and RippleField read.</summary>
    public static void Prepare(WhiteBloodCell c)
    {
        if (c && s_instance && c.TryGetComponent(out MeshRenderer mr)) mr.sharedMaterial = s_instance.material;
    }

    /// <summary>The white cells' material (what a burst one's blobs look like, CellBurst; FarField's stand-ins).</summary>
    public static Material Look => s_instance ? s_instance.material : null;

    void Update()
    {
        if (s_instance != this) return;
        float now = Time.time;
        for (int i = s_cells.Count - 1; i >= 0; i--) // simulation LOD for idle cells; busy ones every frame
        {
            WhiteBloodCell c = s_cells[i];
            if (!c) { s_cells.RemoveAt(i); continue; }
            if (NetIds.Mirrored(c)) { c.Shown(Time.deltaTime); continue; } // a client: the host simulates it
            bool busy = c.Current == WhiteBloodCell.State.Hunt || c.Current == WhiteBloodCell.State.Grip || c.Current == WhiteBloodCell.State.Engulf;
            if (!busy && ImmuneSystem.SkipTick(c.transform.position, c.Radius * 2f, TickDistance, i, out bool seen))
            {
                if (seen) c.Carry(now); // moves every frame on screen; only thinking is LOD'd
                continue;
            }
            float dt = Mathf.Min(now - c.LastTick, 0.25f);
            c.LastTick = now;
            if (dt > 0f) c.Tick(dt, now);
        }
        Respawns(now);
        Draw();
    }

    // Grips pull in the physics step, so the pull is the same whatever the frame rate.
    void FixedUpdate()
    {
        if (s_instance != this || _gripped.Count == 0) return;
        foreach (Grab g in _gripped) if (g.by) g.by.Pull();
    }

    // ---------------- drawing ----------------

    void Draw()
    {
        if (s_cells.Count == 0 || !material) return;
        if (!_nearMesh || _directions == null || !_directions.IsValid()) // a script reload keeps the mesh, drops the buffer
        {
            if (_nearMesh) Destroy(_nearMesh);
            _nearMesh = WhiteBloodCellMesh.Build(1f, out Vector3[] dirs, out _rowLength);
            _nearVerts = dirs.Length;
            _directions?.Release();
            _directions = new GraphicsBuffer(GraphicsBuffer.Target.Structured, dirs.Length, 16);
            _directions.SetData(Array.ConvertAll(dirs, d => (Vector4)d));
        }
        if (!_farMesh) _farMesh = WhiteBloodCellMesh.Build(0.25f, out _, out _);
        _wrap ??= new ShrinkWrap(Shader.Find("Hidden/ShrinkWrapCapture"));
        _wrap.Begin();
        Vector3 cam = SimulationTicker.CameraPosition;
        float lod2 = LodDistance * LodDistance;
        _batch.Clear();
        foreach (WhiteBloodCell c in s_cells)
        {
            Vector3 pos = c.transform.position;
            float reach = c.Radius * (2.5f + c.Stretch), d2 = (pos - cam).sqrMagnitude; // arm, lips and wisps included
            if (d2 > DrawDistance * DrawDistance || !SimulationTicker.OnScreen(pos, reach)) continue;
            // A catch in its mouth: capture its real shape (measured from the mouth's centre) for the lips to wrap round.
            int wrapSlot = (c.Current == WhiteBloodCell.State.Grip || c.Current == WhiteBloodCell.State.Engulf) && c.Prey
                ? _wrap.Capture(c.Prey.transform, c.Spot, Mathf.Max(c.PreySize * 3f, 1f)) : -1;
            // Spikes and ruffles fade out toward LodDistance, so the switch to the plain far mesh doesn't pop.
            float fade = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(lod2 * 0.5f, lod2, d2));
            _batch.Add(c.Instance(fade, wrapSlot), d2 < lod2, pos, reach);
        }
        _wrap.Submit();
        if (!_batch.Upload()) return;
        bool baked = Bake();
        for (int lod = 0; lod < 2; lod++)
        {
            MaterialPropertyBlock props = _batch.Props[lod];
            props.SetFloat(DetailId, 1f - lod);
            props.SetTexture(WrapMapsId, _wrap.Maps);
            props.SetBuffer(BakedId, _baked); // far: unread, but bound
            props.SetInt(BakedStrideId, _nearVerts);
            props.SetFloat(UseBakedId, baked && lod == 0 ? 1f : 0f);
            _batch.Draw(material, lod == 0 ? _nearMesh : _farMesh, lod, CellsId, ShadowCastingMode.On);
        }
    }

    // Near cells' shapes, once a frame, for every pass to read: one Shape per vertex, then normals from the mesh grid
    // (else each pass, incl. every shadow cascade, rebuilt it three times per vertex).
    bool Bake()
    {
        int near = _batch.Near, size = Mathf.NextPowerOfTwo(Mathf.Max(near, 1)) * _nearVerts;
        if (_baked == null || !_baked.IsValid() || _baked.count < size)
        {
            _baked?.Release();
            _baked = new GraphicsBuffer(GraphicsBuffer.Target.Structured, size, BakedStride);
        }
        if (!bake && ViralBuildAssets.Instance) bake = ViralBuildAssets.Instance.whiteBloodCellBake;
        ComputeShader cs = bake;
        if (!cs || near == 0 || !SystemInfo.supportsComputeShaders) return false;
        int shape = cs.FindKernel("Bake"), normals = cs.FindKernel("Normals");
        if (!cs.IsSupported(shape) || !cs.IsSupported(normals)) return false; // didn't compile: shape per pass instead
        foreach (int id in ShapeIds) cs.SetFloat(id, material.GetFloat(id));
        cs.SetFloat(DetailId, 1f);
        cs.SetFloat(TimeId, Time.time); // = the draw shader's _Time.y in play mode
        cs.SetInt(VertexCountId, _nearVerts);
        cs.SetInt(RowLengthId, _rowLength);
        cs.SetInt(RowsId, _nearVerts / _rowLength);
        cs.SetInt(CountId, near);
        cs.SetBuffer(shape, CellsId, _batch.Buffer);
        cs.SetBuffer(shape, DirectionsId, _directions);
        cs.SetBuffer(shape, BakedOutId, _baked);
        cs.SetTexture(shape, WrapMapsId, _wrap.Maps);
        cs.SetBuffer(normals, BakedOutId, _baked);
        int groups = (_nearVerts + 63) / 64;
        cs.Dispatch(shape, groups, near, 1);
        cs.Dispatch(normals, groups, near, 1);
        return true;
    }

    // ---------------- gripping and swallowing ----------------

    [Serializable]
    class Captive
    {
        public Organism organism;
        public Rigidbody body;
        public Vector3 scale;
        public RigidbodyInterpolation interpolation;
        public bool player;
        public Transform parent, pivot; // merging: squashed through a pivot aligned with the way it sinks in
        public Transform pin;           // what a camera following it follows instead: never deeper than where it met the surface
        public float surface;           // its distance from the cell's centre when it met the surface
        public float respawnAt;         // swallowed player: when it's back (0: not yet swallowed)
        public WhiteBloodCell by;       // its captor
        public bool shown;              // a client showing the host's capture (the host runs it, this follows)
        public List<Behaviour> off = new List<Behaviour>();
        public List<Collider> colliders = new List<Collider>();
    }

    [Serializable] struct Grab { public Organism organism; public WhiteBloodCell by; }
    [Serializable] struct SpawnPoint { public Organism organism; public Vector3 at; }

    // Serialized: a script reload keeps them (a handful at most: linear lookups).
    [SerializeField, HideInInspector] List<Captive> _captives = new List<Captive>();
    [SerializeField, HideInInspector] List<Grab> _gripped = new List<Grab>();
    [SerializeField, HideInInspector] List<SpawnPoint> _spawns = new List<SpawnPoint>(); // where each player started

    static Captive CaptiveOf(Organism o)
    {
        if (s_instance && o) foreach (Captive c in s_instance._captives) if (c.organism == o) return c;
        return null;
    }

    static int GripIndex(Organism o)
    {
        if (s_instance && o) for (int i = 0; i < s_instance._gripped.Count; i++) if (s_instance._gripped[i].organism == o) return i;
        return -1;
    }

    public static bool Gripped(Organism o) => GripIndex(o) >= 0;
    /// <summary>Being swallowed (or swallowed, waiting to respawn).</summary>
    public static bool Captured(Organism o) => CaptiveOf(o) != null;

    /// <summary>'by' has hold of 'o': it's torn off what it stood on and seized (can't land), but stays a live
    /// body that 'by' pulls in. False if something already holds or is swallowing it.</summary>
    public static bool Grip(WhiteBloodCell by, Organism o)
    {
        if (!s_instance || !o || !o.Rb || Captured(o) || Gripped(o)) return false;
        if (!NetIds.Authority && o.Driven) return false; // a session player: the host's cells grab it (its state comes here)
        s_instance._gripped.Add(new Grab { organism = o, by = by });
        o.Hold(Intent.Seized);
        if (o.OnSurface) o.grounded.surface.Detach((by.Spot - o.transform.position).normalized * 2f); // plucked off
        Engulfing?.Invoke(by, o);
        return true;
    }

    /// <summary>Let go of a gripped creature (torn free, or handed on to be swallowed).</summary>
    public static void Release(Organism o)
    {
        if (!o) return;
        int i = GripIndex(o);
        if (i >= 0) s_instance._gripped.RemoveAt(i);
        o.Hold(Intent.Seized, 0f);
        o.ClearRestraint();
    }

    /// <summary>Lets go of 'o' at once, however far it's been swallowed, and puts it back in play at 'at' (loading a
    /// save). Call before its captor is destroyed: a captor switched off mid-swallow finishes the job.</summary>
    public static void Free(Organism o, Vector3 at)
    {
        if (!o) return;
        if (Gripped(o)) Release(o);
        Captive c = CaptiveOf(o);
        if (c == null) return;
        s_instance._captives.Remove(c); // a pending respawn sees it's gone and does nothing
        Unpivot(c);
        Unpin(c);
        PutBack(c, at);
    }

    /// <summary>Takes 'o' out of play to be swallowed by 'by'. False if it's already being swallowed.</summary>
    public static bool Capture(WhiteBloodCell by, Organism o)
    {
        if (!s_instance || !o || Captured(o)) return false;
        if (!NetIds.Authority && o.Driven) return false;
        Release(o);
        // A player: the local one, or any session player (on the host another player's has no VirusMovement: taken for
        // an AI virus it was destroyed, a networked player gone).
        bool player = o.GetComponent<VirusMovement>() || o.GetComponent<NetPlayer>();
        var c = new Captive { organism = o, body = o.Rb, scale = o.transform.localScale, player = player, parent = o.transform.parent, by = by };
        if (o.OnSurface) o.grounded.surface.Detach(Vector3.zero); // else it'd pop back onto its cell on respawn
        ImmuneSystem.EatStuck(o); // antibodies on it go down with it

        // Its simulation: the organism (and so its brain), legs, AI.
        c.off.Add(o);
        c.off.AddRange(o.GetComponents<VirusAI>());
        c.off.AddRange(o.GetComponentsInChildren<SpiderLegWalker>());
        foreach (Behaviour b in c.off) b.enabled = false;
        foreach (Collider col in o.GetComponentsInChildren<Collider>())
            if (col.enabled) { col.enabled = false; c.colliders.Add(col); }
        if (c.body)
        {
            c.interpolation = c.body.interpolation;
            if (!c.body.isKinematic) c.body.linearVelocity = c.body.angularVelocity = Vector3.zero;
            c.body.isKinematic = true;
            c.body.interpolation = RigidbodyInterpolation.None; // carried by its transform now
        }

        // The camera stops where it met the surface instead of sinking in after it (and clipping into the cell).
        c.surface = Vector3.Distance(o.transform.position, by.transform.position);
        c.pin = new GameObject(o.name + " (camera pin)").transform;
        c.pin.SetPositionAndRotation(o.transform.position, o.transform.rotation);
        c.pin.SetParent(by.transform, true);
        UniversalCamera.StandIn(o.transform, c.pin);
        s_instance._captives.Add(c);
        return true;
    }

    /// <summary>Swallows an organism that was pulled past an open vessel-wall breach into the dark abyss. AI is
    /// destroyed (and forgotten if streamed); players shrink into the throat while the camera stays pinned near the rim
    /// until respawning safely inside the lumen.</summary>
    public static bool SwallowIntoAbyss(Organism o, Vector3 throatPoint, Vector3 inwardNormal)
    {
        if (!o || Captured(o)) return false;
        if (!NetIds.Authority && o.Driven) return false;
        Release(o);
        bool player = o.GetComponent<VirusMovement>() || o.GetComponent<NetPlayer>();
        if (o.OnSurface) o.grounded.surface.Detach(Vector3.zero);
        ImmuneSystem.EatStuck(o);
        if (o.TryGetComponent(out VirusMovement vm) && vm.rope) vm.rope.ReleaseHeld();

        if (!player)
        {
            if (o.TryGetComponent(out WorldEntity we) && we.uid != 0)
            {
                WorldEvents.Share(new NetWorldEvent { kind = (byte)WorldEvents.Kind.Abyss, uid = we.uid, point = throatPoint });
                if (WorldStreamer.Instance) WorldStreamer.Instance.Forget(we.uid);
            }
            WhiteBloodCell.Forget(o);
            o.gameObject.SetActive(false);
            Destroy(o.gameObject);
            return true;
        }
        if (!s_instance) return false;

        var c = new Captive { organism = o, body = o.Rb, scale = o.transform.localScale, player = true, parent = o.transform.parent, by = null };
        c.off.Add(o);
        c.off.AddRange(o.GetComponents<VirusAI>());
        c.off.AddRange(o.GetComponentsInChildren<SpiderLegWalker>());
        foreach (Behaviour b in c.off) b.enabled = false;
        foreach (Collider col in o.GetComponentsInChildren<Collider>())
            if (col.enabled) { col.enabled = false; c.colliders.Add(col); }
        if (c.body)
        {
            c.interpolation = c.body.interpolation;
            if (!c.body.isKinematic) c.body.linearVelocity = c.body.angularVelocity = Vector3.zero;
            c.body.isKinematic = true;
            c.body.interpolation = RigidbodyInterpolation.None;
        }
        o.transform.position = throatPoint;
        o.transform.localScale = c.scale * 0.02f;
        Vector3 n = inwardNormal.sqrMagnitude > 1e-4f ? inwardNormal.normalized : Vector3.up;
        c.pin = PlayObjects.Make(o.name + " (abyss pin)", HideFlags.DontSave).transform;
        c.pin.SetPositionAndRotation(throatPoint + n * 75f, o.transform.rotation);
        UniversalCamera.StandIn(o.transform, c.pin);
        c.respawnAt = Time.time + RespawnDelay;
        s_instance._captives.Add(c);
        return true;
    }

    /// <summary>The cell swallowing 'o' (null if none).</summary>
    public static WhiteBloodCell CaptorOf(Organism o) => CaptiveOf(o)?.by;

    /// <summary>A client: the host says 'o' (a session player) is being swallowed by 'by' (its synced state). Shown
    /// here: out of play (its organism, legs, colliders off; posed by the host's state), the camera held at the cell's
    /// surface; <see cref="ShowFreed"/> when the host lets it go (respawned).</summary>
    public static void ShowCaptured(Organism o, WhiteBloodCell by)
    {
        if (!s_instance || !o || Captured(o)) return;
        var c = new Captive { organism = o, body = o.Rb, scale = o.transform.localScale, player = true, parent = o.transform.parent, by = by, shown = true };
        c.off.Add(o);
        c.off.AddRange(o.GetComponentsInChildren<SpiderLegWalker>());
        foreach (Behaviour b in c.off) b.enabled = false;
        foreach (Collider col in o.GetComponentsInChildren<Collider>())
            if (col.enabled) { col.enabled = false; c.colliders.Add(col); }
        if (c.body) { c.interpolation = c.body.interpolation; c.body.isKinematic = true; }
        if (by)
        {
            c.surface = Vector3.Distance(o.transform.position, by.transform.position);
            c.pin = PlayObjects.Make(o.name + " (camera pin)", HideFlags.DontSave).transform;
            c.pin.SetPositionAndRotation(o.transform.position, o.transform.rotation);
            c.pin.SetParent(by.transform, true);
            UniversalCamera.StandIn(o.transform, c.pin);
        }
        else
        {
            c.pin = PlayObjects.Make(o.name + " (abyss pin)", HideFlags.DontSave).transform;
            c.pin.SetPositionAndRotation(o.transform.position, o.transform.rotation);
            UniversalCamera.StandIn(o.transform, c.pin);
        }
        s_instance._captives.Add(c);
        Engulfing?.Invoke(by, o);
    }

    /// <summary>A client: the host let 'o' go (respawned): back in play where the host's state has it.</summary>
    public static void ShowFreed(Organism o)
    {
        Captive c = CaptiveOf(o);
        if (c == null || !c.shown) return;
        s_instance._captives.Remove(c);
        Unpin(c);
        PutBack(c, o.transform.position);
    }

    /// <summary>Carries a captive: world position, scale relative to its own, squashed to 'height' along 'axis'
    /// (volume kept). The squash goes through a pivot it's parented to while held, aligned with the axis it first had,
    /// so its own mesh flattens whatever way it's turned.</summary>
    public static void Hold(Organism o, Vector3 position, float scale, Vector3 axis, float height)
    {
        Captive c = CaptiveOf(o);
        if (c == null) return;
        if (!c.pivot)
        {
            c.parent = o.transform.parent;
            c.pivot = new GameObject(o.name + " (merging)").transform;
            c.pivot.SetPositionAndRotation(o.transform.position, Quaternion.FromToRotation(Vector3.up, axis));
            o.transform.SetParent(c.pivot, true);
            o.transform.localPosition = Vector3.zero;
            o.transform.localScale = c.scale;
        }
        height = Mathf.Max(height, 0.05f);
        float wide = 1f / Mathf.Sqrt(height);
        c.pivot.position = position;
        c.pivot.localScale = new Vector3(wide, height, wide) * scale;

        // The pin follows it round the cell and back out, but never deeper than the surface.
        if (c.pin && c.pin.parent)
        {
            Vector3 centre = c.pin.parent.position, d = position - centre;
            float r = d.magnitude;
            if (r > 1e-4f) c.pin.position = centre + d * (Mathf.Max(r, c.surface) / r);
        }
    }

    /// <summary>Swallowed: an AI virus is destroyed, the player respawns after RespawnDelay.</summary>
    public static void Finish(WhiteBloodCell by, Organism o)
    {
        Captive c = CaptiveOf(o);
        if (c == null) return;
        Absorbed?.Invoke(by, o);
        Unpivot(c);
        if (c.player)
        {
            // Rides inside the cell until it respawns: left in the world, the cell crawled off and it poked out.
            o.transform.SetParent(by.transform, true);
            c.respawnAt = Time.time + RespawnDelay;
            return;
        }
        Unpin(c);
        s_instance._captives.Remove(c);
        WhiteBloodCell.Forget(o);
        Destroy(o.gameObject);
    }

    static void Unpin(Captive c)
    {
        if (c.organism) UniversalCamera.StandIn(c.organism.transform, null);
        if (c.pin) Destroy(c.pin.gameObject);
        c.pin = null;
    }

    // Back out of the pivot (the captive stays where it is, small, under the cell's surface).
    static void Unpivot(Captive c)
    {
        if (!c.pivot) return;
        if (c.organism)
        {
            c.organism.transform.SetParent(c.parent, true);
            c.organism.transform.localScale = c.scale * 0.3f;
        }
        Destroy(c.pivot.gameObject);
        c.pivot = null;
    }

    // Swallowed players whose time is up come back where they started (a time, not a coroutine: survives a reload).
    void Respawns(float now)
    {
        for (int i = _captives.Count - 1; i >= 0; i--)
        {
            Captive c = _captives[i];
            if (c.respawnAt <= 0f || now < c.respawnAt) continue;
            _captives.RemoveAt(i);
            Unpin(c);
            int s = _spawns.FindIndex(p => p.organism == c.organism);
            // A session player has none of its own: where the scene's player started (clamped safely inside the lumen).
            Vector3 at = s >= 0 ? _spawns[s].at : _spawns.Count > 0 ? _spawns[0].at : transform.position;
            Vessel vessel = Vessel.Active;
            if (vessel)
            {
                Vessel.Tube t = vessel.ToTube(at);
                float maxR = Mathf.Max(10f, vessel.RadiusAt(t.S) - vessel.InnerMargin);
                if (t.r > maxR) at = vessel.FromTube(t.phi, Mathf.Min(maxR, vessel.radius * 0.45f), t.theta);
            }
            PutBack(c, at);
        }
    }

    // Back in play at 'at', as it was before it was caught.
    static void PutBack(Captive c, Vector3 at)
    {
        Organism o = c.organism;
        if (!o) return;
        o.transform.SetParent(c.parent, true);
        o.transform.position = at;
        o.transform.localScale = c.scale;
        if (c.body)
        {
            c.body.position = at;
            c.body.isKinematic = false;
            c.body.interpolation = c.interpolation;
            c.body.linearVelocity = c.body.angularVelocity = Vector3.zero;
        }
        foreach (Collider col in c.colliders) if (col) col.enabled = true;
        foreach (Behaviour b in c.off) if (b) b.enabled = true;
        o.Halt();
        Respawned?.Invoke(o);
    }
}

/// <summary>
/// The white cells' mesh: a unit sphere of directions in the *reach frame* (+Z = the spot), only the sampling (the
/// shader shapes it all): latitude rings round +Z, packed inside the cap that becomes the pseudopod. Built once per
/// detail level, shared.
/// </summary>
public static class WhiteBloodCellMesh
{
    /// <summary>Half-angle (radians) of the cap that stretches into the pseudopod. Keep equal to CAP_ANGLE in
    /// WhiteBloodCell.shader.</summary>
    public const float CapAngle = 0.7f;
    /// <summary>Share of the cap (from the tip) that rounds the tip (mouth, wrap). Keep equal to TIP_SPLIT in
    /// WhiteBloodCell.hlsl.</summary>
    const float TipSplit = 0.3f;

    /// <summary>detail 1: near mesh (~15.6k vertices, dense enough for the spikes to come to points); 0.25: ~1k.
    /// 'directions' = its vertices (unit directions), row by row, 'rowLength' per row (the seam column repeated): what
    /// WhiteBloodCellBake.compute walks.</summary>
    public static Mesh Build(float detail, out Vector3[] directions, out int rowLength)
    {
        int capRings = Mathf.Max(6, Mathf.RoundToInt(56 * detail)), bodyRings = Mathf.Max(8, Mathf.RoundToInt(64 * detail));
        int segments = Mathf.Max(12, Mathf.RoundToInt(128 * detail / 4f) * 4), rings = capRings + bodyRings; // ring 0 the tip pole
        var vertices = new List<Vector3>((rings + 1) * (segments + 1));
        for (int i = 0; i <= rings; i++)
        {
            // Half the cap's rings in the tip, the rest along the arm (the tip carries the most shape; evenly spaced
            // it had 30% of them and the wrap stretched over a few rings).
            float f = (float)i / capRings;
            float theta = i <= capRings
                ? CapAngle * (f < 0.5f ? TipSplit * f / 0.5f : TipSplit + (1f - TipSplit) * (f - 0.5f) / 0.5f)
                : CapAngle + (Mathf.PI - CapAngle) * (i - capRings) / bodyRings;
            float st = Mathf.Sin(theta), ct = Mathf.Cos(theta);
            for (int j = 0; j <= segments; j++)
            {
                float phi = 2f * Mathf.PI * j / segments - Mathf.PI; // -pi..pi, like atan2 in the shader
                vertices.Add(new Vector3(st * Mathf.Cos(phi), st * Mathf.Sin(phi), ct));
            }
        }
        var triangles = new List<int>(rings * segments * 6);
        int row = segments + 1;
        // Wound so Cross(b - a, c - a) faces out (Unity's front face), whichever way the rings run.
        void Triangle(int a, int b, int c)
        {
            Vector3 pa = vertices[a];
            bool outward = Vector3.Dot(Vector3.Cross(vertices[b] - pa, vertices[c] - pa), pa + vertices[b] + vertices[c]) >= 0f;
            triangles.Add(a); triangles.Add(outward ? b : c); triangles.Add(outward ? c : b);
        }
        for (int i = 0; i < rings; i++)
            for (int j = 0; j < segments; j++)
            {
                int a = i * row + j, b = a + 1, c = a + row, d = c + 1;
                if (i > 0) Triangle(a, b, c); // the pole rows are fans
                if (i < rings - 1) Triangle(b, d, c);
            }
        directions = vertices.ToArray();
        rowLength = row;
        var mesh = new Mesh { name = $"White Blood Cell ({detail:0.##})", hideFlags = HideFlags.DontSave };
        mesh.indexFormat = vertices.Count > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16;
        mesh.SetVertices(vertices);
        mesh.SetNormals(vertices);
        mesh.SetTriangles(triangles, 0);
        mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 8f); // the shader stretches it far past the unit sphere
        mesh.UploadMeshData(true);
        return mesh;
    }
}
