using System.Collections.Generic;
using Unity.Profiling;
using UnityEngine;

/// <summary>
/// One update loop for every Organism (brain first) and SpiderLegWalker instead of thousands of Unity callbacks, with
/// simulation LOD: organisms with a Brain tick every 1..4 frames by camera distance (x2 off screen, at most 8),
/// staggered, handed the skipped time (capped). Also the shared per-frame camera (CameraPosition, OnScreen): use it
/// instead of Camera.main in anything per-object. Created on demand. Markers Simulation.Brains / .Organisms / .Late /
/// .Legs / .Fixed. Cost: O(registered) a frame, no allocations.
/// </summary>
[DefaultExecutionOrder(0)] // after VirusMovement (-10) has written the player's intent
public class SimulationTicker : MonoBehaviour
{
    const float NearLod = 30f, FarLod = 90f; // m: every frame within, FarInterval frames from
    const int FarInterval = 4, OffscreenMultiplier = 2, MaxInterval = 8;
    const float VisibilityRadius = 3f, MaxStep = 0.25f; // MaxStep: most a skipped-up tick may cover (no leaps after a hitch)

    class Entry
    {
        public Organism organism;   // plain null once unregistered ('is null': no native call); dropped at the next loop
        public Transform transform; // cached: .transform is a native call
        public WorldEntity entity;  // a streamed creature: skipped while a client shows the host's (Mirrored)
        public int phase, interval = 1;
        public bool due;
        public float pending, pendingLate, pendingFixed;
    }

    static SimulationTicker s_instance;
    static readonly Plane[] s_planes = new Plane[6]; // static-ok: scratch, refilled every frame
    static int s_cameraFrame = -1;
    static bool s_hasCamera;
    static Vector3 s_cameraPosition;

    readonly List<Entry> _entries = new List<Entry>();
    readonly List<SpiderLegWalker> _walkers = new List<SpiderLegWalker>();
    bool _dirty;
    int _fixedStep;

    // No domain reload on play: a HideAndDontSave ticker outlives play mode with last session's entries; destroy it.
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        PlayObjects.DestroyLeftovers<SimulationTicker>();
        s_instance = null;
        s_cameraFrame = -1;
        s_hasCamera = false;
        s_cameraPosition = default;
    }

    static readonly ProfilerMarker s_brains = new ProfilerMarker("Simulation.Brains"), s_organisms = new ProfilerMarker("Simulation.Organisms"),
                                   s_late = new ProfilerMarker("Simulation.Late"), s_legs = new ProfilerMarker("Simulation.Legs"),
                                   s_fixed = new ProfilerMarker("Simulation.Fixed");

    /// <summary>Whether there's a main camera this frame (looked up once per frame).</summary>
    public static bool HasCamera { get { RefreshCamera(); return s_hasCamera; } }
    /// <summary>The main camera's position this frame (looked up once per frame).</summary>
    public static Vector3 CameraPosition { get { RefreshCamera(); return s_cameraPosition; } }

    /// <summary>Whether a sphere is inside the main camera's view this frame (true without a camera).</summary>
    public static bool OnScreen(Vector3 position, float radius)
    {
        RefreshCamera();
        if (!s_hasCamera) return true;
        for (int i = 0; i < 6; i++)
            if (s_planes[i].GetDistanceToPoint(position) < -radius) return false;
        return true;
    }

    static void RefreshCamera()
    {
        if (s_cameraFrame == Time.frameCount) return;
        s_cameraFrame = Time.frameCount;
        Camera cam = Camera.main;
        s_hasCamera = cam;
        if (!cam) return;
        s_cameraPosition = cam.transform.position;
        GeometryUtility.CalculateFrustumPlanes(cam, s_planes);
    }

    static SimulationTicker Instance
    {
        get
        {
            if (!s_instance) s_instance = FindAnyObjectByType<SimulationTicker>();
            if (!s_instance) // its OnEnable claims s_instance
                new GameObject("Simulation Ticker") { hideFlags = HideFlags.HideAndDontSave }.AddComponent<SimulationTicker>(); // static-ok: its ResetStatics destroys the leftover
            return s_instance;
        }
    }

    public static void Register(Organism o)
    {
        if (o.tickEntry != null) return;
        var e = new Entry { organism = o, transform = o.transform, entity = o.GetComponentInParent<WorldEntity>(), phase = Random.Range(0, 1 << 16) };
        o.tickEntry = e;
        Instance._entries.Add(e);
    }

    public static void Unregister(Organism o)
    {
        if (!(o.tickEntry is Entry e)) return;
        o.tickEntry = null;
        e.organism = null;
        if (s_instance) s_instance._dirty = true;
    }

    public static void Register(SpiderLegWalker w)
    {
        if (w.tickIndex >= 0) return;
        w.tickIndex = Instance._walkers.Count;
        Instance._walkers.Add(w);
    }

    public static void Unregister(SpiderLegWalker w)
    {
        if (w.tickIndex >= 0 && s_instance && w.tickIndex < s_instance._walkers.Count && s_instance._walkers[w.tickIndex] == w)
        {
            s_instance._walkers[w.tickIndex] = null;
            s_instance._dirty = true;
        }
        w.tickIndex = -1;
    }

    // A script reload empties s_instance but not the hidden object (FindAnyObjectByType misses HideAndDontSave ones):
    // the first to re-enable takes the slot, a hidden spare goes. Everything re-registers in its own OnEnable.
    void OnEnable()
    {
        if (!TryGetComponent(out SimulationTickerLate _)) gameObject.AddComponent<SimulationTickerLate>(); // the late pass, before every LateUpdate
        if (!s_instance) s_instance = this;
        else if (s_instance != this && (gameObject.hideFlags & HideFlags.DontSave) != 0) Destroy(gameObject);
    }

    void OnDestroy() { if (s_instance == this) s_instance = null; }

    void Update()
    {
        Compact();
        RefreshCamera();
        float dt = Time.deltaTime;
        int frame = Time.frameCount;

        // Index loops throughout: something ticked may register a newcomer (appended, ticked from the next loop).
        using (s_brains.Auto()) // who is due, and their brains (they write intent for the organism pass)
            for (int i = 0; i < _entries.Count; i++)
            {
                Entry e = _entries[i];
                if (e.organism is null) continue;
                e.pending += dt;
                e.pendingLate += dt;
                IOrganismBrain brain = e.organism.Brain;
                e.interval = brain == null ? 1 : Interval(e.transform.position);
                e.due = (frame + e.phase) % e.interval == 0 && !(e.entity && e.entity.Mirrored) && !e.organism.MirroredHere; // mirrored: NetMirror moves it
                if (e.due) brain?.BrainTick(Mathf.Min(e.pending, MaxStep));
            }

        using (s_organisms.Auto())
            for (int i = 0; i < _entries.Count; i++)
            {
                Entry e = _entries[i];
                if (!(e.organism is null) && e.due && !e.organism.Driven) e.organism.Tick(Take(ref e.pending)); // driven: PurrDiction steps it
            }
    }

    // Called by SimulationTickerLate (order 1100): after PredictionManager (1000) and NetSession (1050), before LegRenderer (1150) and UniversalCamera (1200).
    internal void Late()
    {
        using (s_late.Auto())
            for (int i = 0; i < _entries.Count; i++)
            {
                Entry e = _entries[i];
                if (e.organism is null) continue;
                bool mirrored = (e.entity && e.entity.Mirrored) || e.organism.MirroredHere;
                if (mirrored) { e.organism.PresentMirrored(Take(ref e.pendingLate)); continue; }
                if (!e.due) continue;
                if (e.organism.Driven) e.organism.Present(Take(ref e.pendingLate)); // its look only, every frame
                else e.organism.LateTick(Take(ref e.pendingLate));
            }

        using (s_legs.Auto())
            for (int i = 0; i < _walkers.Count; i++) _walkers[i]?.Tick(); // unregistered = plain null until compacted
    }

    void FixedUpdate()
    {
        Compact();
        _fixedStep++;
        using (s_fixed.Auto())
            for (int i = 0; i < _entries.Count; i++)
            {
                Entry e = _entries[i];
                if (e.organism is null) continue;
                e.pendingFixed += Time.fixedDeltaTime;
                if ((_fixedStep + e.phase) % e.interval == 0 && !(e.entity && e.entity.Mirrored) && !e.organism.MirroredHere && !e.organism.Driven) e.organism.FixedTick(Take(ref e.pendingFixed));
            }
    }

    static float Take(ref float pending)
    {
        float step = Mathf.Min(pending, MaxStep);
        pending = 0f;
        return step;
    }

    // Frames between ticks for a crowd organism here.
    static int Interval(Vector3 position)
    {
        if (!s_hasCamera) return 1;
        float k = Mathf.InverseLerp(NearLod, FarLod, Vector3.Distance(s_cameraPosition, position));
        int interval = k <= 0f ? 1 : Mathf.Max(1, Mathf.RoundToInt(Mathf.Lerp(1f, FarInterval, k)));
        if (!OnScreen(position, VisibilityRadius)) interval *= OffscreenMultiplier;
        return Mathf.Clamp(interval, 1, MaxInterval);
    }

    void Compact()
    {
        if (!_dirty) return;
        _dirty = false;
        _entries.RemoveAll(e => e.organism is null);
        int n = 0;
        for (int i = 0; i < _walkers.Count; i++)
            if (!(_walkers[i] is null)) { _walkers[i].tickIndex = n; _walkers[n++] = _walkers[i]; }
        _walkers.RemoveRange(n, _walkers.Count - n);
    }
}
