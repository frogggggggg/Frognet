using Unity.Collections;
using UnityEngine;

/// <summary>
/// How the world is stirred by what moves through it (the user: "a world that reacts to you"). Two sources:
/// <list type="bullet">
/// <item>the player's <b>wake</b>: its recent path, <see cref="TrailCount"/> samples <see cref="TrailEvery"/> s apart
/// (the newest follows it live), each with the velocity it had through the blood;</item>
/// <item><b>pulses</b> (<see cref="Pulse"/>): a dash, a hard landing, a slam, a drift release, a cell bursting: a front
/// spreading from a point that pushes things out, then lets them settle.</item>
/// </list>
/// Stateless: anything samples it by position and time, so a speck or an agent keeps no state for it. GPU: globals
/// uploaded once a frame (<c>World/Stir.hlsl</c> <c>StirOffset</c>; the ambient specks and motes). Burst:
/// <see cref="Copy"/> into an array the job owns (swarm agents swerve from the player and scatter from pulses).
/// Driven by its users (<see cref="Refresh"/>, once a frame whoever calls first). CPU O(1) a frame; per sample
/// O(trail + pulses) = 32 tests. A new pulse source = one <see cref="Pulse"/> call.
/// </summary>
public static class Stir
{
    public const int TrailCount = 16, PulseCount = 16;
    public const float TrailEvery = 0.1f;   // s between wake samples: 1.6 s of wake (Stir.hlsl STIR_TRAIL_TIME)
    public const float PulseLife = 3f;      // s a pulse lasts (Stir.hlsl STIR_PULSE_LIFE)
    const float MaxPulseDistance = 150f;    // pulses farther from the camera than this aren't worth a slot

    static readonly int TrailId = Shader.PropertyToID("_StirTrail"), TrailVelId = Shader.PropertyToID("_StirTrailVel"),
                        PulseId = Shader.PropertyToID("_StirPulse"), PulseInfoId = Shader.PropertyToID("_StirPulseInfo"),
                        FlowId = Shader.PropertyToID("_StirFlow");

    // xyz where, w when (Time.time) | xyz velocity through the blood, w radius | xyz where, w when | x reach, y push, z front speed, w settle
    static readonly Vector4[] s_trail = new Vector4[TrailCount], s_trailVel = new Vector4[TrailCount]; // static-ok: cleared in ResetStatics
    static readonly Vector4[] s_pulse = new Vector4[PulseCount], s_pulseInfo = new Vector4[PulseCount]; // static-ok: as above
    static int s_head, s_pulseHead, s_frame = -1;
    static float s_nextSample;
    static VirusMovement s_player;
    static float s_lookAt;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        System.Array.Clear(s_trail, 0, TrailCount);
        System.Array.Clear(s_trailVel, 0, TrailCount);
        System.Array.Clear(s_pulse, 0, PulseCount);
        System.Array.Clear(s_pulseInfo, 0, PulseCount);
        s_head = s_pulseHead = 0;
        s_frame = -1;
        s_nextSample = s_lookAt = 0f;
        s_player = null;
    }

    /// <summary>The player's position and velocity through the blood now (false: no player).</summary>
    public static bool Player(out Vector3 position, out Vector3 velocity)
    {
        position = velocity = Vector3.zero;
        if (s_player != VirusMovement.Local)
        {
            s_lookAt = Time.unscaledTime + 1f;
            s_player = VirusMovement.Local;
        }
        if (!s_player) return false;
        Organism o = s_player.Organism;
        if (!o || !o.Rb) return false;
        position = o.Rb.position;
        velocity = o.Rb.isKinematic ? Vector3.zero : o.Rb.linearVelocity - o.Fluid;
        return true;
    }

    public const int MaxPlayers = 8;

    /// <summary>Every player the world should react to, this machine's first: xyz position (w 1), xyz velocity through
    /// the blood. Others are the session's predicted players (each a real Organism here). Count returned; at most
    /// MaxPlayers. (One player only: on the host nothing parted for the others, and on a client the host's loner
    /// positions never parted for you.)</summary>
    public static int Players(NativeArray<Vector4> pos, NativeArray<Vector4> vel)
    {
        int n = 0;
        if (Player(out Vector3 p, out Vector3 v)) { pos[n] = new Vector4(p.x, p.y, p.z, 1f); vel[n] = v; n++; }
        foreach (NetPlayer other in NetPlayer.All)
        {
            if (n >= MaxPlayers) break;
            if (!other || (s_player && other.gameObject == s_player.gameObject)) continue;
            Organism o = other.Organism;
            if (!o || !o.Rb) continue;
            Vector3 op = o.Rb.position;
            pos[n] = new Vector4(op.x, op.y, op.z, 1f);
            vel[n] = o.Rb.isKinematic ? Vector3.zero : o.Rb.linearVelocity - o.Fluid;
            n++;
        }
        return n;
    }

    /// <summary>A push spreading from 'at': things within 'reach' m are shoved out up to 'push' m (at the centre), the
    /// front travelling at 'speed' m/s, settling back at 'settle' /s. Dropped when far from the camera.</summary>
    public static void Pulse(Vector3 at, float reach, float push, float speed = 18f, float settle = 1.2f, float delay = 0f)
    {
        if (reach <= 0f || push <= 0f) return;
        if (SimulationTicker.HasCamera && (at - SimulationTicker.CameraPosition).sqrMagnitude > MaxPulseDistance * MaxPulseDistance) return;
        int i = s_pulseHead;
        s_pulseHead = (s_pulseHead + 1) % PulseCount; // the oldest goes
        s_pulse[i] = new Vector4(at.x, at.y, at.z, Time.time + delay);
        s_pulseInfo[i] = new Vector4(reach, push, speed, settle);
    }

    /// <summary>Samples the wake and uploads the globals: once a frame, by whoever asks first (AmbientParticles, Swarm).</summary>
    public static void Refresh()
    {
        if (s_frame == Time.frameCount) return;
        s_frame = Time.frameCount;
        float now = Time.time;
        if (Player(out Vector3 p, out Vector3 v))
        {
            if (now >= s_nextSample) // a new sample: the live one stays behind at this spot
            {
                s_nextSample = now + TrailEvery;
                s_head = (s_head + 1) % TrailCount;
            }
            s_trail[s_head] = new Vector4(p.x, p.y, p.z, now);
            s_trailVel[s_head] = new Vector4(v.x, v.y, v.z, 1.2f);
        }
        Shader.SetGlobalVectorArray(TrailId, s_trail);
        Shader.SetGlobalVectorArray(TrailVelId, s_trailVel);
        Shader.SetGlobalVectorArray(PulseId, s_pulse);
        Shader.SetGlobalVectorArray(PulseInfoId, s_pulseInfo);
        Shader.SetGlobalVector(FlowId, SimulationTicker.HasCamera ? Vessel.FlowAt(SimulationTicker.CameraPosition) : Vector3.zero);
    }

    /// <summary>The live pulses for a job: 2 x <see cref="PulseCount"/> (where + when, then reach / push / speed / settle),
    /// times as Time.time.</summary>
    public static void Copy(NativeArray<Vector4> into)
    {
        for (int i = 0; i < PulseCount; i++)
        {
            into[i] = s_pulse[i];
            into[PulseCount + i] = s_pulseInfo[i];
        }
    }
}
