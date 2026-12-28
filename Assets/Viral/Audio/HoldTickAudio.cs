using UnityEngine;
using static Synth;

/// <summary>
/// The hold prompt's ticking (WorldButton.All, e.g. F -> focus): a dense quiet ratchet of tiny dry clicks while held,
/// ~22/s rising to ~45/s and a touch higher as the ring fills (a slow tick / tock read as a time bomb), stopping the
/// moment it's let go or completes. Scheduled on the audio clock <see cref="Ahead"/> s ahead, so the rhythm is even at
/// any frame rate. Creates itself. Cost: <see cref="Voices"/> 2D sources, one scan of WorldButton.All a frame.
/// </summary>
public class HoldTickAudio : MonoBehaviour
{
    const float Volume = 0.1f, StartLevel = 0.6f, IntervalStart = 0.045f, IntervalEnd = 0.022f, PitchEnd = 1.25f;
    const int Voices = 10;
    const double Ahead = 0.12;

    AudioClip _tick, _tock;
    AudioSource[] _voices; // serialized: a script reload keeps the pool
    readonly double[] _at = new double[Voices];
    int _voice, _count;
    double _next = -1;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap() => Ensure<HoldTickAudio>("Hold Tick Audio");

    void OnEnable() { if (SceneTransition.Active) EnqueueWarmup(() => { if (this) Ready(); }); }

    void Ready()
    {
        if (!_tick) _tick = Cached("Hold Tick", () => BuildTick(3200f, 11));
        if (!_tock) _tock = Cached("Hold Tock", () => BuildTick(2700f, 23));
        if (_voices != null && _voices.Length == Voices && _voices[Voices - 1]) return;
        AudioSource[] have = GetComponents<AudioSource>();
        _voices = new AudioSource[Voices];
        for (int i = 0; i < Voices; i++) _voices[i] = i < have.Length ? have[i] : Source(this);
    }

    void Update()
    {
        WorldButton held = null;
        foreach (WorldButton b in WorldButton.All)
            if (b.IsHolding && b.IsVisible && !b.IsCompleted) { held = b; break; }

        double now = AudioSettings.dspTime;
        if (!held)
        {
            if (_next < 0) return;
            _next = -1;
            for (int i = 0; _voices != null && i < _voices.Length; i++) // cancel ticks scheduled past the let-go
                if (_voices[i] && _at[i] > now) _voices[i].Stop();
            return;
        }

        Ready();
        if (_next < 0) { _next = now + 0.01; _count = 0; }
        float hold = Mathf.Max(held.holdSeconds, 0.01f), progress = held.HoldProgress;
        while (_next < now + Ahead)
        {
            float p = Mathf.Clamp01(progress + (float)(_next - now) / hold); // where this tick lands: follows the ring
            if (p >= 1f) { _next = double.MaxValue; break; } // the hold completes first: no tick on top of it
            float e = Mathf.Lerp(p, p * p, 0.5f);
            AudioSource v = _voices[_voice];
            _at[_voice] = _next;
            _voice = (_voice + 1) % Voices;
            v.clip = _count % 2 == 0 ? _tick : _tock;
            v.pitch = Mathf.Lerp(1f, PitchEnd, e) * (1f + Random.Range(-0.04f, 0.04f));
            v.volume = Volume * Mathf.Lerp(StartLevel, 1f, p) * Random.Range(0.75f, 1f);
            v.PlayScheduled(_next);
            _count++;
            _next += Mathf.Lerp(IntervalStart, IntervalEnd, e) * Random.Range(0.85f, 1.15f); // uneven: a ratchet, not a buzz
        }
    }

    // One tiny dry click: a very short band-passed grain and a faint body, no ring, no tail.
    static float[] BuildTick(float clickHz, uint seed)
    {
        float[] buf = Stereo(0.05f);
        Grain(buf, 0f, clickHz, 1.6f, 0.0012f, 0.8f, 0f, seed);
        Grain(buf, 0f, 900f, 1.2f, 0.002f, 0.3f, 0f, seed + 5);
        Lowpass(buf, 6000f);
        return Normalize(buf, 0.8f);
    }
}
