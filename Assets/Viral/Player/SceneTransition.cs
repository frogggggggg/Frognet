using System;
using System.Collections;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

/// <summary>
/// Full-screen terminal shutter for Play / Host / Join / Return-to-menu transitions: closes smoothly before
/// SceneManager.LoadSceneAsync so clicks never freeze, yields while Steam lobbies handshake or the host's world seed
/// arrives, steps budgeted world priming + far-field / synth / post warmups across frames, then opens cleanly.
/// Lives on DontDestroyOnLoad (not PlayObjects) so GameScene.ResetAll() can cross a load while the shutter stays closed.
/// </summary>
[DefaultExecutionOrder(2000)]
public sealed class SceneTransition : MonoBehaviour
{
    const float CloseSeconds = 0.18f, OpenSeconds = 0.28f, FastSeconds = 0.02f, TypeSpeed = 80f;
    static readonly Color ShutterBg = new Color(0.11f, 0.05f, 0.09f, 1f);
    static readonly Color DimBg = new Color(0.05f, 0.02f, 0.04f, 0.72f);

    static SceneTransition s_instance; // static-ok: persistent DontDestroyOnLoad overlay across GameScene swaps

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        if (!s_instance) s_instance = null;
    }

    public static bool Active => s_instance && s_instance._busy;

    Canvas _canvas;
    CanvasGroup _group;
    RectTransform _top, _bot, _card, _barFill;
    Image _dim;
    RawImage _scan;
    Texture2D _scanTex;
    Text _headlineText, _detailText, _cancelHint;
    TerminalUI.Typed _headline, _detail;
    Font _font;

    bool _busy;
    float _cover, _progress = -1f, _barWidth = 420f;
    Coroutine _job;
    Action _onCancel;
    bool _allowCancel;

    static SceneTransition Ensure()
    {
        if (s_instance) return s_instance;
        var go = new GameObject("Scene Transition");
        DontDestroyOnLoad(go);
        s_instance = go.AddComponent<SceneTransition>();
        s_instance.Build();
        return s_instance;
    }

    static bool Fast => GameScene.IsAutomatedLaunch;

    void Build()
    {
        if (_canvas) return;
        _font = TerminalUI.Font(TerminalUI.MonoFonts);
        _canvas = TerminalUI.Canvas("Scene Transition Canvas", transform, 1900);
        _group = _canvas.gameObject.AddComponent<CanvasGroup>();
        _group.blocksRaycasts = false;
        _group.interactable = false;

        _dim = TerminalUI.Img("Dim", _canvas.transform, Vector2.zero, Vector2.zero, null, DimBg);
        TerminalUI.Stretch(_dim.rectTransform);
        _dim.raycastTarget = true;

        _top = MakeShutter("Top Shutter", true);
        _bot = MakeShutter("Bottom Shutter", false);

        _scanTex = TerminalUI.ScanTexture();
        _scan = TerminalUI.Graphic<RawImage>("Scanlines", _canvas.transform, Vector2.zero, Vector2.zero);
        TerminalUI.Stretch(_scan.rectTransform);
        _scan.texture = _scanTex;
        _scan.uvRect = new Rect(0f, 0f, 1f, 360f);
        _scan.color = new Color(1f, 1f, 1f, 0.35f);
        _scan.raycastTarget = false;

        _card = TerminalUI.Rect("Status Card", _canvas.transform, Vector2.zero, new Vector2(520f, 148f));
        Image bg = _card.gameObject.AddComponent<Image>();
        bg.color = TerminalUI.Panel;
        bg.raycastTarget = false;
        MakeRule(_card, new Vector2(0f, 74f), new Vector2(520f, 2f), TerminalUI.Live);
        MakeRule(_card, new Vector2(0f, -74f), new Vector2(520f, 2f), TerminalUI.Alpha(TerminalUI.Line, 0.55f));

        Text sys = TerminalUI.Label("Sys", _card, new Vector2(0f, 48f), new Vector2(460f, 18f), _font, 12,
                                    TerminalUI.Alpha(TerminalUI.Live, 0.85f), TextAnchor.MiddleLeft);
        sys.text = "SYS://VIRAL.LINK";

        _headlineText = TerminalUI.Label("Headline", _card, new Vector2(0f, 16f), new Vector2(460f, 34f), _font, 24,
                                         TerminalUI.Line, TextAnchor.MiddleLeft);
        _headline = new TerminalUI.Typed { text = _headlineText };

        _detailText = TerminalUI.Label("Detail", _card, new Vector2(0f, -14f), new Vector2(460f, 20f), _font, 13,
                                       TerminalUI.Text, TextAnchor.MiddleLeft);
        _detail = new TerminalUI.Typed { text = _detailText };

        RectTransform barBg = TerminalUI.Rect("Progress Bg", _card, new Vector2(0f, -40f), new Vector2(_barWidth, 6f));
        Image bgImg = barBg.gameObject.AddComponent<Image>();
        bgImg.color = TerminalUI.Alpha(TerminalUI.Line, 0.16f);
        bgImg.raycastTarget = false;

        _barFill = TerminalUI.Rect("Progress Fill", barBg, Vector2.zero, new Vector2(0f, 6f));
        _barFill.anchorMin = new Vector2(0f, 0f);
        _barFill.anchorMax = new Vector2(0f, 1f);
        _barFill.pivot = new Vector2(0f, 0.5f);
        _barFill.anchoredPosition = Vector2.zero;
        Image fillImg = _barFill.gameObject.AddComponent<Image>();
        fillImg.color = TerminalUI.Live;
        fillImg.raycastTarget = false;

        _cancelHint = TerminalUI.Label("Cancel", _card, new Vector2(0f, -58f), new Vector2(460f, 16f), _font, 11,
                                           TerminalUI.Alpha(TerminalUI.Line, 0.7f), TextAnchor.MiddleRight);
        _cancelHint.text = "";

        ApplyCover(0f);
        _canvas.enabled = false;
    }

    RectTransform MakeShutter(string name, bool top)
    {
        RectTransform r = TerminalUI.Img(name, _canvas.transform, Vector2.zero, Vector2.zero, null, ShutterBg).rectTransform;
        r.anchorMin = new Vector2(0f, top ? 0.5f : 0f);
        r.anchorMax = new Vector2(1f, top ? 1f : 0.5f);
        r.offsetMin = r.offsetMax = Vector2.zero;
        r.GetComponent<Image>().raycastTarget = true;
        RectTransform rule = MakeRule(r, Vector2.zero, Vector2.zero, TerminalUI.Live);
        rule.anchorMin = new Vector2(0f, top ? 0f : 1f);
        rule.anchorMax = new Vector2(1f, top ? 0f : 1f);
        rule.pivot = new Vector2(0.5f, top ? 0f : 1f);
        rule.anchoredPosition = Vector2.zero;
        rule.sizeDelta = new Vector2(0f, 2f);
        return r;
    }

    static RectTransform MakeRule(Transform parent, Vector2 at, Vector2 size, Color color)
    {
        Image img = TerminalUI.Img("Rule", parent, at, size, null, color);
        return img.rectTransform;
    }

    void OnDestroy()
    {
        if (s_instance == this) s_instance = null;
        if (_scanTex) Destroy(_scanTex);
        _scanTex = null;
    }

    /// <summary>Closes the terminal shutter, executes 'routine', then opens the shutter cleanly.</summary>
    public static void Run(string headline, Func<IEnumerator> routine, bool allowCancel = false, Action onCancel = null)
    {
        SceneTransition t = Ensure();
        t.StartJob(t.RunRoutine(headline, routine, allowCancel, onCancel), headline, "", allowCancel, onCancel);
    }

    /// <summary>Closes and holds the terminal shutter (e.g. while Steam lobby join is handshaking) until dismissed or replaced by Run().</summary>
    public static void ShowHold(string headline, string detail = "", bool allowCancel = false, Action onCancel = null)
    {
        SceneTransition t = Ensure();
        t.StartJob(t.HoldRoutine(), headline, detail, allowCancel, onCancel);
    }

    public static void SetStatus(string detail, float progress = -1f)
    {
        if (!s_instance) return;
        s_instance._detail?.Set(detail ?? "", retype: false);
        s_instance._progress = progress;
    }

    public static void Dismiss(float openSeconds = -1f)
    {
        if (!s_instance || !s_instance._busy) return;
        s_instance.StartJob(s_instance.DismissRoutine(openSeconds > 0f ? openSeconds : OpenSeconds),
                            s_instance._headline?.full ?? "", s_instance._detail?.full ?? "", false, null);
    }

    void StartJob(IEnumerator body, string headline, string detail, bool allowCancel, Action onCancel)
    {
        if (_job != null) StopCoroutine(_job);
        _busy = true;
        _allowCancel = allowCancel;
        _onCancel = onCancel;
        _canvas.enabled = true;
        _group.blocksRaycasts = true;
        _headline.Set(headline ?? "");
        _detail.Set(detail ?? "", retype: false);
        _progress = -1f;
        _cancelHint.text = allowCancel ? "[ESC] CANCEL" : "";
        _job = StartCoroutine(body);
    }

    IEnumerator HoldRoutine()
    {
        yield return CloseShutter();
        while (_busy)
        {
            TickVisuals();
            if (_allowCancel && PressedEscape()) { _onCancel?.Invoke(); yield break; }
            yield return null;
        }
    }

    IEnumerator RunRoutine(string headline, Func<IEnumerator> routine, bool allowCancel, Action onCancel)
    {
        _headline.Set(headline ?? "");
        _allowCancel = allowCancel;
        _onCancel = onCancel;
        _cancelHint.text = allowCancel ? "[ESC] CANCEL" : "";

        yield return CloseShutter();
        if (routine != null) yield return StartCoroutine(routine());
        yield return null; // let one settled frame render before opening the shutter
        yield return OpenShutter(Fast ? FastSeconds : OpenSeconds);
        Finish();
    }

    IEnumerator DismissRoutine(float openSeconds)
    {
        yield return OpenShutter(Fast ? FastSeconds : openSeconds);
        Finish();
    }

    IEnumerator CloseShutter()
    {
        float dur = Fast ? FastSeconds : CloseSeconds;
        while (_cover < 1f)
        {
            _cover = Mathf.MoveTowards(_cover, 1f, Time.unscaledDeltaTime / Mathf.Max(0.005f, dur));
            ApplyCover(_cover);
            TickVisuals();
            if (_allowCancel && PressedEscape()) { _onCancel?.Invoke(); yield break; }
            yield return null;
        }
        ApplyCover(1f);
    }

    IEnumerator OpenShutter(float seconds)
    {
        float dur = Mathf.Max(0.005f, seconds);
        while (_cover > 0f)
        {
            _cover = Mathf.MoveTowards(_cover, 0f, Time.unscaledDeltaTime / dur);
            ApplyCover(_cover);
            TickVisuals();
            yield return null;
        }
        ApplyCover(0f);
    }

    void Finish()
    {
        _busy = false;
        _allowCancel = false;
        _onCancel = null;
        _job = null;
        if (_group) _group.blocksRaycasts = false;
        if (_canvas) _canvas.enabled = false;
    }

    void LateUpdate()
    {
        if (!_busy || !_canvas || !_canvas.enabled) return;
        TickVisuals();
        if (_allowCancel && PressedEscape())
        {
            Action cancel = _onCancel;
            _allowCancel = false;
            _onCancel = null;
            cancel?.Invoke();
        }
    }

    static bool PressedEscape() => Keyboard.current != null && Keyboard.current.escapeKey.wasPressedThisFrame;

    void TickVisuals()
    {
        float now = Time.unscaledTime;
        _headline?.Tick(now, TypeSpeed);
        _detail?.Tick(now, TypeSpeed);

        if (_barFill)
        {
            if (_progress >= 0f)
            {
                _barFill.anchoredPosition = Vector2.zero;
                _barFill.sizeDelta = new Vector2(_barWidth * Mathf.Clamp01(_progress), 6f);
            }
            else
            {
                float scanWidth = _barWidth * 0.28f;
                float u = Mathf.PingPong(now * 1.35f, 1f);
                _barFill.anchoredPosition = new Vector2((_barWidth - scanWidth) * u, 0f);
                _barFill.sizeDelta = new Vector2(scanWidth, 6f);
            }
        }
    }

    void ApplyCover(float linear)
    {
        float e = linear * linear * (3f - 2f * linear);
        float halfH = 560f;
        float slide = (1f - e) * halfH;
        if (_top) _top.anchoredPosition = new Vector2(0f, slide);
        if (_bot) _bot.anchoredPosition = new Vector2(0f, -slide);
        if (_dim) _dim.color = TerminalUI.Alpha(DimBg, DimBg.a * e);
        if (_scan) _scan.color = new Color(1f, 1f, 1f, 0.35f * e);
        if (_card)
        {
            _card.localScale = Vector3.one * Mathf.Lerp(0.94f, 1f, e);
            _card.gameObject.SetActive(e > 0.2f);
        }
    }

    /// <summary>Runs inside SceneTransition.Run after loading Viral.unity to finish network handshake, world priming & shader/synth warmups cleanly behind the shutter.</summary>
    public static IEnumerator WarmGameScene(bool joining)
    {
        if (joining)
        {
            while (Lobbies.Busy || NetSession.WaitingForWorld)
            {
                string st = !string.IsNullOrEmpty(Lobbies.Status) ? Lobbies.Status : "CONNECTING & SYNCING VESSEL...";
                SetStatus(st);
                yield return null;
            }
        }

        WorldStreamer streamer = WorldStreamer.Instance;
        if (streamer && streamer.Priming)
        {
            int initial = Mathf.Max(1, streamer.PendingCount);
            while (streamer && streamer.Priming)
            {
                streamer.StepPrime(4f);
                float p = 1f - Mathf.Clamp01(streamer.PendingCount / (float)initial);
                SetStatus("GENERATING VESSEL...", p * 0.65f);
                yield return null;
            }
        }

        ImmuneSystem.NotifyWorldPrimed();

        while (!FarField.StepWarmup(3.5f))
        {
            SetStatus("WARMING OPTICS...", 0.78f);
            yield return null;
        }

        while (!Synth.StepWarmup(3f))
        {
            SetStatus("TUNING SYNTH...", 0.90f);
            yield return null;
        }

        SetStatus("READY", 1f);
        UniversalCamera.PrewarmPost();
    }
}
