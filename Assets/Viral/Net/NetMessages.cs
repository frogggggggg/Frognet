using PurrNet;
using PurrNet.Packing;
using UnityEngine;

// What goes over the wire (PurrNet broadcasts; IPackedAuto: PurrNet's codegen writes the packers). Positions are world
// positions in the shared frame (Vessel.SharedFrame: every machine's world turns with the centreline blood), anchors in
// the vessel's wall frame. Notes: Net/CLAUDE.md.

/// <summary>Host -> a joining client (and every few seconds to all, to keep clocks together): the world to build.</summary>
/// <summary>Host -> a joiner, first: which build it runs (Application.buildGUID; "" in the editor). A different build
/// has different messages: the joiner leaves, saying so, instead of sitting frozen in a half-built world.</summary>
public struct NetHello : IPackedAuto
{
    public string build;
}

public struct NetWorld : IPackedAuto
{
    public int seed;
    public Vector3 home;               // where the streamer placed the loop (WorldStreamer.Home)
    public double clock, wallS, frameAngle; // Vessel.Clock, the wall's S0, the frame's turn (the shared frame: rate 0)
    public double clockBase;           // the session's clock at prediction tick 0 (Vessel.TickClock); valid if hasBase
    public bool hasBase;
    public NetBreach[] breaches;       // active vessel-wall ruptures / clots / healing wounds
}

/// <summary>One rupture in the blood vessel wall (wall-frame coordinates, replicated across host and clients).</summary>
public struct NetBreach : IPackedAuto
{
    public int id;
    public double s;                   // wall-frame arc along the loop
    public float v;                    // circumferential angle [0, 2*pi)
    public float radius;               // full tear radius (m)
    public float age;                  // seconds since rupture began
    public float clot01;               // outside-in platelet plug accumulation [0, 1]
    public float heal01;               // inward endothelial wall healing [0, 1]
    public byte stage;                 // 0 Rupturing, 1 Open, 2 Clotted, 3 Healing
}

/// <summary>A player's own virus, client -> host (then relayed as NetRemoteState). Unreliable, ~20 a second.</summary>
public struct NetPlayerState : IPackedAuto
{
    public Vector3 position, velocity, normal; // world; normal: the surface it stands on (grounded)
    public Quaternion rotation;
    public byte flags;                         // NetPlayerFlags
    public long surface;                       // grounded: the networked thing it stands on (NetIds), else 0 ...
    public Vector3 local;                      // ... and its pose relative to that (it sticks to the cell as it is here)
    public Quaternion localRotation;
    public ulong followers;                    // all its agents per swarm kind, 16 bits each (Swarm.FollowerCounts)
    public NetGroup[] groups;                  // each of its agent groups (followers, commanded squads): where they gather
    public string name;                        // its player's name, every couple of seconds (else null: kept from before)
    public ulong look;                         // its colours (VirusLook), sent with the name (0 with no name: kept)
}

/// <summary>One of a player's agent groups (Swarm.OwnGroups): members per kind (16 bits each) and where they gather, with
/// the player (round its body) or at a commanded place.</summary>
public struct NetGroup : IPackedAuto
{
    public int id;
    public ulong counts;
    public Vector3 at;
    public bool withPlayer;
}

public static class NetPlayerFlags
{
    public const byte Grounded = 1, Dashing = 2;
}

/// <summary>Host -> clients: another player's state.</summary>
public struct NetRemoteState : IPackedAuto
{
    public PlayerID player;
    public NetPlayerState state;
}

/// <summary>Host -> clients: a player left (its avatar goes).</summary>
public struct NetPlayerLeft : IPackedAuto
{
    public PlayerID player;
}

/// <summary>Host -> clients: a wandering swarm anchor (a school / shoal), matched by its seed (every machine generates
/// the same schools from the world seed). Swarm.ApplyAnchor pulls the local one to it.</summary>
public struct NetAnchor : IPackedAuto
{
    public uint seed;
    public double S, clock;
    public float r, theta;
    public Vector3 swim;
    public int count, kind;
    public string spawnKey; // the streamer record it is (a client makes the school from this when it has none)
}

/// <summary>A player's ropes (VirusRope.Capture as JSON, its own body as "n:uid"): owner -> host -> everyone else, when
/// they change (and every few seconds). Shown as puppets (VirusRope.puppet) on that player's predicted copy.</summary>
public struct NetRopes : IPackedAuto
{
    public PlayerID player;
    public string json;
}

/// <summary>A player double-clicked something in command mode to ping it: client -> host -> everyone. If 'targetUid' names
/// a networked thing (NetIds), the ping rides it at 'localOffset' (keeping its last world point if the target goes away);
/// otherwise 'position' in the world.</summary>
public struct NetPing : IPackedAuto
{
    public long senderUid;
    public long targetUid;
    public Vector3 position;
    public Vector3 localOffset;
    public string label;
}
