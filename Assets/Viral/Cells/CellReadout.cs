using System.Text;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// The stats of the cell in focus, under its lowest point on screen (kept on screen; VirusMovement calls
/// <see cref="Show"/> each frame): type, nucleus + organelles / limit, % active per kind, and per store its code, a
/// text bar and amount in its colour. Plain centred text, no panel, nothing to click; rewritten 5x a second.
/// </summary>
public class CellReadout : MonoBehaviour
{
    const float Gap = 16f, FadeSpeed = 5f, Row = 20f, Width = 280f; // 1080p pixels; fades per second
    const int BarChars = 12;

    CellInterior _cell;
    Renderer _renderer;
    Camera _camera;
    Canvas _canvas;
    RectTransform _canvasRect, _root;
    CanvasGroup _group;
    Text _title, _body;
    readonly StringBuilder _text = new StringBuilder(512);
    float _nextText, _shown;
    int _lines = 1;

    public static CellReadout Create() => new GameObject("Cell Readout").AddComponent<CellReadout>();

    /// <summary>Shows 'cell''s stats this frame (null: fades out).</summary>
    public void Show(CellInterior cell, Camera cam)
    {
        if (cell && cell != _cell) { _nextText = 0f; _cell = cell; _renderer = cell.GetComponentInChildren<Renderer>(); }
        if (cell && !_canvas) Build();
        _camera = cam ? cam : Camera.main;
        _shown = Mathf.MoveTowards(_shown, cell ? 1f : 0f, Time.unscaledDeltaTime * FadeSpeed);
        if (!_canvas) return;
        _group.alpha = _shown;
        _canvas.enabled = _shown > 0f && _cell;
        if (!_canvas.enabled || !Place() || Time.unscaledTime < _nextText) return;
        _nextText = Time.unscaledTime + 0.2f;
        Write();
    }

    // Under the cell's lowest point on screen (its bounds' corners), centred on it, kept on screen.
    bool Place()
    {
        if (!_camera || !_renderer) return false;
        Bounds b = _renderer.bounds;
        Vector3 c = b.center, e = b.extents, centre = _camera.WorldToScreenPoint(c);
        if (centre.z <= 0f) return false;
        float lowest = centre.y;
        for (int i = 0; i < 8; i++)
            lowest = Mathf.Min(lowest, _camera.WorldToScreenPoint(c + new Vector3((i & 1) == 0 ? -e.x : e.x, (i & 2) == 0 ? -e.y : e.y, (i & 4) == 0 ? -e.z : e.z)).y);
        RectTransformUtility.ScreenPointToLocalPointInRectangle(_canvasRect, new Vector2(centre.x, lowest), null, out Vector2 at);
        Vector2 half = _canvasRect.rect.size * 0.5f;
        at.x = Mathf.Clamp(at.x, -half.x + Width * 0.5f, half.x - Width * 0.5f);
        at.y = Mathf.Clamp(at.y - Gap, -half.y + Row * (1 + _lines) + 6f, half.y);
        _root.anchoredPosition = at;
        return true;
    }

    void Write()
    {
        _title.text = _cell.DisplayName;
        _text.Clear();
        if (_cell.HasNucleus) _text.Append("NUCLEUS  ").Append(_cell.OrganelleCount).Append(" / ").Append(_cell.Limit).Append(" ORGANELLES");
        else _text.Append("NO NUCLEUS");
        _lines = 1;
        foreach (CellInterior.Organelles o in _cell.organelles)
        {
            if (!o.type || o.count <= 0) continue;
            _text.Append('\n').Append(o.type.code).Append(" x").Append(o.count).Append("  ").Append(Mathf.RoundToInt(o.activity * 100f)).Append('%');
            _lines++;
        }
        float cap = Mathf.Max(_cell.Capacity, 1e-3f);
        foreach (StoreSlot s in _cell.store)
        {
            _lines++;
            _text.Append('\n');
            if (s.Empty) { Colored(TerminalUI.Alpha(TerminalUI.Line, 0.18f), '|', BarChars); continue; }
            int full = Mathf.RoundToInt(BarChars * Mathf.Clamp01(s.amount / cap));
            Colored(s.color, '\0', 0).Append(s.code).Append("</color> ");
            Colored(s.color, '|', full);
            Colored(TerminalUI.Alpha(TerminalUI.Line, 0.18f), '|', BarChars - full);
            _text.Append(' ').Append(Stores.Bars(s.amount));
        }
        _body.text = _text.ToString();
    }

    // '<color=#rrggbbaa>' then 'count' of 'c' (closed when count > 0).
    StringBuilder Colored(Color color, char c, int count)
    {
        _text.Append("<color=#").Append(ColorUtility.ToHtmlStringRGBA(color)).Append('>');
        if (count <= 0) return _text;
        return _text.Append(c, count).Append("</color>");
    }

    void Build()
    {
        Font font = TerminalUI.Font(TerminalUI.DefaultFonts);
        _canvas = TerminalUI.Canvas("Cell Readout Canvas", transform, 590);
        _canvasRect = (RectTransform)_canvas.transform;
        foreach (GraphicRaycaster r in _canvas.GetComponents<GraphicRaycaster>()) r.enabled = false; // nothing to click
        _root = TerminalUI.Rect("Stats", _canvasRect, Vector2.zero, new Vector2(Width, 0f));
        _root.pivot = new Vector2(0.5f, 1f);
        _group = _root.gameObject.AddComponent<CanvasGroup>();
        _group.blocksRaycasts = false;
        _title = Label(15, TerminalUI.Line, 0f);
        _body = Label(13, TerminalUI.Alpha(TerminalUI.Text, 0.55f), -Row);
        _body.supportRichText = true;
        _body.verticalOverflow = VerticalWrapMode.Overflow;
        _body.lineSpacing = Row / (13f * 1.15f);

        Text Label(int size, Color color, float y)
        {
            Text t = TerminalUI.Graphic<Text>("Label", _root, Vector2.zero, new Vector2(Width, Row));
            TerminalUI.Style(t, font, size, color, TextAnchor.UpperCenter);
            t.rectTransform.anchorMin = t.rectTransform.anchorMax = t.rectTransform.pivot = new Vector2(0.5f, 1f);
            t.rectTransform.anchoredPosition = new Vector2(0f, y);
            return t;
        }
    }
}
