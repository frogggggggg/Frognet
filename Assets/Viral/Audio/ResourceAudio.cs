using System.Collections.Generic;
using UnityEngine;
using static Synth;

/// <summary>
/// Resource extraction sounds (ResourceField's events; the field has no audio code): a suction "plup" as the virus
/// latches on, a quiet wet drain loop at the nearest chunk being extracted (faster and brighter as it empties), a
/// breathy underwater poof with a faint E6 / B6 when it's drained. Creates itself. Cost: one 3D source, a pass over
/// the chunks being extracted per frame.
/// </summary>
public class ResourceAudio : MonoBehaviour
{
    const float StartVolume = 0.5f, DrainVolume = 0.22f, PoofVolume = 0.6f, Range = 60f;

    AudioClip _start, _drain, _poof;
    AudioSource _loop;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap() => Ensure<ResourceAudio>("Resource Audio");

    void OnEnable() { ResourceField.Started += OnStarted; ResourceField.Drained += OnDrained; if (SceneTransition.Active) EnqueueWarmup(() => { if (this) Ready(); }); }
    void OnDisable() { ResourceField.Started -= OnStarted; ResourceField.Drained -= OnDrained; }

    void Ready()
    {
        if (!_start) _start = Cached("Resource Start", BuildStart, true);
        if (!_drain) _drain = Cached("Resource Drain", BuildDrain, true);
        if (!_poof) _poof = Cached("Resource Poof", BuildPoof, true);
        if (!_loop) _loop = Source(this, null, _drain, true, 0f, Range);
    }

    void OnStarted(ResourceChunk c, VirusInventory into)
    {
        Ready();
        Sfx.Play(_start, c.Centre, StartVolume, Random.Range(0.92f, 1.08f), Range);
    }

    void OnDrained(ResourceChunk c, VirusInventory into)
    {
        Ready();
        Sfx.Play(_poof, c.Centre, PoofVolume, Mathf.Clamp(1.2f - c.radius * 0.08f, 0.75f, 1.15f), Range); // bigger: lower
    }

    void Update()
    {
        ResourceChunk nearest = null;
        float best = float.MaxValue;
        Vector3 cam = SimulationTicker.CameraPosition;
        if (ResourceField.Any && ResourceField.Instance)
        {
            IReadOnlyList<ResourceChunk> extracting = ResourceField.Instance.Extracting;
            for (int i = 0; i < extracting.Count; i++) // index loop: foreach over the interface boxed an enumerator a frame
            {
                ResourceChunk c = extracting[i];
                if (!c || c.Blocked) continue;
                float d = (c.Centre - cam).sqrMagnitude;
                if (d < best) { best = d; nearest = c; }
            }
        }
        if (!nearest && (!_loop || !_loop.isPlaying)) return;
        Ready();
        if (nearest)
        {
            _loop.transform.position = nearest.Centre;
            _loop.pitch = Mathf.Lerp(0.9f, 1.15f, nearest.Extracted);
        }
        Level(_loop, Mathf.MoveTowards(_loop.volume, nearest ? DrainVolume : 0f, Time.deltaTime * (nearest ? 1.5f : 0.8f)));
    }

    // ---------------- clips ----------------

    static float[] BuildStart()
    {
        float[] buf = Stereo(0.7f);
        double phase = 0;
        int count = Samples(0.16f);
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate, u = t / 0.16f;
            phase += 2.0 * System.Math.PI * Mathf.Lerp(170f, 430f, Mathf.SmoothStep(0f, 1f, u)) / Rate;
            float env = Mathf.SmoothStep(0f, 1f, t / 0.012f) * Mathf.Exp(-t * 16f);
            Add(buf, i, (float)System.Math.Sin(phase) * env);
        }
        Swoosh(buf, 0f, 0.14f, 500f, 1100f, 0.18f, 1.2f, 41);
        Bubble(buf, 0.09f, 480f, 0.05f, 0.3f, 0.2f);
        Reverb(buf, 0.25f, 0.7f, 0.5f);
        return Normalize(buf, 0.8f);
    }

    // Gentle gulps of low muffled noise, sparse low bubbles on the surges (4 s loop).
    static float[] BuildDrain()
    {
        const float Length = 4f, Fade = 0.4f;
        float[] buf = Stereo(Length + Fade);
        int frames = buf.Length / 2;
        for (int ch = 0; ch < 2; ch++)
        {
            var rng = new Noise((uint)(911 + ch * 29));
            Biquad body = default, gulp = default, soft = default;
            body.Bandpass(480f, 1.3f);
            gulp.Lowpass(6f, 0.7f);
            soft.Lowpass(1400f, 0.7f);
            float[] surge = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                float g = Mathf.Clamp01(0.5f + 7f * gulp.Process(rng.Next()));
                surge[i] = 0.3f + 0.7f * g * g;
                buf[i * 2 + ch] = soft.Process(body.Process(rng.Next()) * surge[i]);
            }
            for (float at = 0f; at < Length + Fade; at += 1f / 14f)
            {
                float start = at + rng.Range(0f, 1f / 14f);
                int from = Samples(start);
                if (from >= frames || rng.Range(0f, 1f) > surge[from] * 0.6f) continue;
                Bubble(buf, start, 180f * Mathf.Pow(2f, rng.Range(0f, 1.2f)), rng.Range(0.012f, 0.025f), 0.08f * surge[from], ch == 0 ? -0.4f : 0.4f);
            }
        }
        Reverb(buf, 0.2f, 0.7f, 0.6f);
        return Normalize(Loop(buf, Length, Fade), 0.9f, false);
    }

    // A breath (a broad noise band falling), bubbles scattering up, a faint glassy E6 + B6 (detuned sine pairs).
    static float[] BuildPoof()
    {
        float[] buf = Stereo(2.4f);
        Swoosh(buf, 0f, 0.45f, 1500f, 350f, 0.55f, 0.8f, 77);
        Swoosh(buf, 0.02f, 0.35f, 700f, 250f, 0.35f, 1f, 91);
        var rng = new Noise(313);
        for (int i = 0; i < 9; i++)
        {
            float at = 0.03f + i * 0.035f + rng.Range(0f, 0.03f);
            Bubble(buf, at, 300f * Mathf.Pow(2f, i * 0.12f + rng.Range(0f, 0.4f)), rng.Range(0.02f, 0.04f), 0.22f * (1f - i / 11f), rng.Range(-0.7f, 0.7f));
        }
        float[] notes = { Midi(88), Midi(95) };
        int count = Samples(1.6f), from = Samples(0.05f);
        for (int n = 0; n < notes.Length; n++)
            for (int i = 0; i < count && from + i < buf.Length / 2; i++)
            {
                float t = i / (float)Rate;
                float env = Mathf.SmoothStep(0f, 1f, t / 0.1f) * Mathf.Exp(-t * 2.6f) * 0.045f;
                float v = (Mathf.Sin(2f * Mathf.PI * notes[n] * t) + Mathf.Sin(2f * Mathf.PI * notes[n] * 1.003f * t)) * env;
                Add(buf, from + i, v * (n == 0 ? 1f : 0.7f), v * (n == 0 ? 0.7f : 1f));
            }
        Reverb(buf, 0.45f, 0.86f, 0.4f);
        return Normalize(buf, 0.8f);
    }
}
