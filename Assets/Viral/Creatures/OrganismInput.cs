using PurrNet.Prediction;
using UnityEngine;

/// <summary>A creature's controls as data (prediction: Net/OrganismPrediction sends them, replays them): move, aim, the
/// player's intents as bits (Organism's InputIntents order: Jump, Charge, Tether, Drill, Focus, Inject), Drill's value.</summary>
public struct OrganismInput : IPredictedData
{
    public Vector3 move, aimForward, aimUp;
    public uint pressed, held;
    public float drill;
    public Vector3 tug; // velocity change from outside since the last tick (a rope): every machine applies the same
    public byte emote;  // an emote started this tick (Emotes.All; 0 none)

    public void Dispose() { }
}

/// <summary>What drives an Organism step by step instead of SimulationTicker (Net/OrganismPrediction).</summary>
public interface IOrganismDriver
{
    /// <summary>Re-running past ticks (rollback): presentation stays quiet.</summary>
    bool Replaying { get; }
    /// <summary>This machine's own player.</summary>
    bool LocalOwner { get; }
}
