using UnityEngine;
using static Synth;

/// <summary>
/// Creature sounds (Audio/CLAUDE.md): steps (a soft "bloo" per planted foot: the player's and the <see cref="Voiced"/>
/// nearest crawlers'; everyone else feeds the crowd bed, a 2D loop following crawling *motion* near the camera),
/// impacts (a trampoline "sproing", <see cref="Tiers"/> strengths), the dash burst, the player's flight rush.
/// Creates itself. Cost: a distance check per event (Sfx), a crowd scan O(creatures) every <see cref="ScanEvery"/> s.
/// </summary>
public class CreatureAudio : MonoBehaviour
{
    const float StepVolume = 0.2f, StepRange = 25f, ReferenceLeg = 1.5f, NearStepVolume = 0.5f, NearStepRange = 10f;
    const float CrowdVolume = 0.15f, CrowdRange = 40f, FullCrowd = 8f, ScanEvery = 0.1f, CrowdFade = 0.3f;
    const float ImpactVolume = 0.8f, ImpactRange = 45f, FullImpactSpeed = 15f, BurstVolume = 0.6f, BurstRange = 40f;
    const float ChargedVolume = 0.4f, ChargedRange = 25f;  // a cue every dash: kept small (sounds get too present easily)
    const float ShatterVolume = 0.55f, ShatterRange = 40f;
    const float FlightVolume = 0.15f, FlightCurve = 1.8f, FullFlightSpeed = 25f, FlightEase = 0.25f;
    const int Voiced = 2, Tiers = 4, Variants = 2;

    public static CreatureAudio Instance { get; private set; }
    static VirusMovement s_player;
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { Instance = null; s_player = null; }

    /// <summary>The player: the VirusMovement without a VirusAI (cached).</summary>
    public static VirusMovement Player => s_player ? s_player : s_player = FindPlayer();
    public static VirusMovement FindPlayer()
    {
        foreach (var m in FindObjectsByType<VirusMovement>(FindObjectsSortMode.None))
            if (!m.TryGetComponent<VirusAI>(out _)) return m;
        return null;
    }

    AudioClip[] _steps;
    AudioClip[][] _impacts; // [strength tier][variant]
    AudioClip _burst, _flightClip, _crowdClip, _charged, _shatter;
    AudioSource _flight, _crowd;
    AudioLowPassFilter _flightFilter;
    readonly Organism[] _voiced = new Organism[Voiced];
    readonly float[] _voicedDistance = new float[Voiced];
    Organism _player;
    float _crowdTarget, _crowdLevel, _nextScan, _open;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap() => Ensure<CreatureAudio>("Creature Audio");

    void OnEnable()
    {
        Instance = this;
        EnsureSources();
        if (SceneTransition.Active) EnqueueClips();
        else Ready();
    } // here, not Start: a script reload clears what isn't serialized
    void OnDisable() { if (Instance == this) Instance = null; }

    void EnsureSources()
    {
        if (!_crowd) _crowd = Source(this, "Crowd Bed", loop: true, volume: 0f); // own object: the flight's low-pass would muffle it
        if (!_flight)
        {
            _flight = Source(this, loop: true, volume: 0f);
            _flightFilter = gameObject.AddComponent<AudioLowPassFilter>();
        }
    }

    void EnqueueClips()
    {
        EnqueueWarmup(() => { if (this) ReadySteps(); });
        for (int t = 0; t < Tiers; t++)
        {
            int tier = t;
            EnqueueWarmup(() => { if (this) ReadyImpactTier(tier); });
        }
        EnqueueWarmup(() => { if (this) ReadyMisc(); });
    }

    void ReadySteps()
    {
        if (_steps == null || _steps.Length == 0 || !_steps[0])
        {
            _steps = new AudioClip[6];
            for (int i = 0; i < _steps.Length; i++) { int idx = i; _steps[i] = Cached("Step " + idx, () => BuildStep((uint)(idx + 1)), true); }
        }
    }

    void ReadyImpactTier(int t)
    {
        if (_impacts == null || _impacts.Length != Tiers) _impacts = new AudioClip[Tiers][];
        if (_impacts[t] != null && _impacts[t].Length == Variants && _impacts[t][0]) return;
        _impacts[t] = new AudioClip[Variants];
        for (int v = 0; v < Variants; v++)
        {
            int vv = v;
            _impacts[t][vv] = Cached($"Impact {t}.{vv}", () => BuildImpact((uint)(t * 10 + vv + 11), t / (Tiers - 1f)), true);
        }
    }

    void ReadyMisc()
    {
        if (!_burst) _burst = Cached("Burst", BuildBurst, true);
        if (!_charged) _charged = Cached("Dash Charged", BuildCharged, true);
        if (!_shatter) _shatter = Cached("Dash Shatter", BuildShatter, true);
        if (!_flightClip) _flightClip = Cached("Flight", BuildFlight);
        if (!_crowdClip) _crowdClip = Cached("Crowd Patter", BuildCrowd);
    }

    void Ready()
    {
        ReadySteps();
        for (int t = 0; t < Tiers; t++) ReadyImpactTier(t);
        ReadyMisc();
        EnsureSources();
    }

    /// <summary>A foot planted. 'leg' = the leg's length (bigger legs sound lower); 'owner' = whose.</summary>
    public static void Step(Vector3 position, float leg, ISurfaceContact owner)
    {
        var a = Instance;
        if (!a || a._steps == null || a._steps.Length == 0 || !a._steps[0]) return;
        float volume = StepVolume;
        if (!ReferenceEquals(owner, a._player))
        {
            bool voiced = false;
            foreach (Organism v in a._voiced) voiced |= v && ReferenceEquals(owner, v);
            if (!voiced) return; // the crowd bed covers it
            volume *= NearStepVolume;
        }
        float pitch = Mathf.Clamp(Mathf.Sqrt(ReferenceLeg / Mathf.Max(0.05f, leg)), 0.5f, 2f) * Random.Range(0.93f, 1.08f);
        Sfx.Play(a._steps[Random.Range(0, a._steps.Length)], position, volume * Random.Range(0.75f, 1f), pitch, StepRange);
    }

    /// <summary>Touched down at 'speed' m/s.</summary>
    public static void Impact(Vector3 position, float speed)
    {
        var a = Instance;
        if (!a || a._impacts == null || a._impacts.Length == 0) return;
        float hard = Mathf.Clamp01(speed / FullImpactSpeed);
        AudioClip[] tier = a._impacts[Mathf.Clamp(Mathf.RoundToInt(hard * (Tiers - 1)), 0, Tiers - 1)];
        if (tier == null || tier.Length == 0 || !tier[0]) return;
        Sfx.Play(tier[Random.Range(0, tier.Length)], position, ImpactVolume * Mathf.Lerp(0.3f, 1f, Mathf.Sqrt(hard)), Random.Range(0.96f, 1.04f), ImpactRange);
    }

    /// <summary>A dash started.</summary>
    /// <summary>The player's dash charged again (VirusHead): a small crystal "ching", from the ball.</summary>
    public static void Charged(Vector3 ball)
    {
        if (!Instance) return;
        if (!Instance._charged) Instance.Ready();
        Sfx.Play(Instance._charged, ball, ChargedVolume, Random.Range(0.98f, 1.03f), ChargedRange);
    }

    /// <summary>A dash spent the core's charge (VirusHead): its shell of energy shattering, from the ball.</summary>
    public static void Shatter(Vector3 ball)
    {
        if (!Instance) return;
        if (!Instance._shatter) Instance.Ready();
        Sfx.Play(Instance._shatter, ball, ShatterVolume, Random.Range(0.95f, 1.06f), ShatterRange);
    }

    public static void Burst(Vector3 position)
    {
        var a = Instance;
        if (!a || !a._burst) return;
        Sfx.Play(a._burst, position, BurstVolume, Random.Range(0.95f, 1.08f), BurstRange);
    }

    void Update()
    {
        if (!_flight || !_flightClip || !_crowdClip) Ready();
        if (Time.unscaledTime >= _nextScan)
        {
            _nextScan = Time.unscaledTime + ScanEvery;
            ScanCrowd();
        }
        _crowdLevel = Mathf.MoveTowards(_crowdLevel, _crowdTarget, CrowdVolume / (_crowdTarget > _crowdLevel ? 0.2f : CrowdFade) * Time.deltaTime);
        Level(_crowd, _crowdLevel, 0.002f, _crowdClip, true);

        float target = 0f;
        if (_player && _player.Rb && _player.InState(_player.flying))
            target = Mathf.Clamp01(_player.Rb.linearVelocity.magnitude / FullFlightSpeed);
        _open = Mathf.MoveTowards(_open, target, Time.deltaTime / FlightEase);
        if (!Level(_flight, FlightVolume * Mathf.Pow(_open, FlightCurve), 0.001f, _flightClip, true)) return; // background: up only when really moving
        _flight.pitch = 0.92f + 0.16f * _open; // pitching a noise bed much reads as a machine
        _flightFilter.cutoffFrequency = 250f + 1500f * _open * _open; // water: stays muffled
    }

    // How much crawling there is near the camera (the bed's level; driven by motion, since feet keep settling after a
    // stop) and the nearest few crawlers (voiced). O(creatures): a distance and a state check each.
    void ScanCrowd()
    {
        if (!_player) { VirusMovement m = Player; _player = m ? m.Organism : null; }
        Vector3 cam = SimulationTicker.CameraPosition;
        float sum = 0f, range2 = CrowdRange * CrowdRange;
        for (int i = 0; i < Voiced; i++) { _voiced[i] = null; _voicedDistance[i] = float.MaxValue; }
        foreach (Organism o in Organism.All)
        {
            if (!o || o == _player || !o.OnSurface) continue;
            float d2 = (o.transform.position - cam).sqrMagnitude;
            if (d2 >= range2) continue;
            Crawl crawl = o.grounded.moving.crawl;
            float pace = crawl.speed > 0f ? Mathf.Clamp01(crawl.CurrentSpeed / crawl.speed) : 0f;
            if (pace < 0.15f) continue; // standing, or only settling its feet
            float d = Mathf.Sqrt(d2);
            sum += pace * (1f - d / CrowdRange);
            if (d > NearStepRange) continue;
            for (int k = 0; k < Voiced; k++) // insert into the nearest few
            {
                if (d >= _voicedDistance[k]) continue;
                for (int m = Voiced - 1; m > k; m--) { _voiced[m] = _voiced[m - 1]; _voicedDistance[m] = _voicedDistance[m - 1]; }
                _voiced[k] = o;
                _voicedDistance[k] = d;
                break;
            }
        }
        _crowdTarget = sum < 0.3f ? 0f : CrowdVolume * Mathf.Pow(Mathf.Clamp01(sum / FullCrowd), 0.6f);
    }

    // ---------------- synthesis ----------------

    static float[] BuildStep(uint seed)
    {
        float[] buf = Stereo(0.25f);
        var rng = new Noise(seed * 97u);
        float f0 = rng.Range(170f, 240f);
        Bloo(buf, 0, f0, rng.Range(9f, 14f), 1f, 0f, ref rng);
        return Normalize(buf, 0.7f);
    }

    // "bloo": pitch starts ~35% high and glides into f0 over ~40 ms, ~8 ms onset, a faint 2nd harmonic, a slight gel
    // wobble, a breath of low wet noise; dark (1.2 kHz), ~0.15 s. (A bright click / thumpy squelch were too sharp.)
    static void Bloo(float[] buf, int from, float f0, float wobble, float gain, float pan, ref Noise rng)
    {
        Biquad wet = default, soft = default;
        wet.Bandpass(rng.Range(350f, 600f), 1.5f);
        soft.Lowpass(1200f, 0.7f);
        float l = gain * Mathf.Sqrt(1f - pan), r = gain * Mathf.Sqrt(1f + pan);
        int count = Mathf.Min(buf.Length / 2 - from, Samples(0.2f));
        double phase = 0;
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate;
            float f = f0 * (1f + 0.35f * Mathf.Exp(-t * 25f)) * (1f + 0.04f * Mathf.Exp(-t * 20f) * Mathf.Sin(2f * Mathf.PI * wobble * t));
            phase += 2.0 * System.Math.PI * f / Rate;
            float env = Mathf.SmoothStep(0f, 1f, t / 0.008f) * Mathf.Exp(-t * 22f);
            float tone = (float)System.Math.Sin(phase) + 0.15f * (float)System.Math.Sin(2.0 * phase);
            float v = soft.Process((tone + wet.Process(rng.Next()) * 0.25f) * env);
            Add(buf, from + i, v * l, v * r);
        }
    }

    // Trampoline bounce, 'strength' 0 (light hop) .. 1 (hard landing): a "sproing" then rebounds, each gap x0.68,
    // quieter, a little higher and shorter. Harder: lower, bigger glide, more bounces, longer rings, a membrane thump.
    static float[] BuildImpact(uint seed, float strength)
    {
        float[] buf = Stereo(2f);
        var rng = new Noise(seed * 131u);
        int bounces = 2 + Mathf.RoundToInt(4f * strength);
        float f0 = Mathf.Lerp(135f, 75f, strength) * rng.Range(0.94f, 1.06f);
        float sweep = Mathf.Lerp(0.45f, 1f, strength);      // how far the pitch glides up (x f0)
        float ring = Mathf.Lerp(8f, 4f, strength);          // decay rate of the first bounce, 1/s
        float gap = Mathf.Lerp(0.13f, 0.28f, strength) * rng.Range(0.92f, 1.08f);
        float wobble = rng.Range(11f, 15f), at = 0f, amp = 1f;
        for (int k = 0; k < bounces; k++)
        {
            Sproing(buf, at, f0 * (1f + 0.08f * k), sweep * (1f - 0.12f * k), amp, ring * (1f + 0.45f * k), wobble, (uint)(seed + k * 7));
            at += gap;
            gap *= 0.68f;
            amp *= Mathf.Lerp(0.45f, 0.6f, strength);
        }
        Membrane(buf, Mathf.Lerp(62f, 48f, strength), 0.6f * strength);
        for (int k = 0, n = 2 + Mathf.RoundToInt(3f * strength); k < n; k++)
            Bubble(buf, rng.Range(0.05f, 0.4f), rng.Range(350f, 750f), rng.Range(0.04f, 0.08f), 0.1f, rng.Range(-0.3f, 0.3f));
        Lowpass(buf, 3200f);
        Reverb(buf, 0.15f, 0.6f, 0.6f);
        return Normalize(buf, Mathf.Lerp(0.6f, 0.9f, strength));
    }

    // One bounce: the pitch glides from 0.7x up by 'sweep' as the skin stretches, a dying spring vibrato, a touch of
    // 2nd / 3rd harmonic (rubbery), a short soft slap at contact.
    static void Sproing(float[] buf, float start, float f0, float sweep, float amp, float decay, float wobble, uint seed)
    {
        var rng = new Noise(seed * 977u + 5u);
        Biquad slap = default;
        slap.Lowpass(1500f, 0.8f);
        int from = Samples(start), count = Mathf.Min(buf.Length / 2 - from, Samples(6f / decay));
        double phase = 0;
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate;
            float glide = 0.7f + sweep * (1f - Mathf.Exp(-t * 16f));
            float vibrato = 1f + 0.09f * Mathf.Exp(-t * 3.5f) * Mathf.Sin(2f * Mathf.PI * wobble * t);
            phase += 2.0 * System.Math.PI * f0 * glide * vibrato / Rate;
            float env = amp * Mathf.Exp(-t * decay) * Mathf.Min(1f, t * 300f);
            float body = ((float)System.Math.Sin(phase) + 0.3f * (float)System.Math.Sin(2.0 * phase)
                          + 0.1f * (float)System.Math.Sin(3.0 * phase)) * env;
            float wet = slap.Process(rng.Next()) * amp * 0.25f * Mathf.Exp(-t * 70f);
            Add(buf, from + i, body + wet);
        }
    }

    // The trampoline's skin: a deep thump dropping in pitch, under the first bounce.
    static void Membrane(float[] buf, float freq, float amp)
    {
        if (amp <= 0f) return;
        int count = Mathf.Min(buf.Length / 2, Samples(0.6f));
        double phase = 0;
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate;
            phase += 2.0 * System.Math.PI * freq * (1f + 0.5f * Mathf.Exp(-t * 20f)) / Rate;
            Add(buf, i, (float)System.Math.Sin(phase) * amp * Mathf.Exp(-t * 9f) * Mathf.Min(1f, t * 300f));
        }
    }

    // The dash charged again: the crystal re-forming, a shatter run backwards (the user: a "ching", "not enough ch",
    // "a different kind of shatter", not a "ding"): tiny glass tinkles quickening and swelling together over 0.22 s,
    // landing on a crisp "tsch" (two bright noise bursts) with a brief high glint and a few short sparkles after. No held
    // tone (a sustained crystal partial read as a ding).
    static float[] BuildCharged()
    {
        const float Land = 0.22f;
        float[] buf = Stereo(1.2f);
        var rng = new Noise(61);
        for (int k = 0; k < 26; k++)
        {
            float u = rng.Range(0f, 1f), at = Land * (1f - Mathf.Sqrt(u)); // quickening toward the landing
            float near = at / Land;                                        // 0 far .. 1 at the landing
            Bell(buf, at, rng.Range(4200f, 8800f), 0.025f + 0.07f * near * near, rng.Range(0.025f, 0.06f), rng.Range(-0.5f, 0.5f));
        }
        Grain(buf, Land, 9000f, 0.9f, 0.035f, 0.75f, 0.08f, 63);    // the "tsch"
        Grain(buf, Land + 0.002f, 5600f, 1.4f, 0.02f, 0.4f, -0.12f, 65);
        Bell(buf, Land + 0.003f, 4186f, 0.14f, 0.12f, 0f);           // a brief glint, no ring
        for (int k = 0; k < 7; k++)
            Bell(buf, Land + 0.01f + k * 0.022f + rng.Range(0f, 0.012f), rng.Range(5200f, 9000f), 0.05f * (1f - k / 8f), 0.05f, rng.Range(-0.6f, 0.6f));
        Highpass(buf, 900f);
        Lowpass(buf, 13000f);
        Reverb(buf, 0.22f, 0.78f, 0.4f);
        return Normalize(buf, 0.8f);
    }

    // The dash spent the core's charge: its shell breaking under the push (the user: a shattering sound, then "too magic,
    // not fitting of boost": a spray of glassy tinkles read as a spell). Kinetic now: a hard crack, a quick crunch of
    // short resonant glass grains (all within ~0.09 s), a deep thump under it; a small dry room. The dash's own whoosh
    // (Burst) plays beside it.
    static float[] BuildShatter()
    {
        float[] buf = Stereo(0.8f);
        Glide(buf, 0f, 0.35f, 180f, 55f, 0.002f, 14f, 0.6f, 0.08f);       // the thump
        Grain(buf, 0f, 2600f, 0.8f, 0.012f, 0.7f, 0f, 51);                  // the crack
        Grain(buf, 0.001f, 5200f, 1.2f, 0.008f, 0.4f, 0.15f, 53);
        var rng = new Noise(57);
        for (int k = 0; k < 22; k++)                                        // the crunch
        {
            float u = rng.Range(0f, 1f), at = 0.004f + u * 0.085f;
            Grain(buf, at, rng.Range(1500f, 6000f), rng.Range(3f, 6f), rng.Range(0.004f, 0.012f),
                  0.25f * (1f - 0.7f * u), rng.Range(-0.5f, 0.5f), (uint)(60 + k));
        }
        Bell(buf, 0.006f, 1720f, 0.12f, 0.03f, -0.2f);                      // two glassy knocks, no ring
        Bell(buf, 0.018f, 2580f, 0.09f, 0.025f, 0.25f);
        Lowpass(buf, 9000f);
        Reverb(buf, 0.15f, 0.6f, 0.5f);
        return Normalize(buf, 0.85f);
    }

    // Underwater whoosh with a trail of bubbles.
    static float[] BuildBurst()
    {
        float[] buf = Stereo(1f);
        Swoosh(buf, 0f, 0.5f, 250f, 1800f, 0.9f, 0.8f, 21);
        var rng = new Noise(23);
        for (int b = 0; b < 6; b++)
            Bubble(buf, rng.Range(0.1f, 0.6f), rng.Range(500f, 1200f), rng.Range(0.03f, 0.07f), 0.15f, 0f);
        Lowpass(buf, 2200f);
        Reverb(buf, 0.2f, 0.6f, 0.5f);
        return Normalize(buf, 0.8f);
    }

    // Water, not air (6 s loop): brown noise low-passed + a broad quiet "flow" band the speed filter opens, swelling
    // slowly and unevenly per side. Nothing narrow, resonant or bright (bubbles shrill, gurgle band unpleasant).
    static float[] BuildFlight()
    {
        const float Length = 6f, Fade = 1f;
        float[] buf = Stereo(Length + Fade);
        int frames = buf.Length / 2;
        for (int ch = 0; ch < 2; ch++)
        {
            var rng = new Noise((uint)(31 + ch * 17));
            Biquad deep = default, flow = default;
            deep.Lowpass(320f, 0.6f);
            flow.Bandpass(650f, 0.6f);
            float p1 = rng.Range(0f, 6.28f), p2 = rng.Range(0f, 6.28f), brown = 0f;
            for (int i = 0; i < frames; i++)
            {
                float t = i / (float)Rate, w = rng.Next();
                brown = (brown + 0.02f * w) / 1.02f; // leaky integrator: brown noise
                float swell = (0.75f + 0.25f * Mathf.Sin(2f * Mathf.PI * 0.17f * t + p1)) * (0.85f + 0.15f * Mathf.Sin(2f * Mathf.PI * 0.41f * t + p2));
                float flowSwell = 0.6f + 0.4f * Mathf.Sin(2f * Mathf.PI * 0.29f * t + p2);
                buf[i * 2 + ch] = deep.Process(brown * 6f) * swell + flow.Process(w) * 0.5f * flowSwell;
            }
        }
        Highpass(buf, 140f); // the rumble under ~140 Hz made it sit in front of everything
        Reverb(buf, 0.15f, 0.7f, 0.7f);
        return Normalize(Loop(buf, Length, Fade), 0.8f, false);
    }

    // Crowd bed (6 s loop): a soft low brown-noise wash + 450 quiet low "bloo"s, too dense to pick out (sparse pitched
    // blips sounded like popcorn).
    static float[] BuildCrowd()
    {
        const float Length = 6f, Fade = 0.8f;
        float[] buf = Stereo(Length + Fade);
        var rng = new Noise(77);
        for (int e = 0; e < 450; e++)
        {
            int from = Samples(rng.Range(0f, Length + Fade - 0.2f));
            Bloo(buf, from, rng.Range(110f, 180f), rng.Range(9f, 14f), rng.Range(0.15f, 0.5f), rng.Range(-0.8f, 0.8f), ref rng);
        }
        for (int ch = 0; ch < 2; ch++)
        {
            var n = new Noise((uint)(55 + ch));
            Biquad lp = default;
            lp.Lowpass(400f, 0.6f);
            float brown = 0f;
            for (int i = 0; i < buf.Length / 2; i++)
            {
                brown = (brown + 0.02f * n.Next()) / 1.02f;
                buf[i * 2 + ch] += lp.Process(brown * 6f) * 0.5f;
            }
        }
        Lowpass(buf, 900f);
        Reverb(buf, 0.2f, 0.6f, 0.6f);
        return Normalize(Loop(buf, Length, Fade), 0.8f, false);
    }
}
