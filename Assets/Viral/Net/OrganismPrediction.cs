using PurrNet.Packing;
using PurrNet.Pooling;
using PurrNet.Prediction;
using UnityEngine;

/// <summary>An Organism's whole simulation state as floats (Organism.SyncSim): what PurrDiction keeps per tick,
/// rolls back to and sends from the host.</summary>
public struct OrganismSnapshot : IPredictedData<OrganismSnapshot>, IDuplicate<OrganismSnapshot>
{
    public DisposableList<float> data;

    public OrganismSnapshot Duplicate() =>
        new OrganismSnapshot { data = data.isDisposed ? DisposableList<float>.Create() : DisposableList<float>.Create(data) };

    public void Dispose() { if (!data.isDisposed) data.Dispose(); }
}

/// <summary>
/// PurrDiction drives an Organism (the user: PurrDiction for the player layer, the host the source of truth): the
/// owner's controller (VirusMovement) writes intents as usual; they go out as <see cref="OrganismInput"/> each tick;
/// every machine steps the Organism with it (Organism.Step: the same state tree and effects as single player, on tick
/// time); the host's steps are the truth, a client predicts its own and replays from the host's state when they differ
/// (Organism.SyncSim = the snapshot). Presentation stays quiet while replaying (Organism.Live / Feels). Unity physics is
/// the prediction manager's (UnityPhysics3D: cells are formulas, so the physics scene holds little to re-run).
/// Single player: no prediction manager, this does nothing and SimulationTicker ticks the Organism as ever.
/// Cost per tick: one Step + a snapshot (~150 floats) per driven organism; a replay re-runs both per replayed tick.
/// Notes: Net/CLAUDE.md (PurrDiction).
/// </summary>
[RequireComponent(typeof(Organism))]
public sealed class OrganismPrediction : PredictedIdentity<OrganismInput, OrganismSnapshot>, IOrganismDriver
{
    static readonly NetSync s_sync = new NetSync(); // static-ok: scratch writer / reader (main thread, one at a time)
    static int s_stepDepth;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => s_stepDepth = 0;

    public static void ResetStepClock()
    {
        s_stepDepth = 0;
        Vessel.StepClock = null;
        Glide.RestoreStepPoses();
    }

    Organism _o;
    Organism O => _o ? _o : _o = GetComponent<Organism>();

    public bool Replaying => predictionManager && predictionManager.isReplaying;
    public bool LocalOwner => isOwner;

    protected override void LateAwake() => O.Drive(this);
    protected override void Destroyed() { if (_o) _o.Drive(null); }

    protected override OrganismSnapshot GetInitialState()
    {
        var state = new OrganismSnapshot { data = DisposableList<float>.Create(256) };
        Capture(ref state);
        return state;
    }

    protected override void GetUnityState(ref OrganismSnapshot state) => Capture(ref state);

    /// <summary>Diagnostics (status line): restores (rollbacks) and empty ones, the last restored size.</summary>
    public int Restores, EmptyRestores, LastSize;

    protected override void SetUnityState(OrganismSnapshot state)
    {
        Restores++;
        if (state.data.isDisposed || state.data.Count == 0) { EmptyRestores++; return; }
        LastSize = state.data.Count;
        s_sync.BeginRead(state.data);
        O.SyncSim(s_sync);
    }

    void Capture(ref OrganismSnapshot state)
    {
        if (state.data.isDisposed) state.data = DisposableList<float>.Create(256);
        s_sync.BeginWrite();
        O.SyncSim(s_sync);
        state.data.Clear();
        state.data.AddRange(s_sync.Written);
    }

    // Presses between ticks are kept (a frame's tap isn't lost); the rest is read when the tick's input is taken.
    protected override void UpdateInput(ref OrganismInput input)
    {
        input.pressed |= O.TakePresses();
        byte emote = O.TakeEmote();
        if (emote != 0) input.emote = emote;
    }
    protected override void GetFinalInput(ref OrganismInput input) => O.ReadInput(ref input);
    protected override void ModifyExtrapolatedInput(ref OrganismInput input) { input.pressed = 0; input.emote = 0; } // a missing tick repeats holds, never presses

    protected override void Simulate(OrganismInput input, ref OrganismSnapshot state, float delta)
    {
        if (!O.Driven) O.Drive(this); // PurrDiction may 'destroy' and reuse an instance without a second LateAwake
        // Tick time from PredictedTime: identical on every machine for the same verified tick (replays included).
        var pm = predictionManager;
        double tickTime = pm && pm.time ? pm.time.tick * (double)pm.tickDelta : Time.timeAsDouble;
        float time = (float)tickTime;
        double? stepClock = NetSession.ClockAt(tickTime);
        Vessel.StepClock = stepClock; // stays set across DoPhysicsPass until LateSimulate clears s_stepDepth
        s_stepDepth++;
        if (stepClock.HasValue)
        {
            bool moved = false;
            if (Vessel.Active) { Vessel.Active.SyncWallAtClock(); moved = true; }
            if (Glide.PoseNearForStep(stepClock.Value, O.transform.position, 45f, O.RideSupport)) moved = true;
            if (moved) Physics.SyncTransforms();
        }
        O.Step(input, delta, time);
    }

    protected override void LateSimulate(OrganismInput input, ref OrganismSnapshot state, float delta)
    {
        O.PostStep(delta);
        if (s_stepDepth > 0) s_stepDepth--;
        if (s_stepDepth == 0 && Vessel.StepClock.HasValue)
        {
            Vessel.StepClock = null;
            if (!Replaying)
            {
                Glide.RestoreStepPoses();
                if (Vessel.Active) Vessel.Active.SyncWallAtClock();
                Physics.SyncTransforms();
            }
        }
    }

    protected override OrganismSnapshot Interpolate(OrganismSnapshot from, OrganismSnapshot to, float t) => to.Duplicate();
}

