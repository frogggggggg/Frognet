using Steamworks;
using UnityEngine;

/// <summary>
/// Steam for the game: started on first use (the main menu asks), callbacks pumped every frame, shut down on quit.
/// Absent Steam (not running, no steam_appid.txt in a dev build) everything Steam reports unavailable and the menus
/// fall back to joining by address. App id: steam_appid.txt next to the editor project / the exe (480 = Valve's test
/// app until the game has its own). Notes: Net/CLAUDE.md.
/// </summary>
public static class SteamPlatform
{
    static bool s_tried, s_ok; // static-ok: kept across GameScene swaps while SteamAPI stays initialized
    static SteamPump s_pump;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        if (!s_ok) { s_tried = false; Problem = ""; }
        if (!s_pump) s_pump = null;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void AfterScene() { if (s_ok) EnsurePump(); }

    /// <summary>Steam is running and initialised (tries once).</summary>
    public static bool Available
    {
        get
        {
            if (!s_tried) Init();
            else if (s_ok) EnsurePump();
            return s_ok;
        }
    }

    /// <summary>Why it isn't, for the menu.</summary>
    public static string Problem { get; private set; } = ""; // static-ok: rewritten by Init / ResetStatics

    public static string Name => Available ? SteamFriends.GetPersonaName() : "";
    /// <summary>Steam is up already (doesn't start it).</summary>
    public static bool Ready => s_tried && s_ok;
    public static ulong Id => Available ? SteamUser.GetSteamID().m_SteamID : 0UL;

    static void EnsurePump()
    {
        if (s_pump) return;
        var go = new GameObject("Steam");
        Object.DontDestroyOnLoad(go);
        s_pump = go.AddComponent<SteamPump>();
    }

    static void Init()
    {
        s_tried = true;
        try
        {
            if (!Packsize.Test() || !DllCheck.Test()) { Problem = "STEAMWORKS LIBRARY MISMATCH"; return; }
            s_ok = SteamAPI.Init();
            Problem = s_ok ? "" : "STEAM ISN'T RUNNING";
        }
        catch (System.DllNotFoundException) { Problem = "STEAM LIBRARY MISSING"; }
        catch (System.Exception e) { Problem = "STEAM: " + e.Message; }
        if (!s_ok) return;
        try { SteamNetworkingUtils.InitRelayNetworkAccess(); } catch { }
        EnsurePump();
        Application.quitting -= Shutdown;
        Application.quitting += Shutdown;
    }

    static void Shutdown()
    {
        Application.quitting -= Shutdown;
        if (!s_ok) return;
        s_ok = false;
        s_pump = null;
        SteamAPI.Shutdown();
    }

    /// <summary>Steam's invite dialog for a lobby (the overlay; shift-tab must be allowed).</summary>
    public static void InviteDialog(string lobbyId)
    {
        if (Available && ulong.TryParse(lobbyId, out ulong id)) SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(id));
    }

    internal static void Pump() { if (s_ok) SteamAPI.RunCallbacks(); }
}

/// <summary>SteamPlatform's callbacks on the main thread, once a frame (made by it).</summary>
public sealed class SteamPump : MonoBehaviour
{
    void Update() => SteamPlatform.Pump();
}
