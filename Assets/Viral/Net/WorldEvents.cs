using PurrNet.Packing;
using UnityEngine;

/// <summary>A change to the world, as data (the user: "do world changes as events"): what happened, to which streamed
/// object (WorldEntity uid: the same on every machine, WorldStreamer.GeneratedUid), where, and its numbers.</summary>
public struct NetWorldEvent : IPackedAuto
{
    public byte kind;          // WorldEvents.Kind
    public long uid;           // the object (0: none)
    public Vector3 point, normal;
    public float a, b;         // per kind (a gene: delay, took 0/1; a chunk: what's left)
    public int i;              // per kind (a gene: effect | targets << 8)
    public Color color;        // a gene's colour
    public string text;        // a gene's code + "|" + name; an infection's strain key
    public double time;        // vessel clock when it happened (a push: applied at that time, exactly, however late)
    public bool shared;        // Share (applied by the sender already): the host's relay skips the sender
}

/// <summary>
/// World changes as events, with the host as the source of truth (NetSession carries them). Rules:
/// <list type="bullet">
/// <item>Single player / the host: the action happens here; the host also tells every client.</item>
/// <item>A client: a world-changing action (a burst, a gene delivered, an infection) isn't applied, it's asked of the
/// host (<see cref="Intercept"/> returns true); the host applies it and tells everyone, the client included.</item>
/// <item>An action that is the client's own business first (draining a chunk into its own stores) happens at once and
/// is shared (<see cref="Share"/>): the host applies it too and passes it on.</item>
/// <item>While a received event is applied (<see cref="Applying"/>) the hooks don't send it on again.</item>
/// </list>
/// A new kind = a Kind value + a case in <see cref="Apply"/> + a hook where the action happens. Notes: Net/CLAUDE.md.
/// </summary>
public static class WorldEvents
{
    public enum Kind : byte { Burst, Gene, Infect, ChunkLeft, ChunkGone, Push, Ripple, Abyss }

    /// <summary>A received event is being applied: hooks apply it, they don't send it again.</summary>
    public static bool Applying { get; private set; } // static-ok: only set inside Apply's try / finally

    /// <summary>The uid of the streamed object 'body' belongs to (0: not streamed: not networked).</summary>
    public static long UidOf(Component body)
    {
        WorldEntity e = body ? body.GetComponentInParent<WorldEntity>() : null;
        return e ? e.uid : 0;
    }

    /// <summary>At a world-changing action: true if this machine must not apply it (a client: it asked the host, the
    /// event comes back); false to go on (single player, the host: which also tells everyone; or applying an event).</summary>
    public static bool Intercept(NetWorldEvent e)
    {
        if (Applying || !NetSession.Active || e.uid == 0) return false;
        if (NetSession.IsHost) { NetSession.Broadcast(e); return false; }
        NetSession.Request(e);
        return true;
    }

    /// <summary>After a local action that is shared, not asked (a chunk drained by this machine's player): passed to
    /// the host (a client) or to everyone (the host).</summary>
    public static void Share(NetWorldEvent e)
    {
        if (Applying || !NetSession.Active || e.uid == 0) return;
        e.shared = true;
        if (NetSession.IsHost) NetSession.Broadcast(e);
        else NetSession.Request(e);
    }

    /// <summary>An event from the network, applied here. Objects this machine hasn't loaded are skipped (their records
    /// aren't edited yet: open item).</summary>
    // Events received per kind (the status line): is a kind arriving at all?
    static readonly int[] s_received = new int[16];
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => System.Array.Clear(s_received, 0, s_received.Length);

    public static string Received()
    {
        var sb = new System.Text.StringBuilder();
        for (int k = 0; k < s_received.Length; k++)
            if (s_received[k] > 0) sb.Append(sb.Length > 0 ? ", " : "").Append((Kind)k).Append(' ').Append(s_received[k]);
        return sb.Length > 0 ? sb.ToString() : "none";
    }

    public static void Apply(NetWorldEvent e)
    {
        if (e.kind < s_received.Length) s_received[e.kind]++;
        if ((Kind)e.kind == Kind.Ripple) { Ripple(e); return; } // any networked surface (streamed, scene), not only streamed
        WorldEntity entity = WorldStreamer.Find(e.uid);
        if (!entity)
        {
            // Not loaded here: what destroys it edits its stored record (it won't come back when this machine gets there).
            Kind k = (Kind)e.kind;
            if ((k == Kind.Burst || k == Kind.ChunkGone || k == Kind.Abyss) && WorldStreamer.Instance) WorldStreamer.Instance.Forget(e.uid);
            return;
        }
        Applying = true;
        try
        {
            Surface surface = entity.GetComponentInChildren<Surface>();
            Transform body = surface ? surface.transform : entity.transform;
            switch ((Kind)e.kind)
            {
                case Kind.Abyss:
                    if (WorldStreamer.Instance) WorldStreamer.Instance.Forget(e.uid);
                    entity.gameObject.SetActive(false);
                    Object.Destroy(entity.gameObject);
                    break;
                case Kind.Burst:
                    CellBurst.Kill(body, e.point);
                    break;
                case Kind.Gene:
                {
                    string[] parts = (e.text ?? "").Split('|');
                    var gene = new Genome.Gene
                    {
                        code = parts.Length > 0 ? parts[0] : "", name = parts.Length > 1 ? parts[1] : "", color = e.color,
                        effect = (GeneEffect)(e.i & 0xff), targets = (GeneTarget)(e.i >> 8), delay = e.a,
                    };
                    ImmuneSystem.Deliver(body, gene, e.point, e.normal);
                    break;
                }
                case Kind.Infect:
                    CellInfection.Strain strain = CellInfection.StrainOf(e.text);
                    if (surface && strain != null)
                        CellInfection.Begin(surface, e.point, e.normal, strain, e.a > 0f ? e.a : -1f, e.time > 0.0 ? e.time : -1.0);
                    break;
                case Kind.ChunkLeft:
                    if (entity.TryGetComponent(out ResourceChunk chunk)) ResourceField.SetRemaining(chunk, e.a);
                    break;
                case Kind.ChunkGone:
                    if (entity.TryGetComponent(out ResourceChunk gone)) ResourceField.Drain(gone);
                    break;
                case Kind.Push: // a formula cell, chunk or dynamic body pushed (normal = impulse)
                    if (entity.TryGetComponent(out Glide glide)) glide.Push(e.normal, e.point, e.time);
                    else if (entity.TryGetComponent(out ResourceChunk rc)) rc.Push(e.normal);
                    else if (entity.Body && !entity.Body.isKinematic) entity.Body.AddForceAtPosition(e.normal, e.point, ForceMode.Impulse);
                    break;
            }
        }
        finally { Applying = false; }
    }

    // A ripple someone else made (Surface.Impact): point in the surface's space, a = impact speed.
    static void Ripple(NetWorldEvent e)
    {
        Transform t = NetIds.Find(e.uid);
        Surface s = t ? t.GetComponentInChildren<Surface>() : null;
        if (!s) return;
        Applying = true;
        try { s.AddImpact(s.Space.TransformPoint(e.point), e.a); }
        finally { Applying = false; }
    }
}
