using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using UI = TerminalUI;
using Typed = TerminalUI.Typed;

/// <summary>
/// Bottom-right terminal panel listing the controls for what the player is doing now, retyped when that changes; H folds
/// it. Inputs are prompt icons: keys in circles (pills when wide), mouse buttons as a mouse with that button lit, a double
/// click the icon twice. Data below: a mode = name + when + rows; in a row "[KEY]" is an icon (LMB, RMB, MMB, MOUSE or a
/// key's label), other words small tags. Creates itself on play.
/// </summary>
public class ControlsHint : MonoBehaviour
{
    class Mode
    {
        public string name;
        public System.Func<VirusMovement, Organism, bool> when;
        public string[][] rows;
    }

    // First that applies wins. A new mode is one entry. Essentials only (the user: the full lists were too big and too
    // detailed): 3-4 rows, the rest is learned by playing.
    static readonly Mode[] Modes = // static-ok: constant data
    {
        new Mode { name = "COMMAND", when = (p, o) => CommandMode.Active, rows = new[]
        {
            new[] { "[LMB]", "SELECT" }, new[] { "DRAG > TARGET", "ORDER" }, new[] { "[RMB]", "DELETE" }, new[] { "[Q]", "EXIT" },
        } },
        // A white cell's arm has hold of it: the one way out, so it can't be missed (Burst goes where you look).
        new Mode { name = "SEIZED", when = (p, o) => o && o.Holding(Intent.Seized), rows = new[]
        {
            new[] { "[MOUSE]", "AIM AWAY" }, new[] { "[SPACE]", "TEAR FREE" },
        } },
        new Mode { name = "FOCUS", when = (p, o) => p.IsFocusMode, rows = new[]
        {
            new[] { "[LMB] CORE", "EXTRACT" }, new[] { "[LMB] VIRUS", "GENOME" }, new[] { "[F]", "LEAVE" },
        } },
        new Mode { name = "SURFACE", when = (p, o) => p.IsGrounded, rows = new[]
        {
            new[] { "[W][A][S][D]", "CRAWL" }, new[] { "[SPACE]", "JUMP" }, new[] { "[LMB]", "ROPE" }, new[] { "HOLD [F]", "INJECT" },
        } },
        new Mode { name = "FLIGHT", when = (p, o) => true, rows = new[]
        {
            new[] { "[W][A][S][D]", "FLY" }, new[] { "[SPACE]", "BURST" }, new[] { "[LMB]", "ROPE" }, new[] { "[Q]", "COMMAND" },
        } },
    };

    const Key FoldKey = Key.H;
    // One family with the head disc and the map: same margin, cream on plum, soft round shapes (the user: the circled
    // tiny words looked odd and uneven). Keys are filled caps of one height with readable text; actions in one column.
    const float Width = 200f, Margin = 24f, TypeSpeed = 120f;
    const float RowHeight = 21f, Top = 27f, Bottom = 8f, InputWidth = 74f, Pad = 12f, Icon = 16f, Gap = 3f;
    const int KeyText = 9, ActionText = 11, TitleText = 10;

    VirusMovement _player;
    Organism _organism;
    Mode _shown;
    bool _folded;
    float _nextSearch, _shownAt;
    [System.NonSerialized] float _scale;

    Canvas _canvas;
    RectTransform _panel;
    Font _font;
    Typed _title;
    Sprite _pill;
    readonly List<Row> _rows = new List<Row>();
    List<Object> _made = new List<Object>(); // not readonly: serialized, so a script reload keeps what to destroy

    class Row
    {
        public RectTransform inputs; // the icons, rebuilt when the list changes
        public CanvasGroup group;    // pops the icons in with the row's typing
        public Typed action;
        public float delay;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (!FindAnyObjectByType<ControlsHint>()) new GameObject("Controls Hint").AddComponent<ControlsHint>();
    }

    void Update()
    {
        if (_title == null) // first frame, or a play-mode script reload dropped the plain parts: build (again)
        {
            if (_canvas) Destroy(_canvas.gameObject);
            _rows.Clear();
            _shown = null;
            Build();
        }
        if (CommandLine.Keys != null && CommandLine.Keys[FoldKey].wasPressedThisFrame)
        {
            _folded = !_folded;
            _shown = null; // retype
        }
        if (_player != VirusMovement.Local)
        {
            _nextSearch = Time.unscaledTime + 1f;
            _player = VirusMovement.Local;
            _organism = _player ? _player.GetComponent<Organism>() : null;
        }
        _canvas.enabled = _player && !MainMenu.IsOpen; // the title screen hides the HUD
        if (!_canvas.enabled) return;

        Mode mode = Modes[Modes.Length - 1];
        foreach (Mode m in Modes) if (m.when(_player, _organism)) { mode = m; break; }
        float scale = _canvas.scaleFactor;
        if (mode != _shown) { _scale = scale; Show(mode); }
        else if (Mathf.Abs(scale - _scale) > 1e-3f)
        {
            _scale = scale;
            if (!_folded) for (int i = 0; i < mode.rows.Length; i++) Icons(_rows[i].inputs, mode.rows[i][0]);
        }

        float now = Time.unscaledTime;
        _title.Tick(now, TypeSpeed);
        foreach (Row r in _rows)
        {
            r.action.Tick(now, TypeSpeed);
            float k = Mathf.Clamp01((now - _shownAt - r.delay) * 12f);
            r.group.alpha = k;
            r.inputs.localScale = Vector3.one * Mathf.Lerp(0.6f, 1f, 1f - (1f - k) * (1f - k));
        }
    }

    void Show(Mode mode)
    {
        _shown = mode;
        _shownAt = Time.unscaledTime;
        int rows = _folded ? 0 : mode.rows.Length;
        while (_rows.Count < rows) AddRow();
        _title.Set(_folded ? "CONTROLS  " + FoldKey.ToString().ToUpperInvariant() : mode.name);
        _title.start = _shownAt;
        for (int i = 0; i < _rows.Count; i++)
        {
            Row r = _rows[i];
            bool on = i < rows;
            r.inputs.gameObject.SetActive(on);
            r.action.text.gameObject.SetActive(on);
            if (!on) continue;
            Icons(r.inputs, mode.rows[i][0]);
            r.action.Set(mode.rows[i][1]);
            r.action.start = _shownAt; // each row types in after the one above (its delay)
        }
        _panel.sizeDelta = new Vector2(Width, Top + rows * RowHeight + (rows > 0 ? Bottom : 0f));
    }

    // Lays out "[RMB][RMB]", "HOLD [E]"... left to right.
    void Icons(RectTransform holder, string spec)
    {
        for (int c = holder.childCount - 1; c >= 0; c--) Destroy(holder.GetChild(c).gameObject);
        float x = 0f;
        spec = spec.Replace("[W][A][S][D]", "[WASD]"); // one cap, not four
        foreach (string word in spec.Replace("][", "] [").Split(' '))
        {
            if (word.Length == 0) continue;
            if (word[0] == '[' && word[word.Length - 1] == ']') x += Prompt(holder, x, word.Substring(1, word.Length - 2)) + Gap;
            else
            {
                Text t = UI.Label("Tag", holder, Vector2.zero, new Vector2(80f, Icon), _font, KeyText, UI.Alpha(UI.Line, 0.75f), TextAnchor.MiddleLeft);
                t.text = word;
                x += Place(t.rectTransform, x, t.preferredWidth) + Gap + 2f;
            }
        }
    }

    // One keycap at x (mouse buttons by name too: LMB, RMB, MOUSE); returns its width.
    float Prompt(RectTransform holder, float x, string input)
    {
        Text label = UI.Label("Key", holder, Vector2.zero, new Vector2(80f, Icon), _font, KeyText, UI.Text, TextAnchor.MiddleCenter);
        label.text = input;
        float w = Place(label.rectTransform, x, Mathf.Max(Icon + 4f, label.preferredWidth + 10f));
        Image cap = UI.Img("Cap", holder, Vector2.zero, new Vector2(w, Icon), _pill, UI.Alpha(UI.Line, 0.16f), sliced: true);
        Place(cap.rectTransform, x, w);
        cap.rectTransform.SetAsFirstSibling();
        return w;
    }

    static float Place(RectTransform r, float x, float w)
    {
        r.anchorMin = r.anchorMax = r.pivot = new Vector2(0f, 0.5f);
        r.anchoredPosition = new Vector2(x, 0f);
        r.sizeDelta = new Vector2(w, r.sizeDelta.y);
        return w;
    }

    void Build()
    {
        _font = UI.Font(UI.DefaultFonts);
        _canvas = UI.Canvas("Controls Hint Canvas", transform, 480);
        Destroy(_canvas.GetComponent<GraphicRaycaster>()); // never blocks a click
        _pill = Keep(UI.KeySprite());

        _panel = UI.Img("Panel", _canvas.transform, new Vector2(-Margin, Margin), new Vector2(Width, Top),
                        Keep(UI.ChamferSprite(frame: false)), UI.Panel, sliced: true).rectTransform;
        _panel.anchorMin = _panel.anchorMax = _panel.pivot = new Vector2(1f, 0f);
        UI.Stretch(UI.Img("Frame", _panel, Vector2.zero, Vector2.zero, Keep(UI.ChamferSprite(frame: true)), UI.Line, sliced: true).rectTransform);
        _title = Label(Pad, -14f, Width - Pad * 2f, TitleText, UI.Alpha(UI.Line, 0.8f), 0f);
    }

    void AddRow()
    {
        float y = -Top - (_rows.Count + 0.5f) * RowHeight, delay = 0.05f + _rows.Count * 0.06f;
        RectTransform inputs = UI.Rect("Inputs", _panel, Vector2.zero, new Vector2(InputWidth, Icon));
        inputs.anchorMin = inputs.anchorMax = new Vector2(0f, 1f);
        inputs.pivot = new Vector2(0f, 0.5f);
        inputs.anchoredPosition = new Vector2(Pad, y);
        _rows.Add(new Row
        {
            inputs = inputs,
            group = inputs.gameObject.AddComponent<CanvasGroup>(),
            action = Label(Pad + InputWidth, y, Width - InputWidth - Pad * 2f, ActionText, UI.Text, delay + 0.03f),
            delay = delay,
        });
    }

    // Left-aligned text, 'x' in from the panel's left, 'y' down from its top.
    Typed Label(float x, float y, float w, int size, Color color, float delay)
    {
        Text t = UI.Label("Label", _panel, new Vector2(x, y), new Vector2(w, size + 8f), _font, size, color, TextAnchor.MiddleLeft);
        RectTransform r = t.rectTransform;
        r.anchorMin = r.anchorMax = new Vector2(0f, 1f);
        r.pivot = new Vector2(0f, 0.5f);
        return new Typed { text = t, delay = delay, start = Time.unscaledTime };
    }

    Sprite Keep(Sprite s)
    {
        _made.Add(s.texture);
        _made.Add(s);
        return s;
    }

    void OnDestroy()
    {
        foreach (Object o in _made) if (o) Destroy(o);
    }
}
