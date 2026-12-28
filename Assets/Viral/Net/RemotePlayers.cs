using System.Collections.Generic;
using PurrNet;
using UnityEngine;

/// <summary>
/// Other players, as their viruses (NetSession feeds it): each an avatar = a copy of the local player's virus stripped
/// to its renderers and legs (no control, physics or effects), posed from the states the host relays, shown
/// InterpDelay behind and interpolated (states arrive ~20 a second, unevenly). Grounded states are relative to the
/// networked thing stood on (NetIds), so the avatar sticks to this machine's copy of the cell however it lags; the
/// avatar's ISurfaceContact reports that cell (legs plant on it). Each player's followers are a pinned swarm anchor
/// round its avatar with the counts it reports (Swarm.MirrorFollowers: members flock locally). Players are networked
/// things too (NetIds.Players + PlayerID): an antibody can be posed on one. Cost: per remote player its renderers + one
/// leg walker, a few vector ops a frame. Notes: Net/CLAUDE.md.
/// </summary>
public static class RemotePlayers
{
    const float InterpDelay = 0.1f;  // s shown behind the newest state (smooths the arrival jitter)
    const int Buffer = 16;           // states kept per player

    sealed class Remote
    {
        public long uid;
        public RemoteAvatar avatar;
        public readonly Dictionary<int, int> groups = new Dictionary<int, int>(); // its agent group id -> the mirror anchor here
        public string name;   // its player's name (sent every couple of seconds)
        public ulong look;    // its colours (VirusLook), with the name
        public readonly List<(float at, NetPlayerState s)> states = new List<(float, NetPlayerState)>(Buffer);
    }

    static readonly Dictionary<PlayerID, Remote> s_remotes = new Dictionary<PlayerID, Remote>(); // static-ok: cleared in ResetStatics / Clear

    /// <summary>This machine's own player's uid in the session (NetSession sets it).</summary>
    public static long LocalUid { get; set; } // static-ok: reset in ResetStatics, set per session

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { s_remotes.Clear(); LocalUid = 0; }

    public static int Count => s_remotes.Count;

    /// <summary>Every remote player and where it is now (its newest state).</summary>
    public static IEnumerable<(PlayerID, Vector3)> Positions()
    {
        foreach (KeyValuePair<PlayerID, Remote> kv in s_remotes)
            if (kv.Value.states.Count > 0) yield return (kv.Key, kv.Value.states[kv.Value.states.Count - 1].s.position);
    }

    /// <summary>Every remote player's uid, avatar position and reported follower counts (the audit).</summary>
    public static IEnumerable<(long uid, Vector3 at, ulong followers)> All()
    {
        foreach (KeyValuePair<PlayerID, Remote> kv in s_remotes)
        {
            Remote r = kv.Value;
            if (r.states.Count == 0) continue;
            NetPlayer np = NetPlayer.Of(kv.Key);
            Transform t = np ? np.transform : r.avatar ? r.avatar.transform : null;
            if (t) yield return (r.uid, t.position, r.states[r.states.Count - 1].s.followers);
        }
    }

    /// <summary>The live swarm anchor showing remote player 'uid''s followers here (0: none).</summary>
    /// <summary>Every other player here for markers: its name and the body to mark (a predicted player's smoothed view,
    /// else its avatar).</summary>
    public static void Bodies(List<(long uid, string name, Transform body)> into)
    {
        into.Clear();
        foreach (KeyValuePair<PlayerID, Remote> kv in s_remotes)
        {
            Remote r = kv.Value;
            NetPlayer np = NetPlayer.Of(kv.Key);
            Transform t = np ? np.View : r.avatar ? r.avatar.transform : null;
            if (t) into.Add((r.uid, string.IsNullOrEmpty(r.name) ? "PLAYER " + kv.Key : r.name, t));
        }
    }

    static float s_nameAt; // static-ok: when the name last went out (resent every couple of seconds)

    /// <summary>This player's name for the others: Steam's when Steam is up, else "PLAYER n".</summary>
    static string LocalName() => SteamPlatform.Ready ? SteamPlatform.Name : "PLAYER " + (LocalUid & 0xffff);

    /// <summary>Display name for player 'uid' (local or remote).</summary>
    public static string NameOf(long uid)
    {
        if (uid == 0 || uid == LocalUid) return LocalName();
        foreach (KeyValuePair<PlayerID, Remote> kv in s_remotes)
            if (kv.Value.uid == uid) return !string.IsNullOrEmpty(kv.Value.name) ? kv.Value.name : "PLAYER " + kv.Key;
        return "PLAYER " + (uid & 0xffff);
    }

    /// <summary>Player 'uid''s agents shown here per kind (every mirrored group; the audit).</summary>
    public static ulong FollowersShown(long uid)
    {
        ulong sum = 0;
        foreach (Remote r in s_remotes.Values)
            if (r.uid == uid) foreach (int anchor in r.groups.Values) sum += Swarm.MembersOf(anchor);
        return sum;
    }

    static readonly List<int> s_gone = new List<int>(); // static-ok: scratch

    // Each of its groups as a mirror here: with it round 'body', else where it was sent; groups it no longer has go.
    static void MirrorGroups(Remote r, Transform body, NetPlayerState s)
    {
        s_gone.Clear();
        foreach (int g in r.groups.Keys) s_gone.Add(g);
        if (s.groups != null)
            foreach (NetGroup g in s.groups)
            {
                r.groups.TryGetValue(g.id, out int anchor);
                r.groups[g.id] = Swarm.MirrorGroup(anchor, g.withPlayer ? body : null, g.at, g.counts);
                s_gone.Remove(g.id);
            }
        foreach (int g in s_gone) { Swarm.DropMirror(r.groups[g]); r.groups.Remove(g); }
    }

    /// <summary>Player 'uid''s transform here: this machine's own virus or a remote avatar (NetIds.Find).</summary>
    public static Transform Find(long uid)
    {
        if (uid == LocalUid && uid != 0) { VirusMovement me = VirusMovement.Local; return me ? me.transform : null; }
        foreach (KeyValuePair<PlayerID, Remote> kv in s_remotes)
            if (kv.Value.uid == uid)
            {
                NetPlayer np = NetPlayer.Of(kv.Key);
                return np ? np.transform : kv.Value.avatar ? kv.Value.avatar.transform : null;
            }
        return null;
    }

    /// <summary>The player 't' is part of (its uid), or 0 (NetIds.Of).</summary>
    public static long UidOf(Transform t)
    {
        if (!t) return 0;
        NetPlayer np = t.GetComponentInParent<NetPlayer>();
        if (np && np.Owner.HasValue) return np.Mine ? LocalUid : NetIds.PlayerUid(np.Owner.Value);
        if (t.GetComponentInParent<VirusMovement>()) return LocalUid;
        RemoteAvatar a = t.GetComponentInParent<RemoteAvatar>();
        if (!a) return 0;
        foreach (Remote r in s_remotes.Values) if (r.avatar == a) return r.uid;
        return 0;
    }

    /// <summary>Remote players' avatars that stand on cells (the host's immune signals hear them).</summary>
    public static IEnumerable<RemoteAvatar> Avatars()
    {
        foreach (Remote r in s_remotes.Values) if (r.avatar) yield return r.avatar;
    }

    public static void Receive(PlayerID player, NetPlayerState state)
    {
        if (!s_remotes.TryGetValue(player, out Remote r)) s_remotes[player] = r = new Remote { uid = NetIds.PlayerUid(player) };
        if (!string.IsNullOrEmpty(state.name)) { r.name = state.name; r.look = state.look; }
        r.states.Add((Time.unscaledTime, state));
        if (r.states.Count > Buffer) r.states.RemoveAt(0);
    }

    public static void Remove(PlayerID player)
    {
        if (!s_remotes.TryGetValue(player, out Remote r)) return;
        Drop(r);
        s_remotes.Remove(player);
    }

    public static void Clear()
    {
        foreach (Remote r in s_remotes.Values) Drop(r);
        s_remotes.Clear();
    }

    static void Drop(Remote r)
    {
        if (r.avatar) Object.Destroy(r.avatar.gameObject);
        foreach (int anchor in r.groups.Values) Swarm.DropMirror(anchor);
        r.groups.Clear();
    }

    /// <summary>Each frame (NetSession): every avatar posed InterpDelay behind its newest state.</summary>
    public static void Tick()
    {
        float show = Time.unscaledTime - InterpDelay;
        foreach (KeyValuePair<PlayerID, Remote> kv in s_remotes)
        {
            Remote r = kv.Value;
            if (r.states.Count == 0) continue;
            // A predicted player (PurrDiction spawned it: NetPlayer) is the real thing: no copy, it moves itself.
            NetPlayer np = NetPlayer.Of(kv.Key);
            if (np)
            {
                if (r.avatar) { Object.Destroy(r.avatar.gameObject); r.avatar = null; }
                if (r.name != null) VirusLook.Apply(np.gameObject, r.look); // their colours (once per change)
                MirrorGroups(r, np.transform, r.states[r.states.Count - 1].s);
                continue;
            }
            if (!r.avatar) r.avatar = RemoteAvatar.Make(NetSession.IsHost);
            if (!r.avatar) continue;
            if (r.name != null) VirusLook.Apply(r.avatar.gameObject, r.look);
            // The two states round 'show' (or the newest, held, if it's past them all), each placed where its cell is
            // now, so a virus walking a cell stays on this machine's copy of it.
            int i = r.states.Count - 1;
            while (i > 0 && r.states[i - 1].at > show) i--;
            (float at, NetPlayerState s) b = r.states[i], a = i > 0 ? r.states[i - 1] : b;
            float t = b.at > a.at ? Mathf.Clamp01((show - a.at) / (b.at - a.at)) : 1f;
            Place(a.s, out Vector3 pa, out Quaternion qa, out _);
            Place(b.s, out Vector3 pb, out Quaternion qb, out Transform on);
            bool grounded = (b.s.flags & NetPlayerFlags.Grounded) != 0;
            // The normal turns with the cell too: kept in the body's frame from the sender, put back on the placed body.
            Vector3 normal = on ? qb * (Quaternion.Inverse(b.s.rotation) * b.s.normal) : b.s.normal;
            r.avatar.Pose(Vector3.Lerp(pa, pb, t), Quaternion.Slerp(qa, qb, t), normal, grounded, b.s.surface);
            MirrorGroups(r, r.avatar.transform, b.s);
        }
    }

    // A state's world pose here: on the thing it stood on (as that is here now), else its world pose.
    static void Place(NetPlayerState s, out Vector3 position, out Quaternion rotation, out Transform on)
    {
        on = s.surface != 0 ? NetIds.Find(s.surface) : null;
        if (on)
        {
            position = on.TransformPoint(s.local);
            rotation = on.rotation * s.localRotation;
        }
        else
        {
            position = s.position;
            rotation = s.rotation;
        }
    }

    /// <summary>The local player's virus as a state (false: no player).</summary>
    public static bool LocalState(out NetPlayerState state)
    {
        state = default;
        VirusMovement player = VirusMovement.Local; // cheap enough at 20 Hz; one player
        if (!player || !player.Organism) return false;
        Organism o = player.Organism;
        Transform root = player.transform; // its whole virus (legs included) is under it; avatars copy it
        state.position = root.position;
        state.rotation = root.rotation;
        state.velocity = o.Rb ? o.Rb.linearVelocity : Vector3.zero;
        state.normal = o.OnSurface ? o.SurfaceNormal : o.up;
        state.flags = (byte)(o.OnSurface ? NetPlayerFlags.Grounded : 0);
        state.followers = Swarm.FollowerCounts;
        state.groups = Swarm.OwnGroups();
        if (Time.unscaledTime >= s_nameAt) { s_nameAt = Time.unscaledTime + 2f; state.name = LocalName(); state.look = VirusLook.Mine; }
        long on = o.OnSurface && o.Surface ? NetIds.Of(o.Surface) : 0;
        Transform t = on != 0 ? NetIds.Find(on) : null;
        if (t)
        {
            state.surface = on;
            state.local = t.InverseTransformPoint(root.position);
            state.localRotation = Quaternion.Inverse(t.rotation) * root.rotation;
        }
        return true;
    }
}

/// <summary>
/// A remote player's virus: a copy of the local player's, stripped to its renderers and its leg walker, posed by
/// RemotePlayers; the contact its legs read (grounded: the cell it reported standing on, as it is here).
/// </summary>
public sealed class RemoteAvatar : MonoBehaviour, ISurfaceContact
{
    const float PushRadius = 0.6f; // the player's body (Organism's collider, about)
    Rigidbody _body;
    public bool OnSurface { get; private set; }
    public Vector3 SurfaceNormal { get; private set; }
    public Transform Surface { get; private set; }
    long _surfaceUid;

    /// <summary>A copy of the local player's virus: kept only Transform, mesh renderers / filters and SpiderLegWalker
    /// (everything else removed before it ever wakes up: it's made under an inactive parent).</summary>
    public static RemoteAvatar Make(bool pushes)
    {
        VirusMovement local = VirusMovement.Local;
        if (!local || !local.Organism) return null;
        Transform source = local.transform; // the whole virus: body, head, the leg walker
        var holder = new GameObject("Remote Holder");
        holder.SetActive(false);
        GameObject copy = Instantiate(source.gameObject, holder.transform);
        // Unwanted components, dependants first (a MonoBehaviour can require a Rigidbody): a few passes.
        for (int pass = 0; pass < 4; pass++)
            foreach (Component c in copy.GetComponentsInChildren<Component>(true))
            {
                if (c is Transform || c is MeshFilter || c is MeshRenderer || c is SkinnedMeshRenderer || c is SpiderLegWalker) continue;
                if (pass < 2 && !(c is MonoBehaviour)) continue; // scripts first, then physics / audio
                DestroyImmediate(c);
            }
        copy.name = "Remote Player";
        RemoteAvatar avatar = copy.AddComponent<RemoteAvatar>();
        if (pushes) // the host simulates the world: a remote player's body pushes its cells (a kinematic sphere of its
        {           // own: the avatar is placed exactly, the sphere swept by MovePosition so it shoves what it meets)
            var push = new GameObject("Remote Player Push");
            var body = push.AddComponent<Rigidbody>();
            body.isKinematic = true;
            body.interpolation = RigidbodyInterpolation.Interpolate;
            push.AddComponent<SphereCollider>().radius = PushRadius;
            avatar._body = body;
        }
        copy.transform.SetParent(null, false);
        Destroy(holder);
        copy.SetActive(true);
        return avatar;
    }

    void OnDestroy() { if (_body) Destroy(_body.gameObject); }

    public void Pose(Vector3 position, Quaternion rotation, Vector3 normal, bool grounded, long surface)
    {
        transform.SetPositionAndRotation(position, rotation);
        if (_body) _body.MovePosition(position);
        OnSurface = grounded;
        SurfaceNormal = normal;
        if (!grounded || surface == 0) { Surface = null; _surfaceUid = 0; return; }
        if (surface == _surfaceUid && Surface) return;
        _surfaceUid = surface;
        Transform on = NetIds.Find(surface); // the cell's walkable Surface (what an Organism reports: legs plant on it)
        global::Surface s = on ? on.GetComponentInChildren<global::Surface>() : null;
        Surface = s ? s.Space : on;
    }
}
