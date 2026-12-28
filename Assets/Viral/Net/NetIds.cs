using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// State a client needs to show a thing the host simulates, beyond its pose (NetMirror sends the pose of anything
/// networked that moves by itself; the user: adding things to multiplayer should be easy and systemized). One method,
/// both directions, one line per value:
/// <code>public void Sync(NetSync s) { s.Value(ref _reach); s.Value(ref _reachDir); s.Enum(ref _state); }</code>
/// On the host it writes, on a client it reads (the same fields, so they can't disagree). Any number of components on
/// a networked object may have it (each chunk is tagged by its type: one only one side has is skipped). Where the thing
/// is ticked, skip it while <see cref="NetIds.Mirrored"/>: the client shows the host's, it doesn't simulate its own.
/// </summary>
public interface INetSync
{
    void Sync(NetSync s);
}

/// <summary>Optional, beside INetSync: what this thing is posed relative to when the mirror sends it (an antibody
/// stuck on a virus: the virus), so it stays on it however the two lag. Null: world (or the surface it stands on, when it
/// has an ISurfaceContact).</summary>
public interface INetParent
{
    Transform NetParent { get; }
}

/// <summary>INetSync's writer / reader: floats in a shared buffer (no allocations).</summary>
public sealed class NetSync
{
    internal readonly List<float> data = new List<float>(256);
    internal IList<float> src;
    internal int at, end;
    public bool Reading { get; internal set; }

    /// <summary>Start writing (Written gets what the Sync calls add).</summary>
    public void BeginWrite() { Reading = false; data.Clear(); }
    public List<float> Written => data;
    /// <summary>Start reading 'from' (every Sync call takes its values in order).</summary>
    public void BeginRead(IList<float> from) { Reading = true; src = from; at = 0; end = from?.Count ?? 0; }

    public void Value(ref float v) { if (Reading) { if (at < end) v = src[at++]; } else data.Add(v); }
    public void Value(ref int v) { float f = v; Value(ref f); v = (int)f; } // exact to 2^24
    public void Value(ref bool v) { float f = v ? 1f : 0f; Value(ref f); v = f > 0.5f; }
    public void Value(ref Vector3 v) { Value(ref v.x); Value(ref v.y); Value(ref v.z); }
    public void Value(ref Vector4 v) { Value(ref v.x); Value(ref v.y); Value(ref v.z); Value(ref v.w); }
    public void Value(ref Quaternion q) { Value(ref q.x); Value(ref q.y); Value(ref q.z); Value(ref q.w); }
    public void Value(ref Unity.Mathematics.float3 v) { Value(ref v.x); Value(ref v.y); Value(ref v.z); }
    /// <summary>A long exactly, as three 22-bit floats (uids).</summary>
    public void Value(ref long v)
    {
        ulong u = (ulong)v;
        float a = u & 0x3fffff, b = (u >> 22) & 0x3fffff, c = u >> 44;
        Value(ref a); Value(ref b); Value(ref c);
        if (Reading) v = (long)((ulong)a | ((ulong)b << 22) | ((ulong)c << 44));
    }
    /// <summary>A double as two floats (high + the remainder): clock times keep their precision.</summary>
    public void Value(ref double d)
    {
        float hi = (float)d, lo = (float)(d - hi);
        Value(ref hi); Value(ref lo);
        if (Reading) d = (double)hi + lo;
    }
    public void Enum<T>(ref T e) where T : unmanaged, System.Enum
    {
        int i = Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<T>() == 1
            ? Unity.Collections.LowLevel.Unsafe.UnsafeUtility.As<T, byte>(ref e)
            : Unity.Collections.LowLevel.Unsafe.UnsafeUtility.As<T, int>(ref e);
        Value(ref i);
        if (!Reading) return;
        if (Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<T>() == 1) Unity.Collections.LowLevel.Unsafe.UnsafeUtility.As<T, byte>(ref e) = (byte)i;
        else Unity.Collections.LowLevel.Unsafe.UnsafeUtility.As<T, int>(ref e) = i;
    }

    // Per component: [type tag, length, values...]; a reader skips chunks it has no component for.
    internal void WriteAll(List<INetSync> syncs)
    {
        Reading = false;
        foreach (INetSync s in syncs)
        {
            if (s == null || (s is Object o && !o)) continue;
            data.Add(Tag(s));
            int lengthAt = data.Count;
            data.Add(0f);
            s.Sync(this);
            data[lengthAt] = data.Count - lengthAt - 1;
        }
    }

    internal void ReadAll(List<INetSync> syncs, IList<float> state, int from, int length)
    {
        Reading = true;
        src = state;
        int stop = Mathf.Min(from + length, state?.Count ?? 0);
        for (int p = from; p + 1 < stop;)
        {
            float tag = state[p];
            int n = (int)state[p + 1];
            p += 2;
            foreach (INetSync s in syncs)
            {
                if (s == null || (s is Object o && !o) || Tag(s) != tag) continue;
                at = p; end = Mathf.Min(p + n, stop);
                s.Sync(this);
                break;
            }
            p += n;
        }
        src = null;
    }

    static float Tag(INetSync s) => NetIds.KindId(s.GetType().Name) & 0xffffff; // exact as a float
}

/// <summary>
/// An object the host makes at runtime that isn't from the world seed (an antibody...): only the host makes them
/// (<see cref="NetIds.Authority"/>), each gets a uid, and clients get a copy made by its kind's factory
/// (<see cref="NetIds.Factory"/>) while it's near them, destroyed when they stop hearing of it.
/// </summary>
[DisallowMultipleComponent]
public sealed class NetObject : MonoBehaviour
{
    public string kind;
    [System.NonSerialized] internal long uid;     // 0: not given yet (made before a session; given when first asked)
    [System.NonSerialized] internal bool mirrored; // a client showing the host's (a host-made copy always; a scene one while heard)
    [System.NonSerialized] internal bool hostMade; // made here by a factory from the host's: destroyed when no longer heard
    [System.NonSerialized] internal bool scene;    // placed in the scene (uid from its path): on every machine already
    [System.NonSerialized] internal NetSyncs syncs;

    /// <summary>Its uid (the host gives one on first ask); 0 in single player.</summary>
    public long Uid => uid != 0 || !NetSession.IsHost ? uid : uid = NetIds.NextUid(this);

    void OnEnable() { NetIds.Objects.Add(this); if (uid != 0 && scene) NetIds.TrackScene(this); }
    void OnDisable() { NetIds.Objects.Remove(this); if (uid != 0) NetIds.Forget(uid); }
}

/// <summary>
/// Every networked thing's identity, one 64-bit uid the same on every machine (Net/CLAUDE.md):
/// streamed objects = <see cref="WorldStreamer.GeneratedUid"/> (bit 62, from the world seed), host-made objects = bit 61
/// + a host counter (<see cref="NetObject"/>), players = bit 60 + their PlayerID. <see cref="Find"/> / <see cref="Of"/>
/// turn uids into transforms and back, so anything can be posed relative to anything (a virus on a cell, an antibody on
/// a player).
/// </summary>
public static class NetIds
{
    public const long HostMade = 1L << 61, Players = 1L << 60, SceneObjects = 1L << 59, VesselWallUid = SceneObjects;

    internal static readonly HashSet<NetObject> Objects = new HashSet<NetObject>();        // static-ok: cleared in ResetStatics; enabled NetObjects
    static readonly Dictionary<long, NetObject> s_byUid = new Dictionary<long, NetObject>(); // static-ok: cleared in ResetStatics
    static readonly Dictionary<int, System.Func<Vector3, Quaternion, NetObject>> s_factories =
        new Dictionary<int, System.Func<Vector3, Quaternion, NetObject>>();                    // static-ok: cleared in ResetStatics; re-registered in OnEnable
    static long s_next;                                                                     // static-ok: reset below

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { Objects.Clear(); s_byUid.Clear(); s_factories.Clear(); s_next = 0; }

    /// <summary>This machine decides what happens to the world: single player or the host. False on a client (it
    /// shows the host's world: no host-made objects of its own, no world-changing AI).</summary>
    public static bool Authority => !NetSession.Active || NetSession.IsHost;

    internal static long NextUid(NetObject o) { long u = HostMade | ++s_next; s_byUid[u] = o; return u; }
    internal static void TrackScene(NetObject o) { if (o && o.uid != 0) s_byUid[o.uid] = o; }
    internal static void Forget(long uid) => s_byUid.Remove(uid);

    /// <summary>Ensure the procedural vessel wall collider object carries the shared VesselWallUid.</summary>
    public static void RegisterWall(GameObject wall)
    {
        if (!wall) return;
        NetObject o = wall.GetComponent<NetObject>();
        if (!o) o = wall.AddComponent<NetObject>();
        o.scene = true;
        o.uid = VesselWallUid;
        s_byUid[VesselWallUid] = o;
    }

    /// <summary>A kind's id on the wire: the same on every machine (a stable hash of its name; 0 = streamed).</summary>
    public static int KindId(string kind)
    {
        if (string.IsNullOrEmpty(kind)) return 0;
        unchecked
        {
            int h = (int)2166136261;
            foreach (char c in kind) h = (h ^ c) * 16777619;
            return h == 0 ? 1 : h;
        }
    }

    /// <summary>How a client makes a copy of a host-made 'kind' (ImmuneSystem registers "Antibody" in OnEnable).</summary>
    public static void Factory(string kind, System.Func<Vector3, Quaternion, NetObject> make) => s_factories[KindId(kind)] = make;

    /// <summary>A client: the host's object 'uid' of kind 'kindId' made here (null: no factory).</summary>
    internal static NetObject Make(long uid, int kindId, Vector3 position, Quaternion rotation)
    {
        if (!s_factories.TryGetValue(kindId, out var make)) return null;
        NetObject o = make(position, rotation);
        if (!o) return null;
        o.uid = uid;
        o.mirrored = o.hostMade = true;
        s_byUid[uid] = o;
        return o;
    }

    /// <summary>A session starts: things placed in the scene that move (hand-placed AI viruses, a hand-placed cell: any
    /// Rigidbody outside the streamed world and the players) become networked, their uid from their place in the
    /// hierarchy (the same scene on every machine). The host's are mirrored to clients like anything else.</summary>
    public static void RegisterScene()
    {
        Transform streamed = WorldStreamer.Root;
        foreach (Rigidbody rb in Object.FindObjectsByType<Rigidbody>(FindObjectsSortMode.None))
        {
            if (!rb || !rb.gameObject.scene.IsValid() || (rb.gameObject.hideFlags & HideFlags.DontSave) != 0) continue;
            Transform t = rb.transform;
            if ((streamed && t.IsChildOf(streamed)) || t.GetComponentInParent<WorldEntity>() || t.GetComponentInParent<VirusMovement>()
                || t.GetComponentInParent<NetPlayer>() || t.GetComponentInParent<RemoteAvatar>()) continue;
            NetObject o = t.GetComponent<NetObject>();
            if (!o) o = t.gameObject.AddComponent<NetObject>();
            if (o.hostMade) continue;
            o.scene = true;
            o.uid = SceneObjects | (PathHash(t) & ((1L << 59) - 1));
            s_byUid[o.uid] = o;
            if (t.TryGetComponent(out Organism org)) org.net = o;
        }
        if (Vessel.Active && Vessel.Active.WallSurface) RegisterWall(Vessel.Active.WallSurface.gameObject);
    }

    // How many earlier siblings share its name (not its sibling index: objects made at runtime shift those, differently
    // on each machine; a uid from them didn't match across machines).
    static int SameNameBefore(Transform x)
    {
        int n = 0;
        if (x.parent)
        {
            for (int i = 0; i < x.GetSiblingIndex(); i++) if (x.parent.GetChild(i).name == x.name) n++;
            return n;
        }
        foreach (GameObject root in x.gameObject.scene.GetRootGameObjects())
        {
            if (root.transform == x) break;
            if (root.name == x.name) n++;
        }
        return n;
    }

    static long PathHash(Transform t)
    {
        unchecked
        {
            ulong h = 14695981039346656037UL;
            for (Transform x = t; x; x = x.parent)
            {
                foreach (char c in x.name) h = (h ^ c) * 1099511628211UL;
                h = (h ^ (ulong)SameNameBefore(x)) * 1099511628211UL;
            }
            return (long)h;
        }
    }

    /// <summary>A client joining: host-made objects it made itself before (single player) go; the host's come instead.</summary>
    internal static void DropOwn()
    {
        var own = new List<NetObject>();
        foreach (NetObject o in Objects) if (!o.mirrored && !o.scene) own.Add(o); // scene-placed ones are on every machine
        foreach (NetObject o in own) Object.Destroy(o.gameObject);
    }

    public static long PlayerUid(PurrNet.PlayerID p) => Players | (long)(p.id.value & 0xffffffffUL);

    /// <summary>A client is showing the host's copy of this (skip simulating it where it's ticked). False in single
    /// player, on the host, and for things the host isn't sending (out of range: its own again).</summary>
    public static bool Mirrored(Component c)
    {
        if (!c) return false;
        if (c.TryGetComponent(out WorldEntity e)) return e.Mirrored;
        if (c.TryGetComponent(out NetObject o)) return o.mirrored;
        e = c.GetComponentInParent<WorldEntity>();
        return e && e.Mirrored;
    }

    /// <summary>The transform networked thing 'uid' is here (null: not here).</summary>
    public static Transform Find(long uid)
    {
        if (uid == 0) return null;
        if ((uid & (1L << 62)) != 0) { WorldEntity e = WorldStreamer.Find(uid); return e ? e.T : null; }
        if ((uid & HostMade) != 0) return s_byUid.TryGetValue(uid, out NetObject o) && o ? o.transform : null;
        if ((uid & Players) != 0) return RemotePlayers.Find(uid);
        if ((uid & SceneObjects) != 0) return s_byUid.TryGetValue(uid, out NetObject so) && so ? so.transform : null;
        return null;
    }

    /// <summary>The networked thing 't' belongs to (a streamed object, a host-made one, a player), 0 if none.</summary>
    public static long Of(Component t)
    {
        if (!t) return 0;
        WorldEntity e = t.GetComponentInParent<WorldEntity>();
        if (e) return e.uid;
        NetObject o = t.GetComponentInParent<NetObject>();
        if (o) return o.Uid;
        return RemotePlayers.UidOf(t.transform);
    }
}
