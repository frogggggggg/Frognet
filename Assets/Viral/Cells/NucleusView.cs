using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

/// <summary>
/// A cell's nucleus opened up (focus mode, click the nucleus): it swells on screen in place into a disc (double
/// membrane with pores, faint chromatin behind) holding a readout: a bar per store, a circle per organelle slot (filled
/// and pulsing by activity; hollow = free), and the foreign DNA (<see cref="CellInterior.dna"/>) as small helices.
/// Not the head view's bubble on purpose (user: it read as the player's inventory). One FlatMesh (Hidden/GenomeStrand)
/// into a render texture only while open; pooled UI Text over it, rewritten 5x a second. Read only.
/// </summary>
public class NucleusView : MonoBehaviour
{
    const float AnimationTime = 0.45f, TypeSpeed = 90f, Follow = 9f; // follow: how quickly the open disc tracks
    const float Size = 440f, OutlineWidth = 3f; // disc diameter and membrane width, 1080p pixels
    const int Resolution = 768;
    // Layout in disc units (the texture spans -1..1; the membrane sits at Rim).
    const float Rim = 0.95f, BarsTop = 0.43f, BarsBottom = 0.02f, BarHalf = 0.4f, LabelGap = 0.05f;
    const float OrganelleTitle = -0.1f, OrganelleRow = -0.22f, OrganelleSpan = 0.72f;
    const float DnaTitle = -0.42f, DnaTop = -0.5f, DnaBottom = -0.7f, DnaNames = -0.79f, DnaSpan = 0.56f;

    static readonly int ColorId = Shader.PropertyToID("_Color"), SweepFillId = Shader.PropertyToID("_FillColor");
    // Rung colours by base pair (the head view's).
    static readonly Color[] Bases = { new Color(1f, 0.16f, 0.3f), new Color(0.12f, 0.55f, 1f), new Color(0.15f, 1f, 0.35f), new Color(1f, 0.8f, 0.05f) };

    public bool IsOpen => _open;
    public CellInterior Cell => _cell;

    CellInterior _cell;
    Camera _camera;
    bool _open, _placed, _refresh; // refresh: this frame rewrites the text (a few times a second: strings are garbage)
    float _shown, _nextText, _scale = 1f, _radius; // radius: canvas units, half the texture's side
    Vector2 _centre, _goal;
    Canvas _canvas;
    RectTransform _canvasRect;
    RawImage _disc;
    Material _strandMat;
    RenderTexture _texture, _display;
    Mesh _mesh;
    CommandBuffer _commands;
    MaterialPropertyBlock _props;
    Font _font;
    TerminalUI.Typed _kicker, _title;
    readonly List<Text> _labels = new List<Text>();
    readonly List<float> _fills = new List<float>(); // eased store fills
    readonly System.Text.StringBuilder _names = new System.Text.StringBuilder();
    int _label;
    FocusSweep _sweep;

    public static NucleusView Create() => new GameObject("Nucleus View").AddComponent<NucleusView>();

    public void Open(CellInterior cell, Camera cam)
    {
        if (!Build()) return;
        bool fresh = !_open || cell != _cell;
        _cell = cell;
        _camera = cam;
        _open = true;
        _canvas.gameObject.SetActive(true);
        if (!fresh) return;
        _fills.Clear();
        _nextText = 0f;
        _kicker.start = _title.start = Time.unscaledTime + AnimationTime * 0.6f;
    }

    public void Close() => _open = false;

    /// <summary>Whether a screen point is on the open disc (a click there is the view's, not the world's).</summary>
    public bool Covers(Vector2 screen) =>
        _open && _canvas && _shown >= 0.3f && RectTransformUtility.ScreenPointToLocalPointInRectangle(_canvasRect, screen, null, out Vector2 local)
        && Vector2.Distance(local - _canvasRect.rect.min, _centre) <= _radius * Rim;

    void LateUpdate()
    {
        // A script reload dropped the plain parts (titles, label list): built again, still open if it was.
        if (_canvas && _title == null && Build() && _open) _canvas.gameObject.SetActive(true);
        if (!_canvas) return;
        if (_open && !_cell) _open = false;
        float dt = Time.unscaledDeltaTime, now = Time.unscaledTime;
        _shown = Mathf.MoveTowards(_shown, _open ? 1f : 0f, dt / AnimationTime);
        Camera cam = _camera ? _camera : Camera.main;
        if (_shown <= 0f || !_cell || !cam || !CellInteriorView.Instance.Nucleus(_cell, out Vector3 nucleus, out float radius))
        {
            _placed = false;
            if (_canvas.gameObject.activeSelf) _canvas.gameObject.SetActive(false);
            return;
        }

        // The nucleus on screen; the disc swells out of it (overshooting a little), kept on screen, then follows it.
        bool visible = ToCanvas(cam, nucleus, out Vector2 at);
        ToCanvas(cam, nucleus + cam.transform.right * radius, out Vector2 side);
        float nucleusR = Mathf.Max(4f, Vector2.Distance(at, side)), R = Size * 0.5f, u = _shown;
        Rect area = _canvasRect.rect;
        Vector2 fit = new Vector2(Mathf.Clamp(at.x, R + 24f, Mathf.Max(R + 24f, area.width - R - 24f)),
                                  Mathf.Clamp(at.y, R + 24f, Mathf.Max(R + 24f, area.height - R - 24f)));
        if (!_placed) { _goal = fit; _placed = true; }
        _goal = Vector2.Lerp(_goal, fit, 1f - Mathf.Exp(-Follow * dt));
        float x = Mathf.Clamp01(u) - 1f, swell = 1f + x * x * (2.4f * x + 1.4f); // back-out ease
        _centre = Vector2.LerpUnclamped(at, _goal, Smooth(Mathf.Clamp01(u / 0.7f)));
        float discR = Mathf.Max(nucleusR, Mathf.LerpUnclamped(nucleusR, R, swell));
        _radius = discR / Rim;
        _scale = discR / R;
        float open = Mathf.Clamp01((u - 0.55f) / 0.45f);

        _disc.rectTransform.anchoredPosition = _centre;
        _disc.rectTransform.sizeDelta = new Vector2(_radius * 2f, _radius * 2f);
        _disc.color = new Color(1f, 1f, 1f, visible ? 1f : 0f);

        _refresh = open > 0f && now >= _nextText;
        if (_refresh) _nextText = now + 0.2f;
        _label = 0;
        if (Ready()) Draw(open, now, dt);
        for (int i = _label; i < _labels.Count; i++)
            if (_labels[i].gameObject.activeSelf) _labels[i].gameObject.SetActive(false);
        if (_refresh) _title.Set(_cell.DisplayName + "  ·  " + (_cell.Profile ? _cell.Profile.code : "CEL") + "-" + (_cell.Seed & 0xffff).ToString("X4"));
        Place(_kicker, 0.72f, open, now);
        Place(_title, 0.6f, open, now);
    }

    void Place(TerminalUI.Typed row, float y, float open, float now)
    {
        row.text.rectTransform.anchoredPosition = _centre + new Vector2(0f, y * _radius);
        row.text.canvasRenderer.SetAlpha(open);
        row.Tick(now, TypeSpeed);
    }

    // ---------------- drawing ----------------

    void Draw(float open, float now, float dt)
    {
        _commands.Clear();
        _commands.SetRenderTarget(_texture);
        _commands.ClearRenderTarget(false, true, Color.clear);
        _commands.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.Ortho(-1f, 1f, -1f, 1f, -1f, 1f));
        FlatMesh.Clear();
        Membrane(open, now);
        if (open > 0f)
        {
            Stores(open, now, dt);
            Organelles(open, now);
            Dna(open, now);
        }
        if (!_mesh) { _mesh = new Mesh { name = "Nucleus View", hideFlags = HideFlags.DontSave }; _mesh.MarkDynamic(); }
        FlatMesh.Apply(_mesh);
        _props.SetColor(ColorId, new Color(1f, 1f, 1f, 0f));
        _commands.DrawMesh(_mesh, Matrix4x4.identity, _strandMat, 0, 0, _props);
        _commands.Blit(_texture, _display); // resolve the antialiasing
        Graphics.ExecuteCommandBuffer(_commands);
    }

    // The nucleus itself, grown: its tinted body darkening to focus mode's fill as it opens, chromatin threads and a
    // nucleolus fading behind the readout, and its double membrane (outer line solid, inner broken by pores).
    void Membrane(float open, float now)
    {
        Color nucleus = CellInteriorView.NucleusColor;
        Color body = Color.Lerp(new Color(nucleus.r * 0.35f, nucleus.g * 0.35f, nucleus.b * 0.45f, 0.75f), SweepFill(), open);
        FlatMesh.Disc(Vector2.zero, Rim, body, 72);
        Color thread = TerminalUI.Alpha(nucleus, Mathf.Lerp(0.45f, 0.07f, open));
        for (int t = 0; t < 6; t++)
        {
            float y0 = -0.75f + t * 0.3f, phase = t * 1.7f;
            Vector2 prev = default;
            for (int i = 0; i <= 28; i++)
            {
                float x = -0.85f + 1.7f * i / 28f;
                var p = new Vector2(x, y0 + 0.07f * Mathf.Sin(x * 5f + phase + now * 0.35f) + 0.04f * Mathf.Sin(x * 11f - phase));
                if (i > 0 && prev.sqrMagnitude < 0.64f && p.sqrMagnitude < 0.64f) FlatMesh.Quad(prev, p, 0.008f, thread, thread);
                prev = p;
            }
        }
        if (open < 0.96f) FlatMesh.Disc(new Vector2(0.3f, -0.25f), 0.22f, TerminalUI.Alpha(nucleus, 0.25f * (1f - open)), 24);

        float w = OutlineWidth / Mathf.Max(_radius, 1f); // canvas pixels: scales with the disc
        FlatMesh.Ring(Vector2.zero, Rim, w, Tint(nucleus, 1.1f), 96);
        Color inner = TerminalUI.Alpha(nucleus, 0.7f);
        float innerR = Rim - w * 2.5f - 0.012f, spin = now * 0.05f;
        for (int p = 0; p < 18; p++) // 18 pores
            for (int i = 0; i < 6; i++)
            {
                float a0 = (p + 0.18f + 0.64f * i / 6f) / 18f * Mathf.PI * 2f + spin, a1 = (p + 0.18f + 0.64f * (i + 1) / 6f) / 18f * Mathf.PI * 2f + spin;
                FlatMesh.Quad(Polar(a0, innerR), Polar(a1, innerR), w * 0.7f, inner, inner);
            }
    }

    // A bar per store: a faint track, the fill with a pulsing lip; the code on the left, the percent on the right.
    void Stores(float open, float now, float dt)
    {
        List<StoreSlot> store = _cell.store;
        int n = store.Count;
        while (_fills.Count < n) _fills.Add(0f);
        float cap = Mathf.Max(_cell.Capacity, 1e-3f), step = n > 1 ? Mathf.Min(0.12f, (BarsTop - BarsBottom) / (n - 1)) : 0f;
        float half = Mathf.Min(0.035f, step * 0.32f + (n <= 1 ? 0.035f : 0f)), top = (BarsTop + BarsBottom + step * (n - 1)) * 0.5f;
        int fontSize = FontSize(n > 5 ? 10 : 12);
        for (int s = 0; s < n; s++)
        {
            StoreSlot slot = store[s];
            float y = top - s * step, reveal = Smooth(Mathf.Clamp01(open * 1.6f - s * 0.08f)), f = slot.Empty ? 0f : Mathf.Clamp01(slot.amount / cap);
            _fills[s] = Mathf.Lerp(_fills[s], f, 1f - Mathf.Exp(-dt / 0.15f));
            Color c = slot.Empty ? TerminalUI.Line : slot.color, track = TerminalUI.Alpha(c, 0.25f * open);
            FlatMesh.Quad(new Vector2(-BarHalf, y), new Vector2(Mathf.Lerp(-BarHalf, BarHalf, reveal), y), 2f * half, track, track);
            float fill = _fills[s] * reveal, front = Mathf.Lerp(-BarHalf, BarHalf, fill);
            if (!slot.Empty && fill > 0.002f)
            {
                Color body = TerminalUI.Alpha(c, 0.85f * open), lip = TerminalUI.Alpha(Color.Lerp(c, Color.white, 0.5f + 0.3f * Mathf.Sin(now * 6f + s)), open);
                FlatMesh.Quad(new Vector2(-BarHalf, y), new Vector2(front, y), 2f * half, body, body);
                FlatMesh.Quad(new Vector2(front, y - half), new Vector2(front, y + half), 0.01f, lip, lip);
            }
            Label(new Vector2(-BarHalf - LabelGap, y), 1f, fontSize, !_refresh ? null : slot.Empty ? "--" : slot.code, c, open);
            Label(new Vector2(BarHalf + LabelGap, y), 0f, fontSize, !_refresh ? null : slot.Empty ? "" : Mathf.RoundToInt(f * 100f) + "%", c, open);
        }
    }

    // A small circle per slot the limit allows: filled in its organelle's colour (a ring pulsing out while it works),
    // hollow when free. Wraps to another row past 10.
    void Organelles(float open, float now)
    {
        int limit = _cell.Limit;
        Label(new Vector2(0f, OrganelleTitle), 0.5f, FontSize(11), _refresh ? "ORGANELLES " + _cell.OrganelleCount + " / " + limit : null, Dim(TerminalUI.Line), open);
        if (limit <= 0) return;
        int perRow = Mathf.Min(limit, 10), rows = (limit + 9) / 10, j = 0;
        float gap = OrganelleSpan * 2f / perRow, r = Mathf.Min(0.05f, gap * 0.36f);
        foreach (CellInterior.Organelles o in _cell.organelles)
            for (int k = 0; k < o.count && j < limit; k++, j++) Slot(j, o.type ? o.type.color : TerminalUI.Line, o.activity, true);
        for (; j < limit; j++) Slot(j, TerminalUI.Line, 0f, false);

        void Slot(int i, Color c, float activity, bool filled)
        {
            int row = i / perRow, inRow = row < rows - 1 ? perRow : limit - row * perRow;
            var at = new Vector2((i % perRow - (inRow - 1) * 0.5f) * gap, OrganelleRow - row * r * 2.6f);
            float rr = r * Smooth(Mathf.Clamp01(open * 1.8f - i * 0.05f));
            if (rr <= 1e-4f) return;
            if (!filled) { FlatMesh.Ring(at, rr, 0.006f, TerminalUI.Alpha(c, 0.35f * open), 24); return; }
            FlatMesh.Disc(at, rr, TerminalUI.Alpha(c, 0.9f * open), 24);
            FlatMesh.Ring(at, rr, 0.007f, TerminalUI.Alpha(Tint(c, 1.3f), open), 24);
            if (activity <= 0.02f) return;
            float wave = Mathf.Repeat(now * 0.8f + i * 0.37f, 1f);
            FlatMesh.Ring(at, rr * (1.05f + wave * 0.7f), 0.006f, TerminalUI.Alpha(c, activity * (1f - wave) * 0.8f * open), 24);
        }
    }

    // The foreign DNA inside: an upright double helix per strand (rungs by base, backbones in the gene's colour),
    // turning while it works in the cell, dim and still when inert; the codes under them ('*' = inert).
    void Dna(float open, float now)
    {
        List<CellInterior.Strand> dna = _cell.dna;
        int n = dna.Count;
        Label(new Vector2(0f, DnaTitle), 0.5f, FontSize(11), n == 0 ? "NO FOREIGN DNA" : "DNA", Dim(TerminalUI.Line), open);
        if (n == 0) return;
        float gap = n > 1 ? Mathf.Min(0.16f, DnaSpan * 2f / (n - 1)) : 0f;
        const float Amp = 0.035f, Pitch = 0.11f, K = Mathf.PI * 2f / Pitch;
        for (int i = 0; i < n; i++)
        {
            CellInterior.Strand strand = dna[i];
            float x = (i - (n - 1) * 0.5f) * gap, length = DnaTop - Mathf.Lerp(DnaTop, DnaBottom, Smooth(Mathf.Clamp01(open * 1.8f - i * 0.1f)));
            if (length <= 0.005f) continue;
            float phase = i * 1.3f + (strand.took ? now * 2f : 0f), dim = strand.took ? 1f : 0.45f;
            for (int j = 0; (j + 0.5f) * Pitch / 5f <= length; j++)
            {
                float s = (j + 0.5f) * Pitch / 5f, wave = Mathf.Sin(s * K + phase);
                if (Mathf.Abs(wave) < 0.3f) continue;
                uint h = (uint)j * 73856093u ^ (uint)i * 19349663u;
                h ^= h >> 13; h *= 0x5bd1e995; h ^= h >> 15;
                int pair = (int)(h & 3u); // A-T, T-A, G-C, C-G
                Color a = TerminalUI.Alpha(Tint(Bases[pair], dim), open * (strand.took ? 0.9f : 0.6f));
                Color b = TerminalUI.Alpha(Tint(Bases[pair ^ 1], dim), a.a);
                Vector2 at = new Vector2(x, DnaTop - s), off = new Vector2(Amp * wave, 0f);
                FlatMesh.Quad(at + off, at, 0.006f, a, a);
                FlatMesh.Quad(at, at - off, 0.006f, b, b);
            }
            Color line = TerminalUI.Alpha(Tint(strand.color, strand.took ? 1.2f : 0.6f), open);
            for (int side = -1; side <= 1; side += 2)
                for (int k = 1; k <= 20; k++)
                {
                    float s0 = length * (k - 1) / 20f, s1 = length * k / 20f;
                    FlatMesh.Quad(new Vector2(x + side * Amp * Mathf.Sin(s0 * K + phase), DnaTop - s0),
                                  new Vector2(x + side * Amp * Mathf.Sin(s1 * K + phase), DnaTop - s1), 0.01f, line, line);
                }
        }
        if (_refresh)
        {
            _names.Clear();
            for (int i = 0; i < n; i++) _names.Append(i > 0 ? "  " : "").Append(dna[i].code).Append(dna[i].took ? "" : "*");
        }
        Label(new Vector2(0f, DnaNames), 0.5f, FontSize(n > 4 ? 9 : 11), _refresh ? _names.ToString() : null, TerminalUI.Text, open);
    }

    // A label at a disc point, 'pivotX' 0 = starts there, 1 = ends there, 0.5 = centred. 's' null: text kept.
    void Label(Vector2 local, float pivotX, int fontSize, string s, Color color, float open)
    {
        if (_labels.Count <= _label)
        {
            Text t = TerminalUI.Graphic<Text>("Label", _canvasRect, Vector2.zero, new Vector2(80f, 16f));
            BottomLeft(t.rectTransform);
            TerminalUI.Style(t, _font, 12, TerminalUI.Line, TextAnchor.MiddleCenter);
            t.raycastTarget = false;
            _labels.Add(t);
        }
        Text label = _labels[_label++];
        bool on = open > 0.05f;
        if (label.gameObject.activeSelf != on) label.gameObject.SetActive(on);
        if (!on) return;
        if (label.fontSize != fontSize) label.fontSize = fontSize;
        if (s != null && label.text != s) label.text = s;
        label.alignment = pivotX < 0.25f ? TextAnchor.MiddleLeft : pivotX > 0.75f ? TextAnchor.MiddleRight : TextAnchor.MiddleCenter;
        label.color = TerminalUI.Alpha(color, color.a * open);
        RectTransform r = label.rectTransform;
        r.sizeDelta = new Vector2(label.preferredWidth + 4f, fontSize + 6f);
        r.pivot = new Vector2(pivotX, 0.5f);
        r.anchoredPosition = _centre + local * _radius;
    }

    int FontSize(int at1080) => Mathf.Max(6, Mathf.RoundToInt(at1080 * Mathf.Clamp01(_scale)));
    static Color Dim(Color c) => TerminalUI.Alpha(c, 0.65f);
    static Color Tint(Color c, float k) => new Color(c.r * k, c.g * k, c.b * k, c.a);
    static Vector2 Polar(float a, float r) => new Vector2(Mathf.Cos(a) * r, Mathf.Sin(a) * r);
    static float Smooth(float x) => x * x * (3f - 2f * x);

    // Focus mode's fill (the sweep's), so the open nucleus reads as a window into it.
    Color SweepFill()
    {
        if (!_sweep) _sweep = FindAnyObjectByType<FocusSweep>();
        Material m = _sweep ? _sweep.screenInvertMaterial : null;
        Color c = m && m.HasProperty(SweepFillId) ? m.GetColor(SweepFillId) : new Color(0.016f, 0.055f, 0.16f);
        return TerminalUI.Alpha(c, 0.94f);
    }

    // A world point in canvas units from the bottom left; false if behind.
    bool ToCanvas(Camera cam, Vector3 world, out Vector2 at)
    {
        at = _canvasRect.rect.size * 0.5f;
        Vector3 screen = cam.WorldToScreenPoint(world);
        if (screen.z <= 0f || !RectTransformUtility.ScreenPointToLocalPointInRectangle(_canvasRect, screen, null, out Vector2 local)) return false;
        at = local - _canvasRect.rect.min;
        return true;
    }

    // ---------------- building ----------------

    bool Build()
    {
        if (_canvas && _title != null) return Ready();
        if (_canvas) Destroy(_canvas.gameObject); // a script reload dropped the plain parts
        Shader strand = Shader.Find("Hidden/GenomeStrand");
        if (!strand) return false;
        if (_strandMat) Destroy(_strandMat);
        _strandMat = new Material(strand) { hideFlags = HideFlags.DontSave };
        _font = TerminalUI.Font(TerminalUI.DefaultFonts);
        _labels.Clear();
        _canvas = TerminalUI.Canvas("Nucleus View Canvas", transform, 590);
        _canvasRect = (RectTransform)_canvas.transform;
        foreach (GraphicRaycaster r in _canvas.GetComponents<GraphicRaycaster>()) r.enabled = false; // hit-tested by Covers
        _disc = TerminalUI.Graphic<RawImage>("Disc", _canvasRect, Vector2.zero, Vector2.zero);
        BottomLeft(_disc.rectTransform);
        _disc.raycastTarget = false;
        _kicker = Typed(11, Dim(TerminalUI.Line), 0f);
        _kicker.full = "NUCLEUS";
        _title = Typed(14, TerminalUI.Text, 0.1f);
        _canvas.gameObject.SetActive(false);
        return Ready();
    }

    TerminalUI.Typed Typed(int fontSize, Color color, float delay)
    {
        Text t = TerminalUI.Graphic<Text>("Title", _canvasRect, Vector2.zero, new Vector2(Size, fontSize + 8f));
        BottomLeft(t.rectTransform);
        TerminalUI.Style(t, _font, fontSize, color, TextAnchor.MiddleCenter);
        t.raycastTarget = false;
        return new TerminalUI.Typed { text = t, delay = delay, start = Time.unscaledTime };
    }

    // Positioned in canvas units from the bottom left.
    static void BottomLeft(RectTransform r)
    {
        r.anchorMin = r.anchorMax = Vector2.zero;
        r.pivot = new Vector2(0.5f, 0.5f);
    }

    // Everything drawing needs, made or remade (a script reload drops the plain C# parts).
    bool Ready()
    {
        _commands ??= new CommandBuffer { name = "Nucleus View" };
        _props ??= new MaterialPropertyBlock();
        if (!_texture || !_display)
        {
            Release();
            _texture = new RenderTexture(Resolution, Resolution, 0, RenderTextureFormat.ARGB32) { name = "Nucleus View", hideFlags = HideFlags.DontSave, antiAliasing = 4 };
            _texture.Create();
            _display = new RenderTexture(Resolution, Resolution, 0, RenderTextureFormat.ARGB32)
                { name = "Nucleus View Display", hideFlags = HideFlags.DontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            _display.Create();
        }
        if (_disc && _disc.texture != _display) _disc.texture = _display;
        return _strandMat;
    }

    void Release()
    {
        if (_texture) { _texture.Release(); Destroy(_texture); }
        if (_display) { _display.Release(); Destroy(_display); }
    }

    void OnDestroy()
    {
        Release();
        if (_strandMat) Destroy(_strandMat);
        if (_mesh) Destroy(_mesh);
        _commands?.Release();
        _commands = null;
    }
}
