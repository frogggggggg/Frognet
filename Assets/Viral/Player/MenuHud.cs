using System.Text;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// The main menu's edges (the user: "more kind of hacker / informational virus effects on the outer areas"): corner
/// brackets, a header (system / node / run clock), a column of RNA and hex scrolling up the left, a readout of the virus
/// down the right (capsid, genome, replication, host search, immune trace: values drifting, the odd one glitching), and
/// along the bottom a genome ticker and a progress line. All monospace, faint, under the menu (its own canvas, order
/// 940). Made by MainMenu; menu scene only. Cost: a few strings rebuilt ~10 times a second.
/// </summary>
public sealed class MenuHud : MonoBehaviour
{
    const int CodeLines = 26, Order = 940;
    static readonly string Bases = "AUGC";
    static readonly string[] ReadoutNames =
    {
        "CAPSID INTEGRITY", "GENOME LENGTH", "RNA COPIES", "ENVELOPE LIPIDS", "RECEPTOR MATCH", "HOST CELLS FOUND",
        "IMMUNE TRACE", "REPLICATION", "MUTATION RATE", "SIGNAL",
    };

    Canvas _canvas;
    Font _font;
    Text _header, _clock, _code, _readout, _ticker, _progress;
    readonly string[] _codeLines = new string[CodeLines];
    readonly float[] _values = new float[10];
    readonly StringBuilder _sb = new StringBuilder(1024);
    System.Random _rng = new System.Random(1337);
    float _next, _start, _scroll;
    string _genome;

    void Start()
    {
        _start = Time.unscaledTime;
        _font = TerminalUI.Font(TerminalUI.MonoFonts);
        _canvas = TerminalUI.Canvas("Menu HUD Canvas", transform, Order);
        Destroy(_canvas.GetComponent<GraphicRaycaster>());
        Color faint = TerminalUI.Alpha(TerminalUI.Line, 0.55f), dim = TerminalUI.Alpha(TerminalUI.Line, 0.3f);

        // Corner brackets: two short bars per corner, inset.
        foreach (Vector2 corner in new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 1), new Vector2(1, 1) })
        {
            Vector2 inward = new Vector2(corner.x < 0.5f ? 1 : -1, corner.y < 0.5f ? 1 : -1);
            Bracket(corner, inward, new Vector2(70f, 2f));
            Bracket(corner, inward, new Vector2(2f, 70f));
        }

        _header = Text(new Vector2(0, 1), new Vector2(40f, -34f), new Vector2(900f, 20f), 13, faint, TextAnchor.UpperLeft);
        _header.text = "SYS://VIRAL.BIO   v0.1   NODE 7F3A   //   ENVIRONMENT: BLOOD VESSEL, LOOP 24 KM   //   CONNECTION SECURE";
        _clock = Text(new Vector2(1, 1), new Vector2(-40f, -34f), new Vector2(400f, 20f), 13, faint, TextAnchor.UpperRight);
        _code = Text(new Vector2(0, 0.5f), new Vector2(40f, 0f), new Vector2(240f, 560f), 12, dim, TextAnchor.MiddleLeft);
        _readout = Text(new Vector2(1, 0.5f), new Vector2(-40f, 260f), new Vector2(300f, 300f), 13, faint, TextAnchor.UpperRight);
        _ticker = Text(new Vector2(0, 0), new Vector2(40f, 54f), new Vector2(1400f, 20f), 12, dim, TextAnchor.LowerLeft);
        _progress = Text(new Vector2(0, 0), new Vector2(40f, 32f), new Vector2(1400f, 20f), 12, faint, TextAnchor.LowerLeft);

        var g = new StringBuilder(400);
        for (int i = 0; i < 400; i++) g.Append(Bases[_rng.Next(4)]);
        _genome = g.ToString();
        for (int i = 0; i < CodeLines; i++) _codeLines[i] = CodeLine();
        for (int i = 0; i < _values.Length; i++) _values[i] = (float)_rng.NextDouble();
    }

    void OnDestroy() { if (_canvas) Destroy(_canvas.gameObject); }

    void Update()
    {
        if (!_canvas) return;
        _canvas.enabled = MainMenu.IsOpen;
        float now = Time.unscaledTime;
        _scroll += Time.unscaledDeltaTime * 22f; // the genome ticker, characters a second
        if (now < _next) return;
        _next = now + 0.1f;

        float t = now - _start;
        _clock.text = $"T+{(int)(t / 3600):00}:{(int)(t / 60) % 60:00}:{(int)t % 60:00}.{(int)(t * 10) % 10}   SIGNAL {Bar(0.55f + 0.4f * Mathf.PerlinNoise(t * 0.3f, 1f), 6)}";

        // The code column scrolls up a line now and then.
        if (_rng.NextDouble() < 0.35)
        {
            for (int i = 0; i < CodeLines - 1; i++) _codeLines[i] = _codeLines[i + 1];
            _codeLines[CodeLines - 1] = CodeLine();
        }
        _sb.Clear();
        for (int i = 0; i < CodeLines; i++) _sb.Append(_codeLines[i]).Append('\n');
        _code.text = _sb.ToString();

        // The readout: values drifting, now and then one glitches.
        _sb.Clear();
        for (int i = 0; i < ReadoutNames.Length; i++)
        {
            _values[i] = Mathf.Clamp01(_values[i] + ((float)_rng.NextDouble() - 0.5f) * 0.03f);
            bool glitch = _rng.NextDouble() < 0.015;
            _sb.Append(ReadoutNames[i]).Append("  ").Append(glitch ? "#?!%" : Value(i, _values[i])).Append('\n');
        }
        _readout.text = _sb.ToString();

        // The genome ticking past, and a scan crawling along.
        int start = (int)_scroll % (_genome.Length - 120);
        _ticker.text = "5'-" + _genome.Substring(start, 120) + "-3'";
        float scan = Mathf.Repeat(t / 9f, 1f);
        _progress.text = $"SEQUENCING HOST  [{Bar(scan, 48)}]  {scan * 100f:00.0}%";
    }

    string Value(int i, float v) => i switch
    {
        0 => $"{90f + v * 10f:0.0}%",
        1 => $"{9000 + (int)(v * 2000)} nt",
        2 => $"{(int)(v * 4096)}",
        3 => $"{v * 100f:0}%",
        4 => $"{v:0.000}",
        5 => $"{(int)(v * 12)}",
        6 => v > 0.7f ? "HIGH" : v > 0.4f ? "MID" : "LOW",
        7 => $"{v * 2f:0.00}x",
        8 => $"{v * 0.001f:0.00000}",
        _ => Bar(v, 8),
    };

    static string Bar(float f, int width)
    {
        int n = Mathf.Clamp(Mathf.RoundToInt(f * width), 0, width);
        return new string('|', n) + new string('.', width - n);
    }

    string CodeLine()
    {
        var b = new StringBuilder(32);
        b.Append("0x").Append(_rng.Next(0x1000, 0xFFFF).ToString("X4")).Append("  ");
        for (int i = 0; i < 12; i++) b.Append(Bases[_rng.Next(4)]);
        if (_rng.NextDouble() < 0.2) b.Append("  >> ").Append(_rng.NextDouble() < 0.5 ? "ORF" : "TATA");
        return b.ToString();
    }

    Text Text(Vector2 anchor, Vector2 at, Vector2 size, int fontSize, Color color, TextAnchor align)
    {
        Text t = TerminalUI.Label("HUD", _canvas.transform, Vector2.zero, size, _font, fontSize, color, align);
        RectTransform r = t.rectTransform;
        r.anchorMin = r.anchorMax = anchor;
        r.pivot = new Vector2(anchor.x, align == TextAnchor.UpperLeft || align == TextAnchor.UpperRight ? 1f : align == TextAnchor.LowerLeft ? 0f : 0.5f);
        r.anchoredPosition = at;
        t.horizontalOverflow = HorizontalWrapMode.Overflow;
        t.verticalOverflow = VerticalWrapMode.Overflow;
        return t;
    }

    void Bracket(Vector2 corner, Vector2 inward, Vector2 size)
    {
        Image b = TerminalUI.Img("Bracket", _canvas.transform, Vector2.zero, size, null, TerminalUI.Alpha(TerminalUI.Line, 0.6f));
        RectTransform r = b.rectTransform;
        r.anchorMin = r.anchorMax = corner;
        r.pivot = corner;
        r.anchoredPosition = inward * 22f;
    }
}
