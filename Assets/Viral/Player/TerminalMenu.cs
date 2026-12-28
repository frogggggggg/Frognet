using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

/// <summary>
/// A menu panel in the terminal look (TerminalUI), shared by every menu (pause, main): a framed panel over a dim,
/// buttons that ease to acid green under the pointer, labels, one-line text fields; hit-tested here in screen space (no
/// EventSystem). Built once; <see cref="Clear"/> drops what was added since <see cref="Mark"/> so a screen or a list can
/// be rebuilt in place. <see cref="AnyOpen"/>: a menu holds the pointer and keys (gameplay checks it, not each menu).
/// A plain class: a mid-play script reload drops it and its owner rebuilds (the owner's canvas check).
/// </summary>
public sealed class TerminalMenu
{
    public sealed class Button
    {
        public Image fill, frame;
        public Text label;
        public Action click;
        public bool interactable = true;
        public float hover;
        public string text;
    }

    /// <summary>A one-line text field: click to type, Enter submits, Escape lets go.</summary>
    public sealed class Field
    {
        public Image fill, frame;
        public Text label;
        public string value = "", prompt = "";
        public int maxLength = 64;
        public Action<string> submit;
        public float hover;
    }

    static int s_open; // static-ok: reset in ResetStatics

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => s_open = 0;

    /// <summary>Some menu is open: gameplay leaves the pointer and keys alone.</summary>
    public static bool AnyOpen => s_open > 0;

    public readonly Canvas canvas;
    public readonly RectTransform panel;
    public readonly Font font;
    readonly Sprite _fill, _frame;
    readonly List<Button> _buttons = new List<Button>();
    readonly List<Field> _fields = new List<Field>();
    readonly List<GameObject> _made = new List<GameObject>();
    int _markButtons, _markFields, _markMade;
    Field _typing;
    bool _shown;

    public float Width => panel.sizeDelta.x;
    /// <summary>The field being typed in (the owner's Escape should let go of it first).</summary>
    public bool Typing => _typing != null;

    /// <summary>Bare: no panel, frame or button boxes, a monospace font; buttons are command lines ("> PLAY_" when
    /// pointed at). The main menu (the user: "more of a terminal vibe and not be in the box").</summary>
    public readonly bool bare;

    public TerminalMenu(string name, Transform parent, int order, Vector2 size, float dim = 0.55f, bool bare = false)
    {
        this.bare = bare;
        font = TerminalUI.Font(bare ? TerminalUI.MonoFonts : TerminalUI.DefaultFonts);
        canvas = TerminalUI.Canvas(name, parent, order);
        UnityEngine.Object.Destroy(canvas.GetComponent<GraphicRaycaster>()); // hit-tested here
        _fill = TerminalUI.ChamferSprite(frame: false);
        _frame = TerminalUI.ChamferSprite(frame: true);
        if (dim > 0f) TerminalUI.Stretch(TerminalUI.Img("Dim", canvas.transform, Vector2.zero, Vector2.zero, null, new Color(0f, 0.01f, 0.04f, dim)).rectTransform);
        panel = TerminalUI.Img("Panel", canvas.transform, Vector2.zero, size, _fill, bare ? Color.clear : TerminalUI.Panel, true).rectTransform;
        if (!bare) TerminalUI.Stretch(TerminalUI.Img("Frame", panel, Vector2.zero, Vector2.zero, _frame, TerminalUI.Line, true).rectTransform);
        canvas.enabled = false;
    }

    public void Destroy()
    {
        Show(false);
        if (canvas) UnityEngine.Object.Destroy(canvas.gameObject);
        foreach (Sprite s in new[] { _fill, _frame })
            if (s) { UnityEngine.Object.Destroy(s.texture); UnityEngine.Object.Destroy(s); }
    }

    public void Show(bool shown)
    {
        if (shown == _shown) return;
        _shown = shown;
        s_open = Mathf.Max(0, s_open + (shown ? 1 : -1));
        if (canvas) canvas.enabled = shown;
        if (!shown) _typing = null;
    }

    public bool Shown => _shown;

    public void Resize(Vector2 size) => panel.sizeDelta = size;

    /// <summary>What's added from here on is dropped by Clear.</summary>
    public void Mark() { _markButtons = _buttons.Count; _markFields = _fields.Count; _markMade = _made.Count; }

    public void Clear()
    {
        for (int i = _made.Count - 1; i >= _markMade; i--) if (_made[i]) UnityEngine.Object.Destroy(_made[i]);
        _made.RemoveRange(_markMade, _made.Count - _markMade);
        _buttons.RemoveRange(_markButtons, _buttons.Count - _markButtons);
        _fields.RemoveRange(_markFields, _fields.Count - _markFields);
        if (_typing != null && !_fields.Contains(_typing)) _typing = null;
    }

    /// <summary>A button centred at (x, y) from the panel's top left (y down, negative).</summary>
    public Button AddButton(string text, float x, float y, float w, float h, Action click)
    {
        Image fill = TerminalUI.Img(text, panel, Vector2.zero, new Vector2(w, h), _fill, TerminalUI.Line, true);
        Place(fill.rectTransform, x, y);
        _made.Add(fill.gameObject);
        var b = new Button
        {
            fill = fill, click = click, text = text,
            frame = bare ? null : TerminalUI.Img("Frame", fill.rectTransform, Vector2.zero, Vector2.zero, _frame, TerminalUI.Line, true),
            label = TerminalUI.Label("Label", fill.rectTransform, Vector2.zero, new Vector2(w, h), font, bare ? 20 : 15, TerminalUI.Text,
                                     bare ? TextAnchor.MiddleLeft : TextAnchor.MiddleCenter),
        };
        if (b.frame) TerminalUI.Stretch(b.frame.rectTransform);
        b.label.text = bare ? "  " + text : "[ " + text + " ]";
        _buttons.Add(b);
        return b;
    }

    /// <summary>Left-pivoted text, x from the panel's left edge, y down from its top (negative).</summary>
    public Text Label(float x, float y, float w, int size, Color color, TextAnchor anchor = TextAnchor.MiddleLeft)
    {
        Text t = TerminalUI.Label("Text", panel, Vector2.zero, new Vector2(w, size + 10f), font, size, color, anchor);
        t.rectTransform.pivot = new Vector2(0f, 0.5f);
        Place(t.rectTransform, x, y);
        _made.Add(t.gameObject);
        return t;
    }

    /// <summary>An image of any sprite centred at (x, y) (a picker's square, a strip).</summary>
    public Image Picture(float x, float y, Vector2 size, Sprite sprite, Color color)
    {
        Image p = TerminalUI.Img("Picture", panel, Vector2.zero, size, sprite, color);
        Place(p.rectTransform, x, y);
        _made.Add(p.gameObject);
        return p;
    }

    /// <summary>A plain coloured box centred at (x, y) (a swatch).</summary>
    public Image Box(float x, float y, Vector2 size, Color color)
    {
        Image b = TerminalUI.Img("Box", panel, Vector2.zero, size, _fill, color, true);
        Place(b.rectTransform, x, y);
        _made.Add(b.gameObject);
        return b;
    }

    /// <summary>A thin rule across the panel at y.</summary>
    public void Rule(float y, float pad)
    {
        Image r = TerminalUI.Img("Rule", panel, Vector2.zero, new Vector2(Width - pad * 2f, 1f), null, TerminalUI.Alpha(TerminalUI.Line, 0.15f));
        Place(r.rectTransform, Width * 0.5f, y);
        _made.Add(r.gameObject);
    }

    public Field AddField(string prompt, string value, float x, float y, float w, float h, Action<string> submit)
    {
        Image fill = TerminalUI.Img("Field", panel, Vector2.zero, new Vector2(w, h), _fill, TerminalUI.Line, true);
        Place(fill.rectTransform, x, y);
        _made.Add(fill.gameObject);
        var f = new Field
        {
            fill = fill, prompt = prompt, value = value ?? "", submit = submit,
            frame = TerminalUI.Img("Frame", fill.rectTransform, Vector2.zero, Vector2.zero, _frame, TerminalUI.Line, true),
            label = TerminalUI.Label("Label", fill.rectTransform, Vector2.zero, new Vector2(w - 24f, h), font, 15, TerminalUI.Text, TextAnchor.MiddleLeft),
        };
        TerminalUI.Stretch(f.frame.rectTransform);
        _fields.Add(f);
        return f;
    }

    /// <summary>Starts typing in a field (as if clicked).</summary>
    public void Focus(Field f) => _typing = f;

    /// <summary>Per frame while shown: hover, clicks (fired after the loop: an action may rebuild the menu), typing.
    /// True if it used Escape (let go of a field).</summary>
    public bool Tick(float dt)
    {
        Mouse mouse = Mouse.current;
        Vector2 at = mouse != null ? mouse.position.ReadValue() : new Vector2(-1f, -1f);
        bool click = mouse != null && mouse.leftButton.wasPressedThisFrame;
        Button clicked = null;
        foreach (Button b in _buttons)
        {
            bool over = b.interactable && RectTransformUtility.RectangleContainsScreenPoint(b.fill.rectTransform, at, null);
            b.hover = Mathf.MoveTowards(b.hover, over ? 1f : 0f, dt * 10f);
            Color line = b.interactable ? Color.Lerp(TerminalUI.Line, TerminalUI.Live, b.hover) : new Color(0.55f, 0.65f, 0.75f, 0.3f);
            if (bare)
            {
                // A command line: "> NAME_" with a blinking cursor when pointed at, a faint bar under it; greyed when off.
                bool on = b.hover > 0.5f;
                string shown = on ? "> " + b.text + (Mathf.Repeat(Time.unscaledTime, 0.9f) < 0.5f ? "_" : " ") : "  " + b.text;
                if (b.label.text != shown) b.label.text = shown;
                b.fill.color = TerminalUI.Alpha(TerminalUI.Live, 0.1f * b.hover);
                b.label.color = b.interactable ? Color.Lerp(TerminalUI.Text, TerminalUI.Live, b.hover) : TerminalUI.Alpha(TerminalUI.Line, 0.3f);
            }
            else
            {
                b.frame.color = line;
                b.fill.color = TerminalUI.Alpha(line, b.interactable ? 0.06f + 0.16f * b.hover : 0.03f);
                b.label.color = b.interactable ? Color.Lerp(TerminalUI.Text, TerminalUI.Live, b.hover) : line;
            }
            if (over && click) clicked = b;
        }
        Field focus = _typing;
        foreach (Field f in _fields)
        {
            bool over = RectTransformUtility.RectangleContainsScreenPoint(f.fill.rectTransform, at, null);
            if (click) { if (over) focus = f; else if (focus == f) focus = null; }
            bool on = focus == f;
            f.hover = Mathf.MoveTowards(f.hover, on || over ? 1f : 0f, dt * 10f);
            Color line = Color.Lerp(TerminalUI.Line, TerminalUI.Live, f.hover);
            f.frame.color = line;
            f.fill.color = TerminalUI.Alpha(line, 0.06f + 0.1f * f.hover);
            bool caret = on && Mathf.Repeat(Time.unscaledTime, 1f) < 0.55f;
            f.label.text = f.prompt + "  " + f.value + (caret ? "_" : on ? " " : "");
            f.label.color = on ? TerminalUI.Live : TerminalUI.Text;
            f.label.rectTransform.anchoredPosition = new Vector2(8f, 0f);
        }
        _typing = focus;
        bool usedEscape = Type();
        clicked?.click?.Invoke();
        return usedEscape;
    }

    // Typing into the focused field: printable characters this frame, Backspace, Enter submits, Escape lets go.
    bool Type()
    {
        Keyboard k = Keyboard.current;
        if (_typing == null || k == null) return false;
        if (k.escapeKey.wasPressedThisFrame) { _typing = null; return true; }
        if (k.enterKey.wasPressedThisFrame || k.numpadEnterKey.wasPressedThisFrame) { _typing.submit?.Invoke(_typing.value); return false; }
        if (k.backspaceKey.wasPressedThisFrame && _typing.value.Length > 0) _typing.value = _typing.value.Substring(0, _typing.value.Length - 1);
        if (string.IsNullOrEmpty(s_typed)) return false;
        foreach (char c in s_typed)
            if (!char.IsControl(c) && _typing.value.Length < _typing.maxLength) _typing.value += c;
        s_typed = "";
        return false;
    }

    // Characters typed this frame (Keyboard.onTextInput), taken by the focused field.
    static string s_typed = ""; // static-ok: scratch, emptied each frame it's read
    static bool s_listening;    // static-ok: the keyboard keeps the subscription for the app's life

    public static void ListenForText()
    {
        if (s_listening || Keyboard.current == null) return;
        s_listening = true;
        Keyboard.current.onTextInput += c => s_typed += c;
    }

    public static void Place(RectTransform r, float x, float y)
    {
        r.anchorMin = r.anchorMax = new Vector2(0f, 1f);
        r.anchoredPosition = new Vector2(x, y);
    }
}
