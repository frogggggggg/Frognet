using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Impact ripples on a Surface: renderer-local point (so they ride it), start, strength; the cell shader draws them
/// from a MaterialPropertyBlock set on the first impact (a never-hit surface stays SRP-batchable). Up to MaxRipples,
/// faded ones dropped, the weakest replaced when full, near-simultaneous nearby impacts merged. RippleField uploads the
/// same ripples globally, so riders (legs, ropes, bodies) follow the same waves.
/// </summary>
public partial class Surface
{
    const int MaxRipples = 64; // = RIPPLE_COUNT (BloodCellCore.hlsl)
    const float MergeDistance = 0.6f, MergeTime = 0.1f; // impacts this near, this soon, combine
    const float GoneAmplitude = 5e-4f; // a ripple is gone once its peak is below this (world units)

    [Tooltip("Impact speed that gives strength 1 (not clamped: twice as fast = 2).")]
    public float referenceSpeed = 8f;

    static readonly int PointsId = Shader.PropertyToID("_RipplePoints"), ValuesId = Shader.PropertyToID("_RippleValues"),
                        CountId = Shader.PropertyToID("_RippleCount");

    internal struct Ripple { public Vector3 local; public float start, strength, end; }

    /// <summary>The wave as the material shapes it (its _Ripple* values), read on each impact.</summary>
    internal struct WaveShape { public float amplitude, k, speed, invW2, decay, r0, ramp; public Vector3 centre; }

    // Not serialized: a script reload starts them over (serialized, the arrays came back empty, not null).
    [System.NonSerialized] internal Ripple[] _ripples;
    [System.NonSerialized] internal int _rippleCount;
    [System.NonSerialized] internal WaveShape _wave;
    [System.NonSerialized] Vector4[] _points, _values; // always full length: the first upload fixes the array size
    [System.NonSerialized] MaterialPropertyBlock _block;
    [System.NonSerialized] float _nextExpiry = float.PositiveInfinity;
    [System.NonSerialized] bool _rippling;

    // Surfaces with live ripples (RippleField reads them). One static tick a frame (player loop Update) drops their
    // faded ripples and runs the collider LOD: an Update() per Surface was ~1000 script calls a frame.
    internal static readonly List<Surface> s_rippling = new List<Surface>();
    static bool s_ticking;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetTick() { s_rippling.Clear(); s_ticking = false; }

    // From OnEnable while not installed (a script reload drops the loop's delegates and brings the flag back false).
    static void EnsureTick()
    {
        if (s_ticking) return;
        s_ticking = true;
        PlayerLoopTick.Install(typeof(Surface), TickAll);
        RippleField.EnsureUpload();
    }

    static void TickAll()
    {
        if (!Application.isPlaying) return;
        StepColliderLod();
        float now = Time.time;
        for (int i = s_rippling.Count - 1; i >= 0; i--)
        {
            Surface s = s_rippling[i];
            if (s && s._rippleCount > 0 && now < s._nextExpiry) continue;
            if (s)
            {
                s.DropFaded(now);
                s.PushRipples();
                if (s._rippleCount > 0) continue;
                s._rippling = false;
            }
            s_rippling[i] = s_rippling[s_rippling.Count - 1];
            s_rippling.RemoveAt(s_rippling.Count - 1);
        }
    }

    void EnsureRipples()
    {
        _ripples ??= new Ripple[MaxRipples];
        _points ??= new Vector4[MaxRipples];
        _values ??= new Vector4[MaxRipples];
        _block ??= new MaterialPropertyBlock();
    }

    /// <summary>A ripple everyone sees: made here and shared (WorldEvents.Ripple) in a session. Call it only on the
    /// machine that causes it (Organism.Emits: a player's owner, whoever simulates anything else); the others get the
    /// event. Each machine making its own missed whatever it never simulated live (a remote player's jump arrives in a
    /// corrected snapshot; clients don't tick mirrored AI).</summary>
    public void Impact(Vector3 worldPoint, float impactSpeed)
    {
        if (isVesselWall) return;
        AddImpact(worldPoint, impactSpeed);
        if (!NetSession.Active || WorldEvents.Applying) return;
        long uid = NetIds.Of(this);
        if (uid != 0)
            WorldEvents.Share(new NetWorldEvent
            {
                kind = (byte)WorldEvents.Kind.Ripple, uid = uid, point = Space.InverseTransformPoint(worldPoint), a = impactSpeed,
            });
    }

    /// <summary>Starts a ripple of strength impactSpeed / referenceSpeed (not clamped), here only (see Impact).</summary>
    public void AddImpact(Vector3 worldPoint, float impactSpeed)
    {
        if (isVesselWall) return;
        float strength = referenceSpeed > 0f ? impactSpeed / referenceSpeed : impactSpeed;
        if (strength <= 0f) return;
        EnsureRipples();
        ReadWave();
        Transform space = Space;
        Vector3 local = space.InverseTransformPoint(worldPoint);
        float now = Time.time;
        DropFaded(now);

        // Fold into a ripple that started moments ago nearby: strengths add like energy (a pack landing together
        // makes a bigger ripple, not ten times bigger).
        bool merged = false;
        for (int i = 0; i < _rippleCount && !merged; i++)
        {
            ref Ripple r = ref _ripples[i];
            if (now - r.start > MergeTime || (space.TransformPoint(r.local) - worldPoint).sqrMagnitude > MergeDistance * MergeDistance) continue;
            r.local = (r.local * r.strength + local * strength) / (r.strength + strength);
            r.strength = Mathf.Sqrt(r.strength * r.strength + strength * strength);
            r.end = End(r.start, r.strength);
            merged = true;
        }
        if (!merged)
        {
            int slot = _rippleCount < MaxRipples ? _rippleCount++ : Weakest(now);
            _ripples[slot] = new Ripple { local = local, start = now, strength = strength, end = End(now, strength) };
        }
        _nextExpiry = EarliestEnd();
        PushRipples();
        if (!_rippling) { _rippling = true; s_rippling.Add(this); }
    }

    void ReadWave()
    {
        MeshRenderer r = Renderer;
        Material m = r ? r.sharedMaterial : null;
        float wavelength = Mathf.Max(Get("_RippleWavelength", 0.7f), 1e-3f), width = Mathf.Max(Get("_RippleWidth", 0.9f), 1e-2f);
        _wave = new WaveShape
        {
            amplitude = Get("_RippleAmplitude", 0.12f), decay = Get("_RippleDecay", 1.5f), speed = Get("_RippleSpeed", 2.5f),
            k = Mathf.PI * 2f / wavelength, invW2 = 1f / (width * width), ramp = wavelength * 0.25f,
            r0 = Mathf.Max(0f, Get("_RippleInitialRadius", 0.12f)), centre = r ? r.localBounds.center : Vector3.zero,
        };
        float Get(string name, float fallback) => m && m.HasProperty(name) ? m.GetFloat(name) : fallback;
    }

    // The ripple showing least right now.
    int Weakest(float now)
    {
        int weakest = 0;
        float least = float.MaxValue;
        for (int i = 0; i < _rippleCount; i++)
        {
            float current = _ripples[i].strength * Mathf.Exp(-(now - _ripples[i].start) * _wave.decay);
            if (current < least) { least = current; weakest = i; }
        }
        return weakest;
    }

    void DropFaded(float now)
    {
        int kept = 0;
        for (int i = 0; i < _rippleCount; i++)
            if (now < _ripples[i].end) _ripples[kept++] = _ripples[i];
        _rippleCount = kept;
        _nextExpiry = EarliestEnd();
    }

    float EarliestEnd()
    {
        float earliest = float.PositiveInfinity;
        for (int i = 0; i < _rippleCount; i++) earliest = Mathf.Min(earliest, _ripples[i].end);
        return earliest;
    }

    // When the peak falls below GoneAmplitude.
    float End(float start, float strength) => _wave.decay <= 0f ? start + 60f
        : start + Mathf.Max(0f, Mathf.Log(Mathf.Max(strength * _wave.amplitude, GoneAmplitude) / GoneAmplitude) / _wave.decay);

    void PushRipples()
    {
        MeshRenderer r = Renderer;
        if (!r) return;
        for (int i = 0; i < MaxRipples; i++)
        {
            Ripple rip = i < _rippleCount ? _ripples[i] : default;
            _points[i] = new Vector4(rip.local.x, rip.local.y, rip.local.z, rip.start);
            _values[i] = new Vector4(rip.strength, 0f, 0f, 0f);
        }
        r.GetPropertyBlock(_block);
        _block.SetVectorArray(PointsId, _points);
        _block.SetVectorArray(ValuesId, _values);
        _block.SetFloat(CountId, _rippleCount);
        r.SetPropertyBlock(_block);
    }
}
