using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

/// <summary>
/// Escape menu: pauses time and audio (alone; in a session the world can't stop), frees the cursor, SAVE / LOAD per slot
/// (SaveGame), RESUME, and the session's row: INVITE FRIENDS (a Steam lobby: the overlay's invite dialog), LEAVE SESSION,
/// MAIN MENU (leaves any session). Escape opens it only when nothing else wants that Escape (VirusMovement.ClaimsEscape,
/// command mode, the main menu), so it runs before them. Terminal look (TerminalMenu).
/// </summary>
[DefaultExecutionOrder(-200)]
public class PauseMenu : MonoBehaviour
{
    public static bool IsOpen { get; private set; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => IsOpen = false;

    const float Width = 620f, Top = 92f, RowHeight = 62f, Pad = 34f, TypeSpeed = 70f;

    [System.NonSerialized] TerminalMenu _menu; // a plain class: null after a mid-play script reload, which rebuilds it
    [System.NonSerialized] TerminalUI.Typed _title;
    Text _info, _status;
    readonly Text[] _dates = new Text[SaveGame.Slots];
    readonly TerminalMenu.Button[] _save = new TerminalMenu.Button[SaveGame.Slots], _load = new TerminalMenu.Button[SaveGame.Slots];
    VirusMovement _player;
    float _nextSearch, _timeScale = 1f;
    bool _freedCursor, _pausedAudio, _paused;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        Cmd.AddFn("menu", "()", "back to the main menu (leaves any session)", (e, a) => { GameScene.ToMenu(); return "menu"; });
        Cmd.AddFn("motionblur", "(on)", "toggle or set adaptive camera motion blur (0/1)", (e, a) =>
        {
            bool next = a.Length > 0
                ? (a[0] is bool b ? b : a[0] is float f ? f != 0f : a[0] != null && a[0].ToString() != "0" && !string.Equals(a[0].ToString(), "false", System.StringComparison.OrdinalIgnoreCase))
                : !UniversalCamera.MotionBlurEnabled;
            if (!e.dry) UniversalCamera.MotionBlurEnabled = next;
            return next ? "motion blur: on" : "motion blur: off";
        });
        if (!FindAnyObjectByType<PauseMenu>() && VirusMovement.Local) new GameObject("Pause Menu").AddComponent<PauseMenu>();
    }

    void OnDisable() => Close();
    void OnDestroy() => _menu?.Destroy();

    void Update()
    {
        if (_menu != null && _title == null) { _menu.Destroy(); _menu = null; }

        Keyboard k = CommandLine.Keys; // Escape while typing closes the command line, not this
        if (k != null && k.escapeKey.wasPressedThisFrame)
        {
            if (IsOpen) Close();
            else if (CanOpen()) Open();
        }
        if (!IsOpen) return;
        if (_menu == null) { Build(); _menu.Show(true); Refresh(); }
        _title.Tick(Time.unscaledTime, TypeSpeed);
        _menu.Tick(Time.unscaledDeltaTime);
    }

    bool CanOpen()
    {
        if (CommandMode.Active || MainMenu.IsOpen || SceneTransition.Active) return false;
        if (_player != VirusMovement.Local)
        {
            _nextSearch = Time.unscaledTime + 1f;
            _player = VirusMovement.Local;
        }
        return !(_player && _player.ClaimsEscape);
    }

    public void Open()
    {
        if (IsOpen) return;
        if (_menu == null || _title == null) Build();
        IsOpen = true;
        _paused = !NetSession.Running; // a session's world runs on (the host is the clock)
        if (_paused)
        {
            _timeScale = Time.timeScale;
            Time.timeScale = 0f;
            _pausedAudio = !AudioListener.pause;
            AudioListener.pause = true;
        }
        _freedCursor = !UniversalCamera.FreeCursor;
        UniversalCamera.FreeCursor = true;
        _menu.Show(true);
        Refresh();
        _title.Set(NetSession.Active ? "// SESSION  " + (NetSession.IsHost ? "HOSTING" : "JOINED")
                 : NetSession.Connecting ? "// SESSION  CONNECTING" : "// SESSION  PAUSED");
        _title.start = Time.unscaledTime;
        Status("", TerminalUI.Text);
    }

    public void Close()
    {
        if (!IsOpen) return;
        IsOpen = false;
        if (_paused) Time.timeScale = _timeScale;
        if (_pausedAudio) AudioListener.pause = false;
        if (_freedCursor) UniversalCamera.FreeCursor = false;
        _pausedAudio = _freedCursor = _paused = false;
        _menu?.Show(false);
    }

    void Save(int slot)
    {
        bool ok = SaveGame.Save(slot, out string message);
        Status(message, ok ? TerminalUI.Live : TerminalUI.Blood);
        Refresh();
    }

    void Load(int slot)
    {
        Close(); // time runs again for the rebuilt world
        if (SaveGame.Load(slot, out string message)) return;
        Open();
        Status(message, TerminalUI.Blood);
    }

    void Refresh()
    {
        bool joined = NetSession.Running && !NetSession.IsHost; // a client's world is the host's: no saving / loading it
        for (int i = 0; i < SaveGame.Slots; i++)
        {
            bool used = SaveGame.Exists(i);
            _dates[i].text = SaveGame.Describe(i);
            _dates[i].color = used ? TerminalUI.Text : TerminalUI.Alpha(TerminalUI.Line, 0.4f);
            _load[i].interactable = used && !NetSession.Running;
            _save[i].interactable = !joined;
        }
        WorldStreamer w = WorldStreamer.Instance;
        _info.text = w ? $"SEED {w.Seed}  //  {w.LoadedSectors} SECTORS LOADED  //  {WorldStreamer.Live.Count} OBJECTS" : "NO WORLD STREAMER";

        // The session row, rebuilt per opening.
        _menu.Clear();
        float y = -Top - SaveGame.Slots * RowHeight - 51f - 54f, w3 = (Width - Pad * 2f - 24f) / 3f;
        _menu.AddButton("INVITE FRIENDS", Pad + w3 * 0.5f, y, w3, 40f, Lobbies.Invite).interactable = Lobbies.Current != null;
        _menu.AddButton("LEAVE SESSION", Width * 0.5f, y, w3, 40f, () => { NetSession.Leave(); Close(); }).interactable = NetSession.Running;
        _menu.AddButton("MAIN MENU", Width - Pad - w3 * 0.5f, y, w3, 40f, () => { Close(); GameScene.ToMenu(); });
        _menu.AddButton(UniversalCamera.MotionBlurEnabled ? "MOTION BLUR: ON" : "MOTION BLUR: OFF",
                        Width * 0.5f, y - 48f, Width - Pad * 2f, 38f,
                        () => { UniversalCamera.MotionBlurEnabled = !UniversalCamera.MotionBlurEnabled; Refresh(); });
    }

    void Status(string text, Color color)
    {
        _status.text = text;
        _status.color = color;
    }

    void Build()
    {
        int rows = SaveGame.Slots;
        _menu = new TerminalMenu("Pause Menu Canvas", transform, 900, new Vector2(Width, Top + rows * RowHeight + 226f));
        _title = new TerminalUI.Typed { text = _menu.Label(Pad, -30f, Width - Pad * 2f, 20, TerminalUI.Line), delay = 0.05f };
        _info = _menu.Label(Pad, -58f, Width - Pad * 2f, 11, TerminalUI.Alpha(TerminalUI.Line, 0.6f));

        const float buttonW = 104f, buttonH = 38f;
        for (int i = 0; i < rows; i++)
        {
            int slot = i;
            float y = -Top - (i + 0.5f) * RowHeight;
            _menu.Rule(y + RowHeight * 0.5f, Pad);
            _menu.Label(Pad, y, 110f, 15, TerminalUI.Line).text = $"SLOT {slot + 1}";
            _dates[i] = _menu.Label(Pad + 104f, y, 220f, 14, TerminalUI.Text);
            _save[i] = _menu.AddButton("SAVE", Width - Pad - buttonW * 1.5f - 12f, y, buttonW, buttonH, () => Save(slot));
            _load[i] = _menu.AddButton("LOAD", Width - Pad - buttonW * 0.5f, y, buttonW, buttonH, () => Load(slot));
        }
        float bottom = -Top - rows * RowHeight - 51f;
        _menu.AddButton("RESUME", Width * 0.5f, bottom, Width - Pad * 2f, 44f, Close);
        _status = _menu.Label(Pad, bottom - 148f, Width - Pad * 2f, 13, TerminalUI.Text, TextAnchor.MiddleCenter);
        _menu.Mark();
    }
}
