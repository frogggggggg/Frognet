using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;
using Typed = TerminalUI.Typed;
using Kind = VirusInventory.Kind;
using Mount = VirusInventory.Mount;
using static FlatMesh;

/// <summary>
/// The head at a glance, top-left: a small plain version of the head view's sphere. Dark disc, cyan rim, the same
/// mounts in the same order (DNA as short ladders in the gene's colour, the loaded one lit; stores as bars filling from
/// the rim, flashing as they fill; empty ones a dash), beside it the loaded strand and the key that opens the full view.
/// Folds away while the head view is open; never takes a click. One FlatMesh (Hidden/GenomeStrand) drawn into a 256px
/// MSAA texture by a command buffer while shown. VirusMovement creates and binds it.
/// </summary>
[DefaultExecutionOrder(100)] // after GenomeView this frame
public class InventoryView : MonoBehaviour
{
    // 1080p pixels: circle diameter, distance from the top-left corner; typing speed; texture size.
    const float Size = 150f, Margin = 24f, TypeSpeed = 110f;
    const int Resolution = 256;
    const float Rim = 0.86f, Length = 0.5f; // where the mounts start and how far in they reach (radii)

    GenomeView _view;
    VirusInventory _inventory;
    Genome _genome;
    float _shown;
    bool _wasShown;

    // Per mount: the bar's shown fill and when it last grew (its flash); angles ease to their places.
    class Look { public float angle = float.NaN, fill, last, flashAt = -10f; }
    readonly Dictionary<Mount, Look> _looks = new Dictionary<Mount, Look>();

    Canvas _canvas;
    RectTransform _root;
    CanvasGroup _group;
    RawImage _image;
    Typed _title, _loaded, _hint; // not kept by a script reload: the canvas is rebuilt
    Material _material;
    Mesh _mesh;
    RenderTexture _texture, _display;
    [System.NonSerialized] CommandBuffer _commands;
    [System.NonSerialized] MaterialPropertyBlock _props;

    public static InventoryView Create() => new GameObject("Inventory View").AddComponent<InventoryView>();

    /// <summary>Shows 'inventory' and 'genome' in the corner, folded away while 'view' (the full head) is open.</summary>
    public void Bind(GenomeView view, VirusInventory inventory, Genome genome)
    {
        _view = view;
        _inventory = inventory;
        _genome = genome;
    }

    void LateUpdate()
    {
        if (_canvas && _title == null) { Destroy(_canvas.gameObject); _canvas = null; } // after a script reload
        if (!_inventory || !_genome)
        {
            if (_canvas) _canvas.enabled = false;
            return;
        }
        if (!_canvas && !Build()) return;
        float now = Time.unscaledTime, dt = Time.unscaledDeltaTime;

        // Folds away (shrinking into its corner) as the head view opens, back when it closes.
        bool want = !(_view && (_view.IsOpen || _view.Shown > 0.5f)) && !CommandMode.Active && !MainMenu.IsOpen;
        _shown = Mathf.MoveTowards(_shown, want ? 1f : 0f, dt / 0.25f);
        if (want && !_wasShown) _title.start = _loaded.start = _hint.start = now;
        _wasShown = want;
        _canvas.enabled = _shown > 0f;
        if (_shown <= 0f) return;
        float k = _shown * _shown * (3f - 2f * _shown);
        _group.alpha = k;
        _root.localScale = Vector3.one * Mathf.Lerp(0.6f, 1f, k);

        Genome.Gene gene = _genome.SelectedGene;
        _loaded.Set(gene != null ? gene.code + " LOADED" : "NO STRAND");
        _loaded.text.color = gene != null ? gene.color : Dim(0.6f);
        _title.Tick(now, TypeSpeed);
        _loaded.Tick(now, TypeSpeed);
        _hint.Tick(now, TypeSpeed);
        // Redrawn every frame only while folding; otherwise 15 times a second (store levels, easing mounts): rebuilding
        // the mesh and its texture every frame was 0.18 ms of a ~2 ms frame for a widget that rarely changes.
        if (k < 1f || now >= _nextDraw)
        {
            Draw(now, Mathf.Min(now - _lastDraw, 0.1f), k);
            _lastDraw = now;
            _nextDraw = now + 1f / 15f;
        }
    }
    [System.NonSerialized] float _nextDraw, _lastDraw;

    void Draw(float now, float dt, float reveal)
    {
        IReadOnlyList<Mount> ring = _inventory.Ring(_genome.genes.Count);
        int n = Mathf.Max(ring.Count, 1);
        float gap = 360f / n, ease = 1f - Mathf.Exp(-dt * 12f), len = Length * reveal;
        float half = Mathf.Min(0.07f, Mathf.PI * (Rim - Length) / n * 0.75f); // mount half width
        Color line = TerminalUI.Line, panel = TerminalUI.Panel;

        FlatMesh.Clear();
        Disc(Vector2.zero, 0.985f, new Color(panel.r, panel.g, panel.b, 1f), 64);
        Ring(Vector2.zero, 0.955f, 0.035f, line);
        Ring(Vector2.zero, Rim - Length - 0.08f, 0.012f, Dim(0.25f), 48); // inner guide

        int selected = _genome.Selected;
        for (int i = 0; i < ring.Count; i++)
        {
            Mount m = ring[i];
            if (!_looks.TryGetValue(m, out Look l)) _looks[m] = l = new Look();
            float target = (i + 0.5f) * gap;
            l.angle = float.IsNaN(l.angle) ? target : l.angle + Mathf.DeltaAngle(l.angle, target) * ease;
            float a = (l.angle - 90f) * Mathf.Deg2Rad; // the gap between the first and last at the bottom
            Vector2 dir = new Vector2(Mathf.Cos(a), Mathf.Sin(a)), across = new Vector2(-dir.y, dir.x), root = dir * Rim;
            Vector2 inner = root - dir * len;
            Taper(dir * 0.95f, root, half * 1.5f, half * 1.1f, line); // its base on the rim

            if (m.kind == Kind.Gene)
            {
                if (m.index < 0 || m.index >= _genome.genes.Count)
                {
                    Color dim = Dim(0.3f);
                    Quad(root - dir * 0.05f, root - dir * (len * 0.6f), 0.03f, dim, dim);
                    continue;
                }
                // A ladder: two rails and rungs in the gene's colour; the loaded one lit, the rest dimmed.
                Color c = Saturated(_genome.genes[m.index].color);
                float b = selected < 0 ? 0.9f : m.index == selected ? 1.25f + 0.2f * Mathf.Sin(now * 5f) : 0.45f;
                c = new Color(c.r * b, c.g * b, c.b * b, 1f);
                Vector2 side = across * half * 0.8f;
                Quad(root + side, inner + side, 0.022f, c, c);
                Quad(root - side, inner - side, 0.022f, c, c);
                for (float s = 0.08f; s < len - 0.03f; s += 0.1f) Quad(root - dir * s + side, root - dir * s - side, 0.03f, c, c);
                continue;
            }

            StoreSlot slot = m.index >= 0 && m.index < _inventory.slots.Count ? _inventory.slots[m.index] : null;
            bool empty = slot == null || slot.Empty;
            float amount = empty ? 0f : slot.amount;
            if (amount > l.last + 1e-3f) l.flashAt = now;
            l.last = amount;
            float want = Mathf.Clamp01(amount / Mathf.Max(_inventory.capacity, 1e-3f));
            l.fill = Mathf.MoveTowards(Mathf.Lerp(l.fill, want, ease), want, dt * 0.05f);

            Color sc = empty ? line : Saturated(slot.color);
            Color frame = empty ? Dim(0.35f) : new Color(sc.r, sc.g, sc.b, 0.9f);
            Quad(root + across * half, inner + across * half, 0.02f, frame, frame);
            Quad(root - across * half, inner - across * half, 0.02f, frame, frame);
            Quad(inner + across * (half + 0.01f), inner - across * (half + 0.01f), 0.02f, frame, frame);
            if (empty || l.fill <= 0.002f) continue;
            float f = 0.8f + 0.5f * Mathf.Clamp01(1f - (now - l.flashAt) / 0.35f);
            Color fill = new Color(sc.r * f, sc.g * f, sc.b * f, 0.9f);
            Quad(root, root - dir * (len * l.fill), 2f * half - 0.04f, fill, fill);
        }

        if (!_mesh)
        {
            _mesh = new Mesh { name = "Head Readout", hideFlags = HideFlags.DontSave };
            _mesh.MarkDynamic();
        }
        Apply(_mesh);
        Ready();
        _props.SetColor("_Color", new Color(1f, 1f, 1f, 0f));
        _commands.Clear();
        _commands.SetRenderTarget(_texture);
        _commands.ClearRenderTarget(false, true, Color.clear);
        _commands.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.Ortho(-1f, 1f, -1f, 1f, -1f, 1f));
        _commands.DrawMesh(_mesh, Matrix4x4.identity, _material, 0, 0, _props);
        _commands.Blit(_texture, _display); // resolve the antialiasing
        Graphics.ExecuteCommandBuffer(_commands);
    }

    static Color Dim(float alpha) => new Color(TerminalUI.Line.r, TerminalUI.Line.g, TerminalUI.Line.b, alpha);

    static Color Saturated(Color c)
    {
        Color.RGBToHSV(c, out float h, out float s, out _);
        return Color.HSVToRGB(h, Mathf.Max(s, 0.85f), 1f);
    }

    bool Build()
    {
        Shader shader = _view && _view.strandShader ? _view.strandShader : Shader.Find("Hidden/GenomeStrand");
        if (!shader) { enabled = false; return false; }
        _material = new Material(shader) { hideFlags = HideFlags.DontSave };
        _canvas = TerminalUI.Canvas("Inventory Canvas", transform, 560);
        Destroy(_canvas.GetComponent<GraphicRaycaster>()); // read only, never eats clicks

        _root = TerminalUI.Rect("Head", (RectTransform)_canvas.transform, Vector2.zero, Vector2.one * Size);
        _root.anchorMin = _root.anchorMax = _root.pivot = new Vector2(0f, 1f); // from the top-left corner
        _root.anchoredPosition = new Vector2(Margin, -Margin);
        _group = _root.gameObject.AddComponent<CanvasGroup>();
        _group.blocksRaycasts = _group.interactable = false;

        _image = TerminalUI.Graphic<RawImage>("Circle", _root, Vector2.zero, Vector2.zero);
        RectTransform r = _image.rectTransform;
        r.anchorMin = Vector2.zero;
        r.anchorMax = Vector2.one;
        r.sizeDelta = Vector2.zero;
        _image.raycastTarget = false;

        Font font = TerminalUI.Font(TerminalUI.DefaultFonts);
        _title = Line(font, 0f, 12, Dim(0.7f), 0f, "HEAD");
        _loaded = Line(font, -18f, 14, TerminalUI.Text, 0.1f, "");
        _hint = Line(font, -38f, 11, Dim(0.6f), 0.2f, "[E] OPEN");
        Ready();
        return true;
    }

    // A line of text to the right of the circle, 'y' down from its top third.
    Typed Line(Font font, float y, int fontSize, Color color, float delay, string full)
    {
        Text t = TerminalUI.Graphic<Text>("Line", _root, Vector2.zero, new Vector2(200f, fontSize + 6f));
        t.rectTransform.anchorMin = t.rectTransform.anchorMax = new Vector2(1f, 0.7f);
        t.rectTransform.pivot = new Vector2(0f, 0.5f);
        t.rectTransform.anchoredPosition = new Vector2(12f, y);
        TerminalUI.Style(t, font, fontSize, color, TextAnchor.MiddleLeft);
        return new Typed { text = t, delay = delay, start = Time.unscaledTime, full = full };
    }

    void Ready()
    {
        _commands ??= new CommandBuffer { name = "Head Readout" };
        _props ??= new MaterialPropertyBlock();
        if (_texture && _display) return;
        Release();
        _texture = new RenderTexture(Resolution, Resolution, 0, RenderTextureFormat.ARGB32)
            { name = "Head Readout", hideFlags = HideFlags.DontSave, antiAliasing = 4 };
        _texture.Create();
        _display = new RenderTexture(Resolution, Resolution, 0, RenderTextureFormat.ARGB32)
            { name = "Head Readout Display", hideFlags = HideFlags.DontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
        _display.Create();
        if (_image) _image.texture = _display;
    }

    void Release()
    {
        if (_texture) { _texture.Release(); Destroy(_texture); }
        if (_display) { _display.Release(); Destroy(_display); }
        _texture = _display = null;
    }

    void OnDestroy()
    {
        Release();
        if (_mesh) Destroy(_mesh);
        if (_material) Destroy(_material);
        _commands?.Release();
    }
}
