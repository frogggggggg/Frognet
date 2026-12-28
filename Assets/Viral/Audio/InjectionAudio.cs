using UnityEngine;
using static Synth;

/// <summary>
/// The head view's injection: the strand being *pulled through*, not a reward (Audio/CLAUDE.md). Two loops follow
/// <see cref="GenomeView.InjectSpeed"/>: a dry stick-slip rub and soft rung ticks whose pitch (= tick rate) tracks the
/// speed; past IntoTube both tighten. One-shots for the unclip and the stop at the tip (the slam is the body's landing
/// thump). Creates itself. Cost: three 2D sources, nothing per creature.
/// </summary>
public class InjectionAudio : MonoBehaviour
{
    const float RubVolume = 0.3f, RungVolume = 0.22f, UnclipVolume = 0.3f, StopVolume = 0.4f;
    const float ReferenceSpeed = 6f; // strand speed (sphere radii / s) giving ~2/3 of the loops' level
    const float RungRate = 24f, RungPitchMin = 0.5f, RungPitchMax = 2.2f; // ticks / s in the loop at pitch 1; its pitch range

    AudioClip _unclip, _stop, _rubClip, _rungsClip;
    AudioSource _hits, _rub, _rungs;
    AudioLowPassFilter _rubFilter;
    float _tight;
    GenomeView.InjectStage _stage;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap() => Ensure<InjectionAudio>("Injection Audio");

    void OnEnable() { GenomeView.Injection += OnStage; if (SceneTransition.Active) EnqueueWarmup(() => { if (this) Ready(); }); }
    void OnDisable() => GenomeView.Injection -= OnStage;

    void Ready()
    {
        if (!_unclip) _unclip = Cached("Inject Unclip", BuildUnclip);
        if (!_stop) _stop = Cached("Inject Stop", BuildStop);
        if (!_rubClip) _rubClip = Cached("Inject Rub", BuildRub);
        if (!_rungsClip) _rungsClip = Cached("Inject Rungs", BuildRungs);
        // NB volume 0 scales its one-shots to silence: the unclip / stop are never heard (Audio/CLAUDE.md open item).
        if (!_hits) _hits = Source(this, volume: 0f);
        if (!_rungs) _rungs = Source(this, "Inject Rungs", _rungsClip, true, 0f);
        if (!_rub) // own object, so its low-pass leaves the others alone
        {
            _rub = Source(this, "Inject Rub", _rubClip, true, 0f);
            _rubFilter = _rub.gameObject.AddComponent<AudioLowPassFilter>();
        }
    }

    void OnStage(GenomeView.InjectStage stage, bool took)
    {
        Ready();
        _stage = stage;
        if (stage == GenomeView.InjectStage.Started) _hits.PlayOneShot(_unclip, UnclipVolume);
        else if (stage == GenomeView.InjectStage.Delivered) _hits.PlayOneShot(_stop, StopVolume);
    }

    void Update()
    {
        float speed = GenomeView.InjectSpeed;
        if (speed <= 0f && (!_rub || !_rub.isPlaying)) return;
        Ready();
        float dt = Time.unscaledDeltaTime;
        _tight = Mathf.MoveTowards(_tight, _stage >= GenomeView.InjectStage.IntoTube ? 1f : 0f, dt * 4f);
        float s = 1f - Mathf.Exp(-speed / ReferenceSpeed);
        Follow(_rub, s * RubVolume, dt); // quick both ways: it starts and stops with the strand
        Follow(_rungs, s * RungVolume * Mathf.Lerp(0.8f, 1f, _tight), dt);
        _rub.pitch = Mathf.Lerp(0.8f, 1.25f, s) * Mathf.Lerp(1f, 1.12f, _tight);
        _rubFilter.cutoffFrequency = Mathf.Lerp(700f, 2600f, s) * Mathf.Lerp(1f, 1.3f, _tight);
        // The tick rate tracks the speed itself (not the eased level), so the rungs visibly and audibly agree.
        _rungs.pitch = Mathf.Clamp(RungPitchMin + speed / ReferenceSpeed * 0.35f * Mathf.Lerp(1f, 1.25f, _tight), RungPitchMin, RungPitchMax);
    }

    static void Follow(AudioSource a, float target, float dt) =>
        Level(a, Mathf.MoveTowards(a.volume, target, dt * (target > a.volume ? 8f : 5f)));

    // ---------------- clips ----------------

    // Coming off the mount: two dry clicks (the catch, the release) and a short scrape.
    static float[] BuildUnclip()
    {
        float[] buf = Stereo(0.5f);
        Grain(buf, 0f, 1800f, 1.5f, 0.004f, 0.8f, -0.1f, 11);
        Grain(buf, 0f, 420f, 1.2f, 0.01f, 0.5f, 0f, 13);
        Grain(buf, 0.045f, 1400f, 1.5f, 0.005f, 0.6f, 0.1f, 17);
        Swoosh(buf, 0.03f, 0.12f, 900f, 1400f, 0.15f, 0.8f, 19);
        Lowpass(buf, 3500f);
        Reverb(buf, 0.15f, 0.6f, 0.6f);
        return Normalize(buf, 0.7f);
    }

    // The strand's front meeting the end of the drill: a short muffled stop.
    static float[] BuildStop()
    {
        float[] buf = Stereo(0.6f);
        Glide(buf, 0f, 0.18f, 85f, 60f, 0.004f, 26f, 0.8f, 0.05f);
        Grain(buf, 0f, 380f, 0.9f, 0.018f, 0.7f, 0f, 31);
        Lowpass(buf, 1200f);
        Reverb(buf, 0.2f, 0.65f, 0.6f);
        return Normalize(buf, 0.7f);
    }

    // Friction: broad mid noise (+ a little low end) chopped by fast random stick-slip: dragging through a channel,
    // not air or water.
    static float[] BuildRub()
    {
        const float Length = 2f, Fade = 0.2f;
        float[] buf = Stereo(Length + Fade);
        int frames = buf.Length / 2;
        for (int ch = 0; ch < 2; ch++)
        {
            var rng = new Noise((uint)(401 + ch * 43));
            Biquad body = default, low = default, slip = default, drift = default;
            body.Bandpass(900f, 0.6f);
            low.Lowpass(260f, 0.7f);
            slip.Lowpass(45f, 0.7f);
            drift.Lowpass(3f, 0.7f);
            for (int i = 0; i < frames; i++)
            {
                float n = rng.Next();
                float grain = Mathf.Clamp01(0.45f + 9f * slip.Process(rng.Next())); // stick-slip
                float swell = 0.75f + 0.25f * Mathf.Clamp(8f * drift.Process(rng.Next()), -1f, 1f);
                buf[i * 2 + ch] = (body.Process(n) * (0.3f + 0.7f * grain * grain) + low.Process(n) * 0.5f) * swell;
            }
        }
        return Normalize(Loop(buf, Length, Fade), 0.9f, false);
    }

    // Rung ticks at RungRate, a little uneven, alternating two soft timbres (two base-pair kinds), muffled.
    static float[] BuildRungs()
    {
        const float Length = 2f;
        float[] buf = Stereo(Length + 0.05f);
        var rng = new Noise(733);
        int n = Mathf.RoundToInt(Length * RungRate);
        for (int j = 0; j < n; j++)
        {
            float at = (j + rng.Range(-0.12f, 0.12f)) / RungRate;
            if (at < 0f) at += Length;
            bool pair = (rng.Next() > 0f);
            float gain = rng.Range(0.5f, 1f) * (j % 5 == 0 ? 1.2f : 1f); // a turn of the helix every five
            Grain(buf, at, pair ? 1100f : 1600f, 1.3f, rng.Range(0.003f, 0.005f), gain, rng.Range(-0.3f, 0.3f), (uint)(j * 7 + 1));
            Grain(buf, at, pair ? 300f : 380f, 1f, 0.006f, gain * 0.35f, 0f, (uint)(j * 7 + 3));
        }
        int frames = Samples(Length); // wrap what rang past the end onto the start: seamless
        var loop = new float[frames * 2];
        for (int i = 0; i < buf.Length / 2; i++) Add(loop, i % frames, buf[i * 2], buf[i * 2 + 1]);
        Lowpass(loop, 3000f);
        return Normalize(loop, 0.8f, false);
    }
}
