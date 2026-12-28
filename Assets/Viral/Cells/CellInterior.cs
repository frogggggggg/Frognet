using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Profiling;

/// <summary>
/// What's inside a cell: nucleus (or not), organelles + their limit, stores (<see cref="Stores"/> rules). Rolled once
/// from its <see cref="CellProfile"/> in Awake (the streamer seeds UnityEngine.Random per entity) and kept as world state.
/// Metabolism per turn: uptake from the blood, upkeep, then each organelle kind's process, limited by inputs and room
/// for outputs. One static tick advances CellsPerFrame cells round-robin (each handed the time since its turn), shown
/// cells every frame; a streamed-in cell catches up on the time away (capped). Every flow is kept in a ledger (used /
/// made per organelle kind, moved per membrane <see cref="Port"/>) that CellInteriorView claims as motes.
/// Cost: O(CellsPerFrame) a frame at any cell count; per turn O(uptakes + organelle kinds) x slots.
/// </summary>
[DisallowMultipleComponent]
public class CellInterior : MonoBehaviour, IWorldState, INetSync
{
    [Serializable]
    public class Organelles
    {
        public OrganelleType type;
        public int count;
        [NonSerialized] public float activity;     // how hard they work, 0..1 (eased): runs the view's streams
        [NonSerialized] public float work, wanted; // cycles done / wanted since the last ease
        [NonSerialized] public float[] used, made; // units per input / output not yet shown (the view claims them)
    }

    /// <summary>A flow through the membrane (uptake, upkeep).</summary>
    public struct Port
    {
        public int key;           // uptake index, or UpkeepKey + upkeep index
        public Vector3 direction; // cell-local, unit
        public string substance;
        public float rate, target; // eased units per second (+ in / - out), and the rate eased toward
        public float lastFlow;    // Time.time of the last flow
        public float moved;       // units through it not yet shown
    }

    /// <summary>A virus's gene injected into the cell: shown in the nucleus view.</summary>
    [Serializable]
    public class Strand
    {
        public string code, name;
        public Color color;
        public bool took; // it works on this cell (its effect ran); else inert
    }

    const int CellsPerFrame = 32, MaxDna = 8, UpkeepKey = 1000;
    const float MaxStep = 2f, MaxCatchUp = 600f; // metabolism sub-step; time away made up on load (seconds)
    const float Ease = 0.6f, PortLinger = 0.5f;  // activity / port easing; a port with no flow this long closes
    const float MaxOwed = 50f;                    // unshown flow kept per ledger entry (an unwatched cell doesn't pile it up)

    [Tooltip("Empty: ViralBuildAssets.defaultCellProfile.")]
    public CellProfile profile;
    [Header("State (rolled from the profile)")]
    [SerializeField] bool rolled;
    [SerializeField] bool nucleus;
    [SerializeField, Min(0)] int limit;
    [SerializeField] int seed;
    public List<Organelles> organelles = new List<Organelles>();
    public List<StoreSlot> store = new List<StoreSlot>();
    [Tooltip("Foreign DNA inside it (injected genes), oldest first.")]
    public List<Strand> dna = new List<Strand>();

    static readonly List<CellInterior> All = new List<CellInterior>();
    static readonly Dictionary<Transform, CellInterior> s_byTransform = new Dictionary<Transform, CellInterior>();
    static readonly List<CellInterior> s_shown = new List<CellInterior>(); // advanced every frame
    static int s_next; // round-robin cursor
    static bool s_ticking; // TickAll is in the player loop (put back by the first OnEnable after a reload)

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { All.Clear(); s_byTransform.Clear(); s_shown.Clear(); s_next = 0; s_ticking = false; }

    [NonSerialized] readonly List<Port> _ports = new List<Port>();
    float _last;
    int _shownFrame = -1, _allIndex = -1;

    public CellProfile Profile => profile ? profile : profile = ViralBuildAssets.Instance ? ViralBuildAssets.Instance.defaultCellProfile : null;
    public bool HasNucleus => nucleus;
    /// <summary>Organelles its nucleus allows (0 without one).</summary>
    public int Limit => nucleus ? limit : 0;
    public int Seed => seed;
    public float Capacity => Profile ? Profile.capacity : 100f;
    public IReadOnlyList<Port> Ports => _ports;
    public string DisplayName => Profile ? Profile.displayName : "CELL";

    public int OrganelleCount
    {
        get
        {
            int n = 0;
            foreach (Organelles o in organelles) n += o.count;
            return n;
        }
    }

    void Awake() { if (!rolled) Roll(); }

    void OnEnable()
    {
        _allIndex = All.Count;
        All.Add(this);
        _last = Time.time;
        NetSyncs.Invalidate(this);
        if (!s_ticking) { s_ticking = true; PlayerLoopTick.Install(typeof(CellInterior), TickAll); }
    }

    void OnDisable() // swap-remove: thousands of streamed cells come and go
    {
        if (_allIndex < 0 || _allIndex >= All.Count || All[_allIndex] != this) _allIndex = All.IndexOf(this);
        if (_allIndex < 0) return;
        All[_allIndex] = All[All.Count - 1];
        All[_allIndex]._allIndex = _allIndex;
        All.RemoveAt(All.Count - 1);
        _allIndex = -1;
    }

    /// <summary>The cell a transform belongs to (a Surface marked isCell, or its child), given a CellInterior if it
    /// has none; null if not a cell.</summary>
    public static CellInterior For(Transform t)
    {
        if (!t) return null;
        if (s_byTransform.TryGetValue(t, out CellInterior known) && known) return known;
        Surface s = t.GetComponentInParent<Surface>();
        if (!s || !s.isCell) return null;
        if (!s.TryGetComponent(out CellInterior c)) c = s.gameObject.AddComponent<CellInterior>();
        return s_byTransform[t] = c;
    }

    // Random draw order matters (worlds are regenerated from the streamer's seed): seed, start amounts, nucleus.
    void Roll()
    {
        rolled = true;
        seed = UnityEngine.Random.Range(1, int.MaxValue);
        CellProfile p = Profile;
        if (!p) return;
        Stores.Fit(store, p.slots);
        foreach (CellProfile.StartAmount s in p.startWith)
            if (s != null) Add(SubstanceCatalog.Find(s.substance), UnityEngine.Random.Range(s.amount.x, s.amount.y));
        if (p.nucleus == CellProfile.NucleusRule.Always ||
            p.nucleus == CellProfile.NucleusRule.Chance && UnityEngine.Random.value < p.nucleusChance) GiveNucleus();
    }

    /// <summary>Rolls the organelle limit and fills it with the profile's starting organelles.</summary>
    public void GiveNucleus()
    {
        if (nucleus) return;
        CellProfile p = Profile;
        nucleus = true;
        limit = p ? Between(p.organelleLimit) : 0;
        if (!p) return;
        foreach (CellProfile.OrganelleStart o in p.organelles)
            if (o != null && o.type)
                for (int n = Between(o.count); n > 0 && AddOrganelle(o.type); n--) { }
    }

    static int Between(Vector2Int range) => UnityEngine.Random.Range(range.x, Mathf.Max(range.x, range.y) + 1);

    /// <summary>One more of 'type', if it has a nucleus, its profile allows it and there's room under the limit.</summary>
    public bool AddOrganelle(OrganelleType type)
    {
        if (!type || !nucleus || OrganelleCount >= limit || Profile && !Profile.Allows(type)) return false;
        foreach (Organelles o in organelles)
            if (o.type == type) { o.count++; return true; }
        organelles.Add(new Organelles { type = type, count = 1 });
        return true;
    }

    public float Total(string substance) => Stores.Total(store, substance);
    public float Room(string substance) => Stores.Room(store, Capacity, substance);
    public float Add(Substance s, float amount) => Stores.Add(store, Capacity, s, amount);
    public float Take(string substance, float amount) => Stores.Take(store, substance, amount);

    /// <summary>For the view: whole 'unit's through port i since it last asked (at most 'max'; the rest stays owed).</summary>
    public int ClaimPort(int i, float unit, int max)
    {
        if (i < 0 || i >= _ports.Count) return 0;
        Port p = _ports[i];
        int n = Claim(ref p.moved, unit, max);
        _ports[i] = p;
        return n;
    }

    /// <summary>Whole 'unit's out of 'owed' (at most 'max'), taken off it.</summary>
    public static int Claim(ref float owed, float unit, int max)
    {
        int n = Mathf.Min(max, Mathf.FloorToInt(owed / Mathf.Max(unit, 1e-4f)));
        if (n > 0) owed -= n * unit;
        return n;
    }

    /// <summary>Drops every unshown flow (the view starts watching).</summary>
    public void ForgetFlows()
    {
        foreach (Organelles o in organelles)
        {
            if (o.used != null) Array.Clear(o.used, 0, o.used.Length);
            if (o.made != null) Array.Clear(o.made, 0, o.made.Length);
        }
        for (int i = 0; i < _ports.Count; i++) { Port p = _ports[i]; p.moved = 0f; _ports[i] = p; }
    }

    /// <summary>The view shows it this frame: advanced every frame, so its streams move smoothly.</summary>
    public void MarkShown()
    {
        if (_shownFrame < Time.frameCount - 1 && !s_shown.Contains(this)) s_shown.Add(this);
        _shownFrame = Time.frameCount;
    }

    static void TickAll()
    {
        if (!Application.isPlaying || All.Count == 0) return;
        Profiler.BeginSample("CellInterior.Tick");
        int frame = Time.frameCount;
        for (int i = Mathf.Min(CellsPerFrame, All.Count); i > 0; i--)
        {
            if (s_next >= All.Count) s_next = 0;
            CellInterior c = All[s_next++];
            if (c && c._shownFrame < frame - 1) c.Advance();
        }
        for (int i = s_shown.Count - 1; i >= 0; i--)
        {
            CellInterior c = s_shown[i];
            if (c && c.isActiveAndEnabled && c._shownFrame >= frame - 1) c.Advance(); // shown this frame or the last
            else s_shown.RemoveAt(i);
        }
        Profiler.EndSample();
    }

    void Advance()
    {
        float now = Time.time, dt = now - _last;
        _last = now;
        if (dt <= 0f) return;
        Simulate(dt);
        float k = 1f - Mathf.Exp(-dt / Ease);
        foreach (Organelles o in organelles)
        {
            o.activity += ((o.wanted > 1e-6f ? Mathf.Clamp01(o.work / o.wanted) : 0f) - o.activity) * k;
            o.work = o.wanted = 0f;
        }
        for (int i = _ports.Count - 1; i >= 0; i--)
        {
            Port p = _ports[i];
            if (now - p.lastFlow > PortLinger) p.target = 0f;
            p.rate += (p.target - p.rate) * k;
            if (p.target == 0f && Mathf.Abs(p.rate) < 1e-3f) _ports.RemoveAt(i);
            else _ports[i] = p;
        }
    }

    // Uptake, upkeep, then every organelle's process, in sub-steps of at most MaxStep.
    void Simulate(float dt)
    {
        CellProfile p = Profile;
        if (!p) return;
        int steps = Mathf.Clamp(Mathf.CeilToInt(dt / MaxStep), 1, 16);
        float h = dt / steps;
        for (int step = 0; step < steps; step++)
        {
            for (int i = 0; i < p.uptake.Length; i++)
            {
                CellProfile.Uptake up = p.uptake[i];
                if (up == null || up.rate <= 0f) continue;
                float want = Mathf.Min(up.rate * h, up.upTo - Total(up.substance));
                float got = want > 0f ? Add(SubstanceCatalog.Find(up.substance), want) : 0f;
                Flow(i, up.substance, got / h, got);
            }
            for (int i = 0; p.upkeep != null && i < p.upkeep.Length; i++)
            {
                CellProfile.Upkeep up = p.upkeep[i];
                if (up == null || up.rate <= 0f) continue;
                float spent = Take(up.substance, up.rate * h);
                if (spent > 0f) Flow(UpkeepKey + i, up.substance, -spent / h, spent);
            }
            foreach (Organelles o in organelles) Run(o, h);
        }
    }

    // One organelle kind for h seconds: as many cycles as wanted, inputs allow and outputs have room for.
    void Run(Organelles o, float h)
    {
        OrganelleType type = o.type;
        if (!type || o.count <= 0) return;
        float wanted = o.count * h / type.cycleSeconds, cycles = wanted;
        foreach (SubstanceAmount a in type.inputs) if (a.amount > 0f) cycles = Mathf.Min(cycles, Total(a.substance) / a.amount);
        foreach (SubstanceAmount a in type.outputs) if (a.amount > 0f) cycles = Mathf.Min(cycles, Room(a.substance) / a.amount);
        o.wanted += wanted;
        if (cycles <= 1e-6f) return;
        if (o.used == null || o.used.Length != type.inputs.Length) o.used = new float[type.inputs.Length];
        if (o.made == null || o.made.Length != type.outputs.Length) o.made = new float[type.outputs.Length];
        for (int k = 0; k < type.inputs.Length; k++)
            o.used[k] = Mathf.Min(o.used[k] + Take(type.inputs[k].substance, type.inputs[k].amount * cycles), MaxOwed);
        for (int k = 0; k < type.outputs.Length; k++)
            o.made[k] = Mathf.Min(o.made[k] + Add(SubstanceCatalog.Find(type.outputs[k].substance), type.outputs[k].amount * cycles), MaxOwed);
        o.work += cycles;
    }

    // A membrane flow: crosses at a spot per key, picked from the seed.
    void Flow(int key, string substance, float rate, float amount)
    {
        float now = Time.time;
        for (int i = 0; i < _ports.Count; i++)
        {
            Port p = _ports[i];
            if (p.key != key || p.substance != substance) continue;
            p.target = rate;
            p.lastFlow = now;
            p.moved = Mathf.Min(p.moved + amount, MaxOwed);
            _ports[i] = p;
            return;
        }
        uint hash = (uint)(seed * 747796405 + key * 2891336453);
        float a = (hash & 0xffff) / 65535f * Mathf.PI * 2f, z = ((hash >> 16) & 0xffff) / 65535f * 0.8f - 0.4f, r = Mathf.Sqrt(1f - z * z);
        _ports.Add(new Port { key = key, direction = new Vector3(Mathf.Cos(a) * r, z, Mathf.Sin(a) * r), substance = substance,
                              target = rate, lastFlow = now, moved = amount });
    }

    /// <summary>A gene was delivered into this cell ('took': it works on it). Kept, at most MaxDna (oldest dropped).</summary>
    public void Receive(Genome.Gene gene, bool took)
    {
        if (gene == null) return;
        if (dna.Count >= MaxDna) dna.RemoveAt(0);
        dna.Add(new Strand { code = gene.code, name = gene.name, color = gene.color, took = took });
    }

    [Serializable]
    class Saved
    {
        public bool nucleus;
        public int limit, seed;
        public double clock;
        public List<string> types = new List<string>();
        public List<int> counts = new List<int>();
        public List<StoreSlot> store;
        public List<Strand> dna;
    }

    string IWorldState.SaveState()
    {
        var s = new Saved { nucleus = nucleus, limit = limit, seed = seed, clock = Vessel.Clock, store = store, dna = dna };
        foreach (Organelles o in organelles)
            if (o.type && o.count > 0) { s.types.Add(o.type.name); s.counts.Add(o.count); }
        return JsonUtility.ToJson(s);
    }

    void IWorldState.LoadState(string state)
    {
        Saved s;
        try { s = JsonUtility.FromJson<Saved>(state); }
        catch (ArgumentException) { return; }
        if (s == null) return;
        rolled = true;
        nucleus = s.nucleus;
        limit = s.limit;
        seed = s.seed;
        store = s.store ?? new List<StoreSlot>();
        dna = s.dna ?? new List<Strand>();
        if (Profile) Stores.Fit(store, Profile.slots);
        organelles.Clear();
        for (int i = 0; i < s.types.Count && i < s.counts.Count; i++)
        {
            OrganelleType type = Profile ? Profile.Organelle(s.types[i]) : null;
            if (type) organelles.Add(new Organelles { type = type, count = s.counts[i] });
        }
        _last = Time.time;
        double away = Vessel.Clock - s.clock;
        if (s.clock > 0.0 && away > 0.0) Simulate((float)Math.Min(away, MaxCatchUp));
    }

    public void Sync(NetSync s)
    {
        s.Value(ref nucleus);
        s.Value(ref limit);
        CellProfile profile = Profile;
        int kindCount = profile && profile.organelles != null ? profile.organelles.Length : 0;
        s.Value(ref kindCount);
        for (int i = 0; i < kindCount; i++)
        {
            OrganelleType type = profile && profile.organelles != null && i < profile.organelles.Length ? profile.organelles[i]?.type : null;
            int c = type ? CountOrganelle(type) : 0;
            s.Value(ref c);
            if (s.Reading && type) SetOrganelleCount(type, c);
        }
        int slotCount = store.Count;
        s.Value(ref slotCount);
        if (s.Reading) Stores.Fit(store, slotCount);
        for (int i = 0; i < slotCount; i++)
        {
            StoreSlot slot = store[i];
            int subCode = slot.Empty ? 0 : SubstanceCode(slot.substance);
            float qAmount = Mathf.Round(slot.amount * 2f) * 0.5f;
            s.Value(ref subCode);
            s.Value(ref qAmount);
            if (!s.Reading) continue;
            if (subCode == 0)
            {
                if (!slot.Empty) slot.Clear();
                continue;
            }
            string subName = CodeToSubstance(subCode);
            bool swapped = subName != null && slot.substance != subName;
            if (swapped)
            {
                Substance sub = SubstanceCatalog.Find(subName);
                slot.substance = sub.name;
                slot.code = sub.code;
                slot.color = sub.color;
            }
            if (swapped || Mathf.Abs(slot.amount - qAmount) > 0.55f) slot.amount = qAmount;
        }
        if (s.Reading && store.Count > slotCount) store.RemoveRange(slotCount, store.Count - slotCount);
    }

    int CountOrganelle(OrganelleType type)
    {
        foreach (Organelles o in organelles) if (o.type == type) return o.count;
        return 0;
    }

    void SetOrganelleCount(OrganelleType type, int count)
    {
        for (int i = 0; i < organelles.Count; i++)
        {
            if (organelles[i].type != type) continue;
            if (count <= 0) organelles.RemoveAt(i);
            else organelles[i].count = count;
            return;
        }
        if (count > 0) organelles.Add(new Organelles { type = type, count = count });
    }

    static int SubstanceCode(string name) => name switch
    {
        null or "" => 0,
        SubstanceCatalog.ATP => 1,
        SubstanceCatalog.Oxygen => 2,
        SubstanceCatalog.Glucose => 3,
        SubstanceCatalog.Protein => 4,
        _ => -1,
    };

    static string CodeToSubstance(int code) => code switch
    {
        1 => SubstanceCatalog.ATP,
        2 => SubstanceCatalog.Oxygen,
        3 => SubstanceCatalog.Glucose,
        4 => SubstanceCatalog.Protein,
        _ => null,
    };

    bool IWorldState.Pinned => false;
}
