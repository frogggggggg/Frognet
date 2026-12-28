using System.Collections.Generic;
using PurrLobby;
using PurrLobby.Providers;
using UnityEngine;

/// <summary>
/// Finding and inviting people (FrogNet's PurrLobby providers: Steam now; another platform = another ILobbyProvider).
/// Drop-in co-op, no ready room: <see cref="Host"/> starts the session on the Steam transport, then opens a lobby carrying
/// this player's Steam id; <see cref="Join"/> enters a lobby and connects to that id (Steam P2P, no ports or addresses).
/// A Steam invite accepted, the friends list's "Join game" (GameLobbyJoinRequested) and a launch with
/// "+connect_lobby id" all arrive as a joined lobby and connect the same way. The menus read <see cref="Status"/>.
/// </summary>
public static class Lobbies
{
    const string GameKey = "game", GameValue = "viral", HostKey = "host";
    const int MaxPlayers = 8;

    static SteamLobbyProvider s_provider; // static-ok: kept on DontDestroyOnLoad across GameScene swaps
    static string s_connected;            // static-ok: kept across GameScene swaps while s_provider lives
    static bool s_launchHandled;          // static-ok: once per run (a "+connect_lobby" launch), reset on play start
    static int s_joinToken;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        if (!s_provider) // real play start (DontDestroyOnLoad object gone), not GameScene's scene swap
        {
            if (Current != null && SteamPlatform.Ready && ulong.TryParse(Current, out ulong id))
                Steamworks.SteamMatchmaking.LeaveLobby(new Steamworks.CSteamID(id));
            s_provider = null;
            s_connected = null;
            Current = null;
            s_launchHandled = false;
        }
        Status = "";
        Busy = false;
        s_joinToken = 0;
    }

    /// <summary>The lobby this player is in (null: none).</summary>
    public static string Current { get; private set; }
    /// <summary>What's happening, for the menus ("" when idle).</summary>
    public static string Status { get; private set; } = "";
    public static bool Busy { get; private set; }

    public static bool Available => SteamPlatform.Available;

    // Made on first use; Steam's join requests are heard from then on (kept across scene swaps on DontDestroyOnLoad
    // so GameScene resets don't drop the lobby or leak SteamLobbyProvider's native Steamworks callbacks).
    static SteamLobbyProvider Provider()
    {
        if (s_provider) return s_provider;
        if (!SteamPlatform.Available) return null;
        var go = new GameObject("Lobbies");
        Object.DontDestroyOnLoad(go);
        SteamLobbyProvider p = go.AddComponent<SteamLobbyProvider>();
        p.lobbyType = SteamLobbyProvider.LobbyType.Public;
        p.OnLobbyUpdated += l => { if (p == s_provider) Updated(l); };
        p.OnLobbyJoinFailed += m => { if (p == s_provider) { Status = "COULDN'T JOIN: " + m; Busy = false; NetSession.WillJoin = false; if (GameScene.InMenu) SceneTransition.Dismiss(); } };
        p.OnError += m => { if (p == s_provider) Status = m; };
        s_provider = p;
        _ = p.InitializeAsync();
        return p;
    }

    /// <summary>Listens for Steam invites / "Join game" from now on, and follows a "+connect_lobby id" launch.</summary>
    public static void Listen()
    {
        if (Provider() == null) return;
        string[] args = System.Environment.GetCommandLineArgs();
        int i = System.Array.IndexOf(args, "+connect_lobby");
        if (i >= 0 && i + 1 < args.Length && !s_launchHandled) { s_launchHandled = true; Join(args[i + 1]); }
    }

    /// <summary>Hosts on Steam: the session first (so joiners find it listening), then a lobby pointing at it.</summary>
    public static async void Host()
    {
        SteamLobbyProvider p = Provider();
        if (p == null || Busy) return;
        if (Current != null) Leave();
        Busy = true;
        Status = "OPENING YOUR WORLD...";
        NetSession.Host(steam: true);
        var props = new Dictionary<string, string> { { GameKey, GameValue }, { HostKey, SteamPlatform.Id.ToString() } };
        Lobby lobby = await p.CreateLobbyAsync(MaxPlayers, props);
        Busy = false;
        if (!lobby.IsValid) { Status = "STEAM WOULDN'T OPEN A LOBBY (THE SESSION STILL RUNS: JOIN BY ADDRESS)"; return; }
        Current = s_connected = lobby.LobbyId;
        Status = "";
    }

    /// <summary>Open worlds (lobbies of this game), for the browse screen.</summary>
    public static async void Search(System.Action<List<Lobby>> found)
    {
        SteamLobbyProvider p = Provider();
        if (p == null) { found?.Invoke(new List<Lobby>()); return; }
        Status = "SEARCHING...";
        List<Lobby> lobbies = await p.SearchLobbiesAsync(20, new Dictionary<string, string> { { GameKey, GameValue } });
        Status = "";
        found?.Invoke(lobbies ?? new List<Lobby>());
    }

    /// <summary>Joins a lobby; Updated connects to its host.</summary>
    public static async void Join(string lobbyId)
    {
        SteamLobbyProvider p = Provider();
        if (p == null || Busy || string.IsNullOrEmpty(lobbyId)) return;
        if (Current != null && Current != lobbyId) Leave();
        Busy = true;
        Status = "JOINING...";
        NetSession.WillJoin = true;
        int token = ++s_joinToken;
        if (GameScene.InMenu)
            SceneTransition.ShowHold("JOINING LOBBY", "CONNECTING TO STEAM LOBBY...", allowCancel: true,
                onCancel: () => { ++s_joinToken; Leave(); Busy = false; NetSession.WillJoin = false; Status = "JOIN CANCELLED"; SceneTransition.Dismiss(); });
        Lobby lobby = await p.JoinLobbyAsync(lobbyId);
        if (token != s_joinToken)
        {
            if (lobby.IsValid) _ = p.LeaveLobbyAsync();
            return;
        }
        Busy = false;
        if (!lobby.IsValid)
        {
            NetSession.WillJoin = false;
            Status = "COULDN'T JOIN THAT WORLD";
            if (GameScene.InMenu) SceneTransition.Dismiss();
            return;
        }
        Updated(lobby);
    }

    /// <summary>Steam's invite dialog for this lobby.</summary>
    public static void Invite()
    {
        if (Current != null) SteamPlatform.InviteDialog(Current);
    }

    /// <summary>Leaves the lobby (NetSession.Leave calls it).</summary>
    public static void Leave()
    {
        string id = Current;
        Current = s_connected = null;
        if (id == null) return;
        if (s_provider) _ = s_provider.LeaveLobbyAsync();
        else if (SteamPlatform.Ready && ulong.TryParse(id, out ulong lid))
            Steamworks.SteamMatchmaking.LeaveLobby(new Steamworks.CSteamID(lid));
    }

    // A lobby joined (by us, an invite or a "Join game"): connect to its host once. The owner's own updates (people
    // joining its lobby) need nothing: they connect to it.
    static void Updated(Lobby lobby)
    {
        if (!lobby.IsValid || lobby.IsOwner || lobby.LobbyId == s_connected) return;
        string host = lobby.Properties != null && lobby.Properties.TryGetValue(HostKey, out string h) ? h : null;
        if (!ulong.TryParse(host, out ulong hostId) || hostId == 0)
        {
            if (ulong.TryParse(lobby.LobbyId, out ulong lid))
                hostId = Steamworks.SteamMatchmaking.GetLobbyOwner(new Steamworks.CSteamID(lid)).m_SteamID;
            if (hostId == 0) { Leave(); Status = "THAT WORLD HAS NO HOST"; return; }
        }
        if (hostId == SteamPlatform.Id) { Current = s_connected = lobby.LobbyId; return; } // UpdateUserAvatar sets IsOwner=false
        if (Current != null && Current != lobby.LobbyId && s_provider) _ = s_provider.LeaveLobbyAsync(Current);
        Current = null;
        if (GameScene.InMenu)
        {
            Current = s_connected = lobby.LobbyId;
            Status = "CONNECTING...";
            GameScene.Enter(GameScene.Intent.JoinSteam, hostId.ToString());
            return; // the game first, then join
        }
        if (NetSession.Running) NetSession.Leave(); // a "Join game" mid-session: from here to there
        Current = s_connected = lobby.LobbyId;
        Status = "CONNECTING...";
        NetSession.Join(hostId.ToString(), steam: true);
    }
}
