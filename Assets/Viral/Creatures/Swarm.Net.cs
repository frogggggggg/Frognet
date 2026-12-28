using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;
using static Unity.Mathematics.math;

/// <summary>A loner agent as the host has it (NetAgents).</summary>
public struct NetAgent : PurrNet.Packing.IPackedAuto
{
    public long id;
    public byte kind;
    public Vector3 position, velocity;
}

/// <summary>Host -> a client: the loner agents near its player.</summary>
public struct NetAgents : PurrNet.Packing.IPackedAuto
{
    public double clock;
    public NetAgent[] agents;
}

// Loners across the network (the user: everything synced, systemized). Groups sync through anchors (schools: the host's
// anchors; followers: counts per player); loners (wild viruses wandering alone) are each their own: a row born from a
// streamer record carries the record's uid (the same agent on every machine), one the host makes in a session gets a
// host id. The host sends the loners near each client (id, kind, position, velocity, ~5 a second); a client snaps its
// copy there (between ticks), makes one it hasn't got, and drops its loners near its player that the host stopped
// reporting (gone there: infected a cell, streamed out). Cost: host O(rows) per send per client; client O(heard).
public partial class Swarm
{
    const float LonerRange = 70f, LonerUnheard = 2f;
    const long HostAgentIds = 1L << 58;

    struct LonerFix
    {
        public double clock;
        public NetAgent agent;
    }

    long[] _netId = new long[0];        // per row: network identity (0: none)
    float[] _heard = new float[0];      // per row: when the host last reported it (a client)
    double[] _heardClock = new double[0];
    readonly Dictionary<long, int> _byNet = new Dictionary<long, int>();
    readonly List<LonerFix> _netFix = new List<LonerFix>();
    long _nextHostAgent;
    float _nextUnheard;

    // A birth's identity: its record's, or a host-made one in a session; a client's own (unidentified) births stay local.
    void NetBorn(int i, Birth b)
    {
        long id = b.netId;
        if (id == 0 && b.group == NoGroup && FollowerHere != null && NetIds.Authority) id = HostAgentIds | ++_nextHostAgent;
        _netId[i] = id;
        _heard[i] = _time;
        _heardClock[i] = 0.0;
        if (id != 0) _byNet[id] = i;
    }

    /// <summary>The host: loners with an identity within 'range' of 'at' (a client's player).</summary>
    public static void LonersNear(Vector3 at, List<NetAgent> into)
    {
        into.Clear();
        if (!I || !I._alive.IsCreated) return;
        I._job.Complete();
        float r2 = LonerRange * LonerRange;
        float3 c = at;
        for (int i = 0; i < I._n; i++)
        {
            if (I._alive[i] == 0 || I._netId[i] == 0 || I._group[i] != NoGroup || distancesq(I._pos[i], c) > r2) continue;
            into.Add(new NetAgent { id = I._netId[i], kind = I._kind[i], position = I._pos[i], velocity = I._vel[i] });
        }
    }

    /// <summary>A client: the host's loners near its player (applied at the next tick boundary).</summary>
    public static void HostLoners(NetAgents msg)
    {
        if (msg.agents == null) return;
        if (!I) Bootstrap();
        for (int k = 0; k < msg.agents.Length; k++)
            I._netFix.Add(new LonerFix { clock = msg.clock, agent = msg.agents[k] });
    }

    // Between ticks (the jobs don't own the rows): smoothly steer the heard ones, make the missing, drop the unheard near us.
    void ApplyNet()
    {
        if (!_alive.IsCreated) return;
        EnsureKinds();
        double worldClock = Vessel.Clock;
        foreach (LonerFix fix in _netFix)
        {
            NetAgent a = fix.agent;
            float lag = fix.clock > 0.0 ? Mathf.Clamp((float)(worldClock - fix.clock), 0f, 0.5f) : 0f;
            Vector3 targetPos = a.position + a.velocity * lag;
            if (_byNet.TryGetValue(a.id, out int i) && i < _n && _alive[i] != 0)
            {
                if (fix.clock > 0.0 && _heardClock[i] > 0.0 && fix.clock <= _heardClock[i]) continue;
                _heardClock[i] = fix.clock;
                _heard[i] = _time;
                float3 err = (float3)targetPos - _pos[i];
                if (lengthsq(err) > 64f)
                {
                    _pos[i] = targetPos;
                    _vel[i] = a.velocity;
                    Instance r = _instances[i];
                    r.prev = r.cur = targetPos;
                    _instances[i] = r;
                }
                else
                    _vel[i] = (float3)a.velocity + clamp(err, -10f, 10f) * 3f;
            }
            else if (a.kind < _kinds.Length && !_births.Exists(b => b.netId == a.id))
                _births.Add(new Birth { kind = a.kind, group = NoGroup, position = targetPos, velocity = a.velocity, readyIn = InfectDelay, netId = a.id });
        }
        _netFix.Clear();
        if (FollowerHere == null || NetIds.Authority || _time < _nextUnheard) return;
        _nextUnheard = _time + 0.5f;
        if (!Stir.Player(out Vector3 me, out _)) return;
        float r2 = (LonerRange * 0.8f) * (LonerRange * 0.8f);
        for (int i = 0; i < _n; i++)
            if (_alive[i] != 0 && _netId[i] != 0 && _group[i] == NoGroup && _time - _heard[i] > LonerUnheard
                && distancesq(_pos[i], (float3)me) < r2)
                _deaths.Add(i);
    }
}
