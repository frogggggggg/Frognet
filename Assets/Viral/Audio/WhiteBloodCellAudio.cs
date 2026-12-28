using System.Collections.Generic;
using UnityEngine;
using static Synth;

/// <summary>
/// White blood cell sounds from WhiteBloodCells' events (the cells have no audio code; Audio/CLAUDE.md): one-shots per
/// event (throttled, quieter for a catch that isn't the player), presence / strain loops on the <see cref="LoopVoices"/>
/// nearest cells. Creates itself; clips built on first use. Cost: a pass over the cells every <see cref="ScanEvery"/> s
/// (O(cells)), LoopVoices x 2 looping sources.
/// </summary>
public class WhiteBloodCellAudio : MonoBehaviour
{
    const float NoticeVolume = 0.25f, GulpVolume = 0.6f, SmallGulpVolume = 0.18f, TearVolume = 0.6f, MergeVolume = 0.65f;
    const float AbsorbVolume = 0.55f, RespawnVolume = 0.4f, Range = 80f, OtherPreyVolume = 0.45f;
    const float NoticeCooldown = 12f, SmallGulpGap = 2.2f;
    const float PresenceVolume = 0.12f, StrainVolume = 0.25f, PresenceRange = 45f, ScanEvery = 0.25f, ReferenceRadius = 7f;
    public const int LoopVoices = 2;

    AudioClip _notice, _gulp, _smallGulp, _tear, _merge, _absorb, _respawn, _presenceClip, _strainClip;
    // Per voice: the cell it follows, its presence and strain loops (serialized: a script reload keeps the playing loops).
    WhiteBloodCell[] _cells = new WhiteBloodCell[LoopVoices];
    AudioSource[] _presence, _strain;
    readonly WhiteBloodCell[] _nearest = new WhiteBloodCell[LoopVoices];
    float _nextScan, _nextNotice, _nextSmallGulp;
    WhiteBloodCell _lastNoticer;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap() => Ensure<WhiteBloodCellAudio>("White Blood Cell Audio");

    void OnEnable()
    {
        WhiteBloodCells.Noticed += OnNoticed;
        WhiteBloodCells.Engulfing += OnEngulfing;
        WhiteBloodCells.Gulped += OnGulped;
        WhiteBloodCells.TornFree += OnTornFree;
        WhiteBloodCells.Merging += OnMerging;
        WhiteBloodCells.Absorbed += OnAbsorbed;
        WhiteBloodCells.Respawned += OnRespawned;
        if (SceneTransition.Active) EnqueueWarmup(() => { if (this) Ready(); });
    }

    void OnDisable()
    {
        WhiteBloodCells.Noticed -= OnNoticed;
        WhiteBloodCells.Engulfing -= OnEngulfing;
        WhiteBloodCells.Gulped -= OnGulped;
        WhiteBloodCells.TornFree -= OnTornFree;
        WhiteBloodCells.Merging -= OnMerging;
        WhiteBloodCells.Absorbed -= OnAbsorbed;
        WhiteBloodCells.Respawned -= OnRespawned;
    }

    void Ready()
    {
        if (_notice) return;
        _notice = Cached("White Cell Notice", BuildNotice, true);
        _gulp = Cached("White Cell Gulp", BuildGulp, true);
        _smallGulp = Cached("White Cell Small Gulp", BuildSmallGulp, true);
        _tear = Cached("White Cell Torn Free", BuildTear, true);
        _merge = Cached("White Cell Merge", BuildMerge, true);
        _absorb = Cached("White Cell Absorb", BuildAbsorb, true);
        _respawn = Cached("White Cell Respawn", BuildRespawn, true);
        _presenceClip = Cached("White Cell Presence", BuildPresence, true);
        _strainClip = Cached("White Cell Strain", BuildStrain, true);
    }

    static bool IsPlayer(Organism o) => o && CreatureAudio.Player && o == CreatureAudio.Player.Organism;
    static float PreyGain(Organism o) => IsPlayer(o) ? 1f : OtherPreyVolume;
    static Vector3 At(WhiteBloodCell cell, Organism prey) => prey ? prey.transform.position : cell.Spot;

    // One hunt swell at a time, never twice from the same cell within the cooldown (losing and re-finding the player
    // restacked it every few seconds).
    void OnNoticed(WhiteBloodCell cell, Organism prey)
    {
        if (!IsPlayer(prey) || Time.time < _nextNotice) return;
        if (cell == _lastNoticer && Time.time < _nextNotice + NoticeCooldown) return;
        _nextNotice = Time.time + NoticeCooldown;
        _lastNoticer = cell;
        Ready();
        Sfx.Play(_notice, cell.Spot, NoticeVolume, Random.Range(0.95f, 1.05f), Range);
    }

    void OnEngulfing(WhiteBloodCell cell, Organism prey)
    {
        Ready();
        Sfx.Play(_gulp, At(cell, prey), GulpVolume * PreyGain(prey), Random.Range(0.9f, 1.05f), Range);
    }

    // The cell gulps every ~0.9 s while reeling; heard every time it was a metronome.
    void OnGulped(WhiteBloodCell cell, Organism prey)
    {
        if (Time.time < _nextSmallGulp) return;
        _nextSmallGulp = Time.time + SmallGulpGap * Random.Range(0.8f, 1.3f);
        Ready();
        Sfx.Play(_smallGulp, cell.Spot, SmallGulpVolume * PreyGain(prey), Random.Range(0.8f, 1.15f), Range * 0.5f);
    }

    void OnTornFree(WhiteBloodCell cell, Organism prey)
    {
        Ready();
        Sfx.Play(_tear, At(cell, prey), TearVolume * PreyGain(prey), Random.Range(0.95f, 1.05f), Range);
    }

    void OnMerging(WhiteBloodCell cell, Organism prey, float speed)
    {
        Ready();
        float k = Mathf.Clamp01(speed / 12f); // harder = louder and lower
        Sfx.Play(_merge, At(cell, prey), MergeVolume * PreyGain(prey) * Mathf.Lerp(0.5f, 1f, k), Mathf.Lerp(1.08f, 0.9f, k) * Random.Range(0.97f, 1.03f), Range);
    }

    void OnAbsorbed(WhiteBloodCell cell, Organism prey)
    {
        Ready();
        Sfx.Play(_absorb, prey ? prey.transform.position : cell.transform.position, AbsorbVolume * PreyGain(prey), Random.Range(0.95f, 1.03f), Range);
    }

    void OnRespawned(Organism o)
    {
        if (!o) return;
        Ready();
        Sfx.Play(_respawn, o.transform.position, RespawnVolume, 1f, Range);
    }

    // ---------------- loops ----------------

    void Update()
    {
        bool have = _presence != null && _presence.Length == LoopVoices && _presence[0];
        if (WhiteBloodCells.All.Count == 0 && !have) return;
        Ready();
        if (!have) MakeVoices();
        if (Time.unscaledTime >= _nextScan)
        {
            _nextScan = Time.unscaledTime + ScanEvery;
            Scan();
        }
        float dt = Time.deltaTime;
        for (int i = 0; i < LoopVoices; i++)
        {
            WhiteBloodCell c = _cells[i];
            AudioSource presence = _presence[i], strain = _strain[i];
            float level = 0f, pull = 0f, pitch = presence.pitch, tension = 0f;
            if (c)
            {
                presence.transform.position = c.transform.position;
                level = PresenceVolume * c.Current switch
                {
                    WhiteBloodCell.State.Hunt => 1.3f,
                    WhiteBloodCell.State.Grip => 1.5f,
                    WhiteBloodCell.State.Engulf => 1.5f,
                    WhiteBloodCell.State.Examine => 1.1f,
                    _ => 1f,
                };
                pitch = Mathf.Clamp(Mathf.Pow(ReferenceRadius / Mathf.Max(c.Radius, 0.1f), 0.35f), 0.7f, 1.3f); // bigger: lower
                if (c.Current == WhiteBloodCell.State.Grip)
                {
                    tension = c.Tension;
                    pull = StrainVolume * Mathf.Lerp(0.3f, 1f, tension);
                }
            }
            presence.volume = Mathf.MoveTowards(presence.volume, level, dt * 0.4f);
            presence.pitch = pitch;
            strain.volume = Mathf.MoveTowards(strain.volume, pull, dt * (pull > strain.volume ? 1.5f : 0.8f));
            strain.pitch = pitch * Mathf.Lerp(0.9f, 1.2f, tension);
        }
    }

    // The nearest cells (from their surface) within PresenceRange keep or take a voice; a voice takes a new cell only
    // once it has faded out, so no loop jumps across the world mid-sound.
    void Scan()
    {
        Vector3 cam = SimulationTicker.CameraPosition;
        float d0 = float.MaxValue, d1 = float.MaxValue;
        _nearest[0] = _nearest[1] = null;
        IReadOnlyList<WhiteBloodCell> all = WhiteBloodCells.All;
        for (int i = 0; i < all.Count; i++) // index loop: foreach over the interface boxes an enumerator
        {
            WhiteBloodCell c = all[i];
            if (!c || !c.isActiveAndEnabled) continue;
            float d = Vector3.Distance(c.transform.position, cam) - c.Radius;
            if (d > PresenceRange) continue;
            if (d < d0) { d1 = d0; _nearest[1] = _nearest[0]; d0 = d; _nearest[0] = c; }
            else if (d < d1) { d1 = d; _nearest[1] = c; }
        }
        for (int i = 0; i < LoopVoices; i++)
            if (_cells[i] && _cells[i] != _nearest[0] && _cells[i] != _nearest[1]) _cells[i] = null;
        foreach (WhiteBloodCell c in _nearest)
        {
            if (!c || _cells[0] == c || _cells[1] == c) continue;
            for (int i = 0; i < LoopVoices; i++)
                if (!_cells[i] && _presence[i].volume < 0.01f && _strain[i].volume < 0.01f) { _cells[i] = c; break; }
        }
    }

    void MakeVoices()
    {
        _cells = new WhiteBloodCell[LoopVoices];
        _presence = new AudioSource[LoopVoices];
        _strain = new AudioSource[LoopVoices];
        for (int i = 0; i < LoopVoices; i++)
        {
            Transform old = transform.Find("White Cell Loop " + i); // left by a script reload that lost the arrays
            if (old && old.GetComponents<AudioSource>() is { Length: 2 } had) { _presence[i] = had[0]; _strain[i] = had[1]; continue; }
            var go = new GameObject("White Cell Loop " + i);
            go.transform.SetParent(transform, false);
            _presence[i] = StartLoop(go, _presenceClip, i);
            _strain[i] = StartLoop(go, _strainClip, i + 7);
        }
    }

    AudioSource StartLoop(GameObject go, AudioClip clip, int seed)
    {
        AudioSource s = Source(go.transform, null, clip, true, 0f, PresenceRange + 20f, 4f);
        s.timeSamples = (int)((seed * 0.37f % 1f) * clip.samples); // the voices don't churn in step
        s.Play();
        return s;
    }

    // ---------------- clips ----------------

    // The hunt swell: a D3 + G#3 tritone with a watery wobble swelling in, muffled, a faint rising wash.
    static float[] BuildNotice()
    {
        float[] buf = Stereo(3.2f);
        float[] notes = { Midi(50), Midi(56) };
        int count = Samples(2f);
        Biquad soft = default;
        soft.Lowpass(700f, 0.7f);
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate;
            float env = Mathf.SmoothStep(0f, 1f, t / 0.7f) * Mathf.Exp(-Mathf.Max(0f, t - 0.7f) * 2.2f) * 0.18f;
            float v = 0f;
            for (int n = 0; n < notes.Length; n++)
                v += Mathf.Sin(2f * Mathf.PI * notes[n] * t + Mathf.Sin(t * 1.7f + n) * 0.25f) * (n == 0 ? 1f : 0.7f);
            Add(buf, i, soft.Process(v * env));
        }
        Swoosh(buf, 0.05f, 1.4f, 260f, 520f, 0.08f, 0.9f, 57);
        Reverb(buf, 0.45f, 0.86f, 0.45f);
        return Normalize(buf, 0.7f);
    }

    // The grab: a deep gliding gulp, a muffled suck, bubbles.
    static float[] BuildGulp()
    {
        float[] buf = Stereo(2.2f);
        Glide(buf, 0f, 0.5f, 150f, 62f, 0.02f, 6f, 1f);
        Swoosh(buf, 0f, 0.4f, 900f, 180f, 0.3f, 1f, 19);
        var rng = new Noise(733);
        for (int i = 0; i < 6; i++)
        {
            float at = 0.12f + i * 0.06f + rng.Range(0f, 0.04f);
            Bubble(buf, at, 260f * Mathf.Pow(2f, -i * 0.1f + rng.Range(0f, 0.3f)), rng.Range(0.025f, 0.05f), 0.18f * (1f - i / 8f), rng.Range(-0.5f, 0.5f));
        }
        Reverb(buf, 0.3f, 0.78f, 0.55f);
        return Normalize(buf, 0.8f);
    }

    // One swallow while reeling: the gulp's shape, shorter and softer (mostly wet swallow, tone just a hint).
    static float[] BuildSmallGulp()
    {
        float[] buf = Stereo(1.2f);
        Glide(buf, 0f, 0.28f, 110f, 75f, 0.03f, 13f, 0.45f);
        Swoosh(buf, 0f, 0.25f, 550f, 180f, 0.2f, 1f, 41);
        Bubble(buf, 0.09f, 190f, 0.035f, 0.14f, -0.3f);
        Bubble(buf, 0.15f, 160f, 0.04f, 0.1f, 0.3f);
        Reverb(buf, 0.25f, 0.75f, 0.55f);
        return Normalize(buf, 0.75f);
    }

    // The suction lets go: an elastic "thwup" gliding up, the arm whipping back (a falling wash), rising bubbles, a
    // faint E6 / B6 glint of relief.
    static float[] BuildTear()
    {
        float[] buf = Stereo(2.4f);
        Glide(buf, 0f, 0.3f, 85f, 240f, 0.004f, 14f, 1f, 0.08f);
        Swoosh(buf, 0.02f, 0.45f, 1200f, 280f, 0.28f, 1f, 83);
        var rng = new Noise(311);
        for (int i = 0; i < 6; i++)
        {
            float u = i / 5f;
            Bubble(buf, 0.05f + 0.3f * u + rng.Range(0f, 0.03f), Mathf.Lerp(200f, 520f, u) * rng.Range(0.9f, 1.1f),
                   rng.Range(0.03f, 0.05f), 0.14f * (1f - u * 0.5f), rng.Range(-0.6f, 0.6f));
        }
        Shimmer(buf, 0.14f, 1319f, 0.03f, 0.6f, -0.25f);
        Shimmer(buf, 0.24f, 1976f, 0.018f, 0.5f, 0.25f);
        Reverb(buf, 0.4f, 0.82f, 0.45f);
        return Normalize(buf, 0.75f);
    }

    // A drop into a pool: a plop falling into a low tone, a muffled thump, the jelly's deep wobble.
    static float[] BuildMerge()
    {
        float[] buf = Stereo(2f);
        Glide(buf, 0f, 0.45f, 230f, 88f, 0.003f, 9f, 1f, 0.06f);
        Biquad thump = default;
        thump.Lowpass(260f, 0.7f);
        var n = new Noise(97);
        int count = Samples(0.12f);
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate;
            Add(buf, i, thump.Process(n.Next()) * Mathf.Min(1f, t * 400f) * Mathf.Exp(-t * 35f) * 5f);
        }
        double phase = 0;
        int from = Samples(0.02f);
        count = Samples(1.2f);
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate;
            phase += 2.0 * System.Math.PI * 48.0 * (1.0 + 0.04 * System.Math.Sin(2.0 * System.Math.PI * 7.0 * t)) / Rate;
            Add(buf, from + i, (float)System.Math.Sin(phase) * Mathf.Min(1f, t * 60f) * Mathf.Exp(-t * 3.5f) * 0.55f);
        }
        var rng = new Noise(505);
        for (int i = 0; i < 4; i++)
            Bubble(buf, 0.1f + i * 0.08f + rng.Range(0f, 0.04f), rng.Range(120f, 190f), rng.Range(0.04f, 0.06f), 0.12f, rng.Range(-0.5f, 0.5f));
        Reverb(buf, 0.35f, 0.8f, 0.55f);
        return Normalize(buf, 0.8f);
    }

    // Sinking away: a wash falling into the deep, bubbles sinking fainter, a dark muffled A3 + D#4 tritone under it.
    static float[] BuildAbsorb()
    {
        float[] buf = Stereo(4f);
        Swoosh(buf, 0f, 1.8f, 700f, 140f, 0.25f, 0.9f, 29);
        var rng = new Noise(1201);
        for (int i = 0; i < 10; i++)
        {
            float u = i / 9f;
            Bubble(buf, 0.1f + 1.4f * u + rng.Range(0f, 0.06f), Mathf.Lerp(320f, 110f, u) * rng.Range(0.9f, 1.1f),
                   rng.Range(0.04f, 0.07f), 0.14f * (1f - u * 0.7f), rng.Range(-0.6f, 0.6f));
        }
        Biquad soft = default;
        soft.Lowpass(600f, 0.7f);
        float a = Midi(57), b = Midi(63);
        int count = Samples(2.6f);
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate;
            float env = Mathf.SmoothStep(0f, 1f, t / 0.6f) * Mathf.Exp(-Mathf.Max(0f, t - 0.6f) * 1.8f) * 0.1f;
            float v = Mathf.Sin(2f * Mathf.PI * a * t + Mathf.Sin(t * 2.3f) * 0.5f) + 0.7f * Mathf.Sin(2f * Mathf.PI * b * t + Mathf.Sin(t * 2.9f + 1f) * 0.5f);
            Add(buf, i, soft.Process(v * env));
        }
        Reverb(buf, 0.5f, 0.86f, 0.45f);
        return Normalize(buf, 0.7f);
    }

    // Back again: a wash rising out of the deep, bubbles rising brighter, the focus sound's faint D6 / A6 shimmer.
    static float[] BuildRespawn()
    {
        float[] buf = Stereo(3f);
        Swoosh(buf, 0f, 1f, 250f, 1400f, 0.18f, 0.9f, 61);
        var rng = new Noise(4242);
        for (int i = 0; i < 8; i++)
        {
            float u = i / 7f;
            Bubble(buf, 0.08f + 0.6f * u + rng.Range(0f, 0.04f), Mathf.Lerp(180f, 520f, u) * rng.Range(0.92f, 1.08f),
                   rng.Range(0.03f, 0.05f), 0.12f, rng.Range(-0.6f, 0.6f));
        }
        Shimmer(buf, 0.4f, 1175f, 0.035f, 0.8f, -0.3f);
        Shimmer(buf, 0.55f, 1760f, 0.022f, 0.7f, 0.3f);
        Reverb(buf, 0.45f, 0.84f, 0.45f);
        return Normalize(buf, 0.65f);
    }

    // The amoeba's churn (8 s loop): low brown noise surging slowly, a breath every 4 s, a few deep blubs.
    static float[] BuildPresence()
    {
        const float Length = 8f, Fade = 1f;
        float[] buf = Stereo(Length + Fade + 0.5f);
        int count = buf.Length / 2;
        var nl = new Noise(17); var nr = new Noise(907); var nb = new Noise(55);
        Biquad ll = default, lr = default, breath = default;
        ll.Lowpass(260f, 0.7f);
        lr.Lowpass(275f, 0.7f);
        breath.Bandpass(420f, 0.7f);
        float bl = 0f, br = 0f;
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate;
            bl = (bl + 0.02f * nl.Next()) / 1.02f;
            br = (br + 0.02f * nr.Next()) / 1.02f;
            float surge = 0.55f + 0.25f * Mathf.Sin(2f * Mathf.PI * t / 4f) + 0.15f * Mathf.Sin(2f * Mathf.PI * t / 2.667f + 1.3f);
            float b = Mathf.Max(0f, Mathf.Sin(2f * Mathf.PI * t / 4f - 0.8f));
            float breathe = breath.Process(nb.Next()) * b * b * 0.9f;
            Add(buf, i, ll.Process(bl) * surge * 6f + breathe, lr.Process(br) * surge * 6f + breathe);
        }
        var rng = new Noise(808);
        for (int i = 0; i < 7; i++)
            Bubble(buf, rng.Range(0.2f, Length + Fade - 0.3f), rng.Range(85f, 150f), rng.Range(0.06f, 0.1f), 0.1f, rng.Range(-0.6f, 0.6f));
        Reverb(buf, 0.35f, 0.8f, 0.55f);
        return Loop(Normalize(buf, 0.6f, false), Length, Fade);
    }

    // A rubbery stretch (5 s loop): two broad dark bands drifting, in slow irregular tugs, over a faint low moan
    // (brighter bands and quick tugs were grating).
    static float[] BuildStrain()
    {
        const float Length = 5f, Fade = 1f;
        float[] buf = Stereo(Length + Fade + 0.5f);
        int count = buf.Length / 2;
        var n1 = new Noise(71); var n2 = new Noise(313); var tug = new Noise(9);
        Biquad b1 = default, b2 = default, top = default;
        top.Lowpass(950f, 0.7f);
        float level = 0f, goal = 0.5f;
        double moan = 0;
        int nextTug = 0;
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)Rate;
            if ((i & 15) == 0)
            {
                b1.Bandpass(300f * (1f + 0.12f * Mathf.Sin(2f * Mathf.PI * 0.2f * t)), 0.9f);
                b2.Bandpass(540f * (1f + 0.12f * Mathf.Sin(2f * Mathf.PI * 0.33f * t + 2f)), 0.9f);
            }
            if (i >= nextTug) // a new tug every 0.35-0.9 s, eased into
            {
                goal = tug.Range(0.45f, 1f);
                nextTug = i + Samples(tug.Range(0.35f, 0.9f));
            }
            level += (goal - level) * (1f / (0.25f * Rate));
            moan += 2.0 * System.Math.PI * 70.0 * (1.0 + 0.03 * System.Math.Sin(2.0 * System.Math.PI * 0.4 * t)) / Rate;
            float v = (b1.Process(n1.Next()) + 0.6f * b2.Process(n2.Next())) * level + (float)System.Math.Sin(moan) * 0.06f * level;
            Add(buf, i, top.Process(v));
        }
        Reverb(buf, 0.3f, 0.78f, 0.55f);
        return Loop(Normalize(buf, 0.6f, false), Length, Fade);
    }
}
