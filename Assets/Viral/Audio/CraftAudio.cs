using UnityEngine;
using static Synth;

/// <summary>
/// The head view's synthesizer sounds (GenomeView.Synthesis + Drawing; the view has no audio code; Audio/CLAUDE.md):
/// a glassy D6 E6 A6 arpeggio rising / falling for the menu, a pluck per recipe (its own pentatonic step), a dull
/// tritone "bup-bup" when refused, a wet swish per page, a suction plup on start, a latch click per store, a straw-suck
/// loop while drawing, a squeeze on dispense, a bloo + two-note shimmer when made. All 2D. Creates itself.
/// Cost: three 2D sources, nothing per creature.
/// </summary>
public class CraftAudio : MonoBehaviour
{
    const float MenuVolume = 0.28f, PointVolume = 0.12f, RefuseVolume = 0.3f, PageVolume = 0.2f, StartVolume = 0.35f;
    const float DockVolume = 0.22f, DrawVolume = 0.22f, DispenseVolume = 0.3f, MadeVolume = 0.35f;
    static readonly float[] Steps = { 1f, 1.125f, 1.25f, 1.5f, 1.6667f, 2f }; // pentatonic, for the pluck
    static readonly Vector2[] MadeNotes = { new Vector2(81, 88), new Vector2(86, 93), new Vector2(79, 86) }; // A5 E6, D6 A6, G5 D6

    AudioClip _open, _close, _point, _refuse, _page, _start, _dock, _drawClip, _dispense;
    AudioClip[] _made;
    AudioSource _hits, _plucks, _draw;
    float _pointAt = -10f;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap() => Ensure<CraftAudio>("Craft Audio");

    void OnEnable() { GenomeView.Synthesis += OnStage; if (SceneTransition.Active) EnqueueWarmup(() => { if (this) Ready(); }); }
    void OnDisable() => GenomeView.Synthesis -= OnStage;

    void Ready()
    {
        if (!_open) _open = Cached("Craft Menu Open", () => BuildArp(new[] { 86f, 88f, 93f }));
        if (!_close) _close = Cached("Craft Menu Close", () => BuildArp(new[] { 93f, 88f, 86f }));
        if (!_point) _point = Cached("Craft Point", BuildPluck);
        if (!_refuse) _refuse = Cached("Craft Refuse", BuildRefuse);
        if (!_page) _page = Cached("Craft Page", BuildPage);
        if (!_start) _start = Cached("Craft Start", BuildStart);
        if (!_dock) _dock = Cached("Craft Dock", BuildDock);
        if (!_drawClip) _drawClip = Cached("Craft Draw", BuildDraw);
        if (!_dispense) _dispense = Cached("Craft Dispense", BuildDispense);
        if (_made == null || _made.Length == 0 || !_made[0])
        {
            _made = new AudioClip[MadeNotes.Length];
            for (int i = 0; i < MadeNotes.Length; i++) { int idx = i; _made[i] = Cached("Craft Made " + idx, () => BuildMade(MadeNotes[idx])); }
        }
        if (!_hits) _hits = Source(this);
        if (!_plucks) _plucks = Source(this, "Craft Plucks", _point);
        if (!_draw) _draw = Source(this, "Craft Draw", _drawClip, true, 0f);
    }

    static int Hash(Crafting.Recipe r) => r == null || string.IsNullOrEmpty(r.name) ? 0 : r.name.GetHashCode() & 0x7fffffff;

    void OnStage(GenomeView.CraftStage stage, Crafting.Recipe r)
    {
        Ready();
        switch (stage)
        {
            case GenomeView.CraftStage.MenuOpened: _hits.PlayOneShot(_open, MenuVolume); break;
            case GenomeView.CraftStage.MenuClosed: _hits.PlayOneShot(_close, MenuVolume * 0.7f); break;
            case GenomeView.CraftStage.Pointed:
                if (Time.unscaledTime - _pointAt < 0.04f) break; // sweeping across a ring: not a rattle
                _pointAt = Time.unscaledTime;
                _plucks.pitch = Steps[Hash(r) % Steps.Length];
                _plucks.PlayOneShot(_point, PointVolume);
                break;
            case GenomeView.CraftStage.Refused: _hits.PlayOneShot(_refuse, RefuseVolume); break;
            case GenomeView.CraftStage.PageTurned: _hits.PlayOneShot(_page, PageVolume); break;
            case GenomeView.CraftStage.Started: _hits.PlayOneShot(_start, StartVolume); break;
            case GenomeView.CraftStage.Docked:
                _draw.pitch = Random.Range(0.92f, 1.08f); // each store's draw a little different
                _hits.PlayOneShot(_dock, DockVolume);
                break;
            case GenomeView.CraftStage.Dispensing: _hits.PlayOneShot(_dispense, DispenseVolume); break;
            case GenomeView.CraftStage.Made: _hits.PlayOneShot(_made[Hash(r) % _made.Length], MadeVolume); break;
        }
    }

    void Update()
    {
        if (!_draw && !GenomeView.Drawing) return;
        Ready();
        float target = GenomeView.Drawing ? DrawVolume : 0f;
        Level(_draw, Mathf.MoveTowards(_draw.volume, target, Time.unscaledDeltaTime * (target > _draw.volume ? 3f : 4f)));
    }

    // ---------------- clips ----------------

    // A quick rising (or falling) three-note glassy figure over a soft bubble.
    static float[] BuildArp(float[] notes)
    {
        float[] buf = Stereo(1.6f);
        bool rising = notes[notes.Length - 1] > notes[0];
        Bubble(buf, 0f, rising ? 420f : 520f, 0.05f, 0.35f, 0f);
        for (int i = 0; i < notes.Length; i++)
        {
            float at = 0.02f + i * 0.055f, pan = (i - 1) * 0.3f;
            Glide(buf, at, 0.5f, Midi(notes[i]), Midi(notes[i]), 0.004f, 9f, 0.22f); // soft felt onset
            Shimmer(buf, at, Midi(notes[i]), 0.25f, 0.35f, pan);
        }
        Lowpass(buf, 5000f);
        Reverb(buf, 0.35f, 0.85f, 0.4f);
        return Normalize(buf, 0.7f);
    }

    // A tiny muffled pluck (A5), pitched per recipe by the source.
    static float[] BuildPluck()
    {
        float[] buf = Stereo(0.6f);
        Glide(buf, 0f, 0.4f, Midi(81), Midi(81), 0.003f, 16f, 0.5f);
        Glide(buf, 0f, 0.3f, Midi(93), Midi(93), 0.002f, 40f, 0.12f);
        Grain(buf, 0f, 1800f, 1.5f, 0.003f, 0.25f, 0f, 41);
        Lowpass(buf, 3200f);
        Reverb(buf, 0.2f, 0.7f, 0.5f);
        return Normalize(buf, 0.7f);
    }

    // Can't: two dull low "bup"s, the second a tritone lower, felt more than heard.
    static float[] BuildRefuse()
    {
        float[] buf = Stereo(0.8f);
        Glide(buf, 0f, 0.2f, 240f, 220f, 0.004f, 22f, 0.6f, 0.05f);
        Glide(buf, 0.11f, 0.3f, 170f, 155f, 0.004f, 16f, 0.55f, 0.06f);
        Grain(buf, 0f, 500f, 1f, 0.01f, 0.3f, 0f, 53);
        Grain(buf, 0.11f, 420f, 1f, 0.01f, 0.25f, 0f, 59);
        Lowpass(buf, 900f);
        Reverb(buf, 0.2f, 0.6f, 0.6f);
        return Normalize(buf, 0.7f);
    }

    static float[] BuildPage()
    {
        float[] buf = Stereo(0.6f);
        Swoosh(buf, 0f, 0.16f, 700f, 1500f, 0.4f, 0.9f, 61);
        Bubble(buf, 0.08f, 600f, 0.04f, 0.2f, 0.2f);
        Lowpass(buf, 2800f);
        Reverb(buf, 0.2f, 0.7f, 0.5f);
        return Normalize(buf, 0.6f);
    }

    // The nozzle engaging: a suction "plup" gliding up, a latch click, a bubble.
    static float[] BuildStart()
    {
        float[] buf = Stereo(0.8f);
        Glide(buf, 0f, 0.14f, 260f, 620f, 0.004f, 20f, 0.6f, 0.05f);
        Grain(buf, 0f, 1300f, 1.4f, 0.004f, 0.35f, 0f, 67);
        Bubble(buf, 0.05f, 480f, 0.05f, 0.3f, -0.2f);
        Lowpass(buf, 2400f);
        Reverb(buf, 0.25f, 0.75f, 0.5f);
        return Normalize(buf, 0.7f);
    }

    // Latching onto a store: a small wet click with a round body.
    static float[] BuildDock()
    {
        float[] buf = Stereo(0.5f);
        Grain(buf, 0f, 1100f, 1.5f, 0.004f, 0.6f, 0f, 71);
        Grain(buf, 0f, 260f, 1f, 0.012f, 0.5f, 0f, 73);
        Bubble(buf, 0.015f, 380f, 0.035f, 0.25f, 0.1f);
        Lowpass(buf, 2200f);
        Reverb(buf, 0.18f, 0.6f, 0.6f);
        return Normalize(buf, 0.7f);
    }

    // Sucking through a straw: a wet mid band gulping (slowed noise, squared), a little air, low bubbles; muffled.
    // Nothing narrow, no pulse train.
    static float[] BuildDraw()
    {
        const float Length = 2f, Fade = 0.2f;
        float[] buf = Stereo(Length + Fade);
        int frames = buf.Length / 2;
        for (int ch = 0; ch < 2; ch++)
        {
            var rng = new Noise((uint)(811 + ch * 37));
            Biquad body = default, air = default, low = default, gulp = default;
            body.Bandpass(720f, 0.8f);
            air.Bandpass(1500f, 1f);
            low.Lowpass(280f, 0.7f);
            gulp.Lowpass(9f, 0.7f);
            for (int i = 0; i < frames; i++)
            {
                float n = rng.Next();
                float level = Mathf.Clamp01(0.4f + 12f * gulp.Process(rng.Next()));
                level *= level;
                buf[i * 2 + ch] = body.Process(n) * (0.25f + level) + air.Process(n) * 0.15f + low.Process(n) * 0.35f * level;
            }
        }
        var bub = new Noise(907);
        for (int j = 0; j < 26; j++)
            Bubble(buf, bub.Range(0f, Length), bub.Range(260f, 620f), bub.Range(0.02f, 0.05f), bub.Range(0.08f, 0.18f), bub.Range(-0.4f, 0.4f));
        float[] loop = Loop(buf, Length, Fade);
        Lowpass(loop, 2000f);
        return Normalize(loop, 0.9f, false);
    }

    // Pushing the strand out: a soft squeeze rising and easing off, bubbles let out along the way.
    static float[] BuildDispense()
    {
        float[] buf = Stereo(1.4f);
        Swoosh(buf, 0f, 0.85f, 380f, 1200f, 0.5f, 0.8f, 83);
        Glide(buf, 0.05f, 0.8f, 180f, 260f, 0.25f, 2.5f, 0.2f);
        for (int j = 0; j < 5; j++) Bubble(buf, 0.15f + j * 0.13f, 420f + j * 60f, 0.04f, 0.18f, (j % 2 == 0 ? -0.3f : 0.3f));
        Lowpass(buf, 2400f);
        Reverb(buf, 0.25f, 0.75f, 0.5f);
        return Normalize(buf, 0.7f);
    }

    // Made: a round low bloo and a soft two-note shimmer rising a fifth, in a big gentle reverb.
    static float[] BuildMade(Vector2 notes)
    {
        float[] buf = Stereo(2.4f);
        Glide(buf, 0f, 0.35f, 300f, 220f, 0.006f, 10f, 0.4f, 0.08f);
        Bubble(buf, 0.02f, 520f, 0.05f, 0.2f, 0f);
        Glide(buf, 0.03f, 0.9f, Midi(notes.x), Midi(notes.x), 0.004f, 5f, 0.18f);
        Glide(buf, 0.15f, 1.0f, Midi(notes.y), Midi(notes.y), 0.004f, 4f, 0.15f);
        Shimmer(buf, 0.03f, Midi(notes.x), 0.2f, 0.6f, -0.25f);
        Shimmer(buf, 0.15f, Midi(notes.y), 0.18f, 0.7f, 0.25f);
        Lowpass(buf, 5000f);
        Reverb(buf, 0.4f, 0.88f, 0.4f);
        return Normalize(buf, 0.7f);
    }
}
