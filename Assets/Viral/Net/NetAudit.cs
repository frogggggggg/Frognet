using System.Collections.Generic;
using System.Text;
using PurrNet.Packing;
using UnityEngine;

/// <summary>Client -> host: where do you have these (things here the host didn't have in range)?</summary>
public struct NetAuditQuery : IPackedAuto { public long[] uids; }

/// <summary>Host -> client: per uid, WorldStreamer.Locate's answer (0 unknown, 1 live, 2 stored, 3 waiting to spawn) + where.</summary>
public struct NetAuditAnswer : IPackedAuto { public long[] uids; public byte[] state; public Vector3[] where; }

/// <summary>Host -> a client: what the host has round that client's player, per category (NetAudit).</summary>
public struct NetAuditReport : IPackedAuto
{
    public Vector3 centre;
    public float range;
    public NetTally[] tallies;
    public long[] uids; // every networked thing (streamed / host-made) the host has within 2x range (capped): which differ
    public Vector3[] where; // where the host has each
}

public struct NetTally : IPackedAuto
{
    public string name;
    public int count;
}

/// <summary>
/// Is everything in sync? (the user: "a general easy and efficient way to make sure everything is syncing correctly").
/// Every <see cref="Every"/> s the host counts what it has within <see cref="Range"/> of each client's player, by
/// category, and sends it; the client counts its own round the same spot (a little inside / outside the range, so things
/// on the edge don't count as off) and logs every category off two audits running, plus how far mirrored things were
/// from the host's poses. Categories come for free: every streamed kind ("world:" + prefab key), every host-made kind
/// ("made:" + NetObject kind), every swarm kind ("agents:"), wandering anchors ("schools"), players, and each player's
/// followers ("followers:" + uid). A new system needs nothing to be audited. Console `audit()` prints the last report;
/// in the editor it's also written to Temp/ClaudeNetAudit.txt. Cost: O(live things + swarm rows) every 3 s per client.
/// </summary>
public static class NetAudit
{
    public const float Every = 3f, Range = 80f, Edge = 8f;

    static readonly Dictionary<string, int> s_here = new Dictionary<string, int>(), s_inner = new Dictionary<string, int>(); // static-ok: scratch
    static readonly HashSet<string> s_offBefore = new HashSet<string>(), s_offNow = new HashSet<string>();                // static-ok: cleared in ResetStatics
    static readonly List<NetAnchor> s_anchors = new List<NetAnchor>();                                                    // static-ok: scratch
    static readonly int[] s_kinds = new int[8];                                                                           // static-ok: scratch
    static string s_last = "no audit yet";
    static readonly List<long> s_uids = new List<long>();                                                                 // static-ok: scratch
    static readonly HashSet<long> s_hostUids = new HashSet<long>(), s_outerUids = new HashSet<long>();                    // static-ok: scratch
    static readonly Dictionary<long, Vector3> s_hostWhere = new Dictionary<long, Vector3>();                              // static-ok: scratch
    static readonly HashSet<long> s_asked = new HashSet<long>();                                                          // static-ok: cleared in ResetStatics
    static readonly List<long> s_ask = new List<long>();                                                                  // static-ok: scratch
    const int MaxUids = 512;                                                                                // static-ok: reset below

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { s_offBefore.Clear(); s_offNow.Clear(); s_asked.Clear(); s_last = "no audit yet"; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap() => Cmd.AddFn("audit", "()", "the last multiplayer sync audit (a client)", (e, a) => s_last);

    public static string Last => s_last;

    /// <summary>The host: its counts round 'centre' (a client's player).</summary>
    public static NetAuditReport Report(Vector3 centre)
    {
        Count(centre, Range, s_here);
        var tallies = new NetTally[s_here.Count];
        int i = 0;
        foreach (KeyValuePair<string, int> kv in s_here) tallies[i++] = new NetTally { name = kv.Key, count = kv.Value };
        Uids(centre, Range * 2f, s_uids); // 2x range: a client can tell drifted (host has it elsewhere) from missing
        var where = new Vector3[s_uids.Count];
        for (int k = 0; k < where.Length; k++) { Transform t = NetIds.Find(s_uids[k]); where[k] = t ? t.position : centre; }
        return new NetAuditReport { centre = centre, range = Range, tallies = tallies, uids = s_uids.ToArray(), where = where };
    }

    /// <summary>A client: the host's counts against its own; the differences logged.</summary>
    public static void Check(NetAuditReport report)
    {
        if (report.tallies == null) return;
        Count(report.centre, report.range + Edge, s_here);
        Count(report.centre, Mathf.Max(0f, report.range - Edge), s_inner);
        NetMirror.TakeError(out float mean, out float max, out int mirrored);
        var all = new StringBuilder();
        var off = new StringBuilder();
        s_offNow.Clear();
        foreach (NetTally t in report.tallies)
        {
            s_here.TryGetValue(t.name, out int hi);
            s_inner.TryGetValue(t.name, out int lo);
            int slack = t.name.StartsWith("world:") || t.name == "players" ? 0 : 2 + t.count / 10; // swarm counts drift a little
            bool ok = t.count >= lo - slack && t.count <= hi + slack;
            all.Append($"  {(ok ? "  " : "! ")}{t.name}: host {t.count}, here {lo}-{hi}\n");
            if (ok) continue;
            s_offNow.Add(t.name);
            if (s_offBefore.Contains(t.name)) off.Append($"{t.name} host {t.count} here {lo}-{hi}; ");
        }
        foreach (KeyValuePair<string, int> kv in s_inner) // things here the host doesn't have at all
        {
            bool hostHas = false;
            foreach (NetTally t in report.tallies) if (t.name == kv.Key) { hostHas = true; break; }
            if (hostHas || kv.Value == 0) continue;
            all.Append($"  ! {kv.Key}: host 0, here {kv.Value}\n");
            s_offNow.Add(kv.Key);
            if (s_offBefore.Contains(kv.Key)) off.Append($"{kv.Key} host 0 here {kv.Value}; ");
        }
        s_offBefore.Clear();
        s_offBefore.UnionWith(s_offNow);
        // Which ones: here but not on the host, on the host but not here (where each is, mirrored or not).
        if (report.uids != null)
        {
            s_hostUids.Clear();
            s_hostWhere.Clear();
            for (int k = 0; k < report.uids.Length; k++)
            {
                Vector3 w = report.where != null && k < report.where.Length ? report.where[k] : report.centre;
                s_hostWhere[report.uids[k]] = w;
                if ((w - report.centre).sqrMagnitude <= report.range * report.range) s_hostUids.Add(report.uids[k]); // in range there
            }
            Uids(report.centre, report.range + Edge, s_uids);
            s_outerUids.Clear();
            foreach (long u in s_uids) s_outerUids.Add(u);
            Uids(report.centre, Mathf.Max(0f, report.range - Edge), s_uids);
            int shown = 0;
            foreach (long u in s_uids)
                if (!s_hostUids.Contains(u) && shown++ < 8)
                {
                    Transform mine = NetIds.Find(u);
                    string host = s_hostWhere.TryGetValue(u, out Vector3 hw)
                        ? $"the host has it {(hw - report.centre).magnitude:F0} m from the centre, {(mine ? (hw - mine.position).magnitude : 0f):F1} m from ours"
                        : "the host hasn't it within 2x range (asked where: see 'host about')";
                    if (!s_hostWhere.ContainsKey(u) && s_asked.Add(u)) s_ask.Add(u);
                    all.Append($"  here only: {Describe(u, report.centre)}; {host}\n");
                }
            shown = 0;
            foreach (long u in s_hostUids)
                if (!s_outerUids.Contains(u) && shown++ < 8) all.Append($"  host only: {Describe(u, report.centre)}\n");
        }
        string head = $"NetAudit @{Time.time:F0}s round {report.centre} ({report.range} m): " +
                      (off.Length == 0 ? "in sync" : "OFF: " + off) +
                      $" | {mirrored} mirror updates, off the host's pose by {mean:F2} m mean, {max:F2} m max, {NetMirror.Parked} parked";
        s_last = head + "\n" + all;
        if (off.Length > 0) Debug.LogWarning(head);
        else Debug.Log(head);
#if UNITY_EDITOR
        try { System.IO.File.WriteAllText("Temp/ClaudeNetAudit.txt", s_last); } catch (System.IO.IOException) { }
#endif
    }

    // Every category's count within 'range' of 'centre', on this machine.
    static void Count(Vector3 centre, float range, Dictionary<string, int> into)
    {
        into.Clear();
        float r2 = range * range;
        IReadOnlyList<WorldEntity> live = WorldStreamer.Live;
        for (int i = 0; i < live.Count; i++)
        {
            WorldEntity e = live[i];
            if (e && e.uid != 0 && (e.T.position - centre).sqrMagnitude <= r2) Add(into, "world:" + e.key);
        }
        foreach (NetObject o in NetIds.Objects)
            if (o && (o.transform.position - centre).sqrMagnitude <= r2) Add(into, "made:" + o.kind);
        Swarm.CountNear(centre, range, s_kinds);
        for (int k = 0; k < s_kinds.Length; k++) if (s_kinds[k] > 0) into["agents:" + (Swarm.KindName(k) ?? k.ToString())] = s_kinds[k];
        s_anchors.Clear();
        Swarm.WanderingAnchors(s_anchors);
        Vessel v = Vessel.Active;
        if (v) foreach (NetAnchor a in s_anchors) if ((v.WallPoint(a.S, a.r, a.theta) - centre).sqrMagnitude <= r2) Add(into, "schools");
        // Players, and each one's followers (yours counted, others' as reported / shown here).
        VirusMovement me = VirusMovement.Local;
        if (me && (me.transform.position - centre).sqrMagnitude <= r2)
        {
            Add(into, "players");
            into["followers:" + RemotePlayers.LocalUid] = Sum(Swarm.FollowerCounts);
        }
        foreach ((long uid, Vector3 at, ulong reported) in RemotePlayers.All())
        {
            if ((at - centre).sqrMagnitude > r2) continue;
            Add(into, "players");
            // The host knows each player's own count (reported); a client counts what it shows.
            into["followers:" + uid] = NetSession.IsHost ? Sum(reported) : Sum(RemotePlayers.FollowersShown(uid));
        }
    }

    /// <summary>A client: uids to ask the host about (here, not in the host's range), once each; empty: nothing.</summary>
    public static NetAuditQuery TakeQuery()
    {
        var q = new NetAuditQuery { uids = s_ask.ToArray() };
        s_ask.Clear();
        return q;
    }

    /// <summary>The host: where it has each asked uid.</summary>
    public static NetAuditAnswer Answer(NetAuditQuery q)
    {
        int n = q.uids?.Length ?? 0;
        var a = new NetAuditAnswer { uids = q.uids ?? new long[0], state = new byte[n], where = new Vector3[n] };
        WorldStreamer streamer = WorldStreamer.Instance;
        for (int i = 0; i < n; i++)
        {
            a.state[i] = (byte)(streamer ? streamer.Locate(q.uids[i], out a.where[i]) : 0);
            if (a.state[i] == 0 && NetIds.Find(q.uids[i]) is Transform t) { a.state[i] = 1; a.where[i] = t.position; }
        }
        return a;
    }

    // The gap in tube terms: along the loop (arc), radius, round the tube: a drift (time / rate) is along the loop only.
    static string Gap(Vector3 host, Vector3 here)
    {
        Vessel v = Vessel.Active;
        if (!v) return "";
        Vessel.Tube h = v.ToTube(host), m = v.ToTube(here);
        float along = Mathf.DeltaAngle(m.phi * Mathf.Rad2Deg, h.phi * Mathf.Rad2Deg) * Mathf.Deg2Rad * m.rho;
        return $" (host's is {along:F1} m along the loop, {h.r - m.r:F1} m out, {Mathf.DeltaAngle(m.theta * Mathf.Rad2Deg, h.theta * Mathf.Rad2Deg):F1} deg round; r {m.r:F0})";
    }

    /// <summary>A client: the host's answer, logged (and in the editor appended to Temp/ClaudeNetAudit.txt).</summary>
    public static void Heard(NetAuditAnswer a)
    {
        if (a.uids == null) return;
        var sb = new StringBuilder("NetAudit host about:");
        for (int i = 0; i < a.uids.Length; i++)
        {
            Transform mine = NetIds.Find(a.uids[i]);
            string what = a.state[i] switch { 1 => "live", 2 => "a stored record", 3 => "waiting to spawn", _ => "unknown (never made / gone)" };
            sb.Append($"\n  {Describe(a.uids[i], mine ? mine.position : Vector3.zero)}: host has it {what}" +
                      (a.state[i] != 0 && mine ? $", {(a.where[i] - mine.position).magnitude:F1} m from ours{Gap(a.where[i], mine.position)}" : ""));
        }
        Debug.Log(sb.ToString());
#if UNITY_EDITOR
        try { System.IO.File.AppendAllText("Temp/ClaudeNetAudit.txt", "\n" + sb); } catch (System.IO.IOException) { }
#endif
    }

    // Networked things' uids within 'range' of 'centre' here (streamed with a uid, host-made), at most MaxUids.
    static void Uids(Vector3 centre, float range, List<long> into)
    {
        into.Clear();
        float r2 = range * range;
        IReadOnlyList<WorldEntity> live = WorldStreamer.Live;
        for (int i = 0; i < live.Count && into.Count < MaxUids; i++)
        {
            WorldEntity e = live[i];
            if (e && e.uid != 0 && (e.T.position - centre).sqrMagnitude <= r2) into.Add(e.uid);
        }
        foreach (NetObject o in NetIds.Objects)
            if (o && into.Count < MaxUids && o.Uid != 0 && (o.transform.position - centre).sqrMagnitude <= r2) into.Add(o.Uid);
    }

    // A uid as this machine sees it: what, how far from the audit's centre, mirrored or not, or not here at all.
    static string Describe(long uid, Vector3 centre)
    {
        Transform t = NetIds.Find(uid);
        if (!t) return $"{uid:X}: not loaded here";
        WorldEntity e = t.GetComponent<WorldEntity>();
        NetObject o = e ? null : t.GetComponent<NetObject>();
        string what = e ? e.key : o ? o.kind : t.name;
        bool mirrored = e ? e.Mirrored : o && o.mirrored;
        return $"{what} {uid:X} at {(t.position - centre).magnitude:F0} m, {(mirrored ? "mirrored" : "not mirrored")}";
    }

    static void Add(Dictionary<string, int> d, string key) { d.TryGetValue(key, out int n); d[key] = n + 1; }

    static int Sum(ulong counts)
    {
        int n = 0;
        for (int k = 0; k < 4; k++) n += (int)(counts >> (k * 16) & 0xffff);
        return n;
    }
}
