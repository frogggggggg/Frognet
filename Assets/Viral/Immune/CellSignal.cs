using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// A cell's alarm: how loudly it calls the immune system. Raised by viral activity (ImmuneSystem), halves every
/// ImmuneSystem.HalfLife; loud cells pull antibodies. <see cref="Silence"/>d for good once it's yours. Added on demand
/// (<see cref="For"/>); streamed and saved with its cell (IWorldState).
/// </summary>
public class CellSignal : MonoBehaviour, ICompletable, IWorldState, INetSync
{
    const float MaxSignal = 100f;

    /// <summary>Current strength, 0..100.</summary>
    [field: SerializeField, HideInInspector] public float Signal { get; private set; } // serialized: survives a script reload
    /// <summary>Taken over (a gene silenced it): no signal, no alarm motes, from now on.</summary>
    [field: SerializeField, HideInInspector] public bool Converted { get; private set; }
    bool ICompletable.Complete => Converted; // a task on this cell is done once it is yours
    /// <summary>Where the activity was last, on the cell (world).</summary>
    public Vector3 Hotspot => transform.TransformPoint(_hotspot);

    public static readonly List<CellSignal> All = new List<CellSignal>();
    static readonly Dictionary<Transform, CellSignal> s_byTransform = new Dictionary<Transform, CellSignal>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        All.Clear();
        s_byTransform.Clear();
    }

    Renderer _renderer;
    Vector3 _hotspot;

    // The alarm shown on the cell itself (CellSignalGlow.hlsl): a soft inflamed flush round the hotspot (gliding to it),
    // full at GlowFull signal (the user found the old amber motes hard to notice and out of place). Written into the
    // renderer's property block only when it changes visibly (10 Hz from ImmuneSystem).
    const float GlowFrom = 1f, GlowFull = 30f;
    static readonly int SignalId = Shader.PropertyToID("_CellSignal");
    [System.NonSerialized] MaterialPropertyBlock _block;
    [System.NonSerialized] float _shownLevel = -1f;
    [System.NonSerialized] Vector3 _shownSpot;

    /// <summary>Multiplayer: the host's alarm level and hotspot (its immune system is the one that answers).</summary>
    public void Sync(NetSync s)
    {
        float signal = Signal;
        bool converted = Converted;
        s.Value(ref signal); s.Value(ref converted); s.Value(ref _hotspot);
        if (!s.Reading) return;
        Signal = signal;
        Converted = converted;
    }

    void OnEnable() => All.Add(this);
    void OnDisable() => All.Remove(this);

    /// <summary>The cell a transform belongs to (a Surface, its renderer or a child of either), given a CellSignal
    /// if it has none. Null if it isn't a cell.</summary>
    public static CellSignal For(Transform t)
    {
        if (!t) return null;
        if (s_byTransform.TryGetValue(t, out CellSignal known) && known) return known;
        Surface s = t.GetComponentInParent<Surface>();
        if (!s || !s.isCell) return null;
        if (!s.TryGetComponent(out CellSignal c)) c = s.gameObject.AddComponent<CellSignal>();
        return s_byTransform[t] = c;
    }

    /// <summary>More activity: 'amount' more signal, around 'where' (world).</summary>
    public void Raise(float amount, Vector3 where)
    {
        if (Converted || amount <= 0f) return;
        Signal = Mathf.Min(MaxSignal, Signal + amount);
        _hotspot = Vector3.Lerp(_hotspot, transform.InverseTransformPoint(where), _hotspot == Vector3.zero ? 1f : 0.2f);
    }

    /// <summary>Dies away over 'dt' seconds.</summary>
    public void Decay(float dt) => Signal = Converted ? 0f : Signal * Mathf.Pow(0.5f, dt / ImmuneSystem.HalfLife);

    /// <summary>Stops it calling the immune system for good (it's yours now).</summary>
    public void Silence()
    {
        Converted = true;
        Signal = 0f;
    }

    [System.Serializable]
    struct Saved { public float signal; public Vector3 hotspot; public bool converted; public double time; }

    string IWorldState.SaveState() => Converted || Signal > 0.01f
        ? JsonUtility.ToJson(new Saved { signal = Signal, hotspot = _hotspot, converted = Converted, time = Vessel.Clock })
        : "";

    // Stored, it died away as it would have live (by the vessel clock: no time passes over a save and load).
    void IWorldState.LoadState(string state)
    {
        Saved s = JsonUtility.FromJson<Saved>(state);
        Signal = Mathf.Clamp(s.signal, 0f, MaxSignal);
        _hotspot = s.hotspot;
        float away = (float)(Vessel.Clock - s.time);
        if (away > 0f) Decay(away);
        if (s.converted) Silence();
    }

    bool IWorldState.Pinned => false;

    /// <summary>Its bounding sphere (world): centre, and the radius inside its flattest side (kept outside it, nothing
    /// hovers far off a cube's faces).</summary>
    public Vector3 Centre(out float radius)
    {
        if (!_renderer) _renderer = GetComponentInChildren<Renderer>();
        if (!_renderer) { radius = 1f; return transform.position; }
        Bounds b = _renderer.bounds;
        radius = Mathf.Min(b.extents.x, Mathf.Min(b.extents.y, b.extents.z));
        return b.center;
    }

    /// <summary>Puts the alarm on the cell's surface (its renderer's `_CellSignal`): only when it changed visibly.</summary>
    public void ShowGlow()
    {
        float level = Converted ? 0f : Mathf.Clamp01((Signal - GlowFrom) / (GlowFull - GlowFrom));
        // The shown spot glides toward the hotspot (it jumped with every raise: the glow teleported).
        Vector3 spot = _shownLevel <= 0f ? _hotspot : Vector3.Lerp(_shownSpot, _hotspot, 0.15f);
        if (Mathf.Abs(level - _shownLevel) < 0.02f && (spot - _shownSpot).sqrMagnitude < 0.0025f && (level > 0f || _shownLevel == 0f)) return;
        if (!_renderer) _renderer = GetComponentInChildren<Renderer>();
        if (!_renderer) return;
        _shownLevel = level;
        _shownSpot = spot;
        Vector3 local = _renderer.transform.InverseTransformPoint(transform.TransformPoint(_shownSpot));
        _block ??= new MaterialPropertyBlock();
        _renderer.GetPropertyBlock(_block);
        _block.SetVector(SignalId, new Vector4(local.x, local.y, local.z, level));
        _renderer.SetPropertyBlock(_block);
    }
}
