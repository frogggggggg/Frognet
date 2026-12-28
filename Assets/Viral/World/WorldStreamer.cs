using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Unity.Collections;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Jobs;
using Debug = UnityEngine.Debug;
using Random = UnityEngine.Random;

/// <summary>
/// Streams the world round the player in the Vessel's drifting cells (sectors): loaded within LoadDistance, unloaded
/// past UnloadDistance. A sector's contents are generated once (first load, or the far field reaching it) from (seed,
/// sector) by <see cref="layers"/> in order. Every streamed object carries a <see cref="WorldEntity"/> and belongs to
/// the sector it's *in*: the sweep stashes any in an unloaded sector into its record and destroys it; loading spawns
/// records back, turned to where they drifted (<see cref="Advance"/>). Destroyed by the game = gone for good.
/// Cost: a scan every ScanInterval; the sweep SweepPerFrame objects a frame; generating + spawning SpawnBudgetMs a
/// frame (at least one step), nearest first; a placement try = a grid query of nearby records + one CheckSphere.
/// </summary>
[DefaultExecutionOrder(-30)] // before ResourceField (-20) steps chunks
public class WorldStreamer : MonoBehaviour, ISerializationCallbackReceiver
{
    public enum Sizing { Multiplier, Metres }
    /// <summary>What a layer is, for the Vessel's regions (how much of it a stretch of the loop has).</summary>
    public enum Role { Other, Cells, Resources, Immune }

    [Serializable] public class Pick { public GameObject prefab; [Min(0f)] public float weight = 1f; }

    /// <summary>One kind of thing to generate: a new kind = a new layer (data), its state an IWorldState.</summary>
    [Serializable]
    public class Layer
    {
        public string name = "Layer";
        public Role role;
        public List<Pick> prefabs = new List<Pick>();
        [Tooltip("Per sector (min, max), a fraction rounds up by chance; x region density.")]
        public Vector2 perSector = new Vector2(2f, 6f);
        [Range(0f, 1f), Tooltip("1 = none in voids, 0 = the same everywhere.")]
        public float followDensity = 1f;
        [Tooltip("Multiplier: Size x the prefab's scale. Metres: Size is the scale. Chunks use their own range.")]
        public Sizing sizing = Sizing.Multiplier;
        public Vector2 size = new Vector2(0.5f, 2.5f);
        [Min(1f), Tooltip("Above 1, small ones are commoner.")]
        public float sizeSkew = 1.8f;
        public bool randomRotation = true;
        [Tooltip("Rigidbody mass x size cubed.")]
        public bool massWithSize = true;
        [Min(0f), Tooltip("Least gap to anything else (m).")]
        public float spacing = 5f;
        [Tooltip("Later layers can place things just off these (cells).")]
        public bool anchor;
        [Range(0f, 1f), Tooltip("Share placed hovering off an earlier layer's anchor (same sector), anchorHeight up.")]
        public float nearAnchors;
        public Vector2 anchorHeight = new Vector2(3f, 16f);
    }

    public List<Layer> layers = new List<Layer>();
    /// <summary>The seed when set (Perf's benchmark runs: the same world every run); else random per play.</summary>
    public static int ForcedSeed;

    // Changing SectorSize changes sector ids: old saves would misfile their records.
    // The live bubble: everything inside is a full object (physics, renderer, scripts), outside a far-field stand-in that
    // matches it and swaps instantly. 240 m (was 350) keeps ~1/3 as many live objects: physics, culling, submission and
    // per-object scripts all scale with it. Per player in multiplayer: the simulated bubble round each player.
    const float SectorSize = 200f, LoadDistance = 240f, UnloadDistance = 320f, ScanInterval = 0.25f;
    // Fully dissolved FadeMargin inside LoadDistance (a sector loads when its nearest point comes within it), over
    // FadeLength, or CrossFadeLength while the far field draws stand-ins (then a swap: 120 m dithered ~90% of objects).
    const float FadeLength = 120f, CrossFadeLength = 0.5f, FadeMargin = 15f, FadeEnd = LoadDistance - FadeMargin;
    // Drawn in full only this near (with the far field on): past it a live object keeps its simulation but its renderers
    // are off and the far field draws its stand-in (same look, instanced), so per-renderer culling / submission is paid
    // only for the nearest. Decoupled from LoadDistance: the simulated bubble and the drawn one are separate settings.
    // Only objects the far field can stand in for are hidden (FarField.CanStandIn): ones with no far look (hand-placed,
    // spawned outside the streamer) would vanish. Stand-ins draw only for Camera.main: a second camera sees gaps.
    // OFF (2000) since 2026-11-14: the user saw things vanish and reappear while moving; verified only in still shots.
    // Back to 120 once it's checked in motion (it was worth ~25 fps).
    const float RenderDistance = 2000f, RenderOn = RenderDistance + 10f, RenderOff = RenderDistance + 20f;
    const int RenderChecksPerFrame = 256;
    int _renderCursor;
    float SwapEnd => FarOn ? Mathf.Min(RenderDistance, FadeEnd) : FadeEnd;
    const float RegionSectors = 3f, VoidBelow = 0.2f, HomeDensity = 0.8f; // region noise: patches and voids
    const float SpawnBudgetMs = 1f, RescanInterval = 2f;
    const int SweepPerFrame = 128, MaxUnloadsPerFrame = 24, FarBandsPerFrame = 2, PlacementTries = 24;

    // ---------------- records ----------------

    [Serializable]
    public class EntityRecord
    {
        public string key;
        public int seed;
        public long uid; // WorldEntity.uid once spawned (0: never was): what SaveRef names it by
        public Vector3 position;
        public Quaternion rotation = Quaternion.identity;
        public Vector3 scale = Vector3.one, velocity, spin; // velocity relative to the blood
        public float mass;
        public List<string> stateKeys, states; // IWorldState type names + states
        // Vessel clock and frame angle when posed: drift while stored = band rate x time minus the frame's turn.
        public double time, frame;
        [NonSerialized] internal Template template;
    }

    [Serializable]
    public class SectorRecord
    {
        public long id;
        // touched: loaded once or stored into. Untouched (only seen in the far field) = pristine: dropped out of range,
        // not saved (regenerated from the seed), so memory and saves are bounded by where you've been.
        public bool generated, touched;
        public List<EntityRecord> entities = new List<EntityRecord>();
    }

    [Serializable]
    public class WorldSave
    {
        public int seed;
        public Vector3 home;
        public Vessel.Save vessel;
        public long nextUid;
        public List<SectorRecord> sectors = new List<SectorRecord>();
    }

    // ---------------- statics: the live list ----------------

    static WorldStreamer s_instance;
    static readonly List<WorldEntity> s_live = new List<WorldEntity>();
    static readonly Dictionary<long, WorldEntity> s_byUid = new Dictionary<long, WorldEntity>();
    static long s_nextUid = 1;
    /// <summary>Uids from here up are generated ones (GeneratedUid); the counter stays below.</summary>
    public const long GeneratedUids = 1L << 62;
    /// <summary>More places to stream round besides the player (the host: every remote player: NetSession).</summary>
    public static readonly List<Vector3> ExtraFocus = new List<Vector3>(); // static-ok: cleared in ResetStatics and by NetSession

    /// <summary>A generated object's uid: from its sector, layer and slot in that sector's generation, so it's the same
    /// on every machine that generates it (network events and the host's bodies find it by this).</summary>
    public static long GeneratedUid(long sector, int layer, int slot)
    {
        ulong h = (ulong)sector * 0x9E3779B97F4A7C15UL ^ ((ulong)layer << 40) ^ ((ulong)slot * 0xBF58476D1CE4E5B9UL);
        h ^= h >> 31; h *= 0x94D049BB133111EBUL; h ^= h >> 29;
        return GeneratedUids | (long)(h & (ulong)(GeneratedUids - 1));
    }
    // The live list's transforms and far looks, index for index, for jobs (FarField's PoseJob). Made with the first
    // live object, disposed with the last; every removal goes through RemoveLive.
    static TransformAccessArray s_liveTransforms;
    static NativeList<int> s_liveLooks;

    public static WorldStreamer Instance => s_instance;
    /// <summary>A streamer runs the world: the one-shot spawners (ResourceField, WhiteBloodCells) leave it alone.</summary>
    public static bool Active => s_instance && s_instance.enabled;
    /// <summary>Where streamed objects live (identity transform at the origin).</summary>
    public static Transform Root => s_instance ? s_instance._root : null;
    public static IReadOnlyList<WorldEntity> Live => s_live;
    internal static TransformAccessArray LiveTransforms => s_liveTransforms;
    internal static NativeList<int> LiveLooks => s_liveLooks;
    /// <summary>The live streamed object with this uid (SaveRef), or null.</summary>
    public static WorldEntity Find(long uid) => s_byUid.TryGetValue(uid, out WorldEntity e) && e ? e : null;

    /// <summary>Where uid is here: 1 live (its position), 2 a stored record (its position when posed), 3 a record waiting
    /// to spawn, 0 unknown (never generated here, or gone). O(records): for diagnostics (NetAudit), not per frame.</summary>
    public int Locate(long uid, out Vector3 at)
    {
        at = default;
        WorldEntity e = Find(uid);
        if (e) { at = e.T.position; return 1; }
        foreach (Pending p in _pending)
            if (p.list != null) foreach (EntityRecord r in p.list) if (r != null && r.uid == uid) { at = r.position; return 3; }
        foreach (SectorRecord sector in _records.Values)
            foreach (EntityRecord r in sector.entities) if (r != null && r.uid == uid) { at = r.position; return 2; }
        return 0;
    }

    /// <summary>A stored (not live) object is gone for good (an event about something this machine hasn't loaded: a
    /// burst cell, a drained chunk): its record is dropped. O(records). True if one was.</summary>
    public bool Forget(long uid)
    {
        foreach (SectorRecord sector in _records.Values)
        {
            int i = sector.entities.FindIndex(r => r != null && r.uid == uid);
            if (i < 0) continue;
            sector.entities.RemoveAt(i);
            sector.touched = true;
            return true;
        }
        foreach (Pending p in _pending)
            if (p.list != null)
            {
                int i = p.list.FindIndex(r => r != null && r.uid == uid);
                if (i >= p.next) { p.list.RemoveAt(i); return true; }
            }
        return false;
    }

    /// <summary>A client: the host mentioned uid near this player but it isn't live here (a formula thing drifting at its
    /// own depth's rate leaves its sector: the host has it live where this machine never loads it). Spawned now from
    /// its record, stored or waiting, wherever it's filed; the host's state poses it next. Null if this machine hasn't
    /// that record (its sector not generated here). O(records): only for uids the host mentions that aren't live.</summary>
    public WorldEntity Summon(long uid)
    {
        WorldEntity live = Find(uid);
        if (live) return live;
        foreach (Pending p in _pending)
        {
            if (p.list == null) continue;
            int i = p.list.FindIndex(r => r != null && r.uid == uid);
            if (i < p.next) continue;
            EntityRecord r = p.list[i];
            p.list.RemoveAt(i);
            Spawn(r);
            Recycle(r);
            return Find(uid);
        }
        foreach (SectorRecord sector in _records.Values)
        {
            int i = sector.entities.FindIndex(r => r != null && r.uid == uid);
            if (i < 0) continue;
            EntityRecord r = sector.entities[i];
            sector.entities.RemoveAt(i);
            sector.touched = true;
            if (_farSet.Contains(sector.id)) _far.Changed(sector.id, false); // its stand-in goes
            Spawn(r);
            Recycle(r);
            return Find(uid);
        }
        return null;
    }

    /// <summary>A client: a live thing the host doesn't have here (it has it elsewhere, or not at all) is filed back into
    /// the record of the sector it's in and removed; Summon brings it back when the host mentions it.</summary>
    public void Park(WorldEntity e)
    {
        if (!e) return;
        SectorRecord into = Record(KeyOf(e.T.position));
        into.entities.Add(Stamp(e.CaptureInto(NewRecord())));
        into.touched = true;
        Remove(e);
    }

    // ForcedSeed too: Perf sets it in its AfterSceneLoad bootstrap, which runs after this.
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        ExtraFocus.Clear();
        ForcedSeed = 0;
        s_instance = null;
        s_live.Clear();
        s_byUid.Clear();
        s_nextUid = 1;
        if (s_liveTransforms.isCreated) s_liveTransforms.Dispose();
        if (s_liveLooks.IsCreated) s_liveLooks.Dispose();
        s_liveTransforms = default;
        s_liveLooks = default;
    }

    static bool Tracked(WorldEntity e) => e.index >= 0 && e.index < s_live.Count && s_live[e.index] == e;

    internal static void Track(WorldEntity e)
    {
        if (Tracked(e)) return;
        if (!s_liveTransforms.isCreated)
        {
            s_liveTransforms = new TransformAccessArray(256);
            s_liveLooks = new NativeList<int>(256, Allocator.Persistent);
        }
        e.index = s_live.Count;
        s_live.Add(e);
        if (e.uid != 0) s_byUid[e.uid] = e;
        if (e.uid < GeneratedUids) s_nextUid = Math.Max(s_nextUid, e.uid + 1); // a script reload reset the counter
        s_liveTransforms.Add(e.T);
        s_liveLooks.Add(e.farLook);
    }

    internal static void Untrack(WorldEntity e)
    {
        if (e.uid != 0 && s_byUid.TryGetValue(e.uid, out WorldEntity known) && known == e) s_byUid.Remove(e.uid);
        if (Tracked(e)) RemoveLive(e.index);
        e.index = -1;
    }

    // Swap-back removal, mirrored in the native arrays.
    static void RemoveLive(int i)
    {
        int last = s_live.Count - 1;
        WorldEntity moved = s_live[last];
        s_live[i] = moved;
        if (moved) moved.index = i;
        s_live.RemoveAt(last);
        if (!s_liveTransforms.isCreated) return;
        s_liveTransforms.RemoveAtSwapBack(i);
        s_liveLooks.RemoveAtSwapBack(i);
        if (s_live.Count > 0) return;
        s_liveTransforms.Dispose();
        s_liveLooks.Dispose();
    }

    // A game scene (it has the player) with no streamer gets the one in Resources/ViralBuildAssets.
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (FindAnyObjectByType<WorldStreamer>(FindObjectsInactive.Include) || !VirusMovement.Local) return;
        ViralBuildAssets assets = ViralBuildAssets.Instance;
        if (assets) ViralBuildAssets.Spawn<WorldStreamer>(assets.worldStreamer, "World Streamer");
    }

    // ---------------- runtime state ----------------

    // A catalog prefab, keyed by name (records and saves name prefabs).
    internal sealed class Template
    {
        public GameObject prefab;
        public string key;
        public ResourceChunk chunk; // sized by its own range
        public bool whiteCell;
        public SchoolSpawn school;  // a whole school of agents (its kind is catalogued too: members stream back by its name)
        public float unitRadius, mass; // bounding radius at scale 1; the prefab's Rigidbody mass (0 none)
        public int farLook;            // index in FarPrefabs
    }

    // A loaded sector's records waiting to spawn (list[next..]); list null: not generated yet.
    sealed class Pending { public long key; public List<EntityRecord> list; public int next; public float distance; }

    readonly Dictionary<string, Template> _catalog = new Dictionary<string, Template>();
    readonly List<GameObject> _farPrefabs = new List<GameObject>();
    Template[][] _picks; // per layer, per Pick (null: skipped)
    readonly Dictionary<long, SectorRecord> _records = new Dictionary<long, SectorRecord>(4096);
    readonly HashSet<long> _loaded = new HashSet<long>(), _nearSeen = new HashSet<long>();
    readonly List<Pending> _pending = new List<Pending>();
    readonly List<long> _unload = new List<long>(), _near = new List<long>(), _nearGen = new List<long>();
    readonly List<Vector4> _anchors = new List<Vector4>();
    readonly HashSet<string> _missing = new HashSet<string>();
    readonly Stopwatch _clock = new Stopwatch();
    Transform _player;
    int _cursor;
    bool _pathsDirty;
    float _nextScan, _nextPaths, _nextFind;
    long _lastSector = long.MinValue;
    [NonSerialized] bool _ready; // set up in this domain (a mid-play script reload clears it: OnEnable resumes)

    // A mid-play script reload keeps only serialized fields: the world's identity, and (copied in by OnBeforeSerialize
    // just before it, taken back by Resume) the records and queues. The _kept lists are empty otherwise.
    [SerializeField, HideInInspector] Transform _root;
    [SerializeField, HideInInspector] Vector3 _home;
    [SerializeField, HideInInspector] int _seed;
    [SerializeField, HideInInspector] List<SectorRecord> _keptRecords = new List<SectorRecord>(), _keptPending = new List<SectorRecord>();
    [SerializeField, HideInInspector] List<long> _keptLoaded = new List<long>();
    [SerializeField, HideInInspector] long _keptNextUid;

    // The far field: sectors within its distance that aren't loaded are generated too and drawn from their records.
    // _farSet = generated ones (what FarField draws); _farQueue = waiting, farthest first (popped from the end), its
    // keys in _farDistance. The scan runs FarBandsPerFrame radial bands a frame (all at once: 5-7 ms every second).
    FarField _far;
    // Sized for a full far field (~2-3k sectors in range, more tested): filling them grew each a dozen times.
    readonly HashSet<long> _farSet = new HashSet<long>(4096), _farNow = new HashSet<long>(4096), _farSeen = new HashSet<long>(8192);
    readonly List<long> _farNear = new List<long>(4096), _farQueue = new List<long>(4096), _farDrop = new List<long>(1024);
    readonly Dictionary<long, float> _farDistance = new Dictionary<long, float>(4096);
    Comparison<long> _byFarDistance;

    // Recycled records, sector records and record lists: pristine far sectors dropped out of range, records spawned,
    // spawn lists done. Flying, the far field generates and drops thousands of records a second (~9-15 KB of garbage a
    // frame before). Nothing else holds them by then (FarField copies records into its pages; a save is written at once).
    const int PoolCap = 16384;
    readonly Stack<EntityRecord> _recordPool = new Stack<EntityRecord>();
    readonly Stack<SectorRecord> _sectorPool = new Stack<SectorRecord>();
    readonly Stack<List<EntityRecord>> _listPool = new Stack<List<EntityRecord>>();
    int _farBand, _farBandEnd = -1;
    Vector3 _farCentre;
    Vessel.Tube _farTube;
    float _nextFarScan;
    long _lastFarSector = long.MinValue;
    bool FarOn => _far && _far.On;

    // The Vessel's loop cut into cells that drift with the blood: radial band b (SectorSize wide) x slice k along the
    // loop *in that band's own turning frame* x slice j round the tube. Each band turns rigidly (AngularRate at its
    // middle), so a stored record never changes cell, and bringing it back is one rotation by rate x time away.
    Vessel _vessel;
    int _nS, _nR;
    float _dPhi;
    float[] _bandRate;
    int[] _nT;

    public int Seed => _seed;
    /// <summary>Where the loop was placed (a joining machine builds it at the host's: NetSession).</summary>
    public Vector3 Home => _home;
    public int LoadedSectors => _loaded.Count;
    /// <summary>True while initial sectors are still being spawned over frames (SceneTransition).</summary>
    public bool Priming { get; private set; }
    public int PendingCount => _pending.Count;

    static bool IsPerfRun() =>
        ForcedSeed != 0 || Array.IndexOf(Environment.GetCommandLineArgs(), "-perf") >= 0;

    static readonly ProfilerMarker ScanMarker = new ProfilerMarker("WorldStreamer.Scan"),
                                   SweepMarker = new ProfilerMarker("WorldStreamer.Sweep"),
                                   GenerateMarker = new ProfilerMarker("WorldStreamer.Generate"),
                                   SpawnMarker = new ProfilerMarker("WorldStreamer.Spawn"),
                                   FarScanMarker = new ProfilerMarker("WorldStreamer.FarScan"),
                                   FarGenerateMarker = new ProfilerMarker("WorldStreamer.FarGenerate");
    static readonly int StreamFadeId = Shader.PropertyToID("_StreamFade"), StreamFadeEndId = Shader.PropertyToID("_StreamFadeEnd");
    static readonly Comparison<Pending> ByDistance = (a, b) => a.distance.CompareTo(b.distance);

    // ---------------- lifetime ----------------

    void OnEnable()
    {
        if (s_instance && s_instance != this)
        {
            Debug.LogWarning("WorldStreamer: a second one in the scene; this one is off.", this);
            enabled = false;
            return;
        }
        s_instance = this;
        if (_ready) return;
        _ready = true;
        _far = GetComponent<FarField>();
        if (_root) { Resume(); return; } // a mid-play script reload: the objects are all still there

        _root = new GameObject("Streamed World").transform; // at the origin, never moved: records are world space
        BuildCatalog();
        _seed = ForcedSeed != 0 ? ForcedSeed : Environment.TickCount & 0x7fffffff;
        _home = Centre();
        SetupVessel(true);
        EnsureManagers();
        if (!_far) _far = gameObject.AddComponent<FarField>();
        if (NetSession.WillJoin || NetSession.WaitingForWorld) Priming = true; // client join: wait for NetWorld instead of priming a throwaway world
        else if (SceneTransition.Active && !IsPerfRun()) BeginPrime();
        else Prime();
        // The immune system looks for cells when it starts: make sure there is one now that there are cells.
        if (!FindAnyObjectByType<ImmuneSystem>(FindObjectsInactive.Include)) new GameObject("Immune System").AddComponent<ImmuneSystem>();
    }

    void OnDisable()
    {
        if (s_instance == this) s_instance = null;
        Shader.SetGlobalVector(StreamFadeId, Vector4.zero); // nothing fades without a streamer
    }

    void OnDestroy()
    {
        if (_root) Destroy(_root.gameObject);
    }

    // Just before a mid-play script reload (even while disabled): the records into serialized lists.
    public void OnBeforeSerialize()
    {
        if (!ScriptReload.Pending || !_ready) return;
        ClearKept();
        _keptRecords.AddRange(_records.Values);
        foreach (Pending p in _pending)
            if (p.list != null) _keptPending.Add(new SectorRecord { id = p.key, entities = p.list.GetRange(p.next, p.list.Count - p.next) });
        _keptLoaded.AddRange(_loaded);
        _keptNextUid = s_nextUid;
    }

    public void OnAfterDeserialize() { }

    void ClearKept()
    {
        _keptRecords.Clear();
        _keptPending.Clear();
        _keptLoaded.Clear();
    }

    // After it: catalog and cells rebuilt (the vessel kept its own clock / frame), records taken back. Live objects
    // re-tracked themselves from OnEnable; the far field refills from the next far scan.
    void Resume()
    {
        BuildCatalog();
        SetupVessel(false);
        foreach (SectorRecord s in _keptRecords) if (s != null) _records[s.id] = s;
        foreach (SectorRecord s in _keptPending)
            if (s != null && s.entities.Count > 0) _pending.Add(new Pending { key = s.id, list = s.entities });
        foreach (long key in _keptLoaded)
            if (_loaded.Add(key) && !Record(key).generated) _pending.Add(new Pending { key = key });
        s_nextUid = Math.Max(s_nextUid, _keptNextUid);
        ClearKept();
        _pathsDirty = true;
    }

    void Update()
    {
        WorldEntity.StepPopping();
        Vector3 centre = Centre();
        PublishFade(centre);
        DrawNearOnly(centre);
        if (Priming)
        {
            if (!SceneTransition.Active && !NetSession.WillJoin && !NetSession.WaitingForWorld) StepPrime(4f);
            return;
        }
        long sector = KeyOf(centre);
        float now = Time.unscaledTime;
        if (now >= _nextScan || sector != _lastSector)
        {
            _nextScan = now + ScanInterval;
            _lastSector = sector;
            using (ScanMarker.Auto()) Scan(centre);
        }
        if (FarOn && _farBand > _farBandEnd && (now >= _nextFarScan || sector != _lastFarSector))
        {
            _nextFarScan = now + _far.scanInterval;
            _lastFarSector = sector;
            BeginFarScan(centre);
        }
        if (FarOn && _farBand <= _farBandEnd) using (FarScanMarker.Auto()) StepFarScan();
        using (SweepMarker.Auto()) Sweep();
        _clock.Restart();
        SpawnPending(centre, SpawnBudgetMs);
        if (FarOn)
        {
            _clock.Restart();
            GenerateFar(_far.generateBudgetMs);
        }
        if (_pathsDirty && now >= _nextPaths && PathManager.I)
        {
            _pathsDirty = false;
            _nextPaths = now + RescanInterval;
            PathManager.I.Rescan(); // streamed cells are obstacles for flying AI
        }
    }

    Vector3 Centre()
    {
        if (!_player && Time.unscaledTime >= _nextFind)
        {
            _nextFind = Time.unscaledTime + 1f;
            VirusMovement v = VirusMovement.Local;
            if (v) _player = v.transform;
        }
        return _player ? _player.position : Camera.main ? Camera.main.transform.position : transform.position;
    }

    /// <summary>Loads everything within LoadDistance right now (start, and after loading a save).</summary>
    bool _primingNow;

    public void Prime()
    {
        var timer = Stopwatch.StartNew();
        int before = s_live.Count;
        Vector3 centre = Centre();
        _lastSector = KeyOf(centre);
        _primingNow = true;
        try
        {
            Scan(centre);
            SpawnPending(centre, float.PositiveInfinity);
        }
        finally { _primingNow = false; }
        Debug.Log($"WorldStreamer.Prime: {s_live.Count - before} generated + spawned in {timer.Elapsed.TotalMilliseconds:0} ms");
        Priming = false;
        OnPrimed();
    }

    /// <summary>Starts loading initial sectors without spawning them all on the first frame (stepped via StepPrime).</summary>
    public void BeginPrime()
    {
        Vector3 centre = Centre();
        _lastSector = KeyOf(centre);
        Scan(centre);
        Priming = _pending.Count > 0;
        if (!Priming) OnPrimed();
    }

    /// <summary>Spawns queued priming records up to budgetMs this frame; returns true once priming completes.</summary>
    public bool StepPrime(float budgetMs)
    {
        if (!Priming) return true;
        if (NetSession.WillJoin || NetSession.WaitingForWorld) return false;
        _clock.Restart();
        SpawnPending(Centre(), budgetMs);
        if (_pending.Count > 0) return false;
        Priming = false;
        OnPrimed();
        return true;
    }

    void OnPrimed()
    {
        _pathsDirty = true;
        _nextPaths = 0f;
        _nextFarScan = 0f; // the far field fills in over the next frames, nearest first
        _farBandEnd = -1;  // a scan in progress was round the old position
        ImmuneSystem.NotifyWorldPrimed();
    }

    // Renderers on within RenderOn of the centre, off past RenderOff (round-robin; back on 10 m before the shader would
    // show it, so never a gap). Far field off: everything drawn.
    void DrawNearOnly(Vector3 centre)
    {
        int n = s_live.Count;
        if (n == 0) return;
        int count = Mathf.Min(n, RenderChecksPerFrame);
        for (int i = 0; i < count; i++)
        {
            if (_renderCursor >= n) _renderCursor = 0;
            WorldEntity e = s_live[_renderCursor++];
            if (!e) continue;
            float d2 = (e.transform.position - centre).sqrMagnitude;
            bool standIn = FarOn && _far && _far.CanStandIn(e.farLook); // nothing would draw it otherwise
            if (!standIn || d2 < RenderOn * RenderOn) e.DrawnFar(false);
            else if (d2 > RenderOff * RenderOff) e.DrawnFar(true);
        }
    }

    // ---------------- stream fade ----------------

    float FadeBandLength => FarOn ? CrossFadeLength : FadeLength;

    void PublishFade(Vector3 centre)
    {
        Shader.SetGlobalVector(StreamFadeId, new Vector4(centre.x, centre.y, centre.z, 1f / FadeBandLength));
        Shader.SetGlobalFloat(StreamFadeEndId, SwapEnd);
    }

    /// <summary>The streaming centre and the distance where real objects start dissolving (StreamFade).</summary>
    internal void FadeBand(out Vector3 centre, out float start)
    {
        centre = Centre();
        start = SwapEnd - FadeBandLength;
    }

    // ---------------- sectors ----------------

    void Scan(Vector3 centre)
    {
        Near(centre, LoadDistance, _near);
        foreach (long key in _near)
            if (!_loaded.Contains(key)) Load(key);
        foreach (Vector3 f in ExtraFocus) // the host: round every remote player too
        {
            Near(f, LoadDistance, _near);
            foreach (long key in _near)
                if (!_loaded.Contains(key)) Load(key);
        }
        _unload.Clear();
        foreach (long key in _loaded)
        {
            bool far = Distance(key, centre) > UnloadDistance;
            for (int i = 0; far && i < ExtraFocus.Count; i++) far = Distance(key, ExtraFocus[i]) > UnloadDistance;
            if (far) _unload.Add(key);
        }
        foreach (long key in _unload) Unload(key);
    }

    // Its records go on the spawn queue (generated first if it's new), the stand-ins away.
    void Load(long key)
    {
        _loaded.Add(key);
        SectorRecord record = Record(key);
        record.touched = true;
        if (_farSet.Remove(key)) _far.Changed(key, false);
        Unqueue(key);
        if (!record.generated || record.entities.Count > 0) _pending.Add(new Pending { key = key, list = TakeRecords(record) });
    }

    // A generated sector's records, taken for spawning (null if it isn't generated yet).
    List<EntityRecord> TakeRecords(SectorRecord record)
    {
        if (!record.generated) return null;
        List<EntityRecord> list = record.entities;
        record.entities = NewList();
        return list;
    }

    // ---------------- pools ----------------

    EntityRecord NewRecord()
    {
        if (_recordPool.Count == 0) return new EntityRecord();
        EntityRecord r = _recordPool.Pop();
        r.key = null;
        r.seed = 0;
        r.uid = 0;
        r.position = r.velocity = r.spin = Vector3.zero;
        r.rotation = Quaternion.identity;
        r.scale = Vector3.one;
        r.mass = 0f;
        r.stateKeys = r.states = null;
        r.time = r.frame = 0.0;
        r.template = null;
        return r;
    }

    void Recycle(EntityRecord r)
    {
        if (r != null && _recordPool.Count < PoolCap) _recordPool.Push(r);
    }

    List<EntityRecord> NewList() => _listPool.Count > 0 ? _listPool.Pop() : new List<EntityRecord>();

    void RecycleList(List<EntityRecord> list)
    {
        list.Clear();
        if (_listPool.Count < 256) _listPool.Push(list);
    }

    // A pristine sector forgotten: its records and itself back to the pools.
    void RecycleSector(SectorRecord s)
    {
        foreach (EntityRecord r in s.entities) Recycle(r);
        s.entities.Clear();
        s.generated = s.touched = false;
        if (_sectorPool.Count < 4096) _sectorPool.Push(s);
    }

    // Its live objects go on the sweep; whatever hadn't spawned yet goes straight back into its record, and the sector
    // back to the far field (the far scan drops it later if it's out of range).
    void Unload(long key)
    {
        _loaded.Remove(key);
        SectorRecord record = Record(key);
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            Pending p = _pending[i];
            if (p.key != key) continue;
            if (p.list != null)
            {
                for (int j = p.next; j < p.list.Count; j++) record.entities.Add(p.list[j]);
                RecycleList(p.list);
            }
            _pending.RemoveAt(i);
        }
        if (FarOn && record.generated && _farSet.Add(key)) _far.Changed(key, false);
    }

    SectorRecord Record(long key)
    {
        if (_records.TryGetValue(key, out SectorRecord r)) return r;
        if (_sectorPool.Count > 0)
        {
            r = _sectorPool.Pop();
            r.id = key;
        }
        else r = new SectorRecord { id = key };
        return _records[key] = r;
    }

    // Generates a sector's contents the first time (true then).
    bool EnsureGenerated(long key, SectorRecord record, ProfilerMarker marker)
    {
        if (record.generated) return false;
        record.generated = true;
        using (marker.Auto()) Generate(key, record.entities);
        return true;
    }

    // A world-made wild agent may infect after this long (s; RoundVirusAI's first cooldown).
    static readonly Vector2 WorldMadeReady = new Vector2(15f, 60f);

    /// <summary>Whether the sector holding 'p' is loaded (live things there stay live).</summary>
    public bool IsLoaded(Vector3 p) => _loaded.Contains(KeyOf(p));

    /// <summary>A swarm agent leaving the live world: written into its sector's record like a swept object (key = its
    /// kind's prefab, velocity relative to the blood), drawn by the far field from now on.</summary>
    // A record's state for one IWorldState key (null: none).
    static string StateOf(EntityRecord r, string key)
    {
        if (r.stateKeys == null || r.states == null) return null;
        int i = r.stateKeys.IndexOf(key);
        return i >= 0 && i < r.states.Count ? r.states[i] : null;
    }

    /// <summary>Stash with one state (a swarm anchor: Swarm.AnchorStateKey + its AnchorState).</summary>
    public void Stash(string key, int seed, Vector3 position, Vector3 velocity, string stateKey, string state)
    {
        Stash(key, seed, position, velocity);
        EntityRecord r = Record(KeyOf(position)).entities[^1];
        r.stateKeys = new List<string> { stateKey };
        r.states = new List<string> { state };
    }

    public void Stash(string key, int seed, Vector3 position, Vector3 velocity, long uid = 0)
    {
        long sector = KeyOf(position);
        SectorRecord into = Record(sector);
        EntityRecord r = NewRecord();
        r.key = key; r.seed = seed; r.position = position; r.velocity = velocity; r.uid = uid;
        r.rotation = Quaternion.identity;
        r.scale = _catalog.TryGetValue(key, out Template t) && t.prefab ? t.prefab.transform.localScale : Vector3.one;
        into.entities.Add(Stamp(r));
        into.touched = true;
        if (!FarOn) return;
        if (EnsureGenerated(sector, into, FarGenerateMarker)) Unqueue(sector);
        _farSet.Add(sector);
        _far.Changed(sector, false);
    }

    // Anything standing in an unloaded sector (and not pinned) is written into that sector's record and removed.
    void Sweep()
    {
        int checks = Mathf.Min(SweepPerFrame, s_live.Count), removed = 0;
        for (int n = 0; n < checks && removed < MaxUnloadsPerFrame && s_live.Count > 0; n++)
        {
            if (_cursor >= s_live.Count) _cursor = 0;
            WorldEntity e = s_live[_cursor];
            if (!e) { RemoveLive(_cursor); continue; }
            long key = KeyOf(e.T.position);
            if (_loaded.Contains(key) || e.Pinned) { _cursor++; continue; }
            SectorRecord into = Record(key);
            into.entities.Add(Stamp(e.CaptureInto(NewRecord())));
            into.touched = true;
            if (FarOn)
            {
                // Drawn from its record now: a sector not generated yet is generated round it, so it stays in view.
                if (EnsureGenerated(key, into, FarGenerateMarker)) Unqueue(key);
                _farSet.Add(key);
                _far.Changed(key, false);
            }
            Remove(e); // the last one moves into this index: look at it next
            removed++;
        }
    }

    void Remove(WorldEntity e)
    {
        e.gameObject.SetActive(false); // out of every registry and physics now; destroyed at the end of the frame
        Destroy(e.gameObject);
        _pathsDirty = true;
    }

    // ---------------- far field ----------------

    void BeginFarScan(Vector3 centre)
    {
        _farCentre = centre;
        _farNear.Clear();
        _farSeen.Clear();
        _farTube = _vessel.ToTube(centre);
        _farBand = Band(_farTube.r - _far.distance);
        _farBandEnd = Band(_farTube.r + _far.distance);
    }

    void StepFarScan()
    {
        for (int n = 0; n < FarBandsPerFrame && _farBand <= _farBandEnd; n++)
            NearBand(_farCentre, _far.distance, _farNear, _farSeen, _farTube, _farBand++);
        if (_farBand > _farBandEnd) FarScan();
    }

    // With the cells in range gathered (_farNear): queue the new ones, drop the ones that left (pristine ones forgotten).
    void FarScan()
    {
        _farNow.Clear();
        foreach (long key in _farNear)
        {
            if (_loaded.Contains(key)) continue;
            _farNow.Add(key);
            if (_records.TryGetValue(key, out SectorRecord r) && r.generated) { if (_farSet.Add(key)) _far.Changed(key, false); }
            else if (_farDistance.TryAdd(key, 0f)) _farQueue.Add(key);
        }
        _farDrop.Clear();
        foreach (long key in _farSet) if (!_farNow.Contains(key)) _farDrop.Add(key);
        foreach (long key in _farDrop)
        {
            _farSet.Remove(key);
            _far.Changed(key, false);
            if (_records.TryGetValue(key, out SectorRecord r) && !r.touched)
            {
                _records.Remove(key);
                RecycleSector(r);
            }
        }
        for (int i = _farQueue.Count - 1; i >= 0; i--)
            if (!_farNow.Contains(_farQueue[i])) { _farDistance.Remove(_farQueue[i]); _farQueue.RemoveAt(i); }
        Vessel.Tube tube = _vessel.ToTube(_farCentre);
        foreach (long key in _farQueue) _farDistance[key] = Distance(key, _farCentre, tube);
        _farQueue.Sort(_byFarDistance ??= (a, b) => _farDistance[b].CompareTo(_farDistance[a])); // farthest first
    }

    void Unqueue(long key)
    {
        if (_farDistance.Remove(key)) _farQueue.Remove(key);
    }

    // Far sectors' contents, nearest first (the queue's end), within the budget; at least one a frame.
    void GenerateFar(float budgetMs)
    {
        for (bool first = true; _farQueue.Count > 0 && (first || Within(budgetMs)); first = false)
        {
            long key = _farQueue[_farQueue.Count - 1];
            _farQueue.RemoveAt(_farQueue.Count - 1);
            _farDistance.Remove(key);
            if (_loaded.Contains(key)) continue;
            bool fresh = EnsureGenerated(key, Record(key), FarGenerateMarker);
            _farSet.Add(key);
            _far.Changed(key, fresh);
        }
    }

    // What FarField reads.
    internal bool Ready => _ready;
    internal IEnumerable<long> FarSectors => _farSet;
    internal bool IsFar(long key) => _farSet.Contains(key);
    internal List<EntityRecord> RecordsOf(long key) => _records.TryGetValue(key, out SectorRecord r) ? r.entities : null;
    /// <summary>Every prefab a record can name, in far-look order (Template.farLook).</summary>
    internal IReadOnlyList<GameObject> FarPrefabs => _farPrefabs;
    internal int FarLookOf(EntityRecord r) => TemplateOf(r)?.farLook ?? -1;
    /// <summary>How fast a stored record at p turns round the loop (its band's rate, as Advance).</summary>
    internal float DriftRate(Vector3 p) => _bandRate[Band(_vessel.ToTube(p).r)];

    /// <summary>Loaded sectors' records not spawned yet.</summary>
    internal void PendingRecords(List<EntityRecord> into)
    {
        foreach (Pending p in _pending)
            if (p.list != null) for (int i = p.next; i < p.list.Count; i++) into.Add(p.list[i]);
    }

    // ---------------- spawning ----------------

    bool Within(float budgetMs) => _clock.Elapsed.TotalMilliseconds < budgetMs; // _clock: restarted by Update

    // Loaded sectors, nearest first: generated if new, then their records spawned, within the budget; at least one
    // step a frame (generating every sector that came into range at once was a 60-90 ms hitch).
    void SpawnPending(Vector3 centre, float budgetMs)
    {
        if (_pending.Count == 0) return;
        foreach (Pending p in _pending) p.distance = Distance(p.key, centre);
        _pending.Sort(ByDistance);
        for (bool first = true; _pending.Count > 0 && (first || Within(budgetMs)); first = false)
        {
            Pending p = _pending[0];
            if (p.list == null)
            {
                SectorRecord record = Record(p.key);
                EnsureGenerated(p.key, record, GenerateMarker);
                p.list = TakeRecords(record);
            }
            else
            {
                EntityRecord r = p.list[p.next++];
                using (SpawnMarker.Auto()) Spawn(r);
                Recycle(r); // it lives in its object now
            }
            if (p.next >= p.list.Count)
            {
                _pending.RemoveAt(0);
                RecycleList(p.list);
            }
        }
    }

    GameObject Spawn(EntityRecord r)
    {
        Template t = TemplateOf(r);
        if (t == null)
        {
            if (!string.IsNullOrEmpty(r?.key) && _missing.Add(r.key)) Debug.LogWarning($"WorldStreamer: no prefab named '{r.key}' in the layers; not spawned.", this);
            return null;
        }
        Advance(r); // where it has drifted to while stored
        // A swarm kind (small creatures: Swarm) comes back as an agent, not a GameObject; the swarm hands it back here
        // (Stash) when its sector unloads.
        if (t.school) { t.school.Spawn(r.position, r.velocity, r.seed, StateOf(r, Swarm.AnchorStateKey)); return null; }
        int kind = Swarm.KindOf(r.key);
        if (kind >= 0)
        {
            Swarm.Add(kind, r.position, r.velocity, Random.Range(WorldMadeReady.x, WorldMadeReady.y), r.uid); // the record's identity: the same agent on every machine
            return null;
        }
        // Seeded, so anything the prefab randomizes on Awake (a chunk's tint and bob) comes back the same.
        Random.State state = Random.state;
        Random.InitState(r.seed);
        GameObject go = Instantiate(t.prefab, r.position, r.rotation, _root); // no rename: each stirs the Hierarchy
        Random.state = state;

        go.transform.localScale = r.scale;
        if (t.whiteCell) WhiteBloodCells.Prepare(go.GetComponent<WhiteBloodCell>());
        if (!go.TryGetComponent(out WorldEntity e)) e = go.AddComponent<WorldEntity>(); // Try*: no editor error object
        e.key = r.key;
        e.seed = r.seed;
        if (r.uid == 0) r.uid = s_nextUid++;
        if (r.uid < GeneratedUids) s_nextUid = Math.Max(s_nextUid, r.uid + 1);
        s_byUid[e.uid = r.uid] = e;
        e.farLook = t.farLook;
        if (Tracked(e)) s_liveLooks[e.index] = e.farLook; // tracked (OnEnable) before its look was known
        e.Bind();
        // A new chunk's size is its scale (no state string: one per far-generated chunk was garbage).
        if (t.chunk && (r.states == null || r.states.Count == 0) && go.TryGetComponent(out ResourceChunk chunk)) chunk.Resize(r.scale.x);
        e.Apply(r);
        if (!Priming && !_primingNow && (r.position - Centre()).sqrMagnitude > 625f) e.BeginPopIn(e.T.localScale);
        _pathsDirty = true;
        return go;
    }

    /// <summary>The catalog's prefab names (the layers'): what <see cref="SpawnNew"/> takes.</summary>
    public IEnumerable<string> Keys => _catalog.Keys;

    /// <summary>A new object of a catalog prefab at 'position' (the command line's spawn): streamed, saved and faded
    /// like anything generated. 'key' ignores case, spaces and '_'. 'size': a chunk's radius / a scale multiplier (0:
    /// the prefab's own; a chunk rolls one in its size range). Null if there's no such prefab.</summary>
    public GameObject SpawnNew(string key, Vector3 position, float size = 0f)
    {
        if (!_catalog.TryGetValue(key ?? "", out Template t))
            t = _catalog.Values.FirstOrDefault(c => Squash(c.key) == Squash(key));
        if (t == null) return null;
        Vector3 own = t.prefab.transform.localScale;
        var r = Stamp(new EntityRecord { key = t.key, seed = Random.Range(1, int.MaxValue), position = position, rotation = Random.rotationUniform, scale = own });
        if (t.chunk) r.scale = Vector3.one * (size > 0f ? size : Random.Range(t.chunk.sizeRange.x, t.chunk.sizeRange.y));
        else if (size > 0f) r.scale *= size;
        if (t.mass > 0f) r.mass = t.mass * (t.chunk ? 1f : Mathf.Pow(r.scale.x / Mathf.Max(1e-4f, own.x), 3f));
        return Spawn(r);
    }

    static string Squash(string s) => new string((s ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    // ---------------- generation ----------------

    void Generate(long key, List<EntityRecord> into)
    {
        if (_picks == null) return;
        var rng = new Rng(((ulong)(uint)_seed << 32) ^ ((ulong)key * 0x9E3779B97F4A7C15UL));
        float density = Density(key), volume = VolumeScale(key);
        _canonical = true;
        try { GenerateCanonical(key, into, ref rng, density, volume); }
        finally { _canonical = false; }
    }

    void GenerateCanonical(long key, List<EntityRecord> into, ref Rng rng, float density, float volume)
    {
        Vector3 middle = CellCentre(key, 0.0, 0.0);
        ClearPlaced(middle);
        _anchors.Clear();
        // A pure function of the seed and the sector (multiplayer: every machine makes the same records, same uids, same
        // places, whatever it has loaded, spawned or swept in). Not consulted: things swept in, the neighbours' records,
        // live physics (a CheckSphere against what's loaded made machines place differently). Overlaps at sector borders
        // are rare; formula cells crowd apart (Glide).

        for (int li = 0; li < layers.Count && li < _picks.Length; li++)
        {
            Layer layer = layers[li];
            Template[] picks = _picks[li];
            if (layer == null || picks == null) continue;
            float total = 0f;
            for (int i = 0; i < picks.Length; i++) if (picks[i] != null) total += layer.prefabs[i].weight;
            if (total <= 0f) continue;
            float want = rng.Range(layer.perSector) * Mathf.Lerp(1f, density, layer.followDensity) * volume
                         * _vessel.Density(middle, layer.role, 0f, CanonicalWall);
            int count = (int)want + (rng.Value < want - (int)want ? 1 : 0);
            for (int n = 0; n < count; n++)
            {
                Template t = null;
                float w = rng.Value * total;
                for (int i = 0; i < picks.Length; i++)
                    if (picks[i] != null) { t = picks[i]; if ((w -= layer.prefabs[i].weight) <= 0f) break; }

                Vector3 scale;
                float radius, mass = 0f;
                if (t.chunk)
                {
                    Vector2 range = t.chunk.sizeRange;
                    radius = t.chunk.radius > 0f ? t.chunk.radius
                        : Mathf.Lerp(Mathf.Min(range.x, range.y), Mathf.Max(range.x, range.y), Mathf.Pow(rng.Value, t.chunk.sizeSkew));
                    scale = Vector3.one * radius; // its radius: Spawn resizes it to this
                }
                else
                {
                    bool metres = layer.sizing == Sizing.Metres;
                    float size = Mathf.Lerp(layer.size.x, Mathf.Max(layer.size.x, layer.size.y), Mathf.Pow(rng.Value, layer.sizeSkew));
                    scale = metres ? Vector3.one * size : t.prefab.transform.localScale * size;
                    radius = t.unitRadius * MaxAbs(scale);
                    float cube = metres ? size / Mathf.Max(1e-4f, MaxAbs(t.prefab.transform.localScale)) : size;
                    if (layer.massWithSize && t.mass > 0f && !t.whiteCell) mass = t.mass * cube * cube * cube;
                }
                float room = Room(t, scale);
                if (!FindSpot(ref rng, layer, key, room, out Vector3 p)) continue;
                AddPlaced(new Vector4(p.x, p.y, p.z, room));
                if (layer.anchor) _anchors.Add(new Vector4(p.x, p.y, p.z, radius));
                // Stamped with the frame angle too: unstamped, new sectors landed far round the loop.
                EntityRecord r = NewRecord();
                r.key = t.key;
                r.template = t;
                r.seed = (int)(rng.Next() & 0x7fffffff);
                r.position = p;
                r.rotation = layer.randomRotation ? rng.Rotation() : t.prefab.transform.rotation;
                r.scale = scale;
                r.mass = mass;
                r.uid = GeneratedUid(key, li, n); // the same object on every machine (networking)
                r.time = r.frame = 0.0; // posed at the canonical clock: Advance turns it to now
                into.Add(r);
            }
        }
    }

    // Space a record takes: its bounding radius (a chunk's lumps and the bob it sweeps included).
    static float Room(Template t, Vector3 scale) => t.chunk ? scale.x * 1.2f + t.chunk.bob.y : t.unitRadius * MaxAbs(scale);

    void Occupied(List<EntityRecord> records, int from)
    {
        for (int i = from; i < records.Count; i++)
        {
            EntityRecord r = records[i];
            Template t = TemplateOf(r);
            if (t == null) continue;
            Advance(r);
            AddPlaced(new Vector4(r.position.x, r.position.y, r.position.z, Room(t, r.scale)));
        }
    }

    // What's placed round the sector being generated (xyz centre, w room), bucketed in a 16^3 grid over the sector and
    // its neighbours (outside points clamp to the edge cells, queries stay exact). A flat list was ~3 ms a sector.
    const int PlacedGrid = 16;
    const float PlacedCell = SectorSize * 3f / PlacedGrid;
    readonly List<Vector4> _placed = new List<Vector4>();
    readonly List<int> _placedNext = new List<int>();
    readonly int[] _placedHead = new int[PlacedGrid * PlacedGrid * PlacedGrid];
    Vector3 _placedOrigin;
    float _placedMaxRoom;

    void ClearPlaced(Vector3 middle)
    {
        _placed.Clear();
        _placedNext.Clear();
        _placedMaxRoom = 0f;
        _placedOrigin = middle - Vector3.one * (SectorSize * 1.5f);
        Array.Fill(_placedHead, -1);
    }

    static int PlacedAxis(float v) => Mathf.Clamp(Mathf.FloorToInt(v / PlacedCell), 0, PlacedGrid - 1);

    void AddPlaced(Vector4 o)
    {
        Vector3 q = (Vector3)o - _placedOrigin;
        int cell = (PlacedAxis(q.z) * PlacedGrid + PlacedAxis(q.y)) * PlacedGrid + PlacedAxis(q.x);
        _placedNext.Add(_placedHead[cell]);
        _placedHead[cell] = _placed.Count;
        _placed.Add(o);
        _placedMaxRoom = Mathf.Max(_placedMaxRoom, o.w);
    }

    bool PlacedFree(Vector3 p, float room, float spacing)
    {
        float reach = room + _placedMaxRoom + spacing;
        Vector3 q = p - _placedOrigin;
        for (int z = PlacedAxis(q.z - reach), z1 = PlacedAxis(q.z + reach); z <= z1; z++)
        for (int y = PlacedAxis(q.y - reach), y1 = PlacedAxis(q.y + reach); y <= y1; y++)
        for (int x = PlacedAxis(q.x - reach), x1 = PlacedAxis(q.x + reach); x <= x1; x++)
            for (int i = _placedHead[(z * PlacedGrid + y) * PlacedGrid + x]; i >= 0; i = _placedNext[i])
            {
                float gap = room + _placed[i].w + spacing;
                if (((Vector3)_placed[i] - p).sqrMagnitude < gap * gap) return false;
            }
        return true;
    }

    // Centre inside the sector (so it belongs there), in the tube clear of its wall, clear of what's placed here and in
    // the neighbours' records, and of anything already in the world (the player, streamed neighbours, drifters).
    bool FindSpot(ref Rng rng, Layer layer, long key, float room, out Vector3 p)
    {
        for (int tries = 0; tries < PlacementTries; tries++)
        {
            if (layer.nearAnchors > 0f && _anchors.Count > 0 && rng.Value < layer.nearAnchors)
            {
                Vector4 anchor = _anchors[rng.Range(0, _anchors.Count - 1)];
                float h = rng.Range(layer.anchorHeight); // before OnSphere: the draw order is the world
                p = (Vector3)anchor + rng.OnSphere() * (anchor.w + room + h);
                if (KeyOf(p) != key) continue;
            }
            else p = SamplePoint(ref rng, key);
            if (_vessel.Density(p, Role.Other, room, CanonicalWall) <= 0f) continue;
            if (PlacedFree(p, room, layer.spacing)) return true;
        }
        p = default;
        return false;
    }

    // Smooth noise over sectors, sampled where the cell was at clock 0 (fixed to the drifting cell): patches (1) and
    // voids (0); the start region is always at least HomeDensity.
    float Density(long key)
    {
        Vector3 p = CellCentre(key, 0.0, 0.0) / SectorSize / RegionSectors;
        float n = 0.65f * ValueNoise(p, _seed) + 0.35f * ValueNoise(p * 2.3f + new Vector3(17.1f, 3.7f, 9.2f), _seed + 101);
        float d = Mathf.Clamp01((n - VoidBelow) / (1f - VoidBelow));
        return Distance(key, _home) <= SectorSize ? Mathf.Max(d, HomeDensity) : d;
    }

    static float ValueNoise(Vector3 p, int seed)
    {
        Vector3Int i = Vector3Int.FloorToInt(p);
        Vector3 f = p - i;
        f = new Vector3(f.x * f.x * (3f - 2f * f.x), f.y * f.y * (3f - 2f * f.y), f.z * f.z * (3f - 2f * f.z));
        float Corner(int x, int y, int z) => Hash(i.x + x, i.y + y, i.z + z, seed) * (1f / uint.MaxValue);
        float x00 = Mathf.Lerp(Corner(0, 0, 0), Corner(1, 0, 0), f.x), x10 = Mathf.Lerp(Corner(0, 1, 0), Corner(1, 1, 0), f.x);
        float x01 = Mathf.Lerp(Corner(0, 0, 1), Corner(1, 0, 1), f.x), x11 = Mathf.Lerp(Corner(0, 1, 1), Corner(1, 1, 1), f.x);
        return Mathf.Lerp(Mathf.Lerp(x00, x10, f.y), Mathf.Lerp(x01, x11, f.y), f.z);
    }

    static uint Hash(int x, int y, int z, int seed)
    {
        uint h = (uint)seed * 0x27d4eb2du;
        h = (h ^ (uint)x) * 0x85ebca6bu;
        h = (h ^ (h >> 13) ^ (uint)y) * 0xc2b2ae35u;
        h = (h ^ (h >> 16) ^ (uint)z) * 0x27d4eb2du;
        h = (h ^ (h >> 15)) * 0x2c1b3c6du;
        return h ^ (h >> 12);
    }

    // ---------------- catalog ----------------

    void BuildCatalog()
    {
        _catalog.Clear();
        _farPrefabs.Clear();
        _picks = new Template[layers.Count][];
        for (int li = 0; li < layers.Count; li++)
        {
            if (layers[li] == null) continue;
            List<Pick> picks = layers[li].prefabs;
            _picks[li] = new Template[picks.Count];
            for (int i = 0; i < picks.Count; i++)
                if (picks[i] != null && picks[i].prefab && picks[i].weight > 0f) _picks[li][i] = TemplateOf(picks[i].prefab);
        }
    }

    // A record's prefab, looked up by key once (null: none of that name).
    Template TemplateOf(EntityRecord r)
    {
        if (r?.key == null) return null;
        if (r.template == null) _catalog.TryGetValue(r.key, out r.template);
        return r.template;
    }

    Template TemplateOf(GameObject prefab)
    {
        string key = prefab.name;
        if (_catalog.TryGetValue(key, out Template known))
        {
            if (known.prefab != prefab) Debug.LogWarning($"WorldStreamer: two prefabs named '{key}'; saves find them by name, so rename one.", prefab);
            return known;
        }
        var t = new Template
        {
            prefab = prefab, key = key, chunk = prefab.GetComponent<ResourceChunk>(), farLook = _farPrefabs.Count,
            unitRadius = PrefabRadius(prefab) / Mathf.Max(1e-4f, MaxAbs(prefab.transform.localScale)),
            mass = prefab.TryGetComponent(out Rigidbody body) ? body.mass : 0f,
        };
        t.whiteCell = !t.chunk && prefab.GetComponent<WhiteBloodCell>();
        _farPrefabs.Add(prefab);
        _catalog[key] = t;
        t.school = prefab.GetComponent<SchoolSpawn>();
        if (t.school && t.school.kind) TemplateOf(t.school.kind);
        return t;
    }

    // What a streamed world needs running: the chunk field (draws chunks) and the white cells' manager.
    void EnsureManagers()
    {
        ViralBuildAssets assets = ViralBuildAssets.Instance;
        if (_catalog.Values.Any(t => t.chunk) && !FindAnyObjectByType<ResourceField>(FindObjectsInactive.Include) &&
            !(assets && ViralBuildAssets.Spawn<ResourceField>(assets.resourceField, "Resource Field")))
            new GameObject("Resource Field").AddComponent<ResourceField>();
        if (_catalog.Values.Any(t => t.whiteCell) && !FindAnyObjectByType<WhiteBloodCells>(FindObjectsInactive.Include) &&
            !(assets && ViralBuildAssets.Spawn<WhiteBloodCells>(assets.whiteBloodCells, "White Blood Cells")))
            Debug.LogWarning("WorldStreamer: no WhiteBloodCells prefab in Resources/ViralBuildAssets; white cells won't be drawn.", this);
    }

    /// <summary>Radius round the prefab's origin its meshes and colliders reach, at its own scale (1 if none).</summary>
    internal static float PrefabRadius(GameObject root)
    {
        float radius = 0f;
        Matrix4x4 toRoot = Matrix4x4.Scale(root.transform.localScale) * root.transform.worldToLocalMatrix;
        void Reach(Transform at, Vector3 centre, Vector3 extents) // centre + longest half-axis (a box corner oversizes)
        {
            Matrix4x4 m = toRoot * at.localToWorldMatrix;
            float half = Mathf.Max(Mathf.Max(m.MultiplyVector(new Vector3(extents.x, 0f, 0f)).magnitude,
                                             m.MultiplyVector(new Vector3(0f, extents.y, 0f)).magnitude),
                                   m.MultiplyVector(new Vector3(0f, 0f, extents.z)).magnitude);
            radius = Mathf.Max(radius, m.MultiplyPoint3x4(centre).magnitude + half);
        }
        foreach (MeshFilter f in root.GetComponentsInChildren<MeshFilter>(true))
            if (f.sharedMesh) Reach(f.transform, f.sharedMesh.bounds.center, f.sharedMesh.bounds.extents);
        foreach (Collider c in root.GetComponentsInChildren<Collider>(true))
            switch (c)
            {
                case SphereCollider s: Reach(c.transform, s.center, Vector3.one * s.radius); break;
                case CapsuleCollider k: Reach(c.transform, k.center, Vector3.one * Mathf.Max(k.radius, k.height * 0.5f)); break;
                case BoxCollider b: Reach(c.transform, b.center, b.size * 0.5f); break;
                case MeshCollider mc when mc.sharedMesh: Reach(c.transform, mc.sharedMesh.bounds.center, mc.sharedMesh.bounds.extents); break;
            }
        return radius > 0f ? radius : 1f;
    }

    static float MaxAbs(Vector3 v) => Mathf.Max(Mathf.Max(Mathf.Abs(v.x), Mathf.Abs(v.y)), Mathf.Abs(v.z));

    // ---------------- saving ----------------

    /// <summary>The whole world as it is now: every sector's record, live objects written into the sector they're in.</summary>
    public WorldSave Capture()
    {
        var save = new WorldSave { seed = _seed, home = _home, vessel = _vessel.Capture(), nextUid = s_nextUid };
        var byId = new Dictionary<long, SectorRecord>();
        SectorRecord Get(long id)
        {
            if (byId.TryGetValue(id, out SectorRecord s)) return s;
            // Pristine sectors aren't saved: one holding only a live object that drifted in is saved ungenerated, so
            // its contents generate again round that object.
            s = byId[id] = new SectorRecord { id = id, generated = _records.TryGetValue(id, out SectorRecord r) && r.generated && r.touched, touched = true };
            save.sectors.Add(s);
            return s;
        }
        foreach (KeyValuePair<long, SectorRecord> kv in _records)
            if (kv.Value.touched || !kv.Value.generated) Get(kv.Key).entities.AddRange(kv.Value.entities);
        foreach (Pending p in _pending)
            if (p.list != null) for (int i = p.next; i < p.list.Count; i++) Get(p.key).entities.Add(p.list[i]);
        foreach (WorldEntity e in s_live)
            if (e && !e.Dying) Get(KeyOf(e.T.position)).entities.Add(Stamp(e.Capture())); // bursting / swallowed: gone
        Swarm.Capture((key, seed, position, velocity) =>
        {
            var r = new EntityRecord { key = key, seed = seed, position = position, velocity = velocity };
            r.scale = _catalog.TryGetValue(key, out Template t) && t.prefab ? t.prefab.transform.localScale : Vector3.one;
            Get(KeyOf(position)).entities.Add(Stamp(r));
        });
        Swarm.CaptureAnchors((key, seed, position, velocity, state) => // a school: one record, its anchor's state
        {
            var r = new EntityRecord { key = key, seed = seed, position = position, velocity = velocity,
                                       stateKeys = new List<string> { Swarm.AnchorStateKey }, states = new List<string> { state } };
            Get(KeyOf(position)).entities.Add(Stamp(r));
        });
        return save;
    }

    /// <summary>Throws the streamed world away and puts a saved one in its place, loaded round where the player is
    /// now (move the player first).</summary>
    public void Restore(WorldSave save)
    {
        // Every entry through RemoveLive (a destroyed one too), so the native mirrors stay index for index.
        for (int i = s_live.Count - 1; i >= 0; i--)
        {
            WorldEntity e = s_live[i];
            if (e) Remove(e); // its OnDisable untracks it
            if (i < s_live.Count && s_live[i] == e) RemoveLive(i);
        }
        s_byUid.Clear();
        _pending.Clear();
        Swarm.Clear(); // agents come back from the records like everything else
        _loaded.Clear();
        _records.Clear();
        _farSet.Clear();
        _farQueue.Clear();
        _farDistance.Clear();
        if (_far) _far.Clear();
        _cursor = 0;
        if (save != null)
        {
            _seed = save.seed;
            _home = save.home;
            s_nextUid = Math.Max(s_nextUid, save.nextUid); // and past every uid in it, as they spawn
            foreach (SectorRecord s in save.sectors)
                if (s != null)
                {
                    s.entities ??= new List<EntityRecord>();
                    s.touched = true;
                    _records[s.id] = s;
                }
        }
        SetupVessel(true, save?.vessel);
        if (SceneTransition.Active && !IsPerfRun()) BeginPrime();
        else Prime();
    }

    // ---------------- cells (sector maths) ----------------

    const float Tau = 2f * Mathf.PI;

    // The vessel on this object and its cells: counts along / round, band rates. 'restore': placed on _home with a
    // fresh / saved state (a script reload keeps the vessel's own clock and frame).
    void SetupVessel(bool restore, Vessel.Save save = null)
    {
        _vessel = GetComponent<Vessel>();
        if (restore)
        {
            _vessel.transform.position = _home; // the loop's centreline runs through the start, downstream along forward
            _vessel.Restore(save, _seed);
        }
        _nS = Mathf.Max(3, Mathf.RoundToInt(_vessel.circumference / SectorSize));
        _dPhi = Tau / _nS;
        _nR = Mathf.Clamp(Mathf.CeilToInt(_vessel.MaxRadius / SectorSize), 1, 1 << 12);
        _bandRate = new float[_nR];
        _nT = new int[_nR];
        for (int b = 0; b < _nR; b++)
        {
            float r = (b + 0.5f) * SectorSize;
            _bandRate[b] = _vessel.AngularRate(r);
            _nT[b] = Mathf.Max(1, Mathf.RoundToInt(Tau * r / SectorSize));
        }
    }

    static EntityRecord Stamp(EntityRecord r)
    {
        r.time = Vessel.Clock;
        r.frame = Vessel.FrameAngle;
        return r;
    }

    int Band(float r) => Mathf.Clamp((int)(r / SectorSize), 0, _nR - 1);

    // Where band b's own turning frame stands (world loop angle) at a time, given the world frame's angle then.
    double BandAngle(int b, double time, double frame) => _bandRate[b] * time - frame;

    /// <summary>A stored record drifts rigidly with its band: turn it round the loop for the time it was away.</summary>
    void Advance(EntityRecord r)
    {
        double now = Vessel.Clock, frame = Vessel.FrameAngle;
        if (r.time == now && r.frame == frame) return;
        float rate = _bandRate[Band(_vessel.ToTube(r.position).r)];
        float angle = (float)((rate * (now - r.time) - (frame - r.frame)) % Tau);
        _vessel.Turn(ref r.position, ref r.rotation, ref r.velocity, angle);
        r.spin = Quaternion.AngleAxis(angle * Mathf.Rad2Deg, _vessel.Axis) * r.spin;
        r.time = now;
        r.frame = frame;
    }

    /// <summary>The cell (sector) a point is in now.</summary>
    long KeyOf(Vector3 p)
    {
        Vessel.Tube t = _vessel.ToTube(p);
        int b = Band(t.r), n = _nT[b];
        double time = _canonical ? 0.0 : Vessel.Clock, frame = _canonical ? 0.0 : Vessel.FrameAngle; // generating: the canonical pose
        int k = (int)Wrap((long)Math.Floor((t.phi - BandAngle(b, time, frame)) / _dPhi), _nS);
        int j = Mathf.Clamp((int)(Mathf.Repeat(t.theta, Tau) / (Tau / n)), 0, n - 1);
        return Pack(b, k, j);
    }

    // Where a cell starts at a clock time (with the world frame's angle then): loop angle, radius, angle round the tube
    // and its span. Without a time: now.
    void Cell(long key, out float phi0, out float r0, out float th0, out float dTh) =>
        Cell(key, _canonical ? 0.0 : Vessel.Clock, _canonical ? 0.0 : Vessel.FrameAngle, out phi0, out r0, out th0, out dTh);

    // Generating: in the sector's canonical pose (clock 0, frame 0) and stamped then, so the records are the same
    // whenever and wherever they're made (the sector turns with the blood; generated "now", its density and wall checks
    // fell elsewhere along the loop on each machine). Advance turns them to now.
    [NonSerialized] bool _canonical;
    // The wall's offset at clock 0 (frame 0): what the canonical pose is measured against (Vessel starts it at 0).
    double CanonicalWall => _canonical ? 0.0 : _vessel.WallOffset;

    void Cell(long key, double time, double frameAngle, out float phi0, out float r0, out float th0, out float dTh)
    {
        int b = Mathf.Clamp(Part(key, 2 * Bits), 0, _nR - 1);
        phi0 = (float)Repeat(Part(key, Bits) * (double)_dPhi + BandAngle(b, time, frameAngle), Tau);
        r0 = b * SectorSize;
        dTh = Tau / _nT[b];
        th0 = Part(key, 0) * dTh;
    }

    Vector3 CellCentre(long key, double time, double frameAngle)
    {
        Cell(key, time, frameAngle, out float phi0, out float r0, out float th0, out float dTh);
        return _vessel.FromTube(phi0 + _dPhi * 0.5f, r0 + SectorSize * 0.5f, th0 + dTh * 0.5f);
    }

    Vector3 SamplePoint(ref Rng rng, long key)
    {
        Cell(key, out float phi0, out float r0, out float th0, out float dTh);
        float r1 = r0 + SectorSize;
        float r = Mathf.Sqrt(Mathf.Lerp(r0 * r0, r1 * r1, rng.Value)); // even over the ring's area
        return _vessel.FromTube(phi0 + rng.Value * _dPhi, r, th0 + rng.Value * dTh);
    }

    /// <summary>A cell's volume over a SectorSize cube's, so counts per sector mean the same density everywhere.</summary>
    float VolumeScale(long key)
    {
        Cell(key, out _, out float r0, out _, out float dTh);
        float r1 = r0 + SectorSize;
        return _dPhi * _vessel.LoopRadius * 0.5f * (r1 * r1 - r0 * r0) * dTh / (SectorSize * SectorSize * SectorSize);
    }

    /// <summary>Distance from p to the nearest point of a cell (near enough: clamped in tube coordinates).</summary>
    float Distance(long key, Vector3 p) => Distance(key, p, _vessel.ToTube(p));

    float Distance(long key, Vector3 p, in Vessel.Tube t)
    {
        Cell(key, out float phi0, out float r0, out float th0, out float dTh);
        return (p - _vessel.FromTube(ClampAngle(t.phi, phi0, _dPhi), Mathf.Clamp(t.r, r0, r0 + SectorSize), ClampAngle(t.theta, th0, dTh))).magnitude;
    }

    // An angle clamped into [start, start + span], round the circle's nearer way.
    static float ClampAngle(float a, float start, float span)
    {
        float into = Mathf.Repeat(a - start, Tau);
        if (into <= span) return start + into;
        return into - span < Tau - into ? start + span : start;
    }

    /// <summary>Every cell whose nearest point is within dist of p.</summary>
    void Near(Vector3 p, float dist, List<long> into)
    {
        into.Clear();
        _nearSeen.Clear();
        Vessel.Tube t = _vessel.ToTube(p);
        for (int b = Band(t.r - dist), b1 = Band(t.r + dist); b <= b1; b++) NearBand(p, dist, into, _nearSeen, t, b);
    }

    // Near's cells in one radial band (seen: keys already tested this query).
    void NearBand(Vector3 p, float dist, List<long> into, HashSet<long> seen, in Vessel.Tube t, int b)
    {
        float along = dist / Mathf.Max(_vessel.LoopRadius - _vessel.MaxRadius, 1f); // loop angle dist spans (inner side)
        double frame = t.phi - BandAngle(b, Vessel.Clock, Vessel.FrameAngle);
        long k0 = (long)Math.Floor((frame - along) / _dPhi), k1 = (long)Math.Floor((frame + along) / _dPhi);
        if (k1 - k0 + 1 >= _nS) { k0 = 0; k1 = _nS - 1; }
        int n = _nT[b];
        float dTh = Tau / n, span = dist / Mathf.Max(Mathf.Min(b * SectorSize, t.r), 1f);
        long j0 = 0, j1 = n - 1;
        if (span < Mathf.PI)
        {
            j0 = (long)Math.Floor((t.theta - span) / dTh);
            j1 = (long)Math.Floor((t.theta + span) / dTh);
            if (j1 - j0 + 1 >= n) { j0 = 0; j1 = n - 1; }
        }
        for (long k = k0; k <= k1; k++)
        for (long j = j0; j <= j1; j++)
        {
            long key = Pack(b, (int)Wrap(k, _nS), (int)Wrap(j, n));
            if (seen.Add(key) && Distance(key, p, t) <= dist) into.Add(key);
        }
    }

    static long Wrap(long i, long n) => ((i % n) + n) % n;
    static double Repeat(double x, double length) => x - Math.Floor(x / length) * length;

    // Cell (b, k, j), all >= 0, 21 bits each (the ids saves hold).
    const int Bits = 21;
    const long Mask = (1L << Bits) - 1;
    static long Pack(int b, int k, int j) => ((b & Mask) << (2 * Bits)) | ((k & Mask) << Bits) | (j & Mask);
    static int Part(long key, int shift) => (int)((key >> shift) & Mask);

    // SplitMix64: small, fast, the same everywhere (UnityEngine.Random is global state).
    struct Rng
    {
        ulong _s;
        public Rng(ulong seed) { _s = seed; Next(); }

        public ulong Next()
        {
            ulong z = _s += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        public float Value => (Next() >> 40) * (1f / (1 << 24));
        public float Range(float a, float b) => a + (b - a) * Value;
        public float Range(Vector2 v) => Range(Mathf.Min(v.x, v.y), Mathf.Max(v.x, v.y)); // either order
        public int Range(int a, int bInclusive) => a + (int)(Next() % (ulong)(bInclusive - a + 1));

        public Vector3 OnSphere()
        {
            float z = Range(-1f, 1f), a = Value * Mathf.PI * 2f, r = Mathf.Sqrt(1f - z * z);
            return new Vector3(r * Mathf.Cos(a), r * Mathf.Sin(a), z);
        }

        public Quaternion Rotation() // uniform (Shoemake)
        {
            float u = Value, a = Value * Mathf.PI * 2f, b = Value * Mathf.PI * 2f;
            float s = Mathf.Sqrt(1f - u), t = Mathf.Sqrt(u);
            return new Quaternion(s * Mathf.Sin(a), s * Mathf.Cos(a), t * Mathf.Sin(b), t * Mathf.Cos(b));
        }
    }
}
