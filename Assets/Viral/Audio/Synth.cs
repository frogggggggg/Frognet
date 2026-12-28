using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

/// <summary>
/// Tiny offline synth: sound effects built once into interleaved stereo float buffers at <see cref="Rate"/>, then handed
/// to Unity as AudioClips (no runtime DSP, no assets). Building blocks: seeded noise, sweepable RBJ biquads, swoosh,
/// bubble, glide, shimmer, grain, Freeverb-style reverb, normalise, seamless loops; plus the sound components' shared
/// bootstrap / source / loop-level helpers. Every builder must stay sample-identical (Audio/CLAUDE.md).
/// </summary>
public static class Synth
{
    public const int Rate = 44100;

    static readonly Dictionary<string, AudioClip> s_clips = new Dictionary<string, AudioClip>(); // static-ok: deterministic procedural clips cached across scene swaps; checked for !clip
    static readonly Queue<Action> s_warmup = new Queue<Action>(); // static-ok: cleared in ResetStatics

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => s_warmup.Clear();

    /// <summary>Returns a cached deterministic clip, building and caching it on first request.</summary>
    public static AudioClip Cached(string name, Func<float[]> build, bool mono = false)
    {
        if (s_clips.TryGetValue(name, out AudioClip clip) && clip) return clip;
        clip = Clip(name, build(), mono);
        s_clips[name] = clip;
        return clip;
    }

    public static void EnqueueWarmup(Action step) { if (step != null) s_warmup.Enqueue(step); }

    /// <summary>Builds queued warmup clips within budgetMs per frame; returns true once all queued items are done.</summary>
    public static bool StepWarmup(float budgetMs)
    {
        if (s_warmup.Count == 0) return true;
        var sw = Stopwatch.StartNew();
        while (s_warmup.Count > 0)
        {
            s_warmup.Dequeue().Invoke();
            if (sw.Elapsed.TotalMilliseconds >= budgetMs) break;
        }
        return s_warmup.Count == 0;
    }

    public static int Samples(float seconds) => Mathf.CeilToInt(seconds * Rate);
    public static float[] Stereo(float seconds) => new float[Samples(seconds) * 2];
    public static float Midi(float note) => 440f * Mathf.Pow(2f, (note - 69f) / 12f);

    /// <summary>Adds 'v' to both sides of frame 'i' (or 'left' / 'right' to each).</summary>
    public static void Add(float[] buf, int i, float v) { buf[i * 2] += v; buf[i * 2 + 1] += v; }
    public static void Add(float[] buf, int i, float left, float right) { buf[i * 2] += left; buf[i * 2 + 1] += right; }

    // Equal-power pan, -1 left .. 1 right.
    static void Pan(float gain, float pan, out float left, out float right)
    {
        left = gain * Mathf.Sqrt(0.5f * (1f - pan));
        right = gain * Mathf.Sqrt(0.5f * (1f + pan));
    }

    /// <summary>Deterministic white noise in [-1, 1] (xorshift), so every build sounds the same.</summary>
    public struct Noise
    {
        uint _s;
        public Noise(uint seed) { _s = seed == 0 ? 0x9E3779B9u : seed; }
        public float Next()
        {
            _s ^= _s << 13; _s ^= _s >> 17; _s ^= _s << 5;
            return (_s & 0xFFFFFF) / (float)0x800000 - 1f;
        }
        public float Range(float a, float b) => a + (Next() * 0.5f + 0.5f) * (b - a);
    }

    /// <summary>RBJ biquad. Set the shape each sample (or every few) to sweep it.</summary>
    public struct Biquad
    {
        float _b0, _b1, _b2, _a1, _a2, _x1, _x2, _y1, _y2;

        public void Lowpass(float freq, float q) => Set(0, freq, q);
        public void Highpass(float freq, float q) => Set(1, freq, q);
        /// <summary>Band-pass with 0 dB at the centre.</summary>
        public void Bandpass(float freq, float q) => Set(2, freq, q);

        internal void Set(int kind, float freq, float q)
        {
            float w = 2f * Mathf.PI * Mathf.Clamp(freq, 10f, Rate * 0.45f) / Rate;
            float c = Mathf.Cos(w), alpha = Mathf.Sin(w) / (2f * q), a0 = 1f + alpha;
            switch (kind)
            {
                case 0: _b0 = (1f - c) * 0.5f / a0; _b1 = (1f - c) / a0; _b2 = _b0; break;
                case 1: _b0 = (1f + c) * 0.5f / a0; _b1 = -(1f + c) / a0; _b2 = _b0; break;
                default: _b0 = alpha / a0; _b1 = 0f; _b2 = -alpha / a0; break;
            }
            _a1 = -2f * c / a0; _a2 = (1f - alpha) / a0;
        }

        public float Process(float x)
        {
            float y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1; _x1 = x; _y2 = _y1; _y1 = y;
            return y;
        }
    }

    /// <summary>A band of noise swept from one frequency to another (log, smoothstepped), loudest a third of the way
    /// in; each side its own noise, so it's wide.</summary>
    public static void Swoosh(float[] buf, float start, float length, float fromHz, float toHz, float gain, float q = 1.4f, uint seed = 3)
    {
        int from = Samples(start), count = Mathf.Min(buf.Length / 2 - from, Samples(length));
        var nl = new Noise(seed); var nr = new Noise(seed * 31u + 7u);
        Biquad bl = default, br = default;
        for (int i = 0; i < count; i++)
        {
            float u = i / (float)count;
            if ((i & 15) == 0)
            {
                float f = fromHz * Mathf.Pow(toHz / fromHz, Mathf.SmoothStep(0f, 1f, u));
                bl.Bandpass(f, q);
                br.Bandpass(f * 1.07f, q);
            }
            float s = Mathf.Sin(Mathf.PI * Mathf.Pow(u, 0.6f));
            float env = gain * s * s;
            Add(buf, from + i, bl.Process(nl.Next()) * env, br.Process(nr.Next()) * env);
        }
    }

    /// <summary>One underwater bubble: a sine whose pitch rises as it dies away.</summary>
    public static void Bubble(float[] buf, float start, float freq, float length, float gain, float pan)
    {
        int from = Samples(start), count = Mathf.Min(buf.Length / 2 - from, Samples(length * 3f));
        Pan(gain, pan, out float left, out float right);
        double phase = 0;
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate;
            phase += 2.0 * Math.PI * freq * (1f + 1.8f * t / length) / Rate;
            float v = (float)Math.Sin(phase) * Mathf.Exp(-t / (length * 0.45f)) * Mathf.Min(1f, t * 600f);
            Add(buf, from + i, v * left, v * right);
        }
    }

    /// <summary>A sine gliding between pitches over 'glide' s (smoothstepped; 0 = the whole length), an 'attack' s
    /// fade-in, exponential 'decay' per second.</summary>
    public static void Glide(float[] buf, float start, float length, float fromHz, float toHz, float attack, float decay, float gain, float glide = 0f)
    {
        if (glide <= 0f) glide = length;
        int from = Samples(start), count = Mathf.Min(buf.Length / 2 - from, Samples(length));
        double phase = 0;
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate;
            phase += 2.0 * Math.PI * Mathf.Lerp(fromHz, toHz, Mathf.SmoothStep(0f, 1f, t / glide)) / Rate;
            Add(buf, from + i, (float)Math.Sin(phase) * Mathf.SmoothStep(0f, 1f, t / attack) * Mathf.Exp(-t * decay) * gain);
        }
    }

    /// <summary>A soft glassy tone: two sines 0.2% apart, eased in over 0.12 s, dying over 'decay' s (no attack to
    /// hear as a note or a zap).</summary>
    public static void Shimmer(float[] buf, float start, float freq, float gain, float decay, float pan)
    {
        int from = Samples(start), count = Mathf.Min(buf.Length / 2 - from, Samples(decay * 4f));
        Pan(gain, pan, out float left, out float right);
        double a = 0, b = 0;
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate;
            a += 2.0 * Math.PI * freq * 0.999 / Rate;
            b += 2.0 * Math.PI * freq * 1.001 / Rate;
            float v = (float)(Math.Sin(a) + Math.Sin(b)) * 0.5f * Mathf.SmoothStep(0f, 1f, t / 0.12f) * Mathf.Exp(-t / decay);
            Add(buf, from + i, v * left, v * right);
        }
    }

    /// <summary>A struck crystal: inharmonic partials (a glass's: 1, 2.32, 4.25, 6.63 x), each a pair of sines a hair
    /// apart (it shimmers), a 4 ms attack (a "ding", not a click), higher partials dying faster.</summary>
    public static void Bell(float[] buf, float start, float freq, float gain, float decay, float pan)
    {
        int from = Samples(start), count = Mathf.Min(buf.Length / 2 - from, Samples(decay * 5f));
        if (count <= 0) return;
        Pan(gain, pan, out float left, out float right);
        float[] ratio = { 1f, 2.32f, 4.25f, 6.63f }, amp = { 1f, 0.42f, 0.2f, 0.09f }, fall = { 1f, 0.55f, 0.32f, 0.2f };
        for (int k = 0; k < ratio.Length; k++)
        {
            double a = 0, b = 0;
            float f = freq * ratio[k];
            if (f > Rate * 0.45f) continue;
            for (int i = 0; i < count; i++)
            {
                float t = i / (float)Rate;
                a += 2.0 * Math.PI * f * 0.9985 / Rate;
                b += 2.0 * Math.PI * f * 1.0015 / Rate;
                float v = (float)(Math.Sin(a) + Math.Sin(b)) * 0.5f * amp[k] * Mathf.Min(1f, t / 0.004f) * Mathf.Exp(-t / (decay * fall[k]));
                Add(buf, from + i, v * left, v * right);
            }
        }
    }

    /// <summary>A short burst of band-passed noise, fast attack, exponential decay (a tick, a scrape grain).</summary>
    public static void Grain(float[] buf, float start, float hz, float q, float length, float gain, float pan, uint seed)
    {
        int from = Samples(start), count = Mathf.Min(buf.Length / 2 - from, Samples(length * 4f));
        if (count <= 0) return;
        var rng = new Noise(seed);
        Biquad band = default;
        band.Bandpass(hz, q);
        Pan(gain, pan, out float left, out float right);
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate;
            float v = band.Process(rng.Next()) * Mathf.Min(1f, t * 2000f) * Mathf.Exp(-t / length);
            Add(buf, from + i, v * left, v * right);
        }
    }

    public static void Lowpass(float[] buf, float hz) => Filter(buf, hz, 0);
    public static void Highpass(float[] buf, float hz) => Filter(buf, hz, 1);

    static void Filter(float[] buf, float hz, int kind)
    {
        Biquad l = default, r = default;
        l.Set(kind, hz, 0.7f);
        r.Set(kind, hz, 0.7f);
        for (int i = 0; i < buf.Length; i += 2)
        {
            buf[i] = l.Process(buf[i]);
            buf[i + 1] = r.Process(buf[i + 1]);
        }
    }

    /// <summary>Freeverb-style stereo reverb in place: 8 damped combs + 4 allpasses per side (the right side's delays
    /// spread for width). Leave silence at the end of the buffer for the tail.</summary>
    public static void Reverb(float[] buf, float wet, float room = 0.84f, float damp = 0.3f)
    {
        int[] combs = { 1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617 };
        int[] passes = { 556, 441, 341, 225 };
        int frames = buf.Length / 2;
        var outs = new float[buf.Length];
        for (int ch = 0; ch < 2; ch++)
        {
            int spread = ch * 23;
            var combBuf = new float[combs.Length][];
            var combIdx = new int[combs.Length];
            var combStore = new float[combs.Length];
            for (int j = 0; j < combs.Length; j++) combBuf[j] = new float[combs[j] + spread];
            var passBuf = new float[passes.Length][];
            var passIdx = new int[passes.Length];
            for (int j = 0; j < passes.Length; j++) passBuf[j] = new float[passes[j] + spread];

            for (int i = 0; i < frames; i++)
            {
                float input = (buf[i * 2] + buf[i * 2 + 1]) * 0.015f, o = 0f;
                for (int j = 0; j < combs.Length; j++)
                {
                    float[] b = combBuf[j];
                    float y = b[combIdx[j]];
                    combStore[j] = y * (1f - damp) + combStore[j] * damp;
                    b[combIdx[j]] = input + combStore[j] * room;
                    if (++combIdx[j] >= b.Length) combIdx[j] = 0;
                    o += y;
                }
                for (int j = 0; j < passes.Length; j++)
                {
                    float[] b = passBuf[j];
                    float y = b[passIdx[j]];
                    b[passIdx[j]] = o + y * 0.5f;
                    if (++passIdx[j] >= b.Length) passIdx[j] = 0;
                    o = y - o;
                }
                outs[i * 2 + ch] = o;
            }
        }
        for (int i = 0; i < buf.Length; i++) buf[i] = buf[i] * (1f - wet * 0.5f) + outs[i] * wet * 3f;
    }

    /// <summary>Scales the loudest sample to 'peak' and (unless it loops) fades the last 30 ms out. Returns 'buf'.</summary>
    public static float[] Normalize(float[] buf, float peak = 0.85f, bool fadeEnd = true)
    {
        float max = 1e-6f;
        for (int i = 0; i < buf.Length; i++) max = Mathf.Max(max, Mathf.Abs(buf[i]));
        float k = peak / max;
        int fade = fadeEnd ? Mathf.Min(buf.Length / 2, Samples(0.03f)) : 0;
        for (int i = 0; i < buf.Length; i++)
        {
            int toEnd = buf.Length / 2 - 1 - i / 2;
            buf[i] *= k * (toEnd < fade ? toEnd / (float)fade : 1f);
        }
        return buf;
    }

    /// <summary>A seamless 'seconds' loop from a buffer at least 'seconds + crossfade' long: the tail past the loop
    /// point faded (equal power) into the start.</summary>
    public static float[] Loop(float[] buf, float seconds, float crossfade)
    {
        int length = Samples(seconds), fade = Mathf.Min(Samples(crossfade), buf.Length / 2 - length); // rounding can ask for one past the end
        var loop = new float[length * 2];
        for (int i = 0; i < length; i++)
        {
            float w = i < fade ? i / (float)fade : 1f, a = Mathf.Sqrt(w), b = Mathf.Sqrt(1f - w);
            for (int ch = 0; ch < 2; ch++)
                loop[i * 2 + ch] = buf[i * 2 + ch] * a + (i < fade ? buf[(length + i) * 2 + ch] * b : 0f);
        }
        return loop;
    }

    /// <summary>A clip from a stereo buffer; mono (sides averaged) for 3D sounds.</summary>
    public static AudioClip Clip(string name, float[] stereo, bool mono = false)
    {
        int frames = stereo.Length / 2;
        var clip = AudioClip.Create(name, frames, mono ? 1 : 2, Rate, false);
        if (!mono) { clip.SetData(stereo, 0); return clip; }
        var data = new float[frames];
        for (int i = 0; i < frames; i++) data[i] = (stereo[i * 2] + stereo[i * 2 + 1]) * 0.5f;
        clip.SetData(data, 0);
        return clip;
    }

    // ---------------- the sound components' shared parts ----------------

    /// <summary>Bootstrap of a self-creating sound component: a new object with a T, unless one exists.</summary>
    public static void Ensure<T>(string name) where T : Component
    {
        if (!UnityEngine.Object.FindAnyObjectByType<T>()) new GameObject(name).AddComponent<T>();
    }

    /// <summary>An AudioSource (no play on awake) on 'owner', or on a new child 'child' (so a filter added there stays
    /// its own). 'range' > 0: 3D, linear falloff from 'near' to 'range', no doppler; else 2D.</summary>
    public static AudioSource Source(Component owner, string child = null, AudioClip clip = null, bool loop = false,
                                     float volume = 1f, float range = 0f, float near = 1f)
    {
        GameObject go = owner.gameObject;
        if (child != null)
        {
            go = new GameObject(child);
            go.transform.SetParent(owner.transform, false);
        }
        var s = go.AddComponent<AudioSource>();
        s.playOnAwake = false;
        s.clip = clip;
        s.loop = loop;
        s.volume = volume;
        s.spatialBlend = range > 0f ? 1f : 0f;
        if (range > 0f)
        {
            s.rolloffMode = AudioRolloffMode.Linear;
            s.minDistance = near;
            s.maxDistance = range;
            s.dopplerLevel = 0f;
        }
        return s;
    }

    /// <summary>A loop at 'volume': stopped at or under 'floor', else playing ('clip' switched in if given; a fresh
    /// start from a random point when 'scatter', so a bed never starts the same). True while it plays.</summary>
    public static bool Level(AudioSource s, float volume, float floor = 0f, AudioClip clip = null, bool scatter = false)
    {
        s.volume = volume;
        if (volume <= floor) { if (s.isPlaying) s.Stop(); return false; }
        if (s.isPlaying && (!clip || s.clip == clip)) return true;
        if (clip) s.clip = clip;
        if (scatter) s.time = UnityEngine.Random.Range(0f, s.clip.length * 0.9f);
        s.Play();
        return true;
    }
}

/// <summary>
/// World one-shots for any number of emitters from <see cref="Voices"/> pooled 3D voices. A call is dropped after one
/// distance check (SimulationTicker.CameraPosition) when out of earshot, over the frame's start budget, or when every
/// voice is busy with something louder; else the quietest nearly-finished voice is reused.
/// </summary>
public static class Sfx
{
    public const int Voices = 24, MaxStartsPerFrame = 8;

    static AudioSource[] s_voices;
    static float[] s_loudness, s_ends;
    static GameObject s_root;
    static int s_frame = -1, s_starts;
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { s_voices = null; s_loudness = s_ends = null; s_root = null; s_frame = -1; s_starts = 0; }

    /// <summary>Plays 'clip' at 'position', heard out to 'range' metres (linear falloff).</summary>
    public static void Play(AudioClip clip, Vector3 position, float volume, float pitch = 1f, float range = 30f)
    {
        if (!clip || volume <= 0f) return;
        float distance = Vector3.Distance(position, SimulationTicker.CameraPosition);
        if (distance >= range) return;
        if (Time.frameCount != s_frame) { s_frame = Time.frameCount; s_starts = 0; }
        if (s_starts >= MaxStartsPerFrame) return;
        Ready();

        float loudness = volume * (1f - distance / range), now = Time.unscaledTime, quietest = float.MaxValue;
        int pick = -1;
        for (int i = 0; i < Voices; i++)
        {
            float left = s_ends[i] - now;
            if (left <= 0f || !s_voices[i].isPlaying) { pick = i; quietest = -1f; break; }
            float still = s_loudness[i] * Mathf.Clamp01(left / 0.25f); // a tail is nearly gone
            if (still < quietest) { quietest = still; pick = i; }
        }
        if (loudness <= quietest) return;

        AudioSource s = s_voices[pick];
        s.transform.position = position;
        s.clip = clip;
        s.volume = volume;
        s.pitch = pitch;
        s.maxDistance = range;
        s.Play();
        s_loudness[pick] = loudness;
        s_ends[pick] = now + clip.length / Mathf.Max(0.05f, pitch);
        s_starts++;
    }

    static void Ready()
    {
        if (s_root) return;
        s_root = GameObject.Find("Sfx Voices"); // a script reload clears the statics, not the voices: reuse them
        if (!s_root) s_root = new GameObject("Sfx Voices");
        s_voices = new AudioSource[Voices];
        s_loudness = new float[Voices];
        s_ends = new float[Voices];
        for (int i = 0; i < Voices; i++)
        {
            Transform had = i < s_root.transform.childCount ? s_root.transform.GetChild(i) : null;
            if (!had || !had.TryGetComponent(out s_voices[i]))
                s_voices[i] = Synth.Source(s_root.transform, "Voice " + i, range: 500f); // Play sets the range
        }
    }
}
