using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>Intent names. Add your own anywhere; they're just strings.</summary>
public static class Intent
{
    public const string Jump = "Jump", Charge = "Charge"; // press
    public const string Tether = "Tether";                 // hold: raise; quick tap slams
    public const string Drill = "Drill";                   // hold, value = progress 0-1
    public const string Focus = "Focus";                   // press to request, hold to stay
    public const string Inject = "Inject";                 // press (in focus): the body pumps down onto the drill
    public const string Seized = "Seized";                 // hold: something has hold of it (a white cell's arm); it can't land
}

/// <summary>
/// A state = When() + Effect fields (its behaviour, OrganismEffects.cs) + OrganismState fields (its children), found by
/// reflection (Organism.Add). Children outrank their parent, later siblings earlier ones (override Weight). Switching
/// exits / enters only the levels that change, so Moving -> Still never re-runs Grounded's Kinematic. A new behaviour
/// is a new state class with its effects as fields, added as a field of its parent.
/// </summary>
[Serializable]
public abstract class OrganismState
{
    public bool enabled = true;

    [NonSerialized] internal List<OrganismState> children;
    [NonSerialized] internal List<Effect> effects;
    [NonSerialized] int _order;
    [NonSerialized] float _enteredAt, _exitedAt = float.NegativeInfinity;

    public Organism O { get; private set; }
    public OrganismState Parent { get; private set; }
    public OrganismState[] Chain { get; private set; } // root first

    public virtual int Weight => _order;
    public virtual bool When() => true;

    public float TimeInState => O.Now - _enteredAt;
    public float TimeSinceExit => O.Now - _exitedAt;

    /// <summary>Its times, both ways (prediction).</summary>
    internal void SyncTimes(NetSync s) { s.Value(ref _enteredAt); s.Value(ref _exitedAt); }

    protected bool Held(string intent) => O.Holding(intent);
    protected bool Pressed(string intent) => O.Pressed(intent);
    protected bool Moving => O.Move.sqrMagnitude > 1e-6f;
    protected bool Lasting(float seconds) => O.InState(this) && TimeInState < seconds;
    protected bool Cooldown(float seconds) => TimeSinceExit >= seconds;

    /// <summary>Nearest effect of type T on this state or a parent.</summary>
    public T Find<T>() where T : Effect
    {
        for (var s = this; s != null; s = s.Parent)
            foreach (Effect e in s.effects) if (e is T t) return t;
        return null;
    }

    public bool Is(OrganismState s) => Array.IndexOf(Chain, s) >= 0;
    internal bool Valid => enabled && When();

    internal void Bind(Organism o, OrganismState parent, int order)
    {
        O = o; Parent = parent; _order = order;
        Chain = new OrganismState[parent == null ? 1 : parent.Chain.Length + 1];
        parent?.Chain.CopyTo(Chain, 0);
        Chain[Chain.Length - 1] = this;
        children = new List<OrganismState>();
        effects = new List<Effect>();
    }

    protected virtual void OnEnter() { }
    protected virtual void OnExit() { }

    internal void Enter() { _enteredAt = O.Now; OnEnter(); foreach (Effect e in effects) e.Enter(); }
    internal void Exit() { foreach (Effect e in effects) e.Exit(); _exitedAt = O.Now; OnExit(); }
}

// Flying    Still [Coast], Moving [Thrust], Charging [Burst]
// Grounded  [Kinematic, Ground]  Still, Moving [Crawl], Landing, Tethering, Drilling, Focus
// Jumping   [Launch] (outranks Grounded)

[Serializable]
public class Flying : OrganismState
{
    public FlyStill still = new FlyStill();
    public FlyMoving moving = new FlyMoving();
    public Charging charging = new Charging();
}

[Serializable] public class FlyStill : OrganismState { public Coast coast = new Coast(); }

[Serializable]
public class FlyMoving : OrganismState
{
    public Thrust thrust = new Thrust();
    public override bool When() => Moving;
}

[Serializable]
public class Charging : OrganismState
{
    public Burst burst = new Burst();
    public BurstSound sound = new BurstSound();
    public override bool When() => Lasting(burst.duration) || (Pressed(Intent.Charge) && Cooldown(burst.cooldown));
}

[Serializable]
public class Grounded : OrganismState
{
    public Kinematic kinematic = new Kinematic();
    public Ground surface = new Ground();

    public GroundStill still = new GroundStill();
    public GroundMoving moving = new GroundMoving();
    public Landing landing = new Landing();
    public Tethering tethering = new Tethering();
    public Drilling drilling = new Drilling();
    public Focus focus = new Focus();

    public override bool When() => surface.Attached;

    protected override void OnExit()
    {
        tethering.slam.Cancel();
        drilling.slam.Cancel();
        focus.pump.Cancel();
        O.Hold(Intent.Focus, 0f);
    }
}

[Serializable] public class GroundStill : OrganismState { }

[Serializable]
public class GroundMoving : OrganismState
{
    public Crawl crawl = new Crawl();
    public WalkBob bob = new WalkBob();
    public override bool When() => Moving || crawl.Coasting;
}

/// <summary>The body rises and falls with the stride (BodyOffset): one smooth wave per StrideLength walked, at most
/// MaxRate a second, scaled by speed and eased in, so it follows the walk, not the clock. Not once per footfall: with
/// many legs at crawl speed (~8 m/s) that was ~11 Hz, a buzz. On leaving the state BodyOffset eases home by itself.</summary>
[Serializable]
public class WalkBob : Effect
{
    const float Height = 0.07f;       // m, top to bottom at full crawl speed
    const float StrideLength = 3.5f;  // m walked per rise and fall
    const float MaxRate = 3f;         // waves per second at most
    const float EaseIn = 6f;        // 1/s the bob grows / shrinks with speed

    [NonSerialized] float _phase, _amount;

    public override void Enter() => _phase = 0f;
    public override void Sync(NetSync s) { s.Value(ref _phase); s.Value(ref _amount); }

    public override void Tick(float dt)
    {
        float top = S.Find<Crawl>()?.speed ?? 4f;
        _amount = Mathf.Lerp(_amount, Mathf.Clamp01(O.speed / Mathf.Max(top, 0.01f)), 1f - Mathf.Exp(-EaseIn * dt));
        _phase = Mathf.Repeat(_phase + Mathf.Min(O.speed / StrideLength, MaxRate) * dt, 1f);
        if (_amount > 1e-3f) O.BodyOffset = Mathf.Sin(_phase * Mathf.PI * 2f) * (Height * 0.5f) * _amount;
    }
}

/// <summary>Just touched down: settles before walking (outranks Moving).</summary>
[Serializable]
public class Landing : OrganismState
{
    [Tooltip("Seconds after touchdown before crawling.")] public float duration = 0.25f;
    public Ripple ripple = new Ripple();
    public ImpactSound sound = new ImpactSound();
    public LandAlarm alarm = new LandAlarm();
    public SnapRotation snap = new SnapRotation();
    public override bool When() => Parent.TimeInState < duration;
}

/// <summary>Tether held: body raised and still. A quick tap slams down (Slam.Impact).</summary>
[Serializable]
public class Tethering : OrganismState
{
    public Slam slam = new Slam();
    public override bool When() => Held(Intent.Tether) || slam.Busy;
}

[Serializable]
public class Drilling : OrganismState
{
    public Slam slam = new Slam();
    public override bool When() => Held(Intent.Drill) || Pressed(Intent.Focus) || slam.Busy;
}

[Serializable]
public class Focus : OrganismState
{
    public Halt halt = new Halt();
    public SnapRotation snap = new SnapRotation();
    public Slam pump = new Slam();
    public override bool When() => Held(Intent.Focus);

    protected override void OnExit()
    {
        pump.Cancel();
        O.Hold(Intent.Focus, 0f);
    }
}

/// <summary>Leaving the ground: outranks Grounded, so a Jump press while attached switches straight here. No air
/// control for a moment, then Flying takes over.</summary>
[Serializable]
public class Jumping : OrganismState
{
    const float Duration = Launch.CrouchTime + 0.2f; // s before air control takes over (the crouch, then the leap)
    public Launch launch = new Launch();
    public override bool When() => Lasting(Duration) || (Pressed(Intent.Jump) && O.InState(O.grounded));
}
