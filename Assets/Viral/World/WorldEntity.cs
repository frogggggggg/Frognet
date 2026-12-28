using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>A component's own state kept when its object is streamed out or saved (transform, scale, velocity and
/// mass are kept for everything already). Stored keyed by type name; empty = nothing stored.</summary>
public interface IWorldState
{
    string SaveState();
    /// <summary>Right after a spawn from a record / a load, with what SaveState gave (never empty).</summary>
    void LoadState(string state);
    /// <summary>Busy (a white cell swallowing something...): not streamed out while set.</summary>
    bool Pinned { get; }
}

/// <summary>
/// An object the WorldStreamer owns: catalog prefab (key), seed (it comes back looking the same) and uid (SaveRef
/// "e:uid"). Added on spawn; in the streamer's live list while enabled. Destroyed by the game = gone for good.
/// </summary>
[DisallowMultipleComponent]
public sealed class WorldEntity : MonoBehaviour
{
    public string key;
    public int seed;
    public long uid;

    /// <summary>Rendering layer bit on its renderers: per-renderer shaders (cells) dissolve only these at the streaming
    /// edge (StreamFade.hlsl), never hand-placed scenery.</summary>
    public const uint StreamedLayer = 1u << 30;
    static readonly List<Renderer> s_renderers = new List<Renderer>(); // static-ok: scratch, cleared after each use
    static readonly List<WorldEntity> s_popping = new List<WorldEntity>(); // static-ok: cleared in ResetStatics
    [System.NonSerialized] Vector3 _targetScale;
    [System.NonSerialized] float _popAt = -1f;
    const float PopDuration = 0.28f;

    [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => s_popping.Clear();

    [NonSerialized] internal int index = -1; // in WorldStreamer's live list (rebuilt from OnEnable after a reload)
    // Serialized (hidden) so a mid-play script reload keeps them. farLook: FarField's stand-in.
    [SerializeField, HideInInspector] internal int farLook = -1;
    [SerializeField, HideInInspector] Rigidbody _body;
    [SerializeField, HideInInspector] bool _drifts;
    [NonSerialized] IWorldState[] _states; // found again on use (after a reload, or a state added)
    [NonSerialized] Transform _t;

    public Transform T => _t ? _t : _t = transform;
    /// <summary>A client showing the host's copy (NetMirror): whatever ticks it skips it (NetIds.Mirrored).</summary>
    public bool Mirrored { get; internal set; }
    /// <summary>Moved by a formula every machine shares (Glide): never pose-mirrored, only its state when it changes.</summary>
    public bool Formula { get; internal set; }
    /// <summary>A client: when the host last mentioned this formula thing (NetMirror); 0 = not yet looked at.</summary>
    [NonSerialized] internal float heardAt;
    [SerializeField, HideInInspector] Glide _glide;
    [NonSerialized] internal NetSyncs syncs; // its INetSync components (NetMirror)
    public Rigidbody Body => _body;

    // Past the render distance the far field draws this one (WorldStreamer.DrawNearOnly): its own renderers are off. Only
    // the renderers that were drawing to begin with are switched (managers' hidden ones, white cells / chunks, stay off).
    [System.NonSerialized] Renderer[] _drawn;
    [System.NonSerialized] bool _drawnFar;

    internal void DrawnFar(bool far)
    {
        if (_drawn == null)
        {
            Renderer[] all = GetComponentsInChildren<Renderer>(true);
            int k = 0;
            for (int i = 0; i < all.Length; i++) if (!all[i].forceRenderingOff) all[k++] = all[i];
            System.Array.Resize(ref all, k);
            _drawn = all;
        }
        if (far == _drawnFar) return;
        _drawnFar = far;
        for (int i = 0; i < _drawn.Length; i++) if (_drawn[i]) _drawn[i].forceRenderingOff = far;
    }
    /// <summary>A loose body the Vessel drags with the blood (Organisms fly relative to it themselves).</summary>
    public bool Drifts => _drifts;

    void OnEnable() => WorldStreamer.Track(this);

    void OnDisable()
    {
        if (_popAt >= 0f)
        {
            _popAt = -1f;
            T.localScale = _targetScale;
            s_popping.Remove(this);
        }
        WorldStreamer.Untrack(this);
    }

    internal void BeginPopIn(Vector3 targetScale)
    {
        _targetScale = targetScale;
        if (_popAt < 0f) s_popping.Add(this);
        _popAt = Time.time;
        T.localScale = targetScale * 0.05f;
    }

    internal static void StepPopping()
    {
        if (s_popping.Count == 0) return;
        float now = Time.time;
        for (int i = s_popping.Count - 1; i >= 0; i--)
        {
            WorldEntity e = s_popping[i];
            if (!e || e._popAt < 0f)
            {
                s_popping.RemoveAt(i);
                continue;
            }
            float u = Mathf.Clamp01((now - e._popAt) / PopDuration);
            if (u >= 1f)
            {
                e._popAt = -1f;
                e.T.localScale = e._targetScale;
                s_popping.RemoveAt(i);
                continue;
            }
            float ease = 1f - (1f - u) * (1f - u) * (1f - u);
            e.T.localScale = e._targetScale * Mathf.Lerp(0.05f, 1f, ease);
        }
    }

    internal void Bind()
    {
        _t = transform;
        TryGetComponent(out _body); // Try*: a failed GetComponent allocates an error object in the editor
        _states = null;
        _drifts = _body && !TryGetComponent(out Organism _);
        // A loose cell moves by formula (Glide), not physics: kinematic, posed by the clock (World/CLAUDE.md).
        if (_drifts && !_body.isKinematic && TryGetComponent(out Surface surface) && surface.isCell && !TryGetComponent(out _glide))
            _glide = gameObject.AddComponent<Glide>();
        // Interpolated near the camera only (the Vessel's drag loop toggles it): uninterpolated drifters judder.
        if (_drifts && !_body.isKinematic)
            _body.interpolation = Vessel.Interpolates(T.position) ? RigidbodyInterpolation.Interpolate : RigidbodyInterpolation.None;
        GetComponentsInChildren(true, s_renderers);
        foreach (Renderer r in s_renderers) r.renderingLayerMask |= StreamedLayer;
        s_renderers.Clear();
    }

    /// <summary>Held (reparented off the world root: swallowed, carried) or busy: stays loaded.</summary>
    public bool Pinned
    {
        get
        {
            if (T.parent != WorldStreamer.Root) return true;
            foreach (IWorldState s in _states ??= GetComponents<IWorldState>())
                if (s != null && s.Pinned) return true;
            return false;
        }
    }

    /// <summary>On its way out (bursting, being swallowed): not worth saving.</summary>
    public bool Dying => CellBurst.Bursting(T) || (TryGetComponent(out Organism o) && WhiteBloodCells.Captured(o));

    // Velocities are kept relative to the blood: the world frame turns with the blood round the player, so a
    // world-space velocity belongs to the frame of its day (a body by the wall came back ~30 m/s off).
    public WorldStreamer.EntityRecord Capture() => CaptureInto(new WorldStreamer.EntityRecord());

    /// <summary>Capture into a fresh (or freshly reset, pooled) record.</summary>
    internal WorldStreamer.EntityRecord CaptureInto(WorldStreamer.EntityRecord r)
    {
        r.key = key;
        r.seed = seed;
        r.uid = uid;
        r.position = T.position;
        r.rotation = T.rotation;
        r.scale = _popAt >= 0f ? _targetScale : T.localScale;
        if (_body)
        {
            r.mass = _body.mass;
            if (_glide) { _glide.Evaluate(Vessel.Clock, out _, out _, out r.velocity, out r.spin); } // relative to the blood already
            else if (!_body.isKinematic) { r.velocity = _body.linearVelocity - Vessel.FlowAt(T.position); r.spin = _body.angularVelocity; }
        }
        WorldStates.Capture(gameObject, ref r.stateKeys, ref r.states);
        return r;
    }

    internal void Apply(WorldStreamer.EntityRecord r)
    {
        if (_body)
        {
            if (r.mass > 0f) _body.mass = r.mass;
            if (_glide) _glide.Begin(r.position, r.rotation, r.velocity, r.spin); // on its formula from the record
            else if (!_body.isKinematic) { _body.linearVelocity = r.velocity + Vessel.FlowAt(r.position); _body.angularVelocity = r.spin; }
        }
        if (WorldStates.Apply(gameObject, r.stateKeys, r.states)) _states = null; // one was added
    }
}

/// <summary>
/// Every <see cref="IWorldState"/> on an object as (type name, state) pairs: what streaming and saves keep. Keyed by
/// type, so one added on demand (CellSignal) comes back (added again). Cost: a GetComponents + the states' strings.
/// </summary>
public static class WorldStates
{
    static readonly List<IWorldState> s_states = new List<IWorldState>();          // static-ok: scratch
    static readonly Dictionary<Type, string> s_names = new Dictionary<Type, string>(); // static-ok: cache of type names
    static readonly Dictionary<string, Type> s_types = new Dictionary<string, Type>(); // static-ok: cache of name lookups

    /// <summary>The object's non-empty states into keys / states (left null when there are none).</summary>
    public static void Capture(GameObject go, ref List<string> keys, ref List<string> states)
    {
        keys = states = null;
        go.GetComponents(s_states);
        foreach (IWorldState s in s_states)
        {
            if (s == null || (s is Behaviour b && !b)) continue;
            string state = s.SaveState();
            if (string.IsNullOrEmpty(state)) continue;
            (keys ??= new List<string>(2)).Add(NameOf(s));
            (states ??= new List<string>(2)).Add(state);
        }
        s_states.Clear();
    }

    /// <summary>Hands each state to its component, adding one that's missing. True if one was added. A throwing
    /// LoadState is logged: one bad state mustn't stop the object, or the rest, coming back.</summary>
    public static bool Apply(GameObject go, List<string> keys, List<string> states)
    {
        if (keys == null || states == null) return false;
        go.GetComponents(s_states);
        bool added = false;
        for (int i = 0; i < keys.Count && i < states.Count; i++)
        {
            if (string.IsNullOrEmpty(states[i])) continue;
            IWorldState into = null;
            foreach (IWorldState s in s_states)
                if (s != null && NameOf(s) == keys[i]) { into = s; break; }
            if (into == null && TypeOf(keys[i]) is Type t)
            {
                into = (IWorldState)go.AddComponent(t);
                added = true;
            }
            try { into?.LoadState(states[i]); }
            catch (Exception e) { Debug.LogException(e, go); }
        }
        s_states.Clear();
        return added;
    }

    static string NameOf(IWorldState s)
    {
        Type t = s.GetType();
        if (!s_names.TryGetValue(t, out string name)) s_names[t] = name = t.Name;
        return name;
    }

    // A concrete IWorldState MonoBehaviour of that name in this assembly, or null.
    static Type TypeOf(string name)
    {
        if (s_types.TryGetValue(name, out Type t)) return t;
        t = typeof(WorldStates).Assembly.GetType(name);
        if (t != null && (!typeof(MonoBehaviour).IsAssignableFrom(t) || !typeof(IWorldState).IsAssignableFrom(t) || t.IsAbstract)) t = null;
        return s_types[name] = t;
    }
}
