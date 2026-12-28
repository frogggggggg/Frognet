using UnityEngine;

/// <summary>
/// An emote (the user: "an easy way or system to build emotes"): how the body moves over its time and how the legs
/// dance. Pure functions of the time since it started, so every machine shows the same from the synced start
/// (Organism: emote id + start in the prediction snapshot; keys 1-9 play them, VirusMovement). The body pose goes on the
/// drawn model (Organism.ApplyBodyOffset: a bob along up, a turn round it); the legs lift alternately on the GPU
/// (SpiderLegWalker packs amount + phase, LegSimulation lifts even / odd legs half a cycle apart). Moving cancels one.
/// **A new emote = a subclass + a line in <see cref="Emotes.All"/>** (its number is its key).
/// </summary>
public abstract class Emote
{
    public abstract string Name { get; }
    /// <summary>Seconds it plays.</summary>
    public abstract float Duration { get; }
    /// <summary>The body at t seconds in: 'bob' metres along its up, 'spin' degrees round it.</summary>
    public virtual void Body(float t, out float bob, out float spin) { bob = 0f; spin = 0f; }
    /// <summary>The legs at t: how high the lifting ones go (0..1 of a stride's lift) and where in the lift cycle
    /// (0..1; the other half of the legs is half a cycle behind). False: the legs walk as usual.</summary>
    public virtual bool Legs(float t, out float amount, out float phase) { amount = 0f; phase = 0f; return false; }

    // 0 -> 1 over 'fade' at both ends: no snap in or out.
    protected float Envelope(float t, float fade) => Mathf.Clamp01(t / fade) * Mathf.Clamp01((Duration - t) / fade);
}

public static class Emotes
{
    /// <summary>Every emote, by its key (index 0 unused: key 1 is All[1]).</summary>
    public static readonly Emote[] All = { null, new LegDance(), new BodySpin() };

    public static Emote Get(int id) => id > 0 && id < All.Length ? All[id] : null;
}

/// <summary>1: alternating legs lift and lower to a beat, the body bobbing on it.</summary>
public sealed class LegDance : Emote
{
    const float Beat = 1.6f; // lift cycles a second
    public override string Name => "Dance";
    public override float Duration => 4f;

    public override void Body(float t, out float bob, out float spin)
    {
        bob = 0.06f * Mathf.Abs(Mathf.Sin(t * Beat * Mathf.PI * 2f)) * Envelope(t, 0.3f); // a bounce on each lift
        spin = 8f * Mathf.Sin(t * Beat * Mathf.PI) * Envelope(t, 0.3f);                    // a little sway
    }

    public override bool Legs(float t, out float amount, out float phase)
    {
        amount = Envelope(t, 0.3f);
        phase = Mathf.Repeat(t * Beat, 1f);
        return true;
    }
}

/// <summary>2: the body spins round, twice, eased in and out, with a small hop.</summary>
public sealed class BodySpin : Emote
{
    public override string Name => "Spin";
    public override float Duration => 1.4f;

    public override void Body(float t, out float bob, out float spin)
    {
        float u = Mathf.Clamp01(t / Duration);
        spin = 720f * u * u * (3f - 2f * u);               // two turns, smoothstep
        bob = 0.12f * Mathf.Sin(u * Mathf.PI);              // up and back down
    }
}
