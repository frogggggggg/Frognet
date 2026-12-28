using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using Random = UnityEngine.Random;

/// <summary>
/// The body's defence: viral activity on cells raises their CellSignal (+ alarm motes); loud cells call antibodies in,
/// which patrol and stick to viruses. Ticks and draws every antibody. Creates itself on play when the scene has cells.
/// Shared queries: <see cref="Near"/> (organisms, hashed once a frame), <see cref="CellsAt"/> (cell spheres, 10 Hz).
/// Cost: signals at 10 Hz O(organisms + cells); per antibody tick O(bucket), draw O(1) into one buffer.
/// </summary>
[DefaultExecutionOrder(1300)] // LateUpdate after SimulationTickerLate (1100) and UniversalCamera (1200): stuck antibodies ride this frame's pose
public class ImmuneSystem : MonoBehaviour
{
    const float IdleRate = 0.5f, WalkRate = 1.5f, FocusRate = 8f; // signal/s from a virus on a cell: still, moving, drilling
    public const float HalfLife = 15f;     // s for a quiet cell's signal to halve
    public const float CallThreshold = 4f; // quieter cells call nothing
    public const float CellMargin = 1.5f;  // distance antibodies keep from cells
    public const float AntibodySize = 1.1f;
    const float WrongGeneBurst = 40f, LandSignal = 2f /* at 10 m/s */, LysisSignal = 30f;
    const int AmbientCount = 24, MaxAntibodies = 90;
    const float ReinforceRate = 0.004f; // antibodies/s per unit of signal, per loud cell
    const float ArriveDistance = 45f;   // called in from this far out
    const float LodDistance = 30f, DrawDistance = 400f, TickDistance = 40f;

    readonly List<Antibody> _antibodies = new List<Antibody>();
    /// <summary>Every live antibody (may hold destroyed ones until the next Update).</summary>
    public static IReadOnlyList<Antibody> Antibodies => s_instance ? s_instance._antibodies : Array.Empty<Antibody>();
    /// <summary>Cells over CallThreshold, refreshed at 10 Hz (patrol, pull, calling, reinforcements walk this).</summary>
    public static readonly List<CellSignal> Loud = new List<CellSignal>();

    struct Instance { public Vector4 positionScale, rotation, wiggle; } // Custom/Antibody's _Antibodies
    readonly LodBatch<Instance> _batch = new LodBatch<Instance>();
    readonly Dictionary<CellSignal, float> _owed = new Dictionary<CellSignal, float>();
    Mesh _nearMesh, _farMesh;
    Material _material;
    float _nextActivity, _lastActivity;
    [NonSerialized] bool _initialSpawned;
    static readonly int AntibodiesId = Shader.PropertyToID("_Antibodies");

    static ImmuneSystem s_instance;
    static readonly SpatialHash<Organism> s_organisms = new SpatialHash<Organism>(16f);
    static readonly SpatialHash<Vector4> s_cells = new SpatialHash<Vector4>(24f); // (centre, radius)
    static int s_organismFrame = -1;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        s_instance = null;
        Loud.Clear();
        s_organisms.Clear();
        s_cells.Clear();
        s_organismFrame = -1;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (!FindAnyObjectByType<ImmuneSystem>(FindObjectsInactive.Include) && FindAnyObjectByType<Surface>())
            new GameObject("Immune System").AddComponent<ImmuneSystem>();
    }

    // ---------------- queries ----------------

    /// <summary>Organisms (enabled: not ones being swallowed) within 'radius' of 'at', into 'into'.</summary>
    public static void Near(Vector3 at, float radius, List<Organism> into)
    {
        if (s_organismFrame != Time.frameCount)
        {
            s_organismFrame = Time.frameCount;
            s_organisms.Clear();
            foreach (Organism o in Organism.All) s_organisms.Add(o, o.transform.position);
        }
        s_organisms.Query(at, radius, into);
        float r2 = radius * radius;
        int n = 0;
        for (int i = 0; i < into.Count; i++) // not foreach: writing into[n] while enumerating throws
        {
            Organism o = into[i];
            if (o && o.isActiveAndEnabled && (o.transform.position - at).sqrMagnitude <= r2) into[n++] = o;
        }
        into.RemoveRange(n, into.Count - n);
    }

    /// <summary>Cell spheres (centre, radius) whose bounds + CellMargin may hold 'p'.</summary>
    public static List<Vector4> CellsAt(Vector3 p) => s_cells.At(p);

    /// <summary>Simulation LOD (antibodies, white cells): true when item 'i' at 'pos' skips this frame's tick. Every
    /// frame within 'tickDistance' of the camera, then every 2..4 frames further out (x2 off screen), staggered by
    /// 'i'; the caller hands the skipped time back as dt (capped). 'seen': on screen.</summary>
    public static bool SkipTick(Vector3 pos, float size, float tickDistance, int i, out bool seen)
    {
        int every = Mathf.Clamp(1 + (int)((pos - SimulationTicker.CameraPosition).magnitude / tickDistance), 1, 4);
        seen = SimulationTicker.OnScreen(pos, size);
        if (!seen) every *= 2;
        return (Time.frameCount + i) % every != 0;
    }

    // ---------------- noise ----------------

    /// <summary>A gene injected into a body at 'at' (world, on its surface): takes effect if it works on that kind
    /// of body (GeneEffects), else sets off the cell's alarm there. True if it took.</summary>
    public static bool Deliver(Transform body, Genome.Gene gene, Vector3 at, Vector3 normal)
    {
        if (!body || gene == null) return false;
        bool took = GeneEffects.WorksOn(gene, body);
        // A world change (WorldEvents): a client asks the host (the verdict shown now is its own reading, the same rule).
        var e = new NetWorldEvent
        {
            kind = (byte)WorldEvents.Kind.Gene, uid = WorldEvents.UidOf(body), point = at, normal = normal, a = gene.delay,
            i = (int)gene.effect | ((int)gene.targets << 8), color = gene.color, text = gene.code + "|" + gene.name,
        };
        if (!WorldEvents.Applying && NetSession.Active && !NetSession.IsHost && e.uid != 0)
        {
            Surface s = body.GetComponentInChildren<Surface>();
            if (s) s.AddImpact(at, 18f);
        }
        if (WorldEvents.Intercept(e)) return took;
        CellInterior cell = CellInterior.For(body);
        if (cell) cell.Receive(gene, took); // the nucleus view shows it inside
        if (took) GeneEffects.Apply(gene, body, at, normal);
        else Alarm(body, at, normal, WrongGeneBurst);
        return took;
    }

    /// <summary>Activity on a cell at 'at' (world, on its surface): raises its signal and the vessel's alert, spurts
    /// the cell's glow. No-op off cells and on ones you own.</summary>
    public static void Alarm(Transform cell, Vector3 at, Vector3 normal, float signal)
    {
        ImmuneSystem s = s_instance;
        if (!s || !s.isActiveAndEnabled || signal <= 0f) return;
        CellSignal c = CellSignal.For(cell);
        if (!c || c.Converted) return;
        c.Raise(signal, at);
        Vessel.Alert(at, signal);
    }

    /// <summary>A virus touched down on 'cell' at 'speed' (the LandAlarm effect).</summary>
    public static void Landed(Transform cell, Vector3 at, Vector3 normal, float speed) =>
        Alarm(cell, at, normal, LandSignal * Mathf.Clamp(speed / 10f, 0.3f, 2f));

    /// <summary>A gene burst 'cell' from 'at' (GeneEffects: KILL).</summary>
    public static void Lysed(Transform cell, Vector3 at, Vector3 normal) => Alarm(cell, at, normal, LysisSignal);

    /// <summary>Antibodies stuck on 'o' are destroyed with it (a white blood cell swallowing it).</summary>
    public static void EatStuck(Organism o)
    {
        if (!s_instance || !o) return;
        foreach (Antibody a in s_instance._antibodies)
            if (a && a.Current == Antibody.State.Stuck && a.Prey == o) Destroy(a.gameObject);
    }

    // ---------------- lifecycle ----------------

    // A script reload keeps the antibodies (children) but not this list or the GPU buffers (remade lazily).
    void OnEnable()
    {
        s_instance = this;
        if (_antibodies.Count == 0) GetComponentsInChildren(_antibodies);
        // Multiplayer: only the host makes antibodies (NetIds.Authority); a client's copies of the host's are made here.
        NetIds.Factory(AntibodyKind, (at, rotation) =>
        {
            if (!s_instance) return null;
            Antibody a = s_instance.Spawn(at);
            a.transform.rotation = rotation;
            return a.GetComponent<NetObject>();
        });
    }

    void OnDisable()
    {
        _batch.Release();
    }

    void OnDestroy()
    {
        if (_nearMesh) Destroy(_nearMesh);
        if (_farMesh) Destroy(_farMesh);
        if (_material) Destroy(_material);
    }

    void Start()
    {
        foreach (Surface s in FindObjectsByType<Surface>(FindObjectsSortMode.None)) CellSignal.For(s.transform);
        EnsureInitialSpawn();
    }

    public static void NotifyWorldPrimed()
    {
        if (s_instance) s_instance.EnsureInitialSpawn();
    }

    public void EnsureInitialSpawn()
    {
        if (_initialSpawned || !isActiveAndEnabled) return;
        if (!NetIds.Authority || NetSession.WillJoin || NetSession.WaitingForWorld) return;
        if (WorldStreamer.Instance && WorldStreamer.Instance.Priming) return;
        _initialSpawned = true;
        for (int i = 0; i < AmbientCount; i++) Spawn(AmbientPoint());
    }

    [Serializable]
    public class Save { public List<Antibody.Saved> antibodies = new List<Antibody.Saved>(); }

    /// <summary>Every antibody as it is (in list order: SaveRef "a:i" counts in it). Null without an immune system.</summary>
    public static Save Capture()
    {
        if (!s_instance) return null;
        s_instance._antibodies.RemoveAll(a => !a);
        var save = new Save();
        foreach (Antibody a in s_instance._antibodies) save.antibodies.Add(a.Capture());
        return save;
    }

    /// <summary>Replaces every antibody with the saved ones, in the same order (call once the creatures are back).
    /// Cell signals come back with their cells (CellSignal is an IWorldState).</summary>
    public static void Restore(Save save)
    {
        ImmuneSystem s = s_instance;
        if (!s || save == null) return;
        foreach (Antibody a in s._antibodies)
        {
            if (!a) continue;
            a.gameObject.SetActive(false); // lets go of its slot now, before the new ones claim theirs
            Destroy(a.gameObject);
        }
        s._antibodies.Clear();
        s._owed.Clear();
        foreach (Antibody.Saved saved in save.antibodies)
            if (saved != null) s.Spawn(saved.position).Restore(saved);
    }

    void Update()
    {
        if (!_initialSpawned) EnsureInitialSpawn();
        float now = Time.time;
        if (now >= _nextActivity) // signals, ten times a second
        {
            float step = _lastActivity > 0f ? now - _lastActivity : 0.1f;
            _lastActivity = now;
            _nextActivity = now + 0.1f;
            Activity(step);
            foreach (CellSignal c in CellSignal.All) { c.Decay(step); c.ShowGlow(); }
            RefreshCells();
            Reinforce(step);
        }
        _antibodies.RemoveAll(a => !a);
        for (int i = 0; i < _antibodies.Count; i++) // stuck ones every frame (a cheap check the virus is still there)
        {
            Antibody a = _antibodies[i];
            if (NetIds.Mirrored(a)) continue; // a client showing the host's: NetMirror poses it
            if (a.Current != Antibody.State.Stuck && SkipTick(a.transform.position, AntibodySize, TickDistance, i, out bool seen))
            {
                if (seen) a.Carry(now); // moves every frame on screen; only thinking is LOD'd
                continue;
            }
            float dt = Mathf.Min(now - a.LastTick, 0.25f);
            a.LastTick = now;
            a.Tick(dt, now);
        }
    }

    // After every creature has moved this frame: stuck antibodies ride them, then draw.
    void LateUpdate()
    {
        float dt = Time.deltaTime;
        _antibodies.RemoveAll(a => !a); // some die after Update (eaten with their virus)
        AntibodyHold.UpdateAll(dt);
        foreach (Antibody a in _antibodies)
            if (a.Current == Antibody.State.Stuck)
            {
                if (NetIds.Mirrored(a)) a.FollowMirrored(dt);
                else a.Follow(dt);
            }
        Draw();
    }

    // Viruses on cells raise their signal (the cell shows it: CellSignal's glow).
    void Activity(float dt)
    {
        foreach (Organism o in Organism.All)
        {
            if (!o.OnSurface) continue;
            CellSignal c = CellSignal.For(o.Surface);
            if (!c || c.Converted) continue;
            bool focus = o.InState(o.grounded.focus), moving = o.Move.sqrMagnitude > 0.01f;
            float raised = (focus ? FocusRate : moving ? WalkRate : IdleRate) * dt;
            Vector3 at = o.transform.position - o.up * o.grounded.surface.nav.hoverHeight;
            c.Raise(raised, at);
            Vessel.Alert(at, raised);
        }
        // Other players on the host's cells are heard as walking (their machines don't run an immune system of their own).
        if (!NetSession.IsHost) return;
        foreach (RemoteAvatar r in RemotePlayers.Avatars())
        {
            if (!r.OnSurface || !r.Surface) continue;
            CellSignal c = CellSignal.For(r.Surface);
            if (!c || c.Converted) continue;
            Vector3 at = r.transform.position - r.SurfaceNormal * 0.5f;
            c.Raise(WalkRate * dt, at);
            Vessel.Alert(at, WalkRate * dt);
        }
    }

    // Cell spheres into the hash and the loud list. Asking every cell's renderer per antibody tick was 0.37 ms a frame.
    static void RefreshCells()
    {
        s_cells.Clear();
        Loud.Clear();
        foreach (CellSignal c in CellSignal.All)
        {
            Vector3 centre = c.Centre(out float r);
            s_cells.Add(new Vector4(centre.x, centre.y, centre.z, r), centre, r + CellMargin);
            if (c.Signal >= CallThreshold) Loud.Add(c);
        }
    }

    // Loud cells call antibodies in from afar.
    void Reinforce(float dt)
    {
        if (!NetIds.Authority) return; // a client: the host calls them in
        foreach (CellSignal c in Loud)
        {
            if (!c || _antibodies.Count >= MaxAntibodies) continue;
            _owed.TryGetValue(c, out float owed);
            for (owed += c.Signal * ReinforceRate * dt; owed >= 1f && _antibodies.Count < MaxAntibodies; owed -= 1f)
            {
                Vector3 centre = c.Centre(out float r);
                Spawn(centre + Random.onUnitSphere * (r + ArriveDistance));
            }
            _owed[c] = owed;
        }
    }

    // Somewhere among the cells, outside all of them.
    Vector3 AmbientPoint()
    {
        if (CellSignal.All.Count == 0) return transform.position + Random.insideUnitSphere * 30f;
        Bounds area = default;
        for (int i = 0; i < CellSignal.All.Count; i++)
        {
            var b = new Bounds(CellSignal.All[i].Centre(out float r), Vector3.one * (r * 2f));
            if (i == 0) area = b; else area.Encapsulate(b);
        }
        area.Expand(20f);
        Vector3 p = area.center;
        for (int tries = 0; tries < 20; tries++)
        {
            p = new Vector3(Random.Range(area.min.x, area.max.x), Random.Range(area.min.y, area.max.y), Random.Range(area.min.z, area.max.z));
            bool inside = false;
            foreach (CellSignal c in CellSignal.All) // start only: not worth the hash (its boxes are tighter than this test)
            {
                Vector3 centre = c.Centre(out float r);
                if ((p - centre).sqrMagnitude < (r + CellMargin) * (r + CellMargin) * 2f) { inside = true; break; }
            }
            if (!inside) break;
        }
        return p;
    }

    /// <summary>An antibody school's member that reached 'prey' (Swarm) peels off as a real antibody at its pose, chasing
    /// it (then sticks as any other). False at the cap (MaxAntibodies): it stays in its school.</summary>
    public static bool Recruit(Vector3 at, Vector3 velocity, Organism prey)
    {
        if (!s_instance || s_instance._antibodies.Count >= MaxAntibodies || !NetIds.Authority) return false;
        Antibody a = s_instance.Spawn(at);
        if (velocity.sqrMagnitude > 1e-4f) a.transform.rotation = Quaternion.LookRotation(velocity);
        a.Recruited(velocity, prey);
        return true;
    }

    const string AntibodyKind = "Antibody"; // its NetObject kind (multiplayer)

    Antibody Spawn(Vector3 at)
    {
        var go = new GameObject("Antibody");
        go.transform.SetPositionAndRotation(at, Random.rotation);
        go.transform.localScale = Vector3.one * AntibodySize;
        go.transform.SetParent(transform, true);
        Meshes();
        // Drawn by Draw; the renderer (never drawn) is only there for Selectable's box.
        go.AddComponent<MeshFilter>().sharedMesh = _farMesh;
        var r = go.AddComponent<MeshRenderer>();
        r.forceRenderingOff = true;
        r.shadowCastingMode = ShadowCastingMode.Off;
        Selectable.Add(go, Selectable.Category.Target, "Antibody", CommandBoard.Jobs.Attack | CommandBoard.Jobs.MoveTo);
        var a = go.AddComponent<Antibody>();
        go.AddComponent<NetObject>().kind = AntibodyKind;
        a.LastTick = Time.time;
        _antibodies.Add(a);
        return a;
    }

    void Meshes()
    {
        if (!_nearMesh) _nearMesh = AntibodyMesh.Build(1f);
        if (!_farMesh) _farMesh = AntibodyMesh.Build(0.35f);
    }

    // Near: beaded mesh, far: coarse; culled against the view and DrawDistance.
    void Draw()
    {
        if (_antibodies.Count == 0) return;
        if (!_material)
        {
            Shader shader = Shader.Find("Custom/Antibody");
            if (!shader) return;
            _material = new Material(shader) { name = "Antibody", hideFlags = HideFlags.DontSave };
        }
        Meshes();
        Vector3 cam = SimulationTicker.CameraPosition;
        _batch.Clear();
        foreach (Antibody a in _antibodies)
        {
            Transform t = a.transform;
            Vector3 pos = t.position;
            float scale = t.lossyScale.x, d2 = (pos - cam).sqrMagnitude;
            if (d2 > DrawDistance * DrawDistance || !SimulationTicker.OnScreen(pos, scale)) continue;
            Quaternion q = t.rotation;
            _batch.Add(new Instance { positionScale = new Vector4(pos.x, pos.y, pos.z, scale), rotation = new Vector4(q.x, q.y, q.z, q.w), wiggle = a.Wiggle },
                       d2 < LodDistance * LodDistance, pos, scale);
        }
        if (!_batch.Upload()) return;
        _batch.Draw(_material, _nearMesh, 0, AntibodiesId, ShadowCastingMode.Off);
        _batch.Draw(_material, _farMesh, 1, AntibodiesId, ShadowCastingMode.Off);
    }
}

/// <summary>
/// Instances split into a near and a far LOD in one GraphicsBuffer (near first), one RenderMeshPrimitives per LOD
/// (the shader reads buffer[_InstanceOffset + instanceID]). Arrays grow to a power of two; no per-frame garbage.
/// </summary>
public sealed class LodBatch<T> where T : struct
{
    static readonly int OffsetId = Shader.PropertyToID("_InstanceOffset");
    T[] _near = new T[16], _far = new T[16];
    Bounds _bounds;
    public int Near { get; private set; }
    public int Far { get; private set; }
    public GraphicsBuffer Buffer { get; private set; }
    /// <summary>Per-LOD property blocks: set extra per-LOD values on them before Draw.</summary>
    // Made on first use: a MaterialPropertyBlock can't be built in a MonoBehaviour's field initializers (which run again
    // on a script reload), and this batch is one.
    MaterialPropertyBlock[] _props;
    public MaterialPropertyBlock[] Props => _props ??= new[] { new MaterialPropertyBlock(), new MaterialPropertyBlock() };

    public void Clear() => Near = Far = 0;

    /// <summary>One instance into the near or far LOD; 'extent' = its half size, for the draw's bounds.</summary>
    public void Add(in T instance, bool near, Vector3 pos, float extent)
    {
        if (Near + Far >= _near.Length) { Array.Resize(ref _near, _near.Length * 2); Array.Resize(ref _far, _far.Length * 2); }
        if (near) _near[Near++] = instance; else _far[Far++] = instance;
        var b = new Bounds(pos, Vector3.one * (extent * 2f));
        if (Near + Far == 1) _bounds = b; else _bounds.Encapsulate(b);
    }

    /// <summary>Uploads this frame's instances. False when there are none.</summary>
    public bool Upload()
    {
        if (Near + Far == 0) return false;
        if (Buffer == null || !Buffer.IsValid() || Buffer.count < _near.Length)
        {
            Buffer?.Release();
            Buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _near.Length, Marshal.SizeOf<T>());
        }
        Buffer.SetData(_near, 0, 0, Near);
        Buffer.SetData(_far, 0, Near, Far);
        return true;
    }

    /// <summary>Draws LOD 'lod' (0 near, 1 far) with 'mesh', the buffer bound as 'bufferId'.</summary>
    public void Draw(Material mat, Mesh mesh, int lod, int bufferId, ShadowCastingMode shadows)
    {
        int count = lod == 0 ? Near : Far;
        if (count == 0) return;
        MaterialPropertyBlock props = Props[lod];
        props.SetBuffer(bufferId, Buffer);
        props.SetInt(OffsetId, lod == 0 ? 0 : Near);
        var rp = new RenderParams(mat) { worldBounds = _bounds, shadowCastingMode = shadows, receiveShadows = true, matProps = props };
        Graphics.RenderMeshPrimitives(rp, mesh, 0, count);
    }

    public void Release()
    {
        Buffer?.Release();
        Buffer = null;
    }
}

/// <summary>
/// Spatial hash: items in cubic buckets (pooled lists, no garbage once warm). An item added with a radius sits in
/// every bucket it overlaps: query those at a point (<see cref="At"/>); points can be queried round a radius.
/// </summary>
public sealed class SpatialHash<T>
{
    static readonly List<T> None = new List<T>(); // static-ok: always empty
    readonly float _size;
    readonly Dictionary<Vector3Int, List<T>> _buckets = new Dictionary<Vector3Int, List<T>>();
    readonly Stack<List<T>> _pool = new Stack<List<T>>();

    public SpatialHash(float size) => _size = size;
    Vector3Int Key(Vector3 p) => Vector3Int.FloorToInt(p / _size);

    public void Clear()
    {
        foreach (List<T> l in _buckets.Values) { l.Clear(); _pool.Push(l); }
        _buckets.Clear();
    }

    public void Add(T item, Vector3 at, float radius = 0f)
    {
        Vector3Int lo = Key(at - Vector3.one * radius), hi = Key(at + Vector3.one * radius);
        for (int x = lo.x; x <= hi.x; x++)
        for (int y = lo.y; y <= hi.y; y++)
        for (int z = lo.z; z <= hi.z; z++)
        {
            var k = new Vector3Int(x, y, z);
            if (!_buckets.TryGetValue(k, out List<T> l)) _buckets[k] = l = _pool.Count > 0 ? _pool.Pop() : new List<T>();
            l.Add(item);
        }
    }

    /// <summary>The bucket holding 'p' (don't modify it).</summary>
    public List<T> At(Vector3 p) => _buckets.TryGetValue(Key(p), out List<T> l) ? l : None;

    /// <summary>Everything in the buckets overlapping the box round 'at' (callers check the real distance).</summary>
    public void Query(Vector3 at, float radius, List<T> into)
    {
        into.Clear();
        Vector3Int lo = Key(at - Vector3.one * radius), hi = Key(at + Vector3.one * radius);
        for (int x = lo.x; x <= hi.x; x++)
        for (int y = lo.y; y <= hi.y; y++)
        for (int z = lo.z; z <= hi.z; z++)
            if (_buckets.TryGetValue(new Vector3Int(x, y, z), out List<T> l)) into.AddRange(l);
    }
}
