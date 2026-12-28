using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

/// <summary>The focus-mode terminal look every screen shares: palette, generated sprites, OS terminal font, uGUI builders,
/// text that types itself in. Sprites / textures made here are DontSave; whoever asks for one destroys it.</summary>
public static class TerminalUI
{
    // Navy panels, cyan lines, acid green = engaged (matches the focus sweep).
    // Bio-organic (the user: the old cyan / lime terminal "looked AI generated" and fought the warm wet world): a
    // translucent plum membrane, cream rims and text, warm peach for engaged, lilac for targets. Like the white cells
    // and platelets, it reads clearly against the red.
    public static readonly Color Panel = new Color(0.17f, 0.05f, 0.11f, 0.74f);
    public static readonly Color Line = new Color(1f, 0.87f, 0.82f, 1f);
    public static readonly Color Live = new Color(1f, 0.74f, 0.52f, 1f);
    public static readonly Color Text = new Color(1f, 0.95f, 0.91f, 1f);
    public static readonly Color Blood = new Color(1f, 0.36f, 0.38f, 1f);
    public static readonly Color Target = new Color(0.8f, 0.68f, 1f, 1f); // command mode: hover / selection boxes
    public static readonly Color Task = new Color(1f, 0.74f, 0.3f, 1f);    // command mode: target groups (tasks)

    public const float Chamfer = 9f;

    // Rounded and friendly first (a terminal font read as a hacker overlay); the first one installed is used.
    public static readonly string[] DefaultFonts = { "Nunito", "Quicksand", "Arial Rounded MT Bold", "Segoe UI Semibold", "Segoe UI", "Helvetica Neue", "Arial" };
    /// <summary>A real terminal's (the main menu: the user wanted "more of a terminal vibe").</summary>
    public static readonly string[] MonoFonts = { "Cascadia Mono", "Consolas", "Lucida Console", "Courier New" };

    /// <summary>Text that types itself in after its delay, and again whenever its content changes.</summary>
    public class Typed
    {
        public UnityEngine.UI.Text text;
        public string full = "";
        public float start, delay;

        // retype off: a ticking readout, swapped in place once typed.
        public void Set(string value, bool retype = true)
        {
            if (full == value) return;
            full = value;
            if (retype) start = Time.unscaledTime - delay; // without waiting on the open delay again
        }

        public void Tick(float now, float speed)
        {
            int n = Mathf.Clamp(Mathf.FloorToInt((now - start - delay) * speed), 0, full.Length);
            string shown = n >= full.Length ? full : full.IndexOf('<') < 0 ? full.Substring(0, n) + "_" : Partial(full, n);
            if (text.text != shown) text.text = shown;
        }

        // The first 'n' visible characters of rich text: tags copied whole (never typed out letter by letter), the ones
        // still open closed after the cursor.
        static string Partial(string full, int n)
        {
            var sb = new System.Text.StringBuilder(full.Length + 16);
            var open = new List<string>(2);
            int seen = 0;
            for (int i = 0; i < full.Length && seen < n; i++)
            {
                int close = full[i] == '<' ? full.IndexOf('>', i) : -1;
                if (close < 0) { sb.Append(full[i]); seen++; continue; }
                string tag = full.Substring(i + 1, close - i - 1);
                if (tag.StartsWith("/")) { if (open.Count > 0) open.RemoveAt(open.Count - 1); }
                else { int end = tag.IndexOf('='); open.Add(end < 0 ? tag : tag.Substring(0, end)); }
                sb.Append(full, i, close - i + 1);
                i = close;
            }
            sb.Append('_');
            for (int k = open.Count - 1; k >= 0; k--) sb.Append("</").Append(open[k]).Append('>');
            return sb.ToString();
        }
    }

    // The OS font list is slow to read (a hitch on each screen's first build): read once at load, each font made once.
    static string[] s_installed; // static-ok: OS font list reused across scene swaps
    static readonly Dictionary<string, Font> s_fonts = new Dictionary<string, Font>(); // static-ok: dynamic Fonts reused across scene swaps

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Prewarm() => Font(DefaultFonts);

    public static Font Font(string[] names)
    {
        s_installed ??= UnityEngine.Font.GetOSInstalledFontNames();
        foreach (string name in names)
        {
            if (System.Array.IndexOf(s_installed, name) < 0) continue;
            if (!s_fonts.TryGetValue(name, out Font font) || !font) s_fonts[name] = font = UnityEngine.Font.CreateDynamicFontFromOSFont(name, 32);
            return font;
        }
        return Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
    }

    /// <summary>A screen-space overlay canvas scaled against 1080p.</summary>
    public static Canvas Canvas(string name, Transform parent, int order)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        var canvas = go.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = order;
        var scaler = go.AddComponent<TerminalScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;
        go.AddComponent<GraphicRaycaster>();
        return canvas;
    }

    public static RectTransform Rect(string name, Transform parent, Vector2 at, Vector2 size)
    {
        var rect = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>();
        rect.SetParent(parent, false);
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
        rect.anchoredPosition = at;
        rect.sizeDelta = size;
        return rect;
    }

    public static T Graphic<T>(string name, Transform parent, Vector2 at, Vector2 size) where T : Graphic =>
        Rect(name, parent, at, size).gameObject.AddComponent<T>();

    public static void Style(UnityEngine.UI.Text t, Font font, int size, Color color, TextAnchor anchor)
    {
        t.font = font;
        t.fontSize = size;
        t.color = color;
        t.alignment = anchor;
        t.horizontalOverflow = HorizontalWrapMode.Overflow;
        t.raycastTarget = false;
        t.text = "";
    }

    /// <summary>Text made and styled in one go.</summary>
    public static UnityEngine.UI.Text Label(string name, Transform parent, Vector2 at, Vector2 size, Font font, int fontSize,
                                            Color color, TextAnchor anchor)
    {
        var t = Graphic<UnityEngine.UI.Text>(name, parent, at, size);
        Style(t, font, fontSize, color, anchor);
        return t;
    }

    /// <summary>An image that never takes clicks (sliced: 9-sliced).</summary>
    public static Image Img(string name, Transform parent, Vector2 at, Vector2 size, Sprite sprite, Color color, bool sliced = false)
    {
        var i = Graphic<Image>(name, parent, at, size);
        i.sprite = sprite;
        if (sliced) i.type = Image.Type.Sliced;
        i.color = color;
        i.raycastTarget = false;
        return i;
    }

    /// <summary>Fills its parent.</summary>
    public static RectTransform Stretch(RectTransform r)
    {
        r.anchorMin = Vector2.zero;
        r.anchorMax = Vector2.one;
        r.offsetMin = r.offsetMax = Vector2.zero;
        return r;
    }

    /// <summary>Lays an image as a bar from a to b (its parent's units).</summary>
    public static void Bar(Image img, Vector2 a, Vector2 b, float width, Color color)
    {
        RectTransform r = img.rectTransform;
        Vector2 d = b - a;
        r.anchoredPosition = (a + b) * 0.5f;
        r.sizeDelta = new Vector2(d.magnitude, width);
        r.localRotation = Quaternion.Euler(0f, 0f, Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg);
        img.color = color;
    }

    public static Color Alpha(Color c, float a) => new Color(c.r, c.g, c.b, a);

    public static ColorBlock Tints()
    {
        ColorBlock c = ColorBlock.defaultColorBlock;
        c.normalColor = c.selectedColor = Color.white;
        c.highlightedColor = new Color(1.6f, 1.9f, 2f, 1f);
        c.pressedColor = new Color(0.7f, 0.9f, 1f, 1f);
        c.colorMultiplier = 2f;
        c.fadeDuration = 0.05f;
        return c;
    }

    // ---------------- generated art (white, alpha from a shape) ----------------

    /// <summary>A white texture whose alpha is 'alpha'(x, y) in texels, anti-aliased by 4x4 supersampling.</summary>
    public static Texture2D Paint(int size, System.Func<float, float, float> alpha)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
        var pixels = new Color32[size * size];
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            float a = 0f;
            for (int s = 0; s < 16; s++) a += alpha(x + (s % 4 + 0.5f) / 4f, y + (s / 4 + 0.5f) / 4f);
            pixels[y * size + x] = new Color32(255, 255, 255, (byte)(Mathf.Clamp01(a / 16f) * 255f));
        }
        tex.SetPixels32(pixels);
        tex.Apply();
        return tex;
    }

    static Sprite Whole(Texture2D tex) => Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), 100f);

    static Sprite Sliced(Texture2D tex, float border) => Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f),
                                                                       100f, 0, SpriteMeshType.FullRect, Vector4.one * border);

    // Alpha from the distance to the middle (texels).
    static Texture2D PaintRound(int size, System.Func<float, float> alpha)
    {
        float c = size * 0.5f;
        return Paint(size, (x, y) => alpha(Mathf.Sqrt((x - c) * (x - c) + (y - c) * (y - c))));
    }

    /// <summary>A soft rounded panel (a membrane, not a cut-corner terminal box), anti-aliased, 9-sliced (frame: just
    /// its rim). The name is kept: every screen builds its panels from it.</summary>
    public static Sprite ChamferSprite(bool frame)
    {
        const int S = 32;
        const float R = Chamfer;
        return Sliced(Paint(S, (x, y) =>
        {
            float px = x + 0.5f, py = y + 0.5f;
            float qx = Mathf.Max(Mathf.Max(R - px, px - (S - R)), 0f), qy = Mathf.Max(Mathf.Max(R - py, py - (S - R)), 0f);
            float inside = qx > 0f && qy > 0f ? R - Mathf.Sqrt(qx * qx + qy * qy) : Mathf.Min(Mathf.Min(px, S - px), Mathf.Min(py, S - py));
            float a = Mathf.Clamp01(inside);                                  // soft outer edge
            return frame ? a * Mathf.Clamp01(2.2f - inside) : a;             // rim ~1.5 px
        }), Chamfer + 2f);
    }

    /// <summary>Outer: 12 segments plus a tick every 10 degrees inside them. Inner: a thin ring with 4 gaps.</summary>
    public static Sprite DialSprite(bool outer)
    {
        const int S = 128;
        const float c = S * 0.5f;
        return Whole(Paint(S, (x, y) =>
        {
            float dx = x - c, dy = y - c, r = Mathf.Sqrt(dx * dx + dy * dy);
            float angle = Mathf.Atan2(dy, dx) * Mathf.Rad2Deg + 180f;
            if (!outer) return Mathf.Abs(r - (c - 3f)) < 1.2f && Mathf.Repeat(angle + 20f, 90f) > 40f ? 1f : 0f;
            bool segment = r > c - 5f && r < c - 1f && Mathf.Repeat(angle, 30f) < 24f;
            float tickArc = Mathf.Abs(Mathf.Repeat(angle + 5f, 10f) - 5f) * Mathf.Deg2Rad * r;
            return segment || r > c - 13f && r < c - 8f && tickArc < 0.8f ? 1f : 0f;
        }));
    }

    /// <summary>A filled disc (frame: just its rim).</summary>
    public static Sprite DiscSprite(bool frame) => Whole(PaintRound(128, r => r < 63f && (!frame || r > 61.5f) ? 1f : 0f));

    /// <summary>A ring 'width' texels thick (of 128 across): hold-progress rings (Image.Type.Filled, Radial360).</summary>
    public static Sprite RingSprite(float width) => Whole(PaintRound(128, r => r < 63f && r > 63f - width ? 1f : 0f));

    /// <summary>A filled keycap: a soft rounded rectangle that 9-slices to any width (ControlsHint's keys).</summary>
    /// <summary>A triangle pointing down (frame: its outline only), anti-aliased: player markers.</summary>
    public static Sprite TriangleSprite(bool frame)
    {
        const int S = 64;
        return Whole(Paint(S, (x, y) =>
        {
            // Inside the triangle (0,S)-(S,S)-(S/2,0) (y up: the tip at the bottom), distance to its nearest edge.
            float u = x / S, v = y / S;
            float left = (v - 2f * (0.5f - u)) / 2.236f * S, right = (v - 2f * (u - 0.5f)) / 2.236f * S, top = (1f - v) * S - 1.5f;
            float d = Mathf.Min(left, Mathf.Min(right, top));
            return frame ? (d > 0f && d < 4f ? 1f : 0f) : (d > 0f ? 1f : 0f);
        }));
    }

    public static Sprite KeySprite() => Sliced(PaintRound(32, r => r < 15f ? 1f : 0f), 15f);

    /// <summary>Input prompt outline: a circle that 9-slices into a pill for wide keys (SPACE, ESC).</summary>
    public static Sprite PillSprite() => Sliced(PaintRound(32, r => r < 15f && r > 13.4f ? 1f : 0f), 15f);

    /// <summary>A mouse, outlined, with one button filled: 0 left, 1 right, 2 the wheel, -1 none (move it).</summary>
    public static Sprite MouseSprite(int button)
    {
        const float width = 1.6f, left = 8f, right = 24f, bottom = 3f, top = 29f, round = 8f, split = 18f, mid = 16f;
        return Whole(Paint(32, (x, y) =>
        {
            float qx = Mathf.Max(Mathf.Max(left + round - x, x - (right - round)), 0f);
            float qy = Mathf.Max(Mathf.Max(bottom + round - y, y - (top - round)), 0f);
            float inside = round - Mathf.Sqrt(qx * qx + qy * qy); // in a rounded rectangle (negative outside)
            inside = Mathf.Min(Mathf.Min(inside, Mathf.Min(x - left, right - x)), Mathf.Min(y - bottom, top - y));
            if (inside < 0f) return 0f;
            bool upper = y > split;
            bool on = inside < width || upper && (y < split + width || Mathf.Abs(x - mid) < width * 0.5f) // outline, button edges
                      || button == 0 && upper && x < mid || button == 1 && upper && x > mid
                      || button == 2 && Mathf.Abs(x - mid) < 1.8f && y > split + 2f && y < top - 4f;
            return on ? 1f : 0f;
        }));
    }

    /// <summary>A plain box outline 'width' pixels thick, 9-sliced so any size keeps the same line.</summary>
    public static Sprite BoxSprite(float width) =>
        Sliced(Paint(16, (x, y) => Mathf.Min(Mathf.Min(x, 16 - x), Mathf.Min(y, 16 - y)) < width ? 1f : 0f), Mathf.Ceil(width) + 1f);

    /// <summary>One dark row in three, tiled vertically.</summary>
    public static Texture2D ScanTexture()
    {
        var tex = new Texture2D(1, 3, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Point, hideFlags = HideFlags.DontSave };
        tex.SetPixels32(new[] { new Color32(0, 0, 0, 70), new Color32(0, 0, 0, 0), new Color32(0, 0, 0, 0) });
        tex.Apply();
        return tex;
    }
}

/// <summary>
/// CanvasScaler leaves point-anchored Text meshes at the scaleFactor they were built at (a small window maximized kept
/// 4 px glyphs upscaled into a blur), and Text built while its Canvas was disabled cached no Canvas (1x). Re-dirty
/// every Text under this Canvas whenever its live scaleFactor changes or it turns back on.
/// </summary>
public sealed class TerminalScaler : CanvasScaler
{
    static readonly List<UnityEngine.UI.Text> s_texts = new List<UnityEngine.UI.Text>(); // static-ok: scratch, cleared after use
    [System.NonSerialized] Canvas _canvas;
    [System.NonSerialized] float _scale = -1f;

    protected override void OnEnable()
    {
        _canvas = GetComponent<Canvas>();
        base.OnEnable();
        _scale = -1f; // force one pass on the first preWillRenderCanvases after children are built
    }

    protected override void Handle()
    {
        base.Handle();
        if (!_canvas) _canvas = GetComponent<Canvas>();
        if (!_canvas || !_canvas.isActiveAndEnabled) { _scale = -1f; return; }
        float s = _canvas.scaleFactor;
        if (Mathf.Abs(s - _scale) < 1e-4f) return;
        _scale = s;
        _canvas.GetComponentsInChildren(true, s_texts);
        foreach (UnityEngine.UI.Text t in s_texts)
        {
            if (!t) continue;
            t.cachedTextGenerator.Invalidate();
            t.cachedTextGeneratorForLayout.Invalidate();
            t.SetAllDirty();
        }
        s_texts.Clear();
    }
}
