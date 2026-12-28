using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UI;
using UI = TerminalUI;
using Typed = TerminalUI.Typed;

/// <summary>
/// Radial menu for one rope, opened on a rope base in focus mode (VirusMovement), in the terminal look (TerminalUI): a
/// turning dial on the base, leaders out to scanlined panels, typed text. Straighten toggle, Length field, Cauterize
/// (a rod only; locks the other two). Built at first use; talks to the rope only by handle. A new entry = one
/// <see cref="Panel"/> call (side, title) + a button or field on it + its line in <see cref="Refresh"/>.
/// </summary>
public class RopeRadialMenu : MonoBehaviour
{
    public bool IsOpen => _open;
    public int Handle { get; private set; } = -1;

    const float AnimationTime = 0.18f, TypeSpeed = 90f, PanelWidth = 184f, PanelHeight = 56f; // s, chars / s, px

    VirusRope _rope;
    Camera _camera;
    bool _open;
    float _shown, _openedAt; // _shown: 0 closed .. 1 open

    Canvas _canvas;
    RectTransform _canvasRect, _root, _dialOuter, _dialInner;
    CanvasGroup _group;
    Font _font;
    Sprite _fill, _frame, _outerRing, _innerRing;
    Texture2D _scan;
    readonly List<RawImage> _scanlines = new List<RawImage>();
    struct Callout { public RectTransform panel; public Vector2 from, to; public CanvasGroup group; }
    readonly List<Callout> _callouts = new List<Callout>();
    readonly List<Typed> _typed = new List<Typed>(); // types itself in on open and whenever its content changes

    Image _straightFrame, _sealFrame;
    Typed _straightState, _readout, _lengthReadout, _sealState;
    InputField _length;
    Button _straightButton, _sealButton;

    public static RopeRadialMenu Create() => new GameObject("Rope Menu").AddComponent<RopeRadialMenu>();

    public void Open(VirusRope rope, int handle, Camera cam)
    {
        Build();
        bool fresh = !_open || handle != Handle || rope != _rope;
        _rope = rope;
        _camera = cam;
        Handle = handle;
        _open = true;
        _canvas.gameObject.SetActive(true);
        if (fresh)
        {
            _openedAt = Time.unscaledTime;
            foreach (Typed t in _typed) t.start = _openedAt;
        }
        Refresh(force: true);
    }

    public void Close()
    {
        _open = false;
        if (_length && _length.isFocused) _length.DeactivateInputField();
    }

    void LateUpdate()
    {
        if (_canvas && _readout == null) // a play-mode script reload dropped the plain parts: build again on open
        {
            Destroy(_canvas.gameObject);
            OnDestroy();
            _canvas = null;
            _open = false;
            _shown = 0f;
        }
        if (!_canvas) return;
        if (_open && (!_rope || !_rope.IsBase(Handle))) Close(); // cut, reeled in or pulled up

        _shown = Mathf.MoveTowards(_shown, _open ? 1f : 0f, Time.unscaledDeltaTime / AnimationTime);
        if (_shown <= 0f && !_open)
        {
            if (_canvas.gameObject.activeSelf) _canvas.gameObject.SetActive(false);
            return;
        }

        // Follow the base. Behind the camera: hidden, not clickable.
        Camera cam = _camera ? _camera : Camera.main;
        Vector3 screen = cam && _rope ? cam.WorldToScreenPoint(_rope.BasePoint(Handle)) : Vector3.zero;
        bool visible = screen.z > 0f;
        if (visible && RectTransformUtility.ScreenPointToLocalPointInRectangle(_canvasRect, screen, null, out Vector2 local))
            _root.anchoredPosition = local;

        float now = Time.unscaledTime, e = 1f - (1f - _shown) * (1f - _shown); // ease out
        float flicker = _open && now - _openedAt < 0.22f ? (Mathf.PerlinNoise(now * 60f, 0.5f) > 0.35f ? 1f : 0.35f) : 1f;
        _group.alpha = visible ? e * flicker : 0f;
        _group.interactable = _group.blocksRaycasts = visible && _open;

        // Dial settles in from larger and keeps turning; panels slide out along their leaders one after another;
        // scanlines crawl.
        _dialOuter.localScale = Vector3.one * Mathf.Lerp(1.6f, 1f, e);
        _dialOuter.localRotation = Quaternion.Euler(0f, 0f, now * -25f);
        _dialInner.localRotation = Quaternion.Euler(0f, 0f, now * 40f);
        for (int i = 0; i < _callouts.Count; i++)
        {
            Callout c = _callouts[i];
            float k = Mathf.Clamp01(e * 1.25f - i * 0.25f);
            k = 1f - (1f - k) * (1f - k);
            c.panel.anchoredPosition = Vector2.Lerp(c.from, c.to, k);
            c.group.alpha = k;
        }
        foreach (RawImage s in _scanlines)
        {
            Rect uv = s.uvRect;
            uv.y = -now * 0.6f;
            s.uvRect = uv;
        }

        Refresh(force: false);
        foreach (Typed t in _typed) t.Tick(now, TypeSpeed);
    }

    void Refresh(bool force)
    {
        if (!_rope) return;
        bool straight = _rope.IsStraight(Handle);
        float sealing = _rope.CauterizeProgress(Handle); // -1 none, 0..1 pumping, 1 sealed
        bool locked = sealing >= 0f, done = sealing >= 1f, can = _rope.CanCauterize(Handle);
        _straightState.Set(straight ? "[#] RIGID" : "[ ] SLACK");
        _straightState.text.color = straight ? UI.Live : UI.Text;
        _straightFrame.color = straight ? UI.Live : UI.Line;
        _straightButton.interactable = _length.interactable = !locked;

        // Cauterize: needs a rod; then a blood bar climbing to sealed.
        if (done) _sealState.Set("[#] SEALED");
        else if (locked)
        {
            int bars = Mathf.RoundToInt(sealing * 8f);
            _sealState.Set("[" + new string('|', bars) + new string('.', 8 - bars) + "] " +
                           Mathf.RoundToInt(sealing * 100f).ToString("00") + "%", retype: false);
        }
        else _sealState.Set(can ? "[>] PUMP" : "[-] NEED RIGID");
        _sealState.text.color = done ? UI.Live : locked ? UI.Blood : can ? UI.Text : UI.Alpha(UI.Text, 0.35f);
        _sealFrame.color = done ? UI.Live : locked ? UI.Blood : can ? UI.Line : UI.Alpha(UI.Line, 0.35f);
        _sealButton.interactable = can;

        string length = _rope.LengthOf(Handle).ToString("0.0", CultureInfo.InvariantCulture);
        _readout.Set("STRAND " + (Handle >> 1).ToString("X2") + ((Handle & 1) == 1 ? ".B" : ".A"));
        _lengthReadout.Set(length + " M");
        if (force || !_length.isFocused) _length.text = length;
    }

    void OnLengthEntered(string value)
    {
        if (_rope && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float meters) && meters > 0f)
            _rope.SetLength(Handle, meters);
        Refresh(force: true);
    }

    // ---------------- building ----------------

    void Build()
    {
        if (_canvas) return;
        _font = UI.Font(UI.DefaultFonts);
        _fill = UI.ChamferSprite(frame: false);
        _frame = UI.ChamferSprite(frame: true);
        _outerRing = UI.DialSprite(outer: true);
        _innerRing = UI.DialSprite(outer: false);
        _scan = UI.ScanTexture();
        _canvas = UI.Canvas("Rope Menu Canvas", transform, 600);
        _canvasRect = (RectTransform)_canvas.transform;
        _root = UI.Rect("Menu", _canvasRect, Vector2.zero, Vector2.zero);
        _group = _root.gameObject.AddComponent<CanvasGroup>();

        // Dial on the base: segmented outer ring, gapped inner ring, a diamond at the centre; readouts under it.
        _dialOuter = Deco("Dial", _root, Vector2.zero, 78f, UI.Line, _outerRing);
        _dialInner = Deco("Dial Inner", _root, Vector2.zero, 46f, UI.Alpha(UI.Line, 0.7f), _innerRing);
        Deco("Pip", _root, Vector2.zero, 6f, UI.Line).localRotation = Quaternion.Euler(0f, 0f, 45f);
        _readout = Label(_root, new Vector2(0f, -54f), 12, UI.Alpha(UI.Line, 0.8f), TextAnchor.MiddleCenter, 0.05f);
        _lengthReadout = Label(_root, new Vector2(0f, -70f), 12, UI.Alpha(UI.Line, 0.5f), TextAnchor.MiddleCenter, 0.1f);

        RectTransform straight = Panel(-1f, "STRAIGHTEN", 0.12f, out _straightFrame);
        _straightButton = ButtonOn(straight, () => { if (_rope) _rope.ToggleStraight(Handle); });
        _straightState = Label(straight, new Vector2(14f, -9f), 18, UI.Text, TextAnchor.MiddleLeft, 0.2f);

        RectTransform lengthPanel = Panel(1f, "LENGTH", 0.2f, out _);
        Label(lengthPanel, new Vector2(14f, -9f), 18, UI.Line, TextAnchor.MiddleLeft, 0.28f).full = ">";
        Image field = UI.Graphic<Image>("Field", lengthPanel, Vector2.zero, new Vector2(100f, 24f));
        RectTransform fieldRect = field.rectTransform;
        fieldRect.pivot = new Vector2(0f, 0.5f);
        fieldRect.anchorMin = fieldRect.anchorMax = new Vector2(0f, 0.5f);
        fieldRect.anchoredPosition = new Vector2(30f, -9f);
        field.color = UI.Alpha(UI.Line, 0.08f);
        _length = field.gameObject.AddComponent<InputField>();
        _length.targetGraphic = field;
        _length.colors = UI.Tints();
        _length.contentType = InputField.ContentType.DecimalNumber;
        _length.characterLimit = 7;
        _length.textComponent = UI.Label("Value", fieldRect, Vector2.zero, new Vector2(92f, 24f), _font, 18, UI.Text, TextAnchor.MiddleLeft);
        _length.textComponent.supportRichText = false;
        _length.caretColor = UI.Live;
        _length.customCaretColor = true;
        _length.caretWidth = 4;
        _length.selectionColor = UI.Alpha(UI.Live, 0.35f);
        _length.onEndEdit.AddListener(OnLengthEntered);
        Label(lengthPanel, new Vector2(-14f, -9f), 14, UI.Line, TextAnchor.MiddleRight, 0.3f).full = "M";

        RectTransform seal = Panel(0f, "CAUTERIZE", 0.28f, out _sealFrame);
        _sealButton = ButtonOn(seal, () => { if (_rope) _rope.Cauterize(Handle); });
        _sealState = Label(seal, new Vector2(14f, -9f), 18, UI.Text, TextAnchor.MiddleLeft, 0.36f);

        _canvas.gameObject.SetActive(false);
    }

    static Button ButtonOn(RectTransform panelRect, UnityEngine.Events.UnityAction onClick)
    {
        var button = panelRect.gameObject.AddComponent<Button>();
        button.targetGraphic = panelRect.GetComponent<Image>();
        button.colors = UI.Tints();
        button.onClick.AddListener(onClick);
        return button;
    }

    // A callout on one side (-1 left, +1 right): a leader from the dial up and out to an elbow, then level to a chamfered
    // panel (scanlined fill, frame, title). 0: straight down past the readouts, the panel hanging below.
    RectTransform Panel(float side, string title, float delay, out Image frame)
    {
        Vector2 dir = new Vector2(side * 0.866f, 0.5f);
        Vector2 start = dir * 42f, elbow = dir * 92f, end = elbow + new Vector2(side * 36f, 0f);
        if (side == 0f) { start = new Vector2(0f, -80f); elbow = new Vector2(0f, -92f); end = new Vector2(0f, -104f); }

        var group = UI.Rect("Callout", _root, Vector2.zero, Vector2.zero).gameObject.AddComponent<CanvasGroup>();
        RectTransform holder = (RectTransform)group.transform;
        foreach ((Vector2 a, Vector2 b) in new[] { (start, elbow), (elbow, end) })
            UI.Bar(UI.Img("Leader", holder, Vector2.zero, Vector2.zero, null, Color.white), a, b, 1.5f, UI.Alpha(UI.Line, 0.7f));
        Deco("Node", holder, elbow, 5f, UI.Line);
        Deco("Node", holder, end, 5f, UI.Line);

        Vector2 size = new Vector2(PanelWidth, PanelHeight);
        Image fill = UI.Img("Panel", holder, end, size, _fill, UI.Panel, sliced: true);
        fill.raycastTarget = true; // the panel is the button
        RectTransform rect = fill.rectTransform;
        rect.pivot = side == 0f ? new Vector2(0.5f, 1f) : new Vector2(side < 0f ? 1f : 0f, 0.5f);

        RawImage scan = UI.Graphic<RawImage>("Scan", rect, Vector2.zero, new Vector2(PanelWidth - UI.Chamfer * 2f, PanelHeight - 4f));
        scan.texture = _scan;
        scan.uvRect = new Rect(0f, 0f, 1f, (PanelHeight - 4f) / 3f);
        scan.raycastTarget = false;
        _scanlines.Add(scan);

        frame = UI.Img("Frame", rect, Vector2.zero, size, _frame, UI.Line, sliced: true);
        Label(rect, new Vector2(14f, 12f), 11, UI.Alpha(UI.Line, 0.65f), TextAnchor.MiddleLeft, delay).full = title;
        _callouts.Add(new Callout { panel = rect, from = elbow, to = end, group = group });
        return rect;
    }

    // A square, non-clickable image (a node, the pip, a dial ring).
    static RectTransform Deco(string name, RectTransform parent, Vector2 at, float size, Color color, Sprite sprite = null) =>
        UI.Img(name, parent, at, new Vector2(size, size), sprite, color).rectTransform;

    // In a panel: stretched across it, inset by |at.x| each side, at.y up from its middle. On the root: a fixed-width
    // line centred at at.y.
    Typed Label(RectTransform parent, Vector2 at, int size, Color color, TextAnchor anchor, float delay)
    {
        Text t = UI.Label("Label", parent, Vector2.zero, Vector2.zero, _font, size, color, anchor);
        RectTransform r = t.rectTransform;
        if (parent == _root) r.sizeDelta = new Vector2(220f, size + 8f);
        else
        {
            r.anchorMin = new Vector2(0f, 0.5f);
            r.anchorMax = new Vector2(1f, 0.5f);
            r.sizeDelta = new Vector2(-Mathf.Abs(at.x) * 2f, size + 8f);
        }
        r.anchoredPosition = new Vector2(0f, at.y);
        var typed = new Typed { text = t, delay = delay, start = Time.unscaledTime };
        _typed.Add(typed);
        return typed;
    }

    void OnDestroy()
    {
        foreach (Sprite s in new[] { _fill, _frame, _outerRing, _innerRing })
            if (s) { Destroy(s.texture); Destroy(s); }
        if (_scan) Destroy(_scan);
    }
}
