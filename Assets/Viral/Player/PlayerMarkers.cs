using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// In a session, every other player marked on screen (the user: "a triangle pointing down on other players with their
/// name so we can see each other from far away"): a triangle over its body, its name and distance above it, each player
/// its own colour (hashed from its uid); held to the screen's edge, tip toward it, when it's off screen or behind you.
/// Also draws command-mode pings (double-click in command mode -> visible in and out of command mode, in solo and
/// multiplayer, riding NetIds targets when possible).
/// Terminal look (TerminalUI), its own overlay canvas under the menus (above command mode); hidden by the title menu.
/// Bootstraps itself. Cost: O(players + pings) a frame, pooled markers, minimal allocations.
/// </summary>
public sealed class PlayerMarkers : MonoBehaviour
{
    const float Above = 2.6f, Size = 22f, EdgeMargin = 36f;
    const float PingLifetime = 7.5f, PingFade = 1.2f, PingSize = 24f, PingEdgeMargin = 42f;
    const int MaxPings = 8;

    sealed class PingData
    {
        public long senderUid;
        public long targetUid;
        public Transform localTarget;
        public Vector3 worldPos;
        public Vector3 localOffset;
        public string label;
        public float born;
    }

    static readonly List<PingData> s_pings = new List<PingData>(); // static-ok: cleared in ResetStatics

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => s_pings.Clear();

    /// <summary>Queues or refreshes an active world/target ping on screen.</summary>
    public static void ShowPing(NetPing ping, Transform localTarget = null)
    {
        float now = Time.unscaledTime;
        string lbl = string.IsNullOrEmpty(ping.label) ? "SIGNAL" : ping.label;
        for (int i = s_pings.Count - 1; i >= 0; i--)
        {
            PingData old = s_pings[i];
            if (old.senderUid == ping.senderUid && ((ping.targetUid != 0 && old.targetUid == ping.targetUid) || now - old.born < 0.25f))
                s_pings.RemoveAt(i);
        }
        if (s_pings.Count >= MaxPings) s_pings.RemoveAt(0);
        s_pings.Add(new PingData
        {
            senderUid = ping.senderUid,
            targetUid = ping.targetUid,
            localTarget = localTarget,
            worldPos = ping.position,
            localOffset = ping.localOffset,
            label = lbl,
            born = now,
        });
        if (!FindAnyObjectByType<PlayerMarkers>() && VirusMovement.Local) Bootstrap();
    }

    sealed class Marker
    {
        public RectTransform root;
        public Image fill, frame;
        public Text label;
        public long uid;
        public int metres = -1;
        public string name;
    }

    sealed class PingMarker
    {
        public RectTransform root;
        public Image diamond, pulse, dot;
        public Text label;
        public int metres = -1;
        public string header = "";
    }

    Canvas _canvas;
    RectTransform _canvasRect;
    Font _font;
    Sprite _fill, _frame, _boxBold, _boxThin, _disc;
    Text _connecting;
    readonly List<Marker> _markers = new List<Marker>();
    readonly List<PingMarker> _pingMarkers = new List<PingMarker>();
    readonly List<(long uid, string name, Transform body)> _bodies = new List<(long, string, Transform)>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (!FindAnyObjectByType<PlayerMarkers>() && VirusMovement.Local) new GameObject("Player Markers").AddComponent<PlayerMarkers>();
    }

    void OnDestroy()
    {
        if (_canvas) Destroy(_canvas.gameObject);
        foreach (Sprite s in new[] { _fill, _frame, _boxBold, _boxThin, _disc }) if (s) { Destroy(s.texture); Destroy(s); }
    }

    void LateUpdate()
    {
        float now = Time.unscaledTime;
        for (int i = s_pings.Count - 1; i >= 0; i--)
            if (now - s_pings[i].born >= PingLifetime) s_pings.RemoveAt(i);

        bool show = NetSession.Active && !MainMenu.IsOpen;
        bool waiting = NetSession.WaitingForWorld && !MainMenu.IsOpen && !PauseMenu.IsOpen;
        bool hasPings = !MainMenu.IsOpen && s_pings.Count > 0;
        if (show) RemotePlayers.Bodies(_bodies); else _bodies.Clear();
        if (_bodies.Count == 0 && !waiting && !hasPings) { if (_canvas) _canvas.enabled = false; return; }
        if (!_canvas) Build();
        if (_connecting)
        {
            _connecting.enabled = waiting;
            if (waiting) _connecting.text = "// CONNECTING TO HOST...   [ESC: CANCEL]";
        }
        Camera cam = Camera.main;
        if (!cam && (_bodies.Count > 0 || hasPings))
        {
            for (int i = 0; i < _markers.Count; i++) _markers[i].root.gameObject.SetActive(false);
            for (int i = 0; i < _pingMarkers.Count; i++) _pingMarkers[i].root.gameObject.SetActive(false);
            _canvas.enabled = waiting;
            return;
        }
        _canvas.enabled = true;
        Vector2 half = _canvasRect.rect.size * 0.5f;

        while (_markers.Count < _bodies.Count) _markers.Add(NewMarker());
        for (int i = 0; i < _markers.Count; i++)
        {
            Marker m = _markers[i];
            if (i >= _bodies.Count) { m.root.gameObject.SetActive(false); continue; }
            (long uid, string name, Transform body) = _bodies[i];
            m.root.gameObject.SetActive(true);
            if (m.uid != uid || m.name != name) { m.uid = uid; m.name = name; m.metres = -1; Tint(m, uid); }

            Vector3 world = body.position + body.up * Above;
            Vector3 screen = cam.WorldToScreenPoint(world);
            bool behind = screen.z < 0f;
            RectTransformUtility.ScreenPointToLocalPointInRectangle(_canvasRect, screen, null, out Vector2 at);
            if (behind) at = -at; // mirrored through the middle: it's that way
            Vector2 limit = half - Vector2.one * EdgeMargin;
            bool off = behind || Mathf.Abs(at.x) > limit.x || Mathf.Abs(at.y) > limit.y;
            if (off)
            {
                // Out along the direction from the middle until it meets the edge; the tip points at the player.
                Vector2 dir = at.sqrMagnitude > 1e-4f ? at.normalized : Vector2.down;
                float k = Mathf.Min(limit.x / Mathf.Max(Mathf.Abs(dir.x), 1e-4f), limit.y / Mathf.Max(Mathf.Abs(dir.y), 1e-4f));
                at = dir * k;
                m.fill.rectTransform.localEulerAngles = new Vector3(0f, 0f, Mathf.Atan2(dir.y, dir.x) * Mathf.Rad2Deg + 90f);
            }
            else m.fill.rectTransform.localEulerAngles = Vector3.zero;
            m.root.anchoredPosition = at;

            int metres = Mathf.RoundToInt(Vector3.Distance(cam.transform.position, body.position));
            if (metres != m.metres) { m.metres = metres; m.label.text = $"{m.name.ToUpperInvariant()}\n<size=10>{metres} M</size>"; }
            // Far ones a little smaller and fainter, never gone.
            float near = Mathf.InverseLerp(400f, 20f, metres);
            m.root.localScale = Vector3.one * Mathf.Lerp(0.75f, 1f, near);
            m.label.enabled = true;
        }

        UpdatePings(cam, half, now, hasPings);
    }

    void UpdatePings(Camera cam, Vector2 half, float now, bool hasPings)
    {
        int count = hasPings ? s_pings.Count : 0;
        while (_pingMarkers.Count < count) _pingMarkers.Add(NewPingMarker());
        for (int i = 0; i < _pingMarkers.Count; i++)
        {
            PingMarker pm = _pingMarkers[i];
            if (i >= count) { pm.root.gameObject.SetActive(false); continue; }
            PingData p = s_pings[i];
            Transform t = p.localTarget ? p.localTarget : p.targetUid != 0 ? NetIds.Find(p.targetUid) : null;
            if (t && t.gameObject.activeInHierarchy) p.worldPos = t.TransformPoint(p.localOffset);

            pm.root.gameObject.SetActive(true);
            float age = now - p.born;
            float alpha = Mathf.Clamp01((PingLifetime - age) / PingFade) * Mathf.Clamp01(age / 0.1f);
            Color baseCol = NetSession.Active && p.senderUid != 0 ? PlayerColor(p.senderUid) : TerminalUI.Live;
            Color bright = Color.Lerp(baseCol, Color.white, 0.45f);

            Vector3 screen = cam.WorldToScreenPoint(p.worldPos);
            bool behind = screen.z < 0f;
            RectTransformUtility.ScreenPointToLocalPointInRectangle(_canvasRect, screen, null, out Vector2 at);
            if (behind) at = -at;
            Vector2 limit = half - Vector2.one * PingEdgeMargin;
            bool off = behind || Mathf.Abs(at.x) > limit.x || Mathf.Abs(at.y) > limit.y;
            if (off)
            {
                Vector2 dir = at.sqrMagnitude > 1e-4f ? at.normalized : Vector2.down;
                float k = Mathf.Min(limit.x / Mathf.Max(Mathf.Abs(dir.x), 1e-4f), limit.y / Mathf.Max(Mathf.Abs(dir.y), 1e-4f));
                at = dir * k;
            }
            pm.root.anchoredPosition = at;

            // Pop in smoothly, pulse outward repeatedly for legibility.
            float pop = Mathf.Clamp01(age / 0.16f);
            float popScale = 1.35f - 0.35f * (1f - (1f - pop) * (1f - pop));
            pm.root.localScale = Vector3.one * popScale;

            float pulsePhase = Mathf.Repeat(age / 1.4f, 1f);
            float ringScale = Mathf.Lerp(1f, 2.35f, pulsePhase);
            pm.pulse.rectTransform.localScale = Vector3.one * ringScale;
            pm.pulse.color = TerminalUI.Alpha(bright, (1f - pulsePhase) * 0.75f * alpha);
            pm.diamond.color = TerminalUI.Alpha(baseCol, 0.95f * alpha);
            pm.dot.color = TerminalUI.Alpha(bright, alpha);
            pm.label.color = TerminalUI.Alpha(bright, alpha);

            string head = NetSession.Active
                ? RemotePlayers.NameOf(p.senderUid).ToUpperInvariant() + " // " + p.label
                : p.label;
            int metres = Mathf.RoundToInt(Vector3.Distance(cam.transform.position, p.worldPos));
            if (metres != pm.metres || head != pm.header)
            {
                pm.metres = metres;
                pm.header = head;
                pm.label.text = $"{head}\n<size=10>{metres} M</size>";
            }
        }
    }

    void Build()
    {
        _font = TerminalUI.Font(TerminalUI.DefaultFonts);
        _canvas = TerminalUI.Canvas("Player Markers Canvas", transform, 800); // under the menus (900+), above CommandMode (570)
        Destroy(_canvas.GetComponent<GraphicRaycaster>());
        _canvasRect = (RectTransform)_canvas.transform;
        _fill = TerminalUI.TriangleSprite(frame: false);
        _frame = TerminalUI.TriangleSprite(frame: true);
        _boxBold = TerminalUI.BoxSprite(2.2f);
        _boxThin = TerminalUI.BoxSprite(1.4f);
        _disc = TerminalUI.DiscSprite(frame: false);
        _connecting = TerminalUI.Label("Connecting", _canvasRect, new Vector2(0f, -140f), new Vector2(640f, 36f),
            TerminalUI.Font(TerminalUI.MonoFonts), 15, TerminalUI.Line, TextAnchor.MiddleCenter);
        _connecting.enabled = false;
    }

    Marker NewMarker()
    {
        var m = new Marker { root = TerminalUI.Rect("Marker", _canvas.transform, Vector2.zero, Vector2.one * Size) };
        m.fill = TerminalUI.Img("Triangle", m.root, Vector2.zero, Vector2.one * Size, _fill, Color.white);
        m.frame = TerminalUI.Img("Outline", m.fill.rectTransform, Vector2.zero, Vector2.zero, _frame, Color.white);
        TerminalUI.Stretch(m.frame.rectTransform);
        m.label = TerminalUI.Label("Name", m.root, new Vector2(0f, Size * 0.5f + 16f), new Vector2(220f, 34f), _font, 13, TerminalUI.Text, TextAnchor.LowerCenter);
        m.label.supportRichText = true;
        return m;
    }

    PingMarker NewPingMarker()
    {
        var pm = new PingMarker { root = TerminalUI.Rect("Ping", _canvas.transform, Vector2.zero, Vector2.one * PingSize) };
        pm.pulse = TerminalUI.Img("Pulse", pm.root, Vector2.zero, Vector2.one * PingSize, _boxThin, Color.white, sliced: true);
        pm.pulse.rectTransform.localEulerAngles = new Vector3(0f, 0f, 45f);
        pm.diamond = TerminalUI.Img("Diamond", pm.root, Vector2.zero, Vector2.one * PingSize, _boxBold, Color.white, sliced: true);
        pm.diamond.rectTransform.localEulerAngles = new Vector3(0f, 0f, 45f);
        pm.dot = TerminalUI.Img("Dot", pm.root, Vector2.zero, new Vector2(7f, 7f), _disc, Color.white);
        pm.label = TerminalUI.Label("Label", pm.root, new Vector2(0f, PingSize * 0.72f + 12f), new Vector2(260f, 34f), _font, 13, TerminalUI.Text, TextAnchor.LowerCenter);
        pm.label.supportRichText = true;
        return pm;
    }

    static Color PlayerColor(long uid)
    {
        float hue = (uint)(uid * 2654435761L) / (float)uint.MaxValue;
        return Color.HSVToRGB(hue, 0.45f, 1f);
    }

    // Each player its own colour, the same on every machine (from its uid), light like the terminal's palette.
    static void Tint(Marker m, long uid)
    {
        Color c = PlayerColor(uid);
        m.fill.color = TerminalUI.Alpha(c, 0.85f);
        m.frame.color = TerminalUI.Alpha(Color.Lerp(c, Color.white, 0.6f), 1f);
        m.label.color = Color.Lerp(c, Color.white, 0.5f);
    }
}
