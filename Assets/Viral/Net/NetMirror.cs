using System.Collections.Generic;
using PurrNet.Packing;
using UnityEngine;

/// <summary>Host -> a client: the networked things near that client's player, as the host simulates them.</summary>
public struct NetBodies : IPackedAuto
{
    public uint seq;
    public float sentAt;
    public NetBody[] bodies;
    public float[] state; // every body's INetSync chunks, in order (NetBody.stateLength each)
}

public struct NetBody : IPackedAuto
{
    public long uid, parent;     // parent: what it's on (a cell, a player...): pose relative to it; 0 = world
    public int kind;             // host-made: its kind (NetIds.KindId) so a client can make it; 0 = streamed
    public Vector3 position, velocity;
    public Quaternion rotation;
    public ushort stateLength;
}

/// <summary>Things a networked object is synced through, found on its first use and every few seconds (a component
/// added later, a cell's CellSignal, is picked up). Kept on the WorldEntity / NetObject.</summary>
public sealed class NetSyncs
{
    public readonly List<INetSync> list = new List<INetSync>();
    public ISurfaceContact contact;
    public INetParent parent;
    public uint stateHash;     // its INetSync state as last sent (unchanged: not sent again until Keepalive)
    public float sentAt = -1e9f;
    float _at = -1e9f;

    public void Invalidate() => _at = -1e9f;

    public static void Invalidate(Component c)
    {
        if (!c) return;
        WorldEntity e = c.GetComponentInParent<WorldEntity>();
        if (e && e.syncs != null) e.syncs.Invalidate();
        NetObject o = c.GetComponentInParent<NetObject>();
        if (o && o.syncs != null) o.syncs.Invalidate();
    }

    public static NetSyncs Of(Component root, ref NetSyncs cache)
    {
        cache ??= new NetSyncs();
        float now = Time.unscaledTime;
        if (now - cache._at > 5f)
        {
            cache._at = now;
            root.GetComponentsInChildren(true, cache.list);
            cache.contact = root.GetComponentInChildren<ISurfaceContact>(true);
            cache.parent = root.GetComponentInChildren<INetParent>(true);
        }
        return cache;
    }
}

/// <summary>
/// The host simulates the world and clients show it (the user: the host is the source of truth; adding things to
/// multiplayer should be systemized, not built per thing). Every networked thing near a client's player (within
/// <see cref="Range"/>) that moves by itself (a dynamic body, a transform the host moved since the last send, or one with
/// <see cref="INetSync"/> state) goes to that client <see cref="Rate"/> times a second: uid, pose (relative to the
/// surface it stands on when it has an ISurfaceContact), velocity, and its INetSync chunks. Streamed things (from the
/// world seed) are found by uid; host-made ones (NetObject) are made by their kind's factory. On a client a heard thing
/// is <see cref="NetIds.Mirrored"/>: its body kinematic, its ticker skips it, it's moved to the host's pose
/// (extrapolated, eased); not heard of for <see cref="Release"/> s it's its own again (a host-made one is destroyed).
/// Cost: host O(networked live things) per send + O(things x players) range tests; client O(mirrored).
/// Bandwidth ~70 B + 4 B per state value per thing per send. Notes: Net/CLAUDE.md.
/// </summary>
public static class NetMirror
{
    const float Range = 225f, Rate = 20f, Release = 2.5f;
    const float Keepalive = 2f; // s an unchanged state is resent (a joiner, a lost packet)
    const float FarFrom = 100f; // m: beyond, a thing is sent every FarEvery-th pass (bandwidth)
    const int FarEvery = 2;
    const float MinInterpDelay = 0.06f, MaxInterpDelay = 0.22f, MaxExtrapolate = 0.14f;
    static int s_pass;          // static-ok: a counter (staggering only)
    static uint s_seq;
    static float s_clockOffset, s_jitter;
    static bool s_hasClockOffset;
    const int MessageBytes = 800; // an unreliable packet holds 1160 bytes on this transport; 1000 by this estimate overflowed (1169)

    struct Candidate { public Transform t; public long uid, parent; public int kind, from, length; public Rigidbody body; public bool everywhere; }
    // Scene objects go to every client however far (a dozen hand-placed AI viruses / cells: each machine ran its own
    // since its play began and they wandered 100-300 m apart, out of mirror range, so a client's were never corrected).
    static bool s_everywhere; // static-ok: set and cleared around one call in Gather

    sealed class Mirror
    {
        public Transform t;
        public Rigidbody body;
        public WorldEntity entity;
        public NetObject obj;
        public Antibody antibody;
        public bool wasKinematic, hasPrev, hasSeq;
        public uint seq;
        public long prevParent, parent;
        public Vector3 prevPos, position, prevVel, velocity;
        public Quaternion prevRot = Quaternion.identity, rotation = Quaternion.identity;
        public float prevAt, at, lastHeard, interpDelay = 1.25f / Rate;
    }

    static readonly Dictionary<long, Mirror> s_mirrored = new Dictionary<long, Mirror>(); // static-ok: cleared in ResetStatics / Clear
    static readonly List<Candidate> s_candidates = new List<Candidate>();               // static-ok: scratch
    static readonly List<NetBody> s_batch = new List<NetBody>();                         // static-ok: scratch
    static readonly List<float> s_batchState = new List<float>();                        // static-ok: scratch
    static readonly List<long> s_drop = new List<long>();                                // static-ok: scratch
    static readonly NetSync s_sync = new NetSync();                                      // static-ok: scratch writer / reader
    static float s_nextSend, s_errorSum, s_errorMax;                                     // static-ok: reset below
    static int s_errorCount;                                                             // static-ok: reset below

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        s_mirrored.Clear(); s_nextSend = 0f; s_errorSum = s_errorMax = 0f; s_errorCount = 0;
        s_unknown.Clear(); s_nextPark = 0f; s_heardSince = -1f; s_parked = 0;
        s_seq = 0; s_clockOffset = 0f; s_jitter = 0f; s_hasClockOffset = false;
    }

    public static int MirroredCount => s_mirrored.Count;

    /// <summary>How far mirrored things were from the host's pose when its next one came (m), since the last call.</summary>
    public static void TakeError(out float mean, out float max, out int count)
    {
        count = s_errorCount;
        mean = count > 0 ? s_errorSum / count : 0f;
        max = s_errorMax;
        s_errorSum = s_errorMax = 0f;
        s_errorCount = 0;
    }

    // ---------------- host ----------------

    /// <summary>The host, each frame: every client gets the networked things near its player.</summary>
    public static void HostTick(System.Action<PurrNet.PlayerID, NetBodies> send)
    {
        if (Time.unscaledTime < s_nextSend) return;
        s_nextSend = Time.unscaledTime + 1f / Rate;
        s_pass++;
        Gather();
        foreach ((PurrNet.PlayerID player, Vector3 at) in RemotePlayers.Positions())
        {
            s_batch.Clear();
            s_batchState.Clear();
            int bytes = 0;
            foreach (Candidate c in s_candidates)
            {
                float d2 = (c.t.position - at).sqrMagnitude;
                if (d2 > Range * Range && !c.everywhere) continue;
                // Past FarFrom of that player: every FarEvery-th pass (staggered by uid), well inside Release's second.
                if (d2 > FarFrom * FarFrom && (s_pass + (int)(c.uid & 0xffff)) % FarEvery != 0) continue;
                int size = 70 + c.length * 4;
                if (bytes + size > MessageBytes && s_batch.Count > 0) Flush(player, send, ref bytes);
                bytes += size;
                s_batch.Add(Body(c));
                for (int k = 0; k < c.length; k++) s_batchState.Add(s_sync.data[c.from + k]);
            }
            if (s_batch.Count > 0) Flush(player, send, ref bytes);
        }
    }

    static void Flush(PurrNet.PlayerID player, System.Action<PurrNet.PlayerID, NetBodies> send, ref int bytes)
    {
        send(player, new NetBodies { seq = ++s_seq, sentAt = Time.unscaledTime, bodies = s_batch.ToArray(), state = s_batchState.ToArray() });
        s_batch.Clear();
        s_batchState.Clear();
        bytes = 0;
    }

    // Every networked thing that moves by itself, its state written once (shared by every client's messages).
    static void Gather()
    {
        s_candidates.Clear();
        s_sync.data.Clear();
        IReadOnlyList<WorldEntity> live = WorldStreamer.Live;
        for (int i = 0; i < live.Count; i++)
        {
            WorldEntity e = live[i];
            if (!e || e.uid == 0) continue;
            Transform t = e.T;
            NetSyncs syncs = NetSyncs.Of(e, ref e.syncs);
            bool moved = t.hasChanged && !e.Formula; // a formula cell moves every frame: every machine poses it itself
            t.hasChanged = false;
            bool dynamic = e.Body && !e.Body.isKinematic && !e.Body.IsSleeping();
            if (!moved && !dynamic && syncs.list.Count == 0) continue;
            Add(t, e.uid, 0, e.Body, syncs, moved || dynamic);
        }
        foreach (NetObject o in NetIds.Objects)
        {
            if (!o) continue;
            if (!o.scene) { Add(o.transform, o.Uid, NetIds.KindId(o.kind), null, NetSyncs.Of(o, ref o.syncs), true); continue; }
            // A scene one: like a streamed thing, only when it moved by itself (or its state changed).
            Transform t = o.transform;
            Rigidbody body = t.GetComponent<Rigidbody>();
            bool moved = t.hasChanged || (body && !body.isKinematic && !body.IsSleeping());
            t.hasChanged = false;
            s_everywhere = true;
            Add(t, o.uid, 0, body, NetSyncs.Of(o, ref o.syncs), moved);
            s_everywhere = false;
        }
    }

    // A candidate; one that hasn't moved goes only when its state changed (or every Keepalive s).
    static void Add(Transform t, long uid, int kind, Rigidbody body, NetSyncs syncs, bool moving)
    {
        if (uid == 0) return;
        int start = s_sync.data.Count;
        s_sync.WriteAll(syncs.list);
        uint hash = 2166136261u;
        for (int k = start; k < s_sync.data.Count; k++) hash = (hash ^ (uint)System.BitConverter.SingleToInt32Bits(s_sync.data[k])) * 16777619u;
        float now = Time.unscaledTime;
        if (!moving && hash == syncs.stateHash && now - syncs.sentAt < Keepalive)
        {
            s_sync.data.RemoveRange(start, s_sync.data.Count - start); // nothing new: not sent
            return;
        }
        syncs.stateHash = hash;
        syncs.sentAt = now;
        AddWritten(t, uid, kind, body, syncs, start);
    }

    static void AddWritten(Transform t, long uid, int kind, Rigidbody body, NetSyncs syncs, int from)
    {
        long parent = 0;
        ISurfaceContact contact = syncs.contact;
        Transform on = syncs.parent != null && !(syncs.parent is Object po && !po) ? syncs.parent.NetParent : null;
        if (on) parent = NetIds.Of(on);
        else if (contact != null && !(contact is Object co && !co) && contact.OnSurface && contact.Surface) parent = NetIds.Of(contact.Surface);
        s_candidates.Add(new Candidate { t = t, uid = uid, parent = parent, kind = kind, body = body, from = from, length = s_sync.data.Count - from, everywhere = s_everywhere });
    }

    static NetBody Body(Candidate c)
    {
        var b = new NetBody { uid = c.uid, kind = c.kind, parent = c.parent, stateLength = (ushort)c.length };
        Transform p = c.parent != 0 ? NetIds.Find(c.parent) : null;
        if (p)
        {
            b.position = p.InverseTransformPoint(c.t.position);
            b.rotation = Quaternion.Inverse(p.rotation) * c.t.rotation;
        }
        else
        {
            b.parent = 0;
            b.position = c.body ? c.body.position : c.t.position;
            b.rotation = c.body ? c.body.rotation : c.t.rotation;
            b.velocity = c.body && !c.body.isKinematic ? c.body.linearVelocity : Vector3.zero;
        }
        return b;
    }

    // ---------------- client ----------------

    /// <summary>A client: the host's state for things near its player.</summary>
    public static void Receive(NetBodies msg)
    {
        if (msg.bodies == null) return;
        float recvNow = Time.unscaledTime;
        if (msg.sentAt > 0f)
        {
            float candOffset = recvNow - msg.sentAt;
            if (!s_hasClockOffset || Mathf.Abs(candOffset - s_clockOffset) > 1f)
            {
                s_clockOffset = candOffset;
                s_jitter = 0f;
                s_hasClockOffset = true;
            }
            else
            {
                float diff = candOffset - s_clockOffset;
                s_jitter = Mathf.Lerp(s_jitter, Mathf.Abs(diff), 0.15f);
                s_clockOffset += diff * (diff < 0f ? 0.25f : 0.05f);
            }
        }
        float sampleAt = msg.sentAt > 0f && s_hasClockOffset ? Mathf.Min(msg.sentAt + s_clockOffset, recvNow) : recvNow;
        int offset = 0;
        foreach (NetBody b in msg.bodies)
        {
            int from = offset;
            offset += b.stateLength;
            if (!s_mirrored.TryGetValue(b.uid, out Mirror m))
            {
                Transform t = NetIds.Find(b.uid);
                if (!t && b.kind == 0 && (b.uid & WorldStreamer.GeneratedUids) != 0) t = Summon(b.uid, recvNow);
                // A formula thing (Glide, chunks) poses itself from its shared state: only that is read, its pose left alone.
                WorldEntity formula = t ? t.GetComponent<WorldEntity>() : null;
                if (formula && formula.Formula)
                {
                    if (b.stateLength > 0) s_sync.ReadAll(NetSyncs.Of(formula, ref formula.syncs).list, msg.state, from, b.stateLength);
                    formula.heardAt = recvNow;
                    continue;
                }
                if (!t && b.kind != 0)
                {
                    Pose(b.parent, b.position, b.rotation, out Vector3 wp, out Quaternion wr);
                    NetObject made = NetIds.Make(b.uid, b.kind, wp, wr);
                    t = made ? made.transform : null;
                }
                if (!t) continue; // not loaded here (or generated differently: the audit shows it)
                m = new Mirror { t = t };
                m.entity = t.GetComponent<WorldEntity>();
                m.obj = m.entity ? null : t.GetComponent<NetObject>();
                m.antibody = t.GetComponent<Antibody>();
                if (m.entity) m.entity.Mirrored = true;
                if (m.obj) m.obj.mirrored = true;
                m.body = m.entity ? m.entity.Body : t.GetComponent<Rigidbody>();
                if (m.body) { m.wasKinematic = m.body.isKinematic; m.body.isKinematic = true; } // the host simulates it
                m.parent = b.parent;
                m.position = b.position;
                m.velocity = b.velocity;
                m.rotation = b.rotation;
                m.at = sampleAt;
                m.lastHeard = recvNow;
                m.seq = msg.seq;
                m.hasSeq = msg.seq != 0;
                s_mirrored[b.uid] = m;
            }
            else
            {
                if (msg.seq != 0 && m.hasSeq && (int)(msg.seq - m.seq) <= 0) continue;
                m.seq = msg.seq;
                m.hasSeq = msg.seq != 0;
                m.lastHeard = recvNow;
                if (Evaluate(m, recvNow, out Vector3 was, out _)) // how far it had drifted from the host's last word
                {
                    Pose(b.parent, b.position, b.rotation, out Vector3 hostNow, out _);
                    float err = (was - hostNow).magnitude;
                    s_errorSum += err; s_errorMax = Mathf.Max(s_errorMax, err); s_errorCount++;
                }
                Pose(b.parent, b.position, b.rotation, out Vector3 newWorldPos, out _);
                if (b.parent == m.parent)
                {
                    m.hasPrev = (b.position - m.position).sqrMagnitude <= 144f;
                    m.prevParent = m.parent;
                    m.prevPos = m.position;
                    m.prevRot = m.rotation;
                    m.prevVel = m.velocity;
                    m.prevAt = m.at;
                }
                else
                {
                    Pose(m.parent, m.position, m.rotation, out Vector3 prevWp, out Quaternion prevWr);
                    Transform newP = ParentTransform(b.parent);
                    m.prevParent = b.parent;
                    m.prevPos = newP ? newP.InverseTransformPoint(prevWp) : prevWp;
                    m.prevRot = newP ? Quaternion.Inverse(newP.rotation) * prevWr : prevWr;
                    m.prevVel = m.velocity;
                    m.prevAt = m.at;
                    m.hasPrev = (prevWp - newWorldPos).sqrMagnitude <= 144f;
                }
                float at = sampleAt <= m.at ? m.at + 1e-3f : sampleAt;
                float gap = Mathf.Max(at - m.at, 1f / Rate);
                m.interpDelay = Mathf.Clamp(Mathf.Lerp(m.interpDelay, gap * 1.25f + s_jitter * 2f, 0.25f), MinInterpDelay, MaxInterpDelay);
                m.parent = b.parent;
                m.position = b.position;
                m.velocity = b.velocity;
                m.rotation = b.rotation;
                m.at = at;
            }
            if (b.stateLength > 0)
            {
                NetSyncs syncs = m.entity ? NetSyncs.Of(m.entity, ref m.entity.syncs) : m.obj ? NetSyncs.Of(m.obj, ref m.obj.syncs) : null;
                if (syncs != null) s_sync.ReadAll(syncs.list, msg.state, from, b.stateLength);
            }
        }
    }

    static Transform ParentTransform(long parent)
    {
        Transform p = parent != 0 ? NetIds.Find(parent) : null;
        if (!p) return null;
        return p.TryGetComponent(out NetPlayer np) ? np.View : p;
    }

    static void Pose(long parent, Vector3 position, Quaternion rotation, out Vector3 worldPos, out Quaternion worldRot)
    {
        Transform p = ParentTransform(parent);
        worldPos = p ? p.TransformPoint(position) : position;
        worldRot = p ? p.rotation * rotation : rotation;
    }

    // Jitter-buffered Hermite/linear interpolation between prev and curr snapshots, plus brief extrapolation.
    static bool Evaluate(Mirror m, float now, out Vector3 pos, out Quaternion rot)
    {
        float renderAt = now - m.interpDelay;
        if (m.hasPrev && m.at > m.prevAt + 1e-4f && renderAt <= m.at)
        {
            float span = m.at - m.prevAt;
            float t = Mathf.Clamp01((renderAt - m.prevAt) / span);
            Vector3 lp;
            if (m.parent == 0)
            {
                float t2 = t * t, t3 = t2 * t;
                float h00 = 2f * t3 - 3f * t2 + 1f;
                float h10 = t3 - 2f * t2 + t;
                float h01 = -2f * t3 + 3f * t2;
                float h11 = t3 - t2;
                lp = h00 * m.prevPos + h10 * (m.prevVel * span) + h01 * m.position + h11 * (m.velocity * span);
            }
            else
                lp = Vector3.Lerp(m.prevPos, m.position, t);
            Quaternion lr = Quaternion.Slerp(m.prevRot, m.rotation, t);
            Transform p = ParentTransform(m.parent);
            if (m.parent != 0 && !p) { pos = m.t.position; rot = m.t.rotation; return false; }
            pos = p ? p.TransformPoint(lp) : lp;
            rot = p ? p.rotation * lr : lr;
            return true;
        }
        float extra = Mathf.Clamp(renderAt - m.at, 0f, MaxExtrapolate);
        Transform cp = ParentTransform(m.parent);
        if (m.parent != 0 && !cp) { pos = m.t.position; rot = m.t.rotation; return false; }
        Vector3 cPos = m.parent == 0 ? m.position + m.velocity * extra : m.position;
        pos = cp ? cp.TransformPoint(cPos) : cPos;
        rot = cp ? cp.rotation * m.rotation : m.rotation;
        return true;
    }

    /// <summary>A client, each frame: mirrored things without a body eased to the host's pose; stale ones let go.</summary>
    // ---- the host decides what's near a client (formula things: cells, chunks) ----
    // A thing drifting at its own depth's rate leaves its streaming sector, so the host can have one live by a client
    // that the client never loads, and the client one the host has elsewhere. The host sends every formula thing within
    // range at least every Keepalive: one it mentions that isn't live here is summoned from this machine's record
    // (WorldStreamer.Summon); one here, near the player, unheard for ParkAfter is parked back into its record.
    const float ParkAfter = 6f, ParkRange = 100f, RetryUnknown = 5f;
    static readonly Dictionary<long, float> s_unknown = new Dictionary<long, float>(); // static-ok: cleared in ResetStatics / Clear
    static readonly List<WorldEntity> s_park = new List<WorldEntity>();               // static-ok: scratch
    static float s_nextPark, s_heardSince = -1f;

    static Transform Summon(long uid, float now)
    {
        WorldStreamer streamer = WorldStreamer.Instance;
        if (!streamer || s_unknown.TryGetValue(uid, out float retry) && now < retry) return null;
        WorldEntity e = streamer.Summon(uid);
        if (!e) { s_unknown[uid] = now + RetryUnknown; return null; } // no record here (sector not generated): not every message
        s_unknown.Remove(uid);
        return e.T;
    }

    static void ParkUnheard()
    {
        float now = Time.unscaledTime;
        if (s_heardSince < 0f) s_heardSince = now;
        if (now < s_nextPark || now - s_heardSince < ParkAfter) return; // a fresh session: nothing heard yet
        s_nextPark = now + 1f;
        WorldStreamer streamer = WorldStreamer.Instance;
        if (!streamer || !Stir.Player(out Vector3 me, out _)) return;
        s_park.Clear();
        IReadOnlyList<WorldEntity> live = WorldStreamer.Live;
        for (int i = 0; i < live.Count; i++)
        {
            WorldEntity e = live[i];
            if (!e || !e.Formula || e.uid == 0 || e.Pinned) continue;
            if (e.heardAt == 0f) { e.heardAt = now; continue; } // new here: give the host a chance
            if (now - e.heardAt > ParkAfter && (e.T.position - me).sqrMagnitude < ParkRange * ParkRange) s_park.Add(e);
        }
        foreach (WorldEntity e in s_park) streamer.Park(e);
        s_parked += s_park.Count;
    }

    static int s_parked;
    /// <summary>Formula things parked so far (the audit prints it).</summary>
    public static int Parked => s_parked;

    /// <summary>A client, in LateUpdate (order 1050 after PredictionManager 1000): pose every mirrored object once per frame.</summary>
    public static void ClientLateTick()
    {
        ParkUnheard();
        float now = Time.unscaledTime;
        s_drop.Clear();
        foreach (KeyValuePair<long, Mirror> kv in s_mirrored)
        {
            Mirror m = kv.Value;
            if (!m.t || now - m.lastHeard > Release) { s_drop.Add(kv.Key); continue; }
            if (m.antibody && m.antibody.Current == Antibody.State.Stuck && m.antibody.Prey) continue;
            if (!Evaluate(m, now, out Vector3 p, out Quaternion r)) continue;
            m.t.SetPositionAndRotation(p, r);
            if (m.body) { m.body.position = p; m.body.rotation = r; }
        }
        foreach (long uid in s_drop) Let(uid);
    }

    // Not heard of: a streamed thing is its own again; a host-made copy goes (it's the host's).
    static void Let(long uid)
    {
        if (!s_mirrored.TryGetValue(uid, out Mirror m)) return;
        s_mirrored.Remove(uid);
        if (m.obj && m.obj.hostMade) { Object.Destroy(m.obj.gameObject); return; }
        if (m.obj) m.obj.mirrored = false; // a scene one: its own again
        if (m.entity) m.entity.Mirrored = false;
        if (m.body) { m.body.isKinematic = m.wasKinematic; if (!m.wasKinematic) m.body.linearVelocity = m.velocity; }
    }

    /// <summary>Every mirrored thing back to its own (the session ended).</summary>
    public static void Clear()
    {
        s_drop.Clear();
        s_drop.AddRange(s_mirrored.Keys);
        foreach (long uid in s_drop) Let(uid);
        s_mirrored.Clear();
        s_unknown.Clear();
        s_heardSince = -1f;
        s_seq = 0; s_clockOffset = 0f; s_jitter = 0f; s_hasClockOffset = false;
    }
}
