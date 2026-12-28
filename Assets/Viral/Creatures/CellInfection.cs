using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// A cell a pathogen got into (on its Surface object only while infected: having one is what "infected" means, <see
/// cref="On"/>). Inside for sacrificeDelay, then infected (tendrils, ImmuneSystem.Alarm every 0.5 s), then it bursts
/// with new ones (<see cref="Yield"/>, capped). Vessel clock, so it keeps incubating while streamed out.
/// Cost: one Update per infected cell (bounded by RoundVirusAI's MaxInfections).
/// </summary>
public class CellInfection : MonoBehaviour, IWorldState
{
    /// <summary>What a pathogen does once inside a cell: carried by it (RoundVirusAI.strain), copied in, saved. A new
    /// pathogen kind is a prefab with its own strain.</summary>
    [Serializable]
    public class Strain
    {
        [Tooltip("What bursts out: the prefab's name (WorldStreamer catalog key; else ViralBuildAssets.pathogens).")]
        public string key = "RoundVirus";
        [Min(0f), Tooltip("Seconds inside before it gives itself up and the cell is infected.")] public float sacrificeDelay = 3f;
        [Tooltip("Seconds from infection to the burst (random in this range).")] public Vector2 incubation = new Vector2(25f, 40f);
        [Tooltip("How many come out of a burst with none of them around; fewer as they crowd.")] public Vector2Int yield = new Vector2Int(2, 4);
        [Min(1), Tooltip("Live ones (+ infected cells) around the player at which bursts yield nothing more.")] public int maxPopulation = 24;
        [Min(0f), Tooltip("Signal per second an infected cell raises: it calls the defences.")] public float signal = 3f;
        [Min(0f), Tooltip("Speed (m/s) the new ones are flung out at, on top of the cell's.")] public float burstSpeed = 8f;
        [Tooltip("Colour of the tendrils creeping over an infected cell.")] public Color color = new Color(0.55f, 0.9f, 0.12f);
    }

    // Everything it is, saved as is (IWorldState) and serialized so a script reload keeps it.
    [Serializable]
    struct State { public Strain strain; public Vector3 site, normal; public double infectAt, burstAt; public bool infected; }

    /// <summary>Every infected cell.</summary>
    public static readonly List<CellInfection> All = new List<CellInfection>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { All.Clear(); }

    /// <summary>Clock the infection runs on: the vessel's (keeps going while streamed out, saved), else game time.</summary>
    public static double Now => Vessel.Active ? Vessel.Clock : Time.timeAsDouble;

    /// <summary>Whether 'cell' has a pathogen in it (inside or infected).</summary>
    public static bool On(Surface cell) => cell && cell.TryGetComponent(out CellInfection i) && i.enabled;

    [SerializeField] State _s; // site / normal in the cell's transform space
    [NonSerialized] float _nextAlarm;

    public bool Infected => _s.infected;
    Vector3 Site => transform.TransformPoint(_s.site);
    Vector3 Normal => transform.TransformDirection(_s.normal).normalized;

    void OnEnable() => All.Add(this);
    void OnDisable() => All.Remove(this);

    /// <summary>A pathogen of 'strain' got into 'cell' at 'at' (world, on its surface, 'normal' out of it). Null if it
    /// isn't a cell or already has one in it.</summary>
    /// <summary>The strain with this key (a pathogen prefab's or a swarm kind's), or null: network events name strains.</summary>
    public static Strain StrainOf(string key)
    {
        ViralBuildAssets assets = ViralBuildAssets.Instance;
        if (!assets || string.IsNullOrEmpty(key)) return null;
        foreach (GameObject[] list in new[] { assets.pathogens, assets.agentKinds })
            if (list != null)
                foreach (GameObject p in list)
                    if (p && p.TryGetComponent(out RoundVirusAI ai) && ai.strain != null && ai.strain.key == key) return ai.strain;
        return null;
    }

    public static CellInfection Begin(Surface cell, Vector3 at, Vector3 normal, Strain strain, float incubation = -1f, double startClock = -1.0)
    {
        if (!cell || !cell.isCell || On(cell) || strain == null) return null;
        if (incubation < 0f) incubation = UnityEngine.Random.Range(strain.incubation.x, strain.incubation.y);
        if (startClock < 0.0) startClock = Now;
        var e = new NetWorldEvent { kind = (byte)WorldEvents.Kind.Infect, uid = WorldEvents.UidOf(cell), point = at, normal = normal, a = incubation, time = startClock, text = strain.key };
        if (!WorldEvents.Applying && NetSession.Active && !NetSession.IsHost && e.uid != 0)
            cell.AddImpact(at, 4f); // immediate local surface ripple while host confirms
        if (WorldEvents.Intercept(e)) return null; // a client asked the host
        var i = cell.gameObject.AddComponent<CellInfection>();
        double infectAt = startClock + strain.sacrificeDelay;
        i._s = new State
        {
            strain = strain, site = cell.transform.InverseTransformPoint(at), normal = cell.transform.InverseTransformDirection(normal),
            infectAt = infectAt, burstAt = infectAt + incubation,
        };
        cell.AddImpact(at, 4f); // a small shiver as it closes over
        return i;
    }

    void Update()
    {
        if (_s.strain == null || string.IsNullOrEmpty(_s.strain.key)) { Destroy(this); return; } // a bad load
        double now = Now;
        if (!_s.infected)
        {
            if (now < _s.infectAt) return;
            _s.infected = true;
            // The tendrils' front reaches round the cell's far side about when it bursts.
            if (TryGetComponent(out Surface surface) && !surface.Infected)
                surface.Infect(Site, Normal, _s.strain.color, Mathf.Max(1f, (float)(_s.burstAt - now) * 0.4f));
            ImmuneSystem.Alarm(transform, Site, Normal, _s.strain.signal * 3f);
            return;
        }
        if (Time.time >= _nextAlarm)
        {
            _nextAlarm = Time.time + 0.5f;
            ImmuneSystem.Alarm(transform, Site, Normal, _s.strain.signal * 0.5f);
        }
        if (now >= _s.burstAt && NetIds.Authority) Burst();
    }

    void Burst()
    {
        enabled = false; // once
        Vector3 site = Site;
        Bounds b = TryGetComponent(out Surface surface) && surface.Renderer ? surface.Renderer.bounds : new Bounds(transform.position, Vector3.one * 2f);
        float radius = Mathf.Min(b.extents.x, Mathf.Min(b.extents.y, b.extents.z));
        Vector3 velocity = TryGetComponent(out Rigidbody rb) && !rb.isKinematic ? rb.linearVelocity : Vessel.FlowAt(b.center);
        int count = Yield(_s.strain);
        ImmuneSystem.Lysed(transform, site, Normal); // before it goes: the alarm comes from the cell
        if (CellBurst.Kill(transform, site)) Release(_s.strain, count, b.center, radius, (site - b.center).normalized, velocity);
        Destroy(this);
    }

    /// <summary>How many come out of a burst now: the strain's yield, thinned as the population nears its cap (none at
    /// it) and never past it. So an outbreak levels off instead of growing exponentially.</summary>
    public static int Yield(Strain strain)
    {
        int live = RoundVirusAI.All.Count + All.Count + Swarm.CountOf(Swarm.KindOf(strain.key)); // other infected cells will burst too (a bursting one has left All)
        float crowd = Mathf.Clamp01((float)live / strain.maxPopulation);
        int n = Mathf.RoundToInt(UnityEngine.Random.Range(strain.yield.x, strain.yield.y + 1) * (1f - crowd * crowd));
        return Mathf.Clamp(n, 0, Mathf.Max(0, strain.maxPopulation - live));
    }

    // The new ones come out as the membrane tears (CellBurst's swell + half the break), from the middle outward, mostly
    // out of the side they went in.
    static async void Release(Strain strain, int count, Vector3 centre, float radius, Vector3 entry, Vector3 velocity)
    {
        if (count <= 0) return;
        const float delay = CellBurst.Swell + CellBurst.Break * 0.5f;
        await Awaitable.WaitForSecondsAsync(delay);
        centre += velocity * delay; // the cell drifted on meanwhile
        for (int k = 0; k < count; k++)
        {
            Vector3 dir = (UnityEngine.Random.onUnitSphere + entry * 0.6f).normalized;
            Vector3 at = centre + dir * (radius * 0.8f), v = velocity + dir * strain.burstSpeed * UnityEngine.Random.Range(0.7f, 1.2f);
            int kind = Swarm.KindOf(strain.key); // a swarm kind: born an agent, else the GameObject pathogen
            if (kind >= 0) Swarm.Add(kind, at, v);
            else RoundVirusAI.Spawn(strain.key, at, v);
        }
    }

    string IWorldState.SaveState() => _s.strain == null || !enabled ? "" : JsonUtility.ToJson(_s);

    // The tendrils come back with the Surface (its own state); a cell whose time ran out while away bursts at once.
    void IWorldState.LoadState(string state)
    {
        _s = JsonUtility.FromJson<State>(state);
        _s.burstAt = Math.Max(_s.burstAt, Now + 1.0); // seen burst, not mid-spawn
    }

    bool IWorldState.Pinned => false;
}
