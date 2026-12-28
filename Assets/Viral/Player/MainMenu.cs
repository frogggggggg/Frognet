using System.Collections.Generic;
using PurrLobby;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

/// <summary>
/// The title menu, in its own scene (`MainMenu.unity`, first in a build; the user: "main menu should be like a different
/// scene"): PLAY alone, HOST ON STEAM (your world opens to friends: Lobbies), JOIN ON STEAM (open worlds of this game),
/// QUIT. Each way in goes through GameScene (a fresh start, then the choice). Steam invites and the friends list's
/// "Join game" land here too (Lobbies -> GameScene). A launch with automation args (-host / -join / -perf ...) goes
/// straight into the game. Shows GameScene.Note (why it came back).
/// Beside it your virus turns on a stand (`preview`: the model, set up by Editor/MenuSceneSetup) in your colours
/// (VirusLook); pointed at, it grows a little. **Clicking it pops out the colours** (the user: no separate screen; core
/// and body; "10 or something color choices"): CORE / BODY tabs, ten swatches each (the first as made), DONE; saved on
/// a click, sent to the others in a session. Edges: MenuHud.
/// Terminal look (TerminalMenu).
/// </summary>
[DefaultExecutionOrder(-210)]
public class MainMenu : MonoBehaviour
{
    /// <summary>The menu is up (the menu scene): the pause menu and the HUD stay away.</summary>
    public static bool IsOpen { get; private set; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { IsOpen = false; ShotColours = false; }

    /// <summary>Screenshots (ShotRequest "colours"): the colours open and the virus held as pointed at.</summary>
    public static bool ShotColours;

    [Tooltip("Your virus on its stand (a copy of the player's model): turned slowly, in your colours.")]
    public Transform preview;

    enum Page { Main, Browse }

    const float Width = 520f, Pad = 34f, ButtonH = 34f, Step = 40f, TypeSpeed = 60f, Spin = 18f;
    const float PickerWidth = 300f, HoverGrow = 0.08f;

    [System.NonSerialized] TerminalMenu _menu, _pickerMenu;
    [System.NonSerialized] TerminalUI.Typed _title;
    Text _steam, _status;
    Page _page;
    List<Lobby> _found;
    string _note = "";
    VirusLook.Part _part = VirusLook.Part.Body;
    [System.NonSerialized] SpiderLegWalker[] _walkers;
    [System.NonSerialized] Renderer[] _previewRenderers;
    [System.NonSerialized] Vector3 _previewScale;
    float _hover;

    void Start()
    {
        if (GameScene.IsAutomatedLaunch) { GameScene.Enter(GameScene.Intent.Play); return; } // the args are the game's (NetSession, Perf)
        Open();
    }

    void OnDisable() => Close();

    void OnDestroy()
    {
        _pickerMenu?.Destroy();
        _menu?.Destroy();
    }

    void Open()
    {
        if (_menu == null || _title == null) Build();
        if (!GetComponent<MenuHud>()) gameObject.AddComponent<MenuHud>(); // the edges: readouts, code, brackets
        IsOpen = true;
        _menu.Show(true);
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
        TerminalMenu.ListenForText();
        Lobbies.Listen(); // Steam on, invites heard, a "+connect_lobby" launch followed
        if (preview) { VirusLook.Apply(preview.gameObject, VirusLook.Mine); OverSweep(); }
        _note = GameScene.Note;
        GameScene.Note = "";
        _title.Set("VIRAL");
        _title.start = Time.unscaledTime;
        Go(Page.Main);
    }

    void Close()
    {
        IsOpen = false;
        _menu?.Show(false);
        _pickerMenu?.Show(false);
    }

    void Update()
    {
        if (preview)
        {
            preview.Rotate(Vector3.up, Spin * Time.unscaledDeltaTime, Space.World);
            // Flying in place: its legs trail down as in flight (the spin alone dragged them round the pivot).
            _walkers ??= preview.GetComponentsInChildren<SpiderLegWalker>();
            foreach (SpiderLegWalker w in _walkers) if (w) w.cruise = Vector3.up * 10f;
        }
        if (!IsOpen) return;
        if (_menu == null || _title == null) { _menu?.Destroy(); Build(); _menu.Show(true); Go(_page); } // a script reload
        Mouse mouse = Mouse.current;
        bool click = mouse != null && mouse.leftButton.wasPressedThisFrame;
        Vector2 at = mouse != null ? mouse.position.ReadValue() : Vector2.zero;
        bool overPanels = Over(_menu.panel, at) || (_pickerMenu != null && _pickerMenu.Shown && Over(_pickerMenu.panel, at));
        bool overVirus = (!overPanels && OverVirus(at)) || ShotColours;
        if ((click && overVirus) || (ShotColours && (_pickerMenu == null || !_pickerMenu.Shown))) TogglePicker(); // the virus: its colours
        if (preview)
        {
            // Pointed at, it grows a little (eased): clickable.
            if (_previewScale == Vector3.zero) _previewScale = preview.localScale;
            _hover = Mathf.MoveTowards(_hover, overVirus ? 1f : 0f, Time.unscaledDeltaTime * 6f);
            float grow = _hover * _hover * (3f - 2f * _hover);
            preview.localScale = _previewScale * (1f + HoverGrow * grow);
        }

        bool escapeUsed = _menu.Tick(Time.unscaledDeltaTime);
        if (_pickerMenu != null && _pickerMenu.Shown) _pickerMenu.Tick(Time.unscaledDeltaTime);
        Keyboard k = Keyboard.current;
        if (!escapeUsed && k != null && k.escapeKey.wasPressedThisFrame)
        {
            if (_pickerMenu != null && _pickerMenu.Shown) _pickerMenu.Show(false);
            else if (_page != Page.Main) Go(Page.Main);
        }

        _title.Tick(Time.unscaledTime, TypeSpeed);
        _steam.text = SteamPlatform.Available ? "STEAM  //  " + SteamPlatform.Name.ToUpperInvariant()
                                              : "STEAM  //  " + SteamPlatform.Problem;
        string status = !string.IsNullOrEmpty(Lobbies.Status) ? Lobbies.Status : _note;
        _status.text = status;
        _status.color = status.StartsWith("COULDN") || status.StartsWith("THE ") || status.StartsWith("STEAM WOULDN")
            ? TerminalUI.Blood : TerminalUI.Text;
    }

    static bool Over(RectTransform r, Vector2 screen) => r && RectTransformUtility.RectangleContainsScreenPoint(r, screen, null);

    // The preview's screen rectangle (its renderers' bounds projected; padded for the legs).
    bool OverVirus(Vector2 screen)
    {
        Camera cam = Camera.main;
        if (!preview || !cam) return false;
        _previewRenderers ??= preview.GetComponentsInChildren<Renderer>();
        bool any = false;
        Bounds b = default;
        foreach (Renderer r in _previewRenderers)
        {
            if (!r) continue;
            if (!any) { b = r.bounds; any = true; } else b.Encapsulate(r.bounds);
        }
        if (!any) return false;
        b.Expand(b.size.y * 0.6f); // the legs hang below
        Vector2 lo = new Vector2(float.MaxValue, float.MaxValue), hi = new Vector2(float.MinValue, float.MinValue);
        for (int i = 0; i < 8; i++)
        {
            Vector3 corner = b.center + Vector3.Scale(b.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
            Vector3 p = cam.WorldToScreenPoint(corner);
            if (p.z <= 0f) continue;
            lo = Vector2.Min(lo, p); hi = Vector2.Max(hi, p);
        }
        return screen.x >= lo.x && screen.x <= hi.x && screen.y >= lo.y && screen.y <= hi.y;
    }

    // ---------------- pages: everything below the header is rebuilt per page ----------------

    void Build()
    {
        // Bare: a terminal on the grid, no box (the user: "more of a terminal vibe and not be in the box").
        _menu = new TerminalMenu("Main Menu Canvas", transform, 950, new Vector2(Width, 400f), dim: 0f, bare: true);
        _menu.panel.anchorMin = _menu.panel.anchorMax = new Vector2(0.27f, 0.5f); // left of the middle: the virus stands right
        _title = new TerminalUI.Typed { text = _menu.Label(Pad, -40f, Width - Pad * 2f, 52, TerminalUI.Line), delay = 0.1f };
        _menu.Label(Pad, -84f, Width - Pad * 2f, 13, TerminalUI.Alpha(TerminalUI.Line, 0.65f)).text = "// A VIRUS INSIDE ONE BLOOD VESSEL";
        _steam = _menu.Label(Pad, -106f, Width - Pad * 2f, 12, TerminalUI.Alpha(TerminalUI.Line, 0.55f));
        _menu.Label(Pad, -136f, Width - Pad * 2f, 13, TerminalUI.Alpha(TerminalUI.Live, 0.7f)).text = "viral@capsid:~$ ./host --select";
        _menu.Mark();
    }

    void Go(Page page)
    {
        _page = page;
        _menu.Clear();
        float y = -170f, w = Width - Pad * 2f, half = (w - 12f) * 0.5f;
        switch (page)
        {
            case Page.Main:
                _menu.AddButton("PLAY", Width * 0.5f, y, w, ButtonH, () => GameScene.Enter(GameScene.Intent.Play)); y -= Step;
                _menu.AddButton("HOST ON STEAM", Width * 0.5f, y, w, ButtonH, () => GameScene.Enter(GameScene.Intent.HostSteam)).interactable = Lobbies.Available; y -= Step;
                _menu.AddButton("JOIN ON STEAM", Width * 0.5f, y, w, ButtonH, () => { _note = ""; _found = null; Go(Page.Browse); }).interactable = Lobbies.Available; y -= Step;
                _menu.AddButton("QUIT", Width * 0.5f, y, w, ButtonH, Quit); y -= Step;
                _menu.Label(Pad, y + 10f, w, 12, TerminalUI.Alpha(TerminalUI.Line, 0.5f)).text = "# click your virus to recolour it";
                y -= 18f;
                break;

            case Page.Browse:
                _menu.Label(Pad, y + 8f, w, 13, TerminalUI.Line).text = "// OPEN WORLDS";
                y -= 30f;
                if (_found == null) { _menu.Label(Pad, y, w, 13, TerminalUI.Text).text = "LOOKING..."; y -= Step; Lobbies.Search(Found); }
                else if (_found.Count == 0) { _menu.Label(Pad, y, w, 13, TerminalUI.Text).text = "NO OPEN WORLDS. HOST ONE, OR ASK A FRIEND TO INVITE YOU."; y -= Step; }
                else
                    for (int i = 0; i < _found.Count && i < 6; i++)
                    {
                        Lobby l = _found[i];
                        int members = l.Members != null ? l.Members.Count : 0;
                        _menu.Label(Pad, y, w - 150f, 14, TerminalUI.Text).text = $"{(l.Name ?? "A WORLD").ToUpperInvariant()}   {members}/{l.MaxPlayers}";
                        string id = l.LobbyId;
                        _menu.AddButton("JOIN", Width - Pad - 65f, y, 130f, 38f, () => { _note = ""; Lobbies.Join(id); }); // joined: into the game
                        y -= 48f;
                    }
                y -= 8f;
                _menu.AddButton("REFRESH", Pad + half * 0.5f, y, half, ButtonH, () => { _found = null; Go(Page.Browse); });
                _menu.AddButton("BACK", Width - Pad - half * 0.5f, y, half, ButtonH, () => Go(Page.Main));
                y -= Step;
                break;
        }
        _status = _menu.Label(Pad, y + 22f, w, 12, TerminalUI.Text);
        _menu.Resize(new Vector2(Width, -y + 10f));
    }

    void Found(List<Lobby> lobbies)
    {
        if (!IsOpen || _page != Page.Browse) return;
        _found = lobbies;
        Go(Page.Browse);
    }

    // ---------------- the colour picker, popped out beside the virus ----------------

    void TogglePicker()
    {
        if (_pickerMenu == null)
        {
            _pickerMenu = new TerminalMenu("Colour Picker Canvas", transform, 960, new Vector2(PickerWidth, 470f), dim: 0f, bare: true);
            _pickerMenu.panel.anchorMin = _pickerMenu.panel.anchorMax = new Vector2(0.87f, 0.5f); // right of the virus
            _pickerMenu.Label(26f, -26f, PickerWidth - 52f, 13, TerminalUI.Line).text = "// YOUR VIRUS";
            _pickerMenu.Mark();
        }
        bool show = !_pickerMenu.Shown;
        _pickerMenu.Show(show);
        if (show) BuildPicker();
    }

    // Ten choices per part (the user: "just like 10 or something color choices"): the first is as made.
    static readonly Color?[][] Choices =
    {
        new Color?[] { null, Hex(0xFFD36E), Hex(0xFFB497), Hex(0xFF7FA8), Hex(0xE8455A), Hex(0xC4F06A), Hex(0x8FF0C8), Hex(0x7FC8FF), Hex(0xB58CFF), Hex(0xFF9A3C) }, // core
        new Color?[] { null, Hex(0x4A1F4F), Hex(0x1F2E5C), Hex(0x1F5C5A), Hex(0x2E5A2A), Hex(0x7A1E2C), Hex(0x8C4A1E), Hex(0xE4D8C4), Hex(0x4A5560), Hex(0x5B3A8C) }, // body
    };

    static Color Hex(uint rgb) => new Color(((rgb >> 16) & 0xff) / 255f, ((rgb >> 8) & 0xff) / 255f, (rgb & 0xff) / 255f, 1f);

    void BuildPicker()
    {
        _pickerMenu.Clear();
        float x = 26f, w = PickerWidth - 52f, half = (w - 10f) * 0.5f;
        for (int p = 0; p < VirusLook.PartNames.Length; p++)
        {
            var part = (VirusLook.Part)p;
            string label = part == _part ? "> " + VirusLook.PartNames[p] + " <" : VirusLook.PartNames[p];
            _pickerMenu.AddButton(label, x + half * 0.5f + p * (half + 10f), -62f, half, 36f, () => { _part = part; BuildPicker(); });
        }

        // Two rows of five swatches; the chosen one on a bright border.
        Color?[] choices = Choices[(int)_part];
        bool set = VirusLook.Get(VirusLook.Mine, _part, out Color current);
        const int PerRow = 5;
        float cell = w / PerRow, size = cell - 10f, top = -112f;
        for (int i = 0; i < choices.Length; i++)
        {
            int index = i;
            float cx = x + cell * (i % PerRow + 0.5f), cy = top - cell * (i / PerRow) - cell * 0.5f;
            Color shown = choices[i] ?? Authored(_part);
            bool chosen = choices[i].HasValue ? set && Close(current, choices[i].Value) : !set;
            if (chosen) _pickerMenu.Box(cx, cy, Vector2.one * (size + 8f), TerminalUI.Live);
            _pickerMenu.Box(cx, cy, Vector2.one * size, shown);
            _pickerMenu.AddButton("", cx, cy, size, size, () => Choose(index));
        }
        float y = top - cell * Mathf.Ceil(choices.Length / (float)PerRow) - 30f;
        _pickerMenu.Label(x, y + 8f, w, 11, TerminalUI.Alpha(TerminalUI.Line, 0.5f)).text = "# first: as made";
        y -= 26f;
        _pickerMenu.AddButton("DONE", x + w * 0.5f, y, w, 34f, () => _pickerMenu.Show(false));
        _pickerMenu.Resize(new Vector2(PickerWidth, -y + 30f));
    }

    void Choose(int index)
    {
        VirusLook.Mine = VirusLook.Set(VirusLook.Mine, _part, Choices[(int)_part][index]);
        ApplyPreview();
        BuildPicker();
    }

    static bool Close(Color a, Color b) => Mathf.Abs(a.r - b.r) + Mathf.Abs(a.g - b.g) + Mathf.Abs(a.b - b.b) < 0.02f;

    void ApplyPreview()
    {
        if (!preview) return;
        VirusLook.Apply(preview.gameObject, VirusLook.Mine);
        OverSweep();
    }

    // A part's colour as made (read off the preview's own materials).
    Color Authored(VirusLook.Part part)
    {
        LookState state = preview ? preview.GetComponent<LookState>() : null;
        if (state == null) return Color.grey;
        string name = VirusLook.MaterialOf(part);
        foreach (LookState.Copy c in state.materials)
            if (c.original && c.original.name == name) return VirusLook.AuthoredColor(c.original);
        return Color.grey;
    }

    // The preview drawn after the terminal view (the sweep's quad is queue Overlay, 4000, no depth write), in its own
    // shading and colours (the user: "I should be able to see the virus ... its colors"): its material copies' queues
    // past it, opaque parts first then the crystal. The legs' draw group follows its source's queue (LegRenderer).
    void OverSweep()
    {
        LookState state = preview ? preview.GetComponent<LookState>() : null;
        if (state == null) return;
        foreach (LookState.Copy c in state.materials) if (c.instance && c.original) c.instance.renderQueue = c.original.renderQueue >= 3000 ? 4002 : 4001;
        foreach (LookState.Copy c in state.legs) if (c.instance) c.instance.renderQueue = 4001;
    }

    static void Quit()
    {
#if UNITY_EDITOR
        UnityEditor.EditorApplication.isPlaying = false;
#else
        Application.Quit();
#endif
    }
}
