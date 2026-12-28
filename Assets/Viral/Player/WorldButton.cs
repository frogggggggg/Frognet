using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using UI = TerminalUI;
using Typed = TerminalUI.Typed;

/// <summary>
/// Hold prompt over a point in the world (above the player): a keycap with the bound key, a ring that fills while it's
/// held, a turning dial, a typed tag ("HOLD // INJECT", then the progress), in the terminal look (TerminalUI). Pops in,
/// grows and shakes near the end, bursts on completion, fades when hidden. A new hold needs a fresh press (a key still
/// down when shown doesn't start one). Completes once per showing; onCompleted fires then. Own screen-space canvas.
/// </summary>
[DefaultExecutionOrder(1300)] // LateUpdate after SimulationTickerLate (1100) and UniversalCamera (1200) so the button follows finalized poses
public class WorldButton : MonoBehaviour
{
    [Tooltip("Old world-space visual: hidden (the button draws its own).")] public GameObject visualRoot;
    [Tooltip("The prompt hangs 2.5 m above this, along its up.")] public Transform followPoint;
    [Tooltip("Empty: Camera.main.")] public Camera targetCamera;
    [Tooltip("Input action to hold; its binding is shown on the keycap. Empty: F.")] public InputActionReference holdAction;
    public UnityEvent onCompleted;

    // Viral.unity's values (were fields).
    const float HoldSeconds = 1f, GrowAtFull = 1.1f, ShakeFrom = 0.7f, ShakePixels = 2.5f, ShakeFrequency = 10f,
        QuadraticFeel = 0.35f, DrainTime = 0.18f, TypeSpeed = 60f, Size = 38f; // Size: keycap, 1080p pixels
    const string Label = "INJECT", HoldingLabel = "DRILLING";
    static readonly Vector3 Offset = new Vector3(0f, 2.5f, 0f); // in followPoint's space

    public float holdSeconds => HoldSeconds; // HoldTickAudio
    public float HoldProgress => Mathf.Clamp01(_holdTime / HoldSeconds);
    public bool IsCompleted => _completed;
    public bool IsHolding => _holding;
    public bool IsVisible => _visible;

    /// <summary>Every enabled button (HoldTickAudio reads them).</summary>
    public static readonly List<WorldButton> All = new List<WorldButton>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => All.Clear();

    float _holdTime, _fill, _drainFrom, _drainAt = -10f, _shownAt = -10f, _doneAt = -10f, _fade, _spin;
    bool _holding, _completed, _visible = true, _armed, _enabledAction;

    Canvas _canvas;
    RectTransform _canvasRect, _root, _cap, _tag;
    CanvasGroup _group;
    Image _ring, _dial, _burst, _capFrame, _tagFrame;
    Text _key;
    Typed _text;
    List<Object> _made = new List<Object>(); // painted sprites + textures; not readonly: kept over a script reload

    void Awake()
    {
        if (visualRoot) visualRoot.SetActive(false);
    }

    // Built up front, hidden: built on first show it was a ~220 ms hitch (OS font list, painted sprites, canvas, JIT).
    void Start()
    {
        if (_canvas) return;
        Build();
        _canvas.enabled = false;
    }

    void OnEnable()
    {
        All.Add(this);
        if (_text == null && _tag) _text = new Typed { text = _tag.GetComponentInChildren<Text>(true) }; // a script reload drops it
        _enabledAction = holdAction && holdAction.action != null && !holdAction.action.enabled;
        if (_enabledAction) holdAction.action.Enable();
    }

    void OnDisable()
    {
        All.Remove(this);
        if (_enabledAction && holdAction && holdAction.action != null) holdAction.action.Disable();
        _enabledAction = _holding = false;
        if (_canvas) _canvas.enabled = false;
    }

    void OnDestroy()
    {
        if (_canvas) Destroy(_canvas.gameObject);
        foreach (Object o in _made) if (o) Destroy(o);
    }

    public void SetVisible(bool visible)
    {
        if (!visible)
        {
            _visible = _holding = false;
            return;
        }
        if (!enabled) enabled = true;
        if (visualRoot && visualRoot.activeSelf) visualRoot.SetActive(false);
        if (!_visible && _fade <= 0f) _shownAt = Time.unscaledTime; // still fading out: carry on from there, no second pop
        _visible = true;
        _holdTime = _fill = 0f;
        _holding = _completed = false;
        _armed = !Pressed(); // the next hold needs a fresh press
        _drainAt = -10f;
    }

    bool Pressed()
    {
        if (CommandLine.Typing) return false;
        if (holdAction && holdAction.action != null) return holdAction.action.IsPressed();
        return CommandLine.Keys is Keyboard k && k[Key.F].isPressed;
    }

    static float Ease(float t) => Mathf.Lerp(t, t * t, QuadraticFeel); // fills slowly at first, then quicker

    void Update()
    {
        if (!_visible) return;
        bool pressed = Pressed();
        if (!pressed) _armed = true;
        if (_completed) return;

        if (pressed && _armed)
        {
            _holding = true;
            _drainAt = -10f;
            _holdTime += Time.unscaledDeltaTime;
            _fill = Ease(HoldProgress);
            if (_holdTime < HoldSeconds) return;
            _holdTime = HoldSeconds;
            _completed = true;
            _holding = false;
            _fill = 1f;
            _doneAt = Time.unscaledTime;
            onCompleted?.Invoke();
            return;
        }
        if (_holding) // let go: the ring drains
        {
            _drainFrom = _fill;
            _drainAt = Time.unscaledTime;
        }
        _holding = false;
        _holdTime = 0f;
        if (_drainAt < 0f) return;
        float t = Mathf.Clamp01((Time.unscaledTime - _drainAt) / DrainTime);
        _fill = Mathf.Lerp(_drainFrom, 0f, 1f - (1f - t) * (1f - t));
    }

    void LateUpdate()
    {
        float now = Time.unscaledTime, dt = Time.unscaledDeltaTime;
        _fade = Mathf.MoveTowards(_fade, _visible ? 1f : 0f, dt / (_visible ? 0.12f : 0.2f));
        if (_fade <= 0f)
        {
            if (_canvas && _canvas.enabled) _canvas.enabled = false;
            return;
        }
        if (!_canvas || _text == null) Build(); // a play-mode script reload drops the plain parts
        Camera cam = targetCamera ? targetCamera : Camera.main;
        if (!cam || !followPoint) { _canvas.enabled = false; return; }

        transform.position = followPoint.position + followPoint.TransformVector(Offset);
        Vector3 screen = cam.WorldToScreenPoint(transform.position);
        Vector2 at = default;
        _canvas.enabled = !MainMenu.IsOpen && screen.z > 0f && RectTransformUtility.ScreenPointToLocalPointInRectangle(_canvasRect, screen, null, out at);
        if (!_canvas.enabled) return;

        // Pop in, grow and shake as it fills, a burst when it completes.
        float p = _fill, pop = BackOut(Mathf.Clamp01((now - _shownAt) / 0.28f));
        float shake = p >= ShakeFrom && _holding ? Ease(Mathf.Clamp01((p - ShakeFrom) / (1f - ShakeFrom))) * ShakePixels : 0f;
        float phase = now * ShakeFrequency * Mathf.PI * 2f;
        _root.anchoredPosition = at + new Vector2(Mathf.Sin(phase), Mathf.Sin(phase * 1.37f + 1.1f)) * shake;
        _root.localScale = Vector3.one * (Mathf.Lerp(0.6f, 1f, pop) * (_visible ? 1f : Mathf.Lerp(0.85f, 1f, _fade)));
        _group.alpha = _fade;
        _cap.localScale = Vector3.one * Mathf.Lerp(1f, GrowAtFull, p);

        Color line = UI.Line, live = UI.Live, lit = Color.Lerp(line, live, p);
        _ring.fillAmount = p;
        _ring.color = lit;
        _capFrame.color = Color.Lerp(UI.Alpha(line, 0.9f), live, p);
        _key.color = Color.Lerp(UI.Text, live, p);
        _spin += dt * Mathf.Lerp(18f, 400f, p * p);
        _dial.rectTransform.localEulerAngles = new Vector3(0f, 0f, -_spin);
        _dial.color = UI.Alpha(lit, Mathf.Lerp(0.3f, 0.8f, p));

        float done = Mathf.Clamp01((now - _doneAt) / 0.4f);
        _burst.enabled = _completed && done < 1f;
        if (_burst.enabled)
        {
            _burst.rectTransform.localScale = Vector3.one * Mathf.Lerp(1f, 2.4f, 1f - (1f - done) * (1f - done));
            _burst.color = UI.Alpha(live, 1f - done);
        }

        // The tag: "HOLD // INJECT", the progress while held, the label lit once done.
        if (_completed) _text.Set(Label, false);
        else if (_holding) _text.Set(HoldingLabel + "  " + Mathf.FloorToInt(HoldProgress * 100f).ToString("00") + "%", false);
        else _text.Set("HOLD  ·  " + Label);
        _text.Tick(now, TypeSpeed);
        bool engaged = _completed || _holding;
        _text.text.color = engaged ? live : UI.Text;
        _tagFrame.color = engaged ? live : UI.Alpha(line, 0.8f);
        _tag.sizeDelta = new Vector2(Mathf.Max(40f, _text.text.preferredWidth + 26f), 24f);
    }

    static float BackOut(float x)
    {
        const float c = 1.7f;
        x -= 1f;
        return 1f + (c + 1f) * x * x * x + c * x * x;
    }

    void Build()
    {
        if (_canvas) Destroy(_canvas.gameObject);
        foreach (Object o in _made) if (o) Destroy(o);
        _made.Clear();

        Font font = UI.Font(UI.DefaultFonts);
        // A root canvas: under this (moving) transform it was dragged along until Unity re-pinned it at canvas rebuild,
        // after LateUpdate, so the screen -> canvas mapping lagged by the player's motion.
        _canvas = UI.Canvas("World Button Canvas", null, 570);
        Destroy(_canvas.GetComponent<GraphicRaycaster>()); // read only
        _canvasRect = (RectTransform)_canvas.transform;
        _root = UI.Rect("Prompt", _canvasRect, Vector2.zero, Vector2.one * Size);
        _group = _root.gameObject.AddComponent<CanvasGroup>();
        _group.blocksRaycasts = _group.interactable = false;

        Sprite ring = Made(UI.RingSprite(7f));
        Vector2 big = Vector2.one * (Size * 1.5f);
        _dial = UI.Img("Dial", _root, Vector2.zero, Vector2.one * (Size * 2f), Made(UI.DialSprite(true)), UI.Line);
        UI.Img("Track", _root, Vector2.zero, big, ring, UI.Alpha(UI.Line, 0.18f));
        _ring = UI.Img("Progress", _root, Vector2.zero, big, ring, UI.Line);
        _ring.type = Image.Type.Filled;
        _ring.fillMethod = Image.FillMethod.Radial360;
        _ring.fillOrigin = (int)Image.Origin360.Top;
        _ring.fillClockwise = true;
        _ring.fillAmount = 0f;
        _burst = UI.Img("Burst", _root, Vector2.zero, big, ring, UI.Live);
        _burst.enabled = false;

        _cap = UI.Rect("Keycap", _root, Vector2.zero, Vector2.one * Size);
        UI.Img("Fill", _cap, Vector2.zero, Vector2.one * Size, Made(UI.DiscSprite(false)), UI.Panel);
        _capFrame = UI.Img("Frame", _cap, Vector2.zero, Vector2.one * Size, Made(UI.DiscSprite(true)), UI.Line);
        _key = UI.Label("Key", _cap, Vector2.zero, Vector2.one * Size, font, Mathf.RoundToInt(Size * 0.5f), UI.Text, TextAnchor.MiddleCenter);
        string bound = holdAction && holdAction.action != null ? holdAction.action.GetBindingDisplayString() : null;
        _key.text = string.IsNullOrEmpty(bound) ? "F" : bound.ToUpperInvariant();

        // The tag: chamfered, to the right of the ring.
        _tag = UI.Rect("Tag", _root, new Vector2(Size * 1.05f, 0f), new Vector2(120f, 24f));
        _tag.pivot = new Vector2(0f, 0.5f);
        UI.Stretch(UI.Img("Fill", _tag, Vector2.zero, Vector2.zero, Made(UI.ChamferSprite(false)), UI.Panel, sliced: true).rectTransform);
        _tagFrame = UI.Img("Frame", _tag, Vector2.zero, Vector2.zero, Made(UI.ChamferSprite(true)), Color.white, sliced: true);
        UI.Stretch(_tagFrame.rectTransform);
        Text t = UI.Label("Label", _tag, Vector2.zero, Vector2.zero, font, 13, UI.Text, TextAnchor.MiddleLeft);
        UI.Stretch(t.rectTransform).offsetMin = new Vector2(13f, 0f);
        _text = new Typed { text = t, start = Time.unscaledTime };
    }

    Sprite Made(Sprite s)
    {
        _made.Add(s.texture);
        _made.Add(s);
        return s;
    }
}
