using System;
using System.Collections;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// The menu scene (`MainMenu.unity`, first in a build) and the game scene (`Viral.unity`). Entering the game is a fresh
/// play start, the way the editor starts one (no domain reload): every SubsystemRegistration reset in Viral runs (statics
/// cleared, last session's PlayObjects destroyed), the scene loads asynchronously behind <see cref="SceneTransition"/>,
/// every AfterSceneLoad bootstrap runs, then the menu's intent (play alone, host on Steam, join a Steam host, join an
/// address). Back to the menu: the shutter closes cleanly, loads the menu asynchronously, then resets clear the game.
/// One rule for every system: be correct after a SubsystemRegistration reset. In the editor, playing Viral.unity skips
/// the menu (open MainMenu.unity to see it).
/// </summary>
public static class GameScene
{
    public const string Game = "Viral", Menu = "MainMenu";

    public enum Intent { Play, HostSteam, JoinSteam, JoinAddress }

    static readonly string[] AutomatedArgs = { "-host", "-join", "-perf", "-fly", "-spawn", "-swarm", "-nomenu", "-batchmode" };

    // The intent carried over the load, and why the menu came back (shown there). Never reset: they cross the resets.
    static Intent s_intent;   // static-ok: set before a load, used once after it
    static string s_arg;      // static-ok: as above
    static bool s_entering, s_leaving; // static-ok: as above

    /// <summary>Why we're back in the menu ("" if nothing to say): the menu shows it once.</summary>
    public static string Note { get; set; } = ""; // static-ok: crosses the load to the menu, cleared by the menu

    /// <summary>The menu scene is the active one (bootstraps that act on launch arguments wait for the game).</summary>
    public static bool InMenu => SceneManager.GetActiveScene().name == Menu;

    /// <summary>True when launched from an automated CLI / test harness (-host, -join, -perf, ...).</summary>
    public static bool IsAutomatedLaunch
    {
        get
        {
            string[] args = Environment.GetCommandLineArgs();
            foreach (string a in AutomatedArgs) if (Array.IndexOf(args, a) >= 0) return true;
#if UNITY_EDITOR
            if (UnityEditor.SessionState.GetBool("Viral.Automated", false)) return true;
#endif
            return false;
        }
    }

    /// <summary>Into the game, then the intent: Play, HostSteam, JoinSteam (arg: the host's Steam id), JoinAddress (arg).</summary>
    public static void Enter(Intent intent, string arg = null)
    {
        s_intent = intent;
        s_arg = arg;
        if (s_entering) return;
        s_entering = true;
        s_leaving = false;
        bool joining = intent is Intent.JoinSteam or Intent.JoinAddress;
        string headline = intent == Intent.HostSteam ? "HOSTING SESSION"
                        : joining ? "JOINING VESSEL" : "ENTERING VESSEL";
        SceneTransition.Run(headline, () => EnterRoutine(joining), allowCancel: joining,
                            onCancel: joining ? () => ToMenu("JOIN CANCELLED") : null);
    }

    static IEnumerator EnterRoutine(bool joining)
    {
        SceneTransition.SetStatus("RESETTING SESSION...", 0.05f);
        ResetAll(); // before the game scene wakes: its objects register into fresh statics
        NetSession.WillJoin = joining; // set after ResetAll so WorldStreamer.OnEnable skips throwaway world priming
        SceneTransition.SetStatus("LOADING VESSEL...", 0.1f);
        AsyncOperation op = SceneManager.LoadSceneAsync(Game);
        while (op != null && !op.isDone)
        {
            SceneTransition.SetStatus("LOADING VESSEL...", 0.1f + Mathf.Clamp01(op.progress) * 0.25f);
            yield return null;
        }
        yield return SceneTransition.WarmGameScene(joining);
    }

    /// <summary>Back to the menu (leaving any session); 'note' is shown there.</summary>
    public static void ToMenu(string note = "")
    {
        Note = note ?? "";
        if (s_leaving) return;
        s_leaving = true;
        s_entering = false;
        SceneTransition.Run("RETURNING TO TERMINAL", LeaveRoutine);
    }

    static IEnumerator LeaveRoutine()
    {
        SceneTransition.SetStatus("DISCONNECTING...", 0.15f);
        NetSession.Leave(); // even while connecting or already dropped, so physics, sockets and lobbies clean up
        AsyncOperation op = SceneManager.LoadSceneAsync(Menu);
        while (op != null && !op.isDone)
        {
            SceneTransition.SetStatus("LOADING TERMINAL...", 0.25f + Mathf.Clamp01(op.progress) * 0.75f);
            yield return null;
        }
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Hook()
    {
        s_entering = s_leaving = false;
        s_arg = null;
        Note = "";
        SceneManager.sceneLoaded -= Loaded;
        SceneManager.sceneLoaded += Loaded;
        AstarPath.OnAwakeSettings -= SuppressStartupScan;
        AstarPath.OnAwakeSettings += SuppressStartupScan;
#if !UNITY_EDITOR
        // An automated -screen-width/-screen-height run writes that tiny window into Unity's registry prefs;
        // a normal launch heals back to native borderless fullscreen.
        if ((Screen.width < 960 || Screen.height < 540) && Display.main.systemWidth >= 960 && Display.main.systemHeight >= 540 && !HasScreenArg())
            Screen.SetResolution(Display.main.systemWidth, Display.main.systemHeight, FullScreenMode.FullScreenWindow);
#endif
    }

    static void SuppressStartupScan()
    {
        if (AstarPath.active) AstarPath.active.scanOnStartup = false;
    }

#if !UNITY_EDITOR
    static bool HasScreenArg()
    {
        foreach (string a in Environment.GetCommandLineArgs())
            if (a == "-screen-width" || a == "-screen-height" || a == "-screen-fullscreen" || a == "-window-mode" || a == "-batchmode")
                return true;
        return false;
    }
#endif

    static void Loaded(Scene scene, LoadSceneMode mode)
    {
        if (s_leaving && scene.name == Menu)
        {
            s_leaving = false;
            ResetAll(); // the game's objects are gone with its scene; its session objects and statics go now
            // The menu's objects woke before the reset (their registrations went with it: the preview's legs never
            // ticked): off and on again, so they register into the fresh state.
            foreach (GameObject root in scene.GetRootGameObjects())
                if (root.activeSelf) { root.SetActive(false); root.SetActive(true); }
            return;
        }
        if (!s_entering || scene.name != Game) return;
        s_entering = false;
        Run(RuntimeInitializeLoadType.AfterSceneLoad); // the bootstraps, as at a play start
        Lobbies.Listen(); // Steam invites / "Join game" heard while playing
        switch (s_intent)
        {
            case Intent.HostSteam: Lobbies.Host(); break;
            case Intent.JoinSteam: NetSession.Join(s_arg, steam: true); NetSession.FromMenu = true; break;
            case Intent.JoinAddress: NetSession.Join(s_arg); NetSession.FromMenu = true; break;
        }
        s_arg = null;
    }

    static void ResetAll() => Run(RuntimeInitializeLoadType.SubsystemRegistration);

    // Every [RuntimeInitializeOnLoadMethod(when)] static in this assembly but GameScene's own.
    static void Run(RuntimeInitializeLoadType when)
    {
        foreach (Type t in typeof(GameScene).Assembly.GetTypes())
        {
            if (t == typeof(GameScene)) continue;
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                var a = m.GetCustomAttribute<RuntimeInitializeOnLoadMethodAttribute>();
                if (a == null || a.loadType != when || m.GetParameters().Length != 0 || m.ContainsGenericParameters) continue;
                try { m.Invoke(null, null); }
                catch (Exception e) { Debug.LogException(e.InnerException ?? e); }
            }
        }
    }
}
