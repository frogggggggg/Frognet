using UnityEngine;
using static Synth;

/// <summary>
/// Focus mode's sound, following the player's focus events (Audio/CLAUDE.md): entering, a wet muffled underwater
/// inject, then (after <see cref="TransitionDelay"/>) a soft underwater bloom as the sweep washes outward; leaving fades
/// that and plays the wash falling back. No piano, nothing sharp or tonal up front. Creates itself.
/// Cost: two 2D sources, a fade eased per frame.
/// </summary>
public class FocusSound : MonoBehaviour
{
    const float InjectVolume = 0.9f, TransitionVolume = 0.6f, ExitVolume = 0.4f, TransitionDelay = 0.12f, FadeTime = 0.25f;

    AudioClip _inject, _transition, _exit;
    AudioSource _hits, _sweep;
    VirusMovement _hooked;
    bool _fading, _inFocus, _resetTried; // _inFocus (serialized): a script reload re-fires enter on a focused player

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap() => Ensure<FocusSound>("Focus Sound");

    void OnEnable() => Hook();
    void Start() { Hook(); if (SceneTransition.Active) EnqueueWarmup(() => { if (this) Ready(); }); else Ready(); } // again: the player may turn up after the bootstrap

    void OnDisable()
    {
        if (_hooked)
        {
            _hooked.onFocusModeEnter.RemoveListener(Enter);
            _hooked.onFocusModeExit.RemoveListener(Leave);
        }
        _hooked = null;
    }

    void Hook()
    {
        OnDisable(); // always re-add: a script reload keeps _hooked but drops its runtime listeners
        _hooked = CreatureAudio.Player;
        if (!_hooked) return;
        _hooked.onFocusModeEnter.AddListener(Enter);
        _hooked.onFocusModeExit.AddListener(Leave);
    }

    void Ready()
    {
        if (!_hits) _hits = Source(this); // 2D, on this object (hidden DontSave children made no sound)
        if (!_sweep) _sweep = Source(this);
        if (!_inject) _inject = Cached("Focus Inject", BuildInject);
        if (!_transition) _transition = Cached("Focus Transition", BuildTransition);
        if (!_exit) _exit = Cached("Focus Exit", BuildExit);
    }

    void Enter()
    {
        if (_inFocus) return;
        _inFocus = true;
        Ready();
        _fading = false;
        _hits.PlayOneShot(_inject, InjectVolume);
        _sweep.Stop();
        _sweep.clip = _transition;
        _sweep.volume = TransitionVolume;
        _sweep.PlayScheduled(AudioSettings.dspTime + TransitionDelay);
        if (!_resetTried) StartCoroutine(CheckDevice());
    }

    // Unity's audio device can stall (everything "plays", the mixer clock stands still): restart it once.
    System.Collections.IEnumerator CheckDevice()
    {
        double dspStart = AudioSettings.dspTime;
        float realStart = Time.realtimeSinceStartup;
        for (float t = 0f; t < 0.5f; t += Time.unscaledDeltaTime) yield return null;
        if (_resetTried || AudioSettings.dspTime - dspStart > (Time.realtimeSinceStartup - realStart) * 0.5f) yield break;
        _resetTried = true;
        Debug.LogWarning("FocusSound: Unity's audio device is stalled; restarting it (AudioSettings.Reset).", this);
        AudioSettings.Reset(AudioSettings.GetConfiguration());
    }

    void Leave()
    {
        _inFocus = false;
        Ready();
        _fading = _sweep.isPlaying;
        _hits.PlayOneShot(_exit, ExitVolume);
    }

    void Update()
    {
        if (!_fading || !_sweep) return;
        _sweep.volume = Mathf.MoveTowards(_sweep.volume, 0f, TransitionVolume * Time.unscaledDeltaTime / FadeTime);
        if (_sweep.volume > 0f) return;
        _sweep.Stop();
        _fading = false;
    }

    // ---------------- synthesis ----------------

    // A meaty wet injection: a saturated thump dropping in pitch, a resonant squelch sliding down, a lumpy gurgle,
    // bubbles, all heard through water.
    static float[] BuildInject()
    {
        float[] buf = Stereo(1.4f);
        var noise = new Noise(11);
        Biquad squelch = default, gurgle = default, water = default;
        gurgle.Lowpass(260f, 0.9f);
        water.Lowpass(1100f, 0.8f);
        double phase = 0;
        int body = Samples(1f);
        for (int i = 0; i < body; i++)
        {
            float t = i / (float)Rate;
            phase += 2.0 * System.Math.PI * (40f + 115f * Mathf.Exp(-t * 13f)) / Rate;
            float thump = (float)System.Math.Tanh(System.Math.Sin(phase) * Mathf.Exp(-t * 6f) * Mathf.Min(1f, t * 300f) * 2.5f) * 0.7f;
            if ((i & 15) == 0) squelch.Bandpass(170f + 1300f * Mathf.Exp(-t * 8f) * (1f + 0.2f * Mathf.Sin(2f * Mathf.PI * 19f * t)), 5f);
            float n = noise.Next();
            float sq = squelch.Process(n) * Mathf.Exp(-t * 7f) * Mathf.Min(1f, t * 120f) * 2.2f;
            float lump = 0.5f + 0.5f * Mathf.Sin(2f * Mathf.PI * 7f * t + 3f * Mathf.Sin(2f * Mathf.PI * 2.3f * t));
            float gu = gurgle.Process(n) * lump * Mathf.Exp(-t * 3.5f) * Mathf.Min(1f, t * 20f) * 1.5f;
            Add(buf, i, water.Process(thump + sq + gu));
        }
        for (int b = 0; b < 9; b++)
        {
            float at = 0.04f + noise.Range(0f, 0.55f);
            Bubble(buf, at, noise.Range(280f, 800f), noise.Range(0.04f, 0.11f), 0.3f * (1f - at), noise.Range(-0.6f, 0.6f));
        }
        Reverb(buf, 0.3f, 0.7f, 0.6f);
        return Normalize(buf);
    }

    // The sweep washing outward: a broad noise band swelling 300 Hz -> 1.6 kHz (water moving, not air), 16 small
    // bubbles rising and thinning, a faint glassy D6 + A6 shimmer, a big soft reverb.
    static float[] BuildTransition()
    {
        float[] buf = Stereo(2.2f);
        Swoosh(buf, 0f, 0.9f, 300f, 1600f, 0.09f, 0.8f, 5);
        var rng = new Noise(71);
        for (int b = 0; b < 16; b++)
        {
            float u = b / 15f, at = 0.05f + 0.7f * u * u + rng.Range(0f, 0.04f);
            Bubble(buf, at, 300f + 700f * u + rng.Range(-40f, 40f), rng.Range(0.03f, 0.06f), 0.16f * (1f - 0.6f * u), rng.Range(-0.7f, 0.7f));
        }
        Shimmer(buf, 0.15f, 1175f, 0.05f, 0.9f, -0.3f);
        Shimmer(buf, 0.25f, 1760f, 0.035f, 0.8f, 0.3f);
        Reverb(buf, 0.3f, 0.8f, 0.5f);
        return Normalize(buf, 0.7f);
    }

    // Back out: the wash falling (1.4 kHz -> 300 Hz), a few sinking bubbles, a soft A5 shimmer.
    static float[] BuildExit()
    {
        float[] buf = Stereo(1.5f);
        Swoosh(buf, 0f, 0.55f, 1400f, 300f, 0.07f, 0.8f, 9);
        var rng = new Noise(83);
        for (int b = 0; b < 6; b++)
        {
            float u = b / 5f;
            Bubble(buf, 0.03f + 0.3f * u + rng.Range(0f, 0.03f), 700f - 350f * u, rng.Range(0.03f, 0.05f), 0.12f, rng.Range(-0.6f, 0.6f));
        }
        Shimmer(buf, 0.02f, 880f, 0.035f, 0.5f, 0f);
        Reverb(buf, 0.25f, 0.75f, 0.5f);
        return Normalize(buf, 0.55f);
    }
}
