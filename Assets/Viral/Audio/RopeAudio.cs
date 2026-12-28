using UnityEngine;
using static Synth;

/// <summary>
/// The player's rope sounds, from VirusRope's events (no audio code in the rope; Audio/CLAUDE.md): a wet sticky attach
/// (Anchored, 3 variants), two spool loops (paying out = a line being cast, reeling in = a slurp; pitch and brightness
/// follow the speed) with a soft squeeze as it starts, a wet "plp" when stowed. Creates itself if there's a VirusRope.
/// Cost: two 2D sources, a few floats a frame.
/// </summary>
public class RopeAudio : MonoBehaviour
{
    const float AnchorVolume = 0.7f, AnchorRange = 40f, SlimeVolume = 0.3f, FullSlimeSpeed = 15f, Smoothing = 0.12f;
    const float SqueezeVolume = 0.35f, StowVolume = 0.5f;

    AudioClip[] _anchor;
    AudioClip _squeeze, _cast, _slurp, _stow;
    AudioSource _oneShots, _slime;
    AudioLowPassFilter _slimeFilter;
    VirusRope _hooked;
    float _speed, _speedAt, _smooth, _level, _lastSqueeze = -1f, _direction = 1f;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap() { if (FindAnyObjectByType<VirusRope>()) Ensure<RopeAudio>("Rope Audio"); }

    void OnEnable() { Hook(); if (SceneTransition.Active) EnqueueWarmup(() => { if (this) Ready(); }); else Ready(); } // Ready here too: a script reload clears what isn't serialized

    void OnDisable()
    {
        if (_hooked)
        {
            _hooked.Anchored -= OnAnchored;
            _hooked.Spooled -= OnSpooled;
            _hooked.Stowed -= OnStowed;
        }
        _hooked = null;
    }

    void Hook()
    {
        OnDisable(); // always re-subscribe: a script reload keeps _hooked but drops the rope's handlers
        _hooked = FindAnyObjectByType<VirusRope>();
        if (!_hooked) return;
        _hooked.Anchored += OnAnchored;
        _hooked.Spooled += OnSpooled;
        _hooked.Stowed += OnStowed;
    }

    void Ready()
    {
        if (_anchor == null || _anchor.Length == 0 || !_anchor[0])
        {
            _anchor = new AudioClip[3];
            for (int i = 0; i < _anchor.Length; i++) { int idx = i; _anchor[i] = Cached("Rope Anchor " + idx, () => BuildAnchor((uint)(idx + 1)), true); }
        }
        if (!_squeeze) _squeeze = Cached("Rope Squeeze", BuildSqueeze);
        if (!_cast) _cast = Cached("Rope Cast", BuildCast);
        if (!_slurp) _slurp = Cached("Rope Slurp", BuildSlurp);
        if (!_stow) _stow = Cached("Rope Stow", BuildStow);
        if (!_oneShots) _oneShots = Source(this);
        if (!_slime) // own object, so its low-pass leaves the one-shots alone
        {
            _slime = Source(this, "Rope Slime", loop: true, volume: 0f);
            _slimeFilter = _slime.gameObject.AddComponent<AudioLowPassFilter>();
        }
    }

    void OnAnchored(Vector3 point, Vector3 normal) =>
        Sfx.Play(_anchor[Random.Range(0, _anchor.Length)], point, AnchorVolume, Random.Range(0.95f, 1.06f), AnchorRange);

    void OnSpooled(float metres)
    {
        if (metres == 0f) return;
        _direction = Mathf.Sign(metres);
        _speed = Mathf.Abs(metres) / Mathf.Max(Time.fixedDeltaTime, 1e-4f);
        _speedAt = Time.time;
    }

    void OnStowed()
    {
        Ready();
        _oneShots.pitch = 1f;
        _oneShots.PlayOneShot(_stow, StowVolume);
    }

    void Update()
    {
        if (!_oneShots || !_slime || !_cast || !_slurp || !_squeeze) Ready(); // clips can be unloaded under us
        if (!_hooked && Time.frameCount % 30 == 0) Hook(); // the rope came back: a scene search, not every frame

        // Speed arrives per physics step and jitters; ease it so everything glides.
        if (Time.time - _speedAt > Time.fixedDeltaTime * 1.5f) _speed = 0f;
        _smooth += (_speed - _smooth) * (1f - Mathf.Exp(-Time.deltaTime / Smoothing));
        float amount = Mathf.Clamp01(_smooth / FullSlimeSpeed);

        if (_speed > 0.5f && _level < 0.02f && Time.time - _lastSqueeze > 0.3f) // a soft squeeze starting from rest
        {
            _lastSqueeze = Time.time;
            _oneShots.pitch = (_direction > 0f ? 0.9f : 1.1f) * Random.Range(0.96f, 1.04f);
            _oneShots.PlayOneShot(_squeeze, SqueezeVolume);
        }

        _level = SlimeVolume * Mathf.Pow(amount, 0.6f);
        bool cast = _direction > 0f;
        if (!Level(_slime, _level, 0.002f, cast ? _cast : _slurp, true)) return;
        // Faster = a little higher and clearer; the cast lives up high, the slurp low.
        _slime.pitch = cast ? 0.8f + 0.45f * amount : 0.8f + 0.35f * amount;
        if (_slimeFilter) _slimeFilter.cutoffFrequency = cast ? 1500f + 2000f * amount : 900f + 1800f * amount;
    }

    // ---------------- synthesis ----------------

    // Sticking to a cell: a soft wet slap, a suction "plup" gliding up as it takes hold, the glue stretching (a rising
    // noise band), the cell's jelly wobbling. All wet and rounded (a crisp "ch" didn't suit a living cell).
    static float[] BuildAnchor(uint seed)
    {
        float[] buf = Stereo(0.5f);
        var rng = new Noise(seed * 613u);
        Biquad slap = default, glue = default, soft = default;
        slap.Lowpass(rng.Range(1100f, 1400f), 0.8f);
        soft.Lowpass(2500f, 0.7f);
        float plupF = rng.Range(230f, 280f), jellyF = rng.Range(140f, 175f), wobble = rng.Range(10f, 14f);
        double plup = 0, jelly = 0;
        int count = Samples(0.35f);
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate, n = rng.Next();
            float hit = slap.Process(n) * Mathf.Exp(-t * 90f) * Mathf.Min(1f, t * 1500f) * 1.2f;
            float tp = Mathf.Max(0f, t - 0.012f); // takes hold just after contact
            plup += 2.0 * System.Math.PI * plupF * (1f + 0.6f * (1f - Mathf.Exp(-tp * 40f))) / Rate;
            float suction = t < 0.012f ? 0f : (float)System.Math.Sin(plup) * Mathf.Exp(-tp * 35f) * Mathf.Min(1f, tp * 400f) * 0.8f;
            if ((i & 7) == 0) glue.Bandpass(600f + 700f * Mathf.Min(1f, t / 0.06f), 3f);
            float stretch = glue.Process(n) * Mathf.Exp(-t * 30f) * Mathf.Min(1f, t * 150f) * 0.5f;
            jelly += 2.0 * System.Math.PI * jellyF * (1f + 0.06f * Mathf.Exp(-t * 12f) * Mathf.Sin(2f * Mathf.PI * wobble * t)) / Rate;
            float body = (float)System.Math.Sin(jelly) * Mathf.Exp(-t * 16f) * Mathf.Min(1f, t * 500f) * 0.5f;
            float v = soft.Process(hit + suction + stretch + body);
            buf[i * 2] = buf[i * 2 + 1] = v;
        }
        Reverb(buf, 0.12f, 0.55f, 0.6f);
        return Normalize(buf, 0.85f);
    }

    // A thick wet "shlp": a low tone swelling up in pitch under a squelchy noise band, round and muffled.
    static float[] BuildSqueeze()
    {
        float[] buf = Stereo(0.35f);
        var rng = new Noise(29);
        Biquad squelch = default, soft = default;
        soft.Lowpass(1600f, 0.7f);
        double phase = 0;
        int count = Samples(0.22f);
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate;
            float env = Mathf.SmoothStep(0f, 1f, t / 0.025f) * Mathf.Exp(-t * 14f);
            phase += 2.0 * System.Math.PI * (120f + 90f * (1f - Mathf.Exp(-t * 20f))) / Rate;
            if ((i & 15) == 0) squelch.Bandpass(350f + 500f * Mathf.Min(1f, t / 0.12f), 2.5f);
            Add(buf, i, soft.Process((float)System.Math.Sin(phase) * 0.6f + squelch.Process(rng.Next()) * 1.1f) * env);
        }
        Reverb(buf, 0.12f, 0.55f, 0.6f);
        return Normalize(buf, 0.8f);
    }

    // Paying out, a line being cast: a smooth mid swish (broad band drifting, two cycles a loop), a warm body, a faint
    // sheen, all under ~3 kHz. Rejected: bright line hiss ("unpleasant"), pulse trains (lawnmower), narrow sweeps (laser).
    static float[] BuildCast()
    {
        const float Length = 4f, Fade = 0.3f;
        float[] buf = Stereo(Length + Fade);
        int frames = buf.Length / 2;
        for (int ch = 0; ch < 2; ch++)
        {
            var rng = new Noise((uint)(401 + ch * 13));
            Biquad swish = default, warm = default, warmCut = default, sheen = default, grain = default, soft = default;
            warm.Lowpass(1300f, 0.7f);
            warmCut.Highpass(280f, 0.7f);
            sheen.Bandpass(2100f, 1.2f);
            grain.Lowpass(40f, 0.7f); // the sheen shimmers a little on slowed noise
            soft.Lowpass(2800f, 0.7f);
            for (int i = 0; i < frames; i++)
            {
                float t = i / (float)Rate;
                if ((i & 7) == 0) swish.Bandpass(850f * (1f + 0.18f * Mathf.Sin(2f * Mathf.PI * 0.5f * t + ch * 1.3f)), 0.8f);
                float n = rng.Next();
                float shimmer = Mathf.Clamp(0.6f + 3f * Mathf.Abs(grain.Process(rng.Next())), 0f, 1.2f);
                float v = swish.Process(n) + warmCut.Process(warm.Process(n)) * 0.35f + sheen.Process(n) * 0.12f * shimmer;
                buf[i * 2 + ch] = soft.Process(v);
            }
        }
        Reverb(buf, 0.16f, 0.6f, 0.55f);
        return Normalize(Loop(buf, Length, Fade), 0.7f, false);
    }

    // Reeling in, a slurp: a broad wet "aw" (two soft formants) in irregular gulps (slowed noise, squared: ~10-20 wet
    // surges a second, never a beat), low bubbles on the surges, a little sucked air.
    static float[] BuildSlurp()
    {
        const float Length = 4f, Fade = 0.3f;
        float[] buf = Stereo(Length + Fade);
        int frames = buf.Length / 2;
        for (int ch = 0; ch < 2; ch++)
        {
            var rng = new Noise((uint)(733 + ch * 17));
            Biquad f1 = default, f2 = default, suck = default, gulp = default, soft = default;
            f1.Bandpass(650f, 2f);
            f2.Bandpass(1100f, 2.5f);
            suck.Bandpass(2000f, 1f);
            gulp.Lowpass(14f, 0.7f);
            soft.Lowpass(2600f, 0.7f);
            float[] surge = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                float g = Mathf.Clamp01(0.5f + 9f * gulp.Process(rng.Next()));
                surge[i] = 0.15f + 0.85f * g * g;
                float n = rng.Next();
                float wet = (f1.Process(n) * 1.4f + f2.Process(n) * 0.8f) * surge[i];
                buf[i * 2 + ch] = soft.Process(wet + suck.Process(n) * 0.2f * (0.4f + 0.6f * surge[i]));
            }
            for (float at = 0f; at < Length + Fade; at += 1f / 120f) // bubbles, denser and bigger on the surges
            {
                float start = at + rng.Range(0f, 1f / 120f);
                int from = Samples(start);
                if (from >= frames || rng.Range(0f, 1f) > surge[from]) continue;
                float f = 170f * Mathf.Pow(2.5f, rng.Range(0f, 1f)), len = rng.Range(0.006f, 0.014f);
                float gain = rng.Range(0.3f, 1f) * 0.12f * surge[from];
                int count = Samples(len * 4f);
                double phase = 0;
                for (int k = 0; k < count && from + k < frames; k++)
                {
                    float tk = k / (float)Rate;
                    phase += 2.0 * System.Math.PI * f * (1f + 0.3f * tk / (len * 4f)) / Rate;
                    float env = Mathf.SmoothStep(0f, 1f, tk / 0.002f) * Mathf.Exp(-tk / len);
                    buf[(from + k) * 2 + ch] += (float)System.Math.Sin(phase) * env * gain;
                }
            }
        }
        Reverb(buf, 0.16f, 0.6f, 0.6f);
        return Normalize(Loop(buf, Length, Fade), 0.95f, false); // its bubbles set the peak: match the cast's loudness
    }

    // "plp": the end popping back into the mouth, a quick falling blip and a bubble.
    static float[] BuildStow()
    {
        float[] buf = Stereo(0.4f);
        double phase = 0;
        int count = Samples(0.12f);
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate;
            phase += 2.0 * System.Math.PI * (150f + 180f * Mathf.Exp(-t * 35f)) / Rate;
            Add(buf, i, (float)System.Math.Sin(phase) * Mathf.Exp(-t * 30f) * Mathf.SmoothStep(0f, 1f, t / 0.004f));
        }
        Bubble(buf, 0.05f, 520f, 0.05f, 0.35f, 0f);
        Reverb(buf, 0.12f, 0.55f, 0.6f);
        return Normalize(buf, 0.8f);
    }
}
