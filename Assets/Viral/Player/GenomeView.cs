using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using UnityEngine.UI;
using Typed = TerminalUI.Typed;
using Kind = VirusInventory.Kind;
using Mount = VirusInventory.Mount;
using static FlatMesh;

/// <summary>
/// The virus's head opened up (E, or a click on the head in focus mode): a tube grows out of the head on screen and swells
/// into a sphere to one side. Round its inside sit the head's mounts (VirusInventory.Ring): DNA strands (click to inject /
/// load) and store bars (fed by extraction flows); drag to rearrange. In the middle the synthesizer (last section).
/// Bubble = one full-screen UI image (Hidden/GenomeBubble); mounts = one FlatMesh into a render texture; the travelling
/// strand + flows = a canvas-sized overlay, only while moving. Notes: Player/CLAUDE.md (GenomeView, Synthesizer).
/// </summary>
public class GenomeView : MonoBehaviour
{
    [Tooltip("Hidden/GenomeStrand (InventoryView uses it too). Found by name when empty.")]
    public Shader strandShader;

    // Made by code (Create): its old inspector defaults. Canvas units = 1080p pixels; "radii" = sphere radii.
    const float AnimationTime = 0.55f, TypeSpeed = 90f, Size = 440f, Rise = 90f, NeckWidth = 0.3f, SideAngle = 50f, Follow = 9f;
    const float OutlineWidth = 3f, StrandLength = 0.6f, Jiggle = 0.06f, DragThreshold = 8f, ReflowTime = 0.08f; // mounts
    const float ToHeadTime = 0.7f, ToDrillTime = 0.4f, DrillPause = 0.25f, ZoomTime = 0.45f, VerdictTime = 2.2f, MinInjectWidth = 14f;
    const float HubSize = 0.09f, TurnTime = 0.14f, SuckTime = 0.9f, DispenseTime = 0.9f, MenuStrands = 0.4f, OptionSize = 0.1f;
    const float FlowSpeed = 320f, CrossSpeed = 1100f, CrossMin = 0.18f, CrossMax = 0.5f, FlowSpacing = 20f, FlowSize = 5.5f;
    const int Resolution = 1024, Samples = 64;  // ring texture; points along a strand's backbones
    const float Pitch = 0.2f, Rim = 0.93f;      // one helix turn; where the strands start, in from the outline (radii)
    const float BackboneWidth = 0.011f, RungWidth = 0.014f, Frame = 0.009f; // backbone half width, rung, bar outlines
    static readonly Color Inside = new Color(0.016f, 0.055f, 0.16f, 1f), Outline = new Color(0.95f, 0.97f, 1f, 1f); // without a FocusSweep
    static readonly Color Unavailable = new Color(0.55f, 0.58f, 0.62f, 0.5f);
    static readonly Color BaseA = new Color(1f, 0.16f, 0.3f), BaseT = new Color(0.12f, 0.55f, 1f), // base pairs A-T, G-C
                          BaseG = new Color(0.15f, 1f, 0.35f), BaseC = new Color(1f, 0.8f, 0.05f);
    static Color Line => TerminalUI.Line;
    static Color Live => TerminalUI.Live;
    static Color Ink => TerminalUI.Text;

    public bool IsOpen => _open;
    /// <summary>How far open, 0..1.</summary>
    public float Shown => _shown;
    /// <summary>A mount is being dragged round the ring (the pointer is the view's until it's let go).</summary>
    public bool Dragging => _dragging;
    /// <summary>A strand click injects it (focus mode: down the drill) or only loads it. Set by VirusMovement.</summary>
    public bool CanInject { get; set; } = true;
    /// <summary>A strand is on its way down the drill (VirusMovement holds the virus in focus).</summary>
    public bool Injecting => _injecting >= 0;
    /// <summary>The stores on the ring, and where extraction flows to. Empty: found from the genome.</summary>
    public VirusInventory Inventory { get; set; }

    /// <summary>Where an injection has got to, in order (InjectionAudio listens).</summary>
    public enum InjectStage { None, Started, IntoTube, AtDrill, Pushed, Shot, Delivered }
    /// <summary>An injection reached a stage; the bool is true on a Delivered that took the cell over.</summary>
    public static event System.Action<InjectStage, bool> Injection;
    /// <summary>How fast the injected strand is sliding, in radii per second (0 when none is).</summary>
    public static float InjectSpeed { get; private set; }
    /// <summary>What the synthesizer just did (CraftAudio listens). PageTurned is no longer sent (no paging).</summary>
    public enum CraftStage { MenuOpened, MenuClosed, Pointed, Refused, PageTurned, Started, Docked, Dispensing, Made }
    /// <summary>The synthesizer reached a stage; the recipe is the job's (or the one pointed at / refused), else null.</summary>
    public static event System.Action<CraftStage, Crafting.Recipe> Synthesis;
    /// <summary>True while the nozzle is sucking a store's share up.</summary>
    public static bool Drawing { get; private set; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { Injection = null; InjectSpeed = 0f; Synthesis = null; Drawing = false; }

    static readonly int FillId = Shader.PropertyToID("_Fill"), OutlineId = Shader.PropertyToID("_Outline"),
                        BubbleAId = Shader.PropertyToID("_BubbleA"), BubbleBId = Shader.PropertyToID("_BubbleB"),
                        AreaId = Shader.PropertyToID("_BubbleArea"), DnaId = Shader.PropertyToID("_BubbleDNA"),
                        HeadId = Shader.PropertyToID("_BubbleHead"), SweepFillId = Shader.PropertyToID("_FillColor"),
                        SweepOutlineId = Shader.PropertyToID("_HighlightColor");

    Genome _genome;
    Camera _camera;
    bool _open, _placed;
    float _shown, _sphereR;
    Vector2 _sphere, _offset, _goal;  // sphere centre this frame (canvas units from the bottom left); placement
    Vector2 _entry = Vector2.down;    // from the sphere's centre toward the tube's mouth
    Color _fill, _outline;
    FocusSweep _sweep;
    Canvas _canvas;
    RectTransform _canvasRect;
    CanvasGroup _group;
    RawImage _bubble, _traveller;
    Font _font;
    readonly List<Typed> _typed = new List<Typed>();
    Typed _title, _code, _state;
    Material _bubbleMat, _strandMat;
    RenderTexture _texture, _display, _travelTexture, _travelDisplay; // MSAA + resolved: the ring; the overlay
    Mesh _ringMesh, _travelMesh;
    CommandBuffer _commands; // not kept by a play-mode script reload: remade on use

    class Look
    {
        public float angle = float.NaN; // degrees from _entry, eased toward its place
        public float jiggleAt = -10f, flashAt = -10f, dispenseAt = -10f, fill, last;
        public Text label;
        public int labelAmount = -1;
        public string labelCode, labelText;
        // Stores: the bar shows the slot 'delay' late (the flow's travel time while one feeds it), from (time, amount) samples.
        public float delay, fedAt = -10f, shown;
        public readonly List<Vector2> history = new List<Vector2>();
    }
    readonly Dictionary<Mount, Look> _looks = new Dictionary<Mount, Look>();
    readonly List<Mount> _order = new List<Mount>(), _drop = new List<Mount>(); // this frame's ring (+ the free mount)
    readonly Mount _free = new Mount { kind = Kind.Store, index = -2 }; // the "+": not on the inventory's ring
    [System.NonSerialized] Mount _pressed; // a reference into the inventory: a script reload would hand back a copy
    int _hover = -1;
    Vector2 _pressAt;
    bool _dragging;
    float _dragAngle;

    // Injection: one strand at a time along _path (canvas units); rings where the push lands / it bursts.
    int _injecting = -1;
    float _injectAt, _impactDelay, _lastFront = float.NaN, _pulseTime = -10f, _burstTime = -10f;
    bool _delivered, _pushed, _took;
    InjectStage _stage;
    Vector2 _pulseAt, _burstAt;
    Color _burstColor;
    string _deliveredName;
    Organism _organism;
    InjectionDrill _drill;
    readonly Polyline _path = new Polyline();

    public static GenomeView Create() => new GameObject("Genome View").AddComponent<GenomeView>();

    /// <summary>Debug: the synthesizer's recipe menu out (or in).</summary>
    public void DebugMenu(bool on) => _menu = on;

    public void Open(Genome genome, Camera cam)
    {
        if (!Build()) return;
        bool fresh = !_open || genome != _genome;
        if (genome != _genome) { FinishCraft(); _crafting = null; }
        _genome = genome;
        _camera = cam;
        _open = true;
        _canvas.gameObject.SetActive(true);
        if (fresh) foreach (Typed t in _typed) t.start = Time.unscaledTime + AnimationTime * 0.6f; // once the sphere is up
    }

    public void Close()
    {
        _open = _menu = _menuWas = false;
        _hover = _optionWas = -1;
        EndDrag();
    }

    /// <summary>The virus was knocked out of focus: stop the injection. Kept before the tip, spent if delivered.</summary>
    public void CancelInjection()
    {
        if (_injecting < 0) return;
        if (_delivered && _genome && _injecting < _genome.genes.Count) Spend(_injecting);
        StopInjecting();
    }

    void StopInjecting() { _injecting = -1; InjectSpeed = 0f; }

    /// <summary>Whether a screen point is on the open sphere (a click there is the view's, not the world's): VirusMovement
    /// asks this rather than the EventSystem (an invisible click catcher was culled and missed).</summary>
    public bool Covers(Vector2 screen) =>
        _open && _canvasRect && _shown > 0f && ToLocal(screen, out Vector2 at) && (at - _sphere).sqrMagnitude <= _sphereR * _sphereR * 1.1f;

    void Reach(InjectStage stage, bool took = false)
    {
        if (stage <= _stage) return;
        _stage = stage;
        Injection?.Invoke(stage, took);
    }

    // A craft can't carry over a script reload (its recipe and mounts are references): it's made at once instead.
    void OnDisable() { if (ScriptReload.Pending) FinishCraft(); }

    VirusInventory Inv => Inventory ? Inventory : _genome ? Inventory = VirusInventory.Of(_genome) : null;

    void LateUpdate()
    {
        if (_canvas && _title == null) // a play-mode script reload dropped the plain parts: build again on open
        {
            Destroy(_canvas.gameObject);
            _canvas = null;
            _typed.Clear();
            _looks.Clear();
            _open = false;
            StopInjecting();
        }
        if (!_canvas) return;
        if (_open && !_genome) Close();
        float dt = Time.unscaledDeltaTime, now = Time.unscaledTime;
        _shown = Mathf.MoveTowards(_shown, _open ? 1f : 0f, dt / AnimationTime);
        if (_shown <= 0f && !_open && _injecting < 0 || !_genome)
        {
            if (!_genome) FinishCraft(); // the virus is gone: made at once
            else if (_job != null) { Gather(); Craft(dt, now); Settle(dt); } // shut mid-way: carries on unseen
            StopInjecting();
            ReleaseTravel();
            _placed = false; // choose again next time
            if (_canvas.gameObject.activeSelf) _canvas.gameObject.SetActive(false);
            return;
        }

        // The head on screen (a sphere) and the way the virus faces on screen.
        Camera cam = _camera ? _camera : Camera.main;
        if (!cam) return;
        Vector3 head = _genome.HeadSphere(out float headRadius), up = head - _genome.transform.position;
        up = up.sqrMagnitude > 1e-6f ? up.normalized : _genome.transform.up;
        Rect area = _canvasRect.rect;
        bool visible = ToCanvas(cam, head, out Vector2 headAt);
        ToCanvas(cam, head + up * headRadius, out Vector2 top);
        ToCanvas(cam, head + cam.transform.right * headRadius, out Vector2 side);
        float headR = Mathf.Max(4f, Vector2.Distance(headAt, side)), tube = Mathf.Max(3f, headR * NeckWidth), R = Size * 0.5f;
        Vector2 dir = (top - headAt).sqrMagnitude > 1e-4f ? (top - headAt).normalized : Vector2.up;

        // The sphere: placed once per opening to the side of the virus's up that needs the least pushing on screen, then
        // kept as an offset from the head (turning the virus doesn't swing it round), eased, kept on screen.
        if (!_placed)
        {
            Vector2 left = headAt + Rotate(dir, -SideAngle) * (headR + Rise + R), right = headAt + Rotate(dir, SideAngle) * (headR + Rise + R);
            _goal = Fit((Fit(right, R, area) - right).magnitude < (Fit(left, R, area) - left).magnitude - 1f ? right : left, R, area);
            _offset = _goal - headAt;
            _placed = true;
        }
        _goal = Vector2.Lerp(_goal, Fit(headAt + _offset, R, area), 1f - Mathf.Exp(-Follow * dt));

        // The tube grows out of the head toward it and its end swells into the sphere; closing plays it backwards.
        float u = _shown, reach = Smooth(Mathf.Clamp01(u / 0.55f)), swell = BackOut(Mathf.Clamp01((u - 0.3f) / 0.7f));
        Vector2 end = Vector2.LerpUnclamped(headAt + (_goal - headAt).normalized * headR, _goal, reach); // from the head's edge
        float grown = tube * Mathf.Clamp01(u * 5f), sphereR = Mathf.Max(grown, Mathf.LerpUnclamped(grown, R, swell));
        float since = now - _burstTime, flash = 0f; // a delivery kicks the sphere and flashes it the gene's colour (red: didn't take)
        if (since >= 0f && since < VerdictTime)
        {
            sphereR *= 1f + 0.07f * Mathf.Exp(-since * 6f) * Mathf.Sin(since * 22f);
            flash = Mathf.Pow(1f - since / VerdictTime, 3f);
        }
        _sphere = end;
        _sphereR = sphereR;
        _entry = (headAt - end).sqrMagnitude > 1e-4f ? (headAt - end).normalized : -_offset.normalized;
        _bubbleMat.SetVector(BubbleAId, new Vector4(headAt.x, headAt.y, headR, grown * 1.2f));
        _bubbleMat.SetVector(BubbleBId, new Vector4(end.x, end.y, sphereR, Mathf.Max(grown * 1.5f, sphereR * 0.3f)));
        _bubbleMat.SetVector(AreaId, new Vector4(area.width, area.height, grown, OutlineWidth));
        _bubbleMat.SetFloat(DnaId, Mathf.Clamp01((u - 0.55f) / 0.35f));
        _bubbleMat.SetFloat(HeadId, Mathf.Clamp01(u * 4f));
        LookFromFocus();
        Color flashColor = _took ? _burstColor : TerminalUI.Blood;
        _bubbleMat.SetColor(FillId, Alpha(Color.Lerp(_fill, flashColor, 0.3f * flash), _fill.a));
        _bubbleMat.SetColor(OutlineId, Alpha(Color.Lerp(_outline, flashColor, flash), _outline.a));

        float open = Mathf.Clamp01((u - 0.6f) / 0.4f); // the labels above the sphere
        for (int i = 0; i < _typed.Count; i++)
        {
            _typed[i].text.rectTransform.anchoredPosition = end + new Vector2(0f, sphereR + 18f + (_typed.Count - 1 - i) * 22f);
            _typed[i].text.canvasRenderer.SetAlpha(open);
        }
        _group.alpha = visible ? 1f : 0f;
        Gather();
        Interact(u, now);
        Craft(dt, now);
        Settle(dt);
        Refresh();
        PlaceCraftLabels(open, now);
        foreach (Typed t in _typed) t.Tick(now, TypeSpeed);
        if (Ready()) Draw(Mathf.Clamp01((u - 0.45f) / 0.55f), now);
        PlaceLabels(open);

        // What's moving outside the sphere: the injected strand, material flowing in.
        FlatMesh.Clear();
        Travel(cam, headAt, headR, grown, now);
        Flow(cam, headAt, headR, grown, now, open);
        Rings(now);
        if (Verts.Count == 0 || _commands == null) { ReleaseTravel(); return; }
        int w = Mathf.Max(16, Screen.width), h = Mathf.Max(16, Screen.height);
        if (!_travelTexture || _travelTexture.width != w || _travelTexture.height != h)
        {
            ReleaseTravel();
            MakeTargets(ref _travelTexture, ref _travelDisplay, w, h, 0, "Genome Overlay");
        }
        Render(ref _travelMesh, _travelTexture, _travelDisplay, Matrix4x4.Ortho(0f, area.width, 0f, area.height, -1f, 1f));
        _traveller.texture = _travelDisplay;
        _traveller.enabled = true;
    }

    static float Smooth(float x) => x * x * (3f - 2f * x);
    static float ExpoInOut(float x) => x <= 0f ? 0f : x >= 1f ? 1f
        : x < 0.5f ? Mathf.Pow(2f, 20f * x - 10f) * 0.5f : 1f - Mathf.Pow(2f, -20f * x + 10f) * 0.5f;
    static float CubicOut(float x) { x = 1f - Mathf.Clamp01(x); return 1f - x * x * x; }
    static float BackOut(float x) { x -= 1f; return 1f + 2.4f * x * x * x + 1.4f * x * x; }
    static Color Tint(Color c, float k) => new Color(c.r * k, c.g * k, c.b * k, c.a);
    static Color Alpha(Color c, float a) { c.a = a; return c; }
    static Vector2 Perp(Vector2 d) => new Vector2(-d.y, d.x);

    static Vector2 Rotate(Vector2 v, float degrees)
    {
        float a = degrees * Mathf.Deg2Rad, c = Mathf.Cos(a), s = Mathf.Sin(a);
        return new Vector2(v.x * c - v.y * s, v.x * s + v.y * c);
    }

    static Color Saturated(Color c)
    {
        Color.RGBToHSV(c, out float h, out float s, out _);
        return Alpha(Color.HSVToRGB(h, Mathf.Max(s, 0.85f), 1f), c.a);
    }

    // A sphere centre kept on the canvas, with room above for the labels.
    static Vector2 Fit(Vector2 g, float R, Rect area) =>
        new Vector2(Mathf.Clamp(g.x, R + 24f, Mathf.Max(R + 24f, area.width - R - 24f)), Mathf.Clamp(g.y, R + 24f, Mathf.Max(R + 24f, area.height - R - 96f)));

    // A world point in canvas units from the bottom left (like the bubble's maths); false (the middle) if behind.
    bool ToCanvas(Camera cam, Vector3 world, out Vector2 at)
    {
        Vector3 screen = cam.WorldToScreenPoint(world);
        if (screen.z > 0f && ToLocal(screen, out at)) return true;
        at = _canvasRect.rect.size * 0.5f;
        return false;
    }

    bool ToLocal(Vector2 screen, out Vector2 at)
    {
        bool ok = RectTransformUtility.ScreenPointToLocalPointInRectangle(_canvasRect, screen, null, out Vector2 local);
        at = ok ? local - _canvasRect.rect.min : default;
        return ok;
    }

    // Focus mode's colours (the sweep's fill and player outline), so the head reads as itself swelling up (the user
    // likes the focus screen's blue blueprint look: kept).
    void LookFromFocus()
    {
        _fill = Inside;
        _outline = Outline;
        if (!_sweep) _sweep = FindAnyObjectByType<FocusSweep>();
        Material m = _sweep ? _sweep.screenInvertMaterial : null;
        if (m && m.HasProperty(SweepFillId)) _fill = Alpha(m.GetColor(SweepFillId), 1f);
        if (m && m.HasProperty(SweepOutlineId)) _outline = m.GetColor(SweepOutlineId);
    }

    // ---------------- the ring ----------------

    // This frame's mounts: the inventory's ring, then the free one while there's room. Looks follow.
    void Gather()
    {
        _order.Clear();
        VirusInventory inv = Inv;
        if (inv)
        {
            foreach (Mount m in inv.Ring(_genome.genes.Count)) _order.Add(m);
            if (inv.CanAddMount) _order.Add(_free);
        }
        _drop.Clear();
        foreach (KeyValuePair<Mount, Look> kv in _looks) if (!_order.Contains(kv.Key)) _drop.Add(kv.Key);
        foreach (Mount m in _drop)
        {
            if (_looks[m].label) Destroy(_looks[m].label.gameObject);
            _looks.Remove(m);
        }
        if (_pressed != null && !_order.Contains(_pressed)) EndDrag();
        if (_hover >= _order.Count) _hover = -1;
    }

    Look LookOf(Mount m)
    {
        if (_looks.TryGetValue(m, out Look l)) return l;
        Text label = TerminalUI.Label("Mount", _canvasRect, Vector2.zero, new Vector2(120f, 16f), _font, 11, Ink, TextAnchor.MiddleCenter);
        BottomLeft(label.rectTransform);
        return _looks[m] = new Look { label = label };
    }

    float Gap => 360f / Mathf.Max(_order.Count, 1);
    Vector2 Spoke(Mount m) => Rotate(_entry, LookOf(m).angle);
    // Helix half-height (radii): as much as fits between the mounts at their inner ends.
    float Amp() => Mathf.Min(0.06f, Mathf.PI * (Rim - Len) / Mathf.Max(_order.Count, 1) * 0.8f);
    // How far strands and bars reach in now (every strand / bar / pick / flow length): pulled back while the menu is out.
    float Len => StrandLength * Mathf.Lerp(1f, MenuStrands, Smooth(_menuShown));

    // Mounts slide to their places (evenly round, the mouth midway between two; a dragged one follows the pointer); bars
    // ease to their amounts and flash as they fill.
    void Settle(float dt)
    {
        float gap = Gap, k = 1f - Mathf.Exp(-dt / ReflowTime), now = Time.unscaledTime;
        for (int i = 0; i < _order.Count; i++)
        {
            Mount m = _order[i];
            Look l = LookOf(m);
            float target = (i + 0.5f) * gap;
            l.angle = _dragging && m == _pressed ? _dragAngle : float.IsNaN(l.angle) ? target : l.angle + Mathf.DeltaAngle(l.angle, target) * k;
            StoreSlot slot = SlotOf(m);
            if (slot == null) continue;
            float amount = Delayed(l, slot.Empty ? 0f : slot.amount, now, dt);
            if (amount > l.last + 1e-3f) l.flashAt = now;
            l.last = amount;
            float want = Mathf.Clamp01(amount / Mathf.Max(Inv.capacity, 1e-3f));
            l.fill = Mathf.MoveTowards(Mathf.Lerp(l.fill, want, 1f - Mathf.Exp(-dt * 10f)), want, dt * 0.05f);
        }
    }

    // A store's amount as its bar shows it: 'delay' seconds old while a flow feeds it (still on its way).
    static float Delayed(Look l, float amount, float now, float dt)
    {
        List<Vector2> h = l.history;
        if (h.Count > 0 && now - h[h.Count - 1].x > 0.5f) { h.Clear(); l.delay = 0f; } // the view was shut
        if (now - l.fedAt > 0.1f) l.delay = Mathf.MoveTowards(l.delay, 0f, dt);
        h.Add(new Vector2(now, amount));
        while (h.Count > 1 && h[1].x <= now - l.delay) h.RemoveAt(0);
        return l.shown = h[0].y;
    }

    // Hover, click, drag (past DragThreshold; the rest reflow live, it snaps in on release). Click: a strand injects /
    // loads, the free mount adds a store (RMB: a DNA slot); RMB on an empty mount frees it. The synthesizer first.
    void Interact(float u, float now)
    {
        Mouse m = Mouse.current;
        VirusInventory inv = Inv;
        if (!_open || u < 0.95f || m == null || !inv || _injecting >= 0) // nothing else until the strand is in
        {
            EndDrag();
            _hover = _option = -1;
            _onHub = false;
            _preview.Clear();
            return;
        }
        Vector2 pointer = m.position.ReadValue();
        int was = _hover;
        PointCrafter(pointer, inv); // the hub toggles the menu, an option makes it, a click elsewhere shuts the menu
        if (_menu && _option >= 0 && _option != _optionWas) Say(CraftStage.Pointed, Recipes.recipes[_option]);
        _optionWas = _option;
        if (_pressed == null && (_onHub || _option >= 0))
        {
            _hover = -1;
            if (!m.leftButton.wasPressedThisFrame) return;
            if (_option < 0) { if (_job == null) _menu = !_menu; }
            else if (_optionCan[_option]) { StartCraft(Recipes.recipes[_option], now); _menu = false; }
            else Say(CraftStage.Refused, Recipes.recipes[_option]);
            return;
        }
        if (_menu && (m.leftButton.wasPressedThisFrame || m.rightButton.wasPressedThisFrame)) _menu = false;
        if (_pressed != null)
        {
            if (!_dragging && _pressed != _free && (pointer - _pressAt).magnitude > DragThreshold) _dragging = true;
            if (_dragging && ToLocal(pointer, out Vector2 at))
            {
                _dragAngle = Vector2.SignedAngle(_entry, at - _sphere);
                int from = inv.ring.IndexOf(_pressed), to = Mathf.Clamp(Mathf.FloorToInt(Mathf.Repeat(_dragAngle, 360f) / Gap), 0, inv.ring.Count - 1);
                if (from >= 0 && to != from) { inv.MoveMount(from, to); Gather(); }
            }
            if (!m.leftButton.isPressed)
            {
                if (!_dragging) Click(_pressed, now);
                EndDrag();
            }
        }
        _hover = _dragging ? _order.IndexOf(_pressed) : Pick(pointer);
        if (_hover < 0) return;
        if (_hover != was) LookOf(_order[_hover]).jiggleAt = now; // pointed at: a jiggle
        if (m.leftButton.wasPressedThisFrame) { _pressed = _order[_hover]; _pressAt = pointer; _dragging = false; }
        if (_dragging || !m.rightButton.wasPressedThisFrame) return;
        if (_order[_hover] == _free) inv.AddMount(Kind.Gene);
        else if (_job == null) inv.RemoveMount(inv.ring.IndexOf(_order[_hover])); // not while crafting: it may be drawing from it
        Gather();
    }

    void EndDrag() { _pressed = null; _dragging = false; }

    void Click(Mount m, float now)
    {
        LookOf(m).jiggleAt = now;
        if (m == _free) Inv.AddMount(Kind.Store);
        else if (m.kind != Kind.Gene || m.index < 0) return;
        else if (CanInject) Inject(m.index, now);
        else _genome.Select(_genome.Selected == m.index ? -1 : m.index); // out of focus (no drill): only loads it (again: unloads)
    }

    // The mount under a screen point: the one nearest its angle (within half the gap), within reach.
    int Pick(Vector2 pointer)
    {
        if (!ToLocal(pointer, out Vector2 at)) return -1;
        Vector2 q = (at - _sphere) / Mathf.Max(_sphereR, 1e-3f);
        float r = q.magnitude, a = Vector2.SignedAngle(_entry, q), best = Gap * 0.5f;
        if (_order.Count == 0 || r > 1.04f || r < Rim - Len - 0.08f) return -1;
        int pick = -1;
        for (int i = 0; i < _order.Count; i++)
        {
            float d = Mathf.Abs(Mathf.DeltaAngle(LookOf(_order[i]).angle, a));
            if (d < best) { best = d; pick = i; }
        }
        return pick;
    }

    // The two text lines over the sphere: what's pointed at (else the loaded strand, a job, a summary).
    void Refresh()
    {
        List<Genome.Gene> genes = _genome.genes;
        VirusInventory inv = Inv;
        Mount m = _hover >= 0 ? _order[_hover] : null;
        int selected = _genome.Selected, index = m != null ? m.index : selected; // nothing pointed at: the loaded strand
        Kind kind = m != null ? m.kind : Kind.Gene;
        Color dim = Alpha(Line, 0.7f), red = TerminalUI.Blood;
        StoreSlot slot = m != null ? SlotOf(m) : null;
        if (_dragging) Show(_code.full, _code.text.color, "[<>] DROP TO PLACE", Live);
        else if (_injecting < 0 && _deliveredName != null && Time.unscaledTime - _burstTime < VerdictTime)
            Show("DELIVERED " + _deliveredName, _burstColor, _took ? "[OK] GENE TOOK HOLD" : "[X] REJECTED // ALARM RAISED", _took ? Live : red);
        else if (_option >= 0)
        {
            Crafting.Recipe r = Recipes.recipes[_option];
            bool can = _optionCan[_option];
            string cost = "";
            foreach (Crafting.Cost c in r.costs) cost += (cost.Length > 0 ? " + " : "") + Big(Stores.Bars(c.amount), _code.text) + " " + c.substance.code;
            Show(r.code + "  ·  " + r.name + "   " + cost, can ? Saturated(r.color) : dim,
                 can ? "[>] CLICK TO SYNTHESIZE" : "[X] " + _optionWhy[_option], can ? Live : red);
        }
        else if (_onHub || m == null && _job != null)
        {
            if (_job == null) Show("SYNTHESIZER", Ink, _menu ? "[LMB] CLOSE" : "[LMB] CRAFT", Ink);
            else Show("SYNTHESIZING " + _job.code + "  ·  " + _job.name, Saturated(_job.color),
                      _phase == Phase.Dispense ? "[>>] DISPENSING" : "[<<] DRAWING " + (_step + 1) + " / " + _plan.Count, Live);
        }
        else if (m == _free) Show("FREE SLOT  " + inv.ring.Count + " / " + inv.maxSlots, Ink, "[LMB] + STORE   [RMB] + DNA", Ink);
        else if (kind == Kind.Gene && index >= 0 && index < genes.Count)
        {
            bool going = index == _injecting, loaded = index == selected, hovered = m != null;
            Show(genes[index].code + "  ·  " + genes[index].name, genes[index].color,
                 CanInject ? (going ? "[>>] INJECTING" : loaded && !hovered ? "[#] INJECTED" : "[>] CLICK TO INJECT")
                           : loaded ? (!hovered ? "[#] LOADED" : "[>] CLICK TO UNLOAD") : "[>] CLICK TO LOAD",
                 going || loaded ? Live : Ink);
        }
        else if (slot != null && !slot.Empty)
            Show(slot.code + "  ·  " + slot.substance, slot.color,
                 Big(Stores.Bars(LookOf(m).shown), _state.text) + (slot.amount >= inv.capacity - 0.01f ? "  FULL" : ""),
                 slot.amount >= inv.capacity - 0.01f ? Live : Ink, false);
        else if (m != null) Show(kind == Kind.Gene ? "EMPTY DNA SLOT" : "EMPTY STORE", dim, "[RMB] FREE SLOT   [DRAG] MOVE", dim);
        else
        {
            int stores = inv ? inv.slots.Count : 0;
            Show(genes.Count + (genes.Count == 1 ? " STRAND" : " STRANDS") + "  ·  " + stores + (stores == 1 ? " STORE" : " STORES"), Ink,
                 "[ ] SELECT A STRAND   [DRAG] ARRANGE", dim);
        }
    }

    void Show(string code, Color codeColor, string state, Color stateColor, bool retypeState = true)
    {
        _code.Set(code);
        _code.text.color = codeColor;
        _state.Set(state, retypeState);
        _state.text.color = stateColor;
    }

    // A store mount's slot (null: not a store, or out of range).
    StoreSlot SlotOf(Mount m)
    {
        VirusInventory inv = Inv;
        return m.kind == Kind.Store && inv && m.index >= 0 && m.index < inv.slots.Count ? inv.slots[m.index] : null;
    }

    // ---------------- drawing the ring ----------------

    void Draw(float e, float now)
    {
        FlatMesh.Clear();
        int dragged = _dragging ? _order.IndexOf(_pressed) : -1;
        for (int i = 0; i < _order.Count; i++) if (i != dragged) DrawMount(i, e, now);
        if (dragged >= 0) DrawMount(dragged, e, now); // over the rest
        DrawCrafter(e, now);
        Render(ref _ringMesh, _texture, _display, Matrix4x4.Ortho(-1f, 1f, -1f, 1f, -1f, 1f));
    }

    // FlatMesh's shapes into 'mesh', drawn into the MSAA texture and resolved into the one shown.
    void Render(ref Mesh mesh, RenderTexture msaa, RenderTexture display, Matrix4x4 projection)
    {
        if (!mesh) { mesh = new Mesh { name = "Genome View", hideFlags = HideFlags.DontSave }; mesh.MarkDynamic(); }
        Apply(mesh);
        _commands.Clear();
        _commands.SetRenderTarget(msaa);
        _commands.ClearRenderTarget(false, true, Color.clear);
        _commands.SetViewProjectionMatrices(Matrix4x4.identity, projection);
        _commands.DrawMesh(mesh, Matrix4x4.identity, _strandMat, 0, 0); // _Color left at its default (no dim / highlight)
        _commands.Blit(msaa, display);
        Graphics.ExecuteCommandBuffer(_commands);
    }

    static void MakeTargets(ref RenderTexture msaa, ref RenderTexture display, int w, int h, int depth, string name)
    {
        msaa = new RenderTexture(w, h, depth, RenderTextureFormat.ARGB32) { name = name, hideFlags = HideFlags.DontSave, antiAliasing = 4 };
        display = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32)
        { name = name + " Display", hideFlags = HideFlags.DontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
        msaa.Create();
        display.Create();
    }

    static void Release(ref RenderTexture rt)
    {
        if (rt) { rt.Release(); Destroy(rt); }
        rt = null;
    }

    // One mount: its white base on the outline, then what it holds.
    void DrawMount(int i, float e, float now)
    {
        Mount m = _order[i];
        Look l = LookOf(m);
        Vector2 dir = Spoke(m), across = Perp(dir);
        float amp = Amp(), reveal = Smooth(Mathf.Clamp01(e * 1.6f - i * 0.1f)); // each grows in from the outline
        bool hot = i == _hover, free = m == _free;
        Color baseColor = _dragging && m == _pressed ? Live : free ? Alpha(Line, (hot ? 0.6f : 0.3f) + 0.1f * Mathf.Sin(now * 4f)) : _outline;
        Taper(dir * 1.02f, dir * Mathf.Lerp(1.02f, Rim - 0.03f, reveal), amp * 1.7f, amp * 1.1f, baseColor); // the base: a stub, narrowing in
        if (free)
        {
            Vector2 c = dir * (Rim - 0.13f);
            float arm = 0.045f * reveal;
            Color plus = Alpha(Line, hot ? 1f : 0.55f);
            Quad(c - dir * arm, c + dir * arm, 0.014f, plus, plus);
            Quad(c - across * arm, c + across * arm, 0.014f, plus, plus);
        }
        else if (m.kind == Kind.Store)
        {
            float cap = Mathf.Max(Inv.capacity, 1e-3f);
            Bar(dir, amp, reveal, SlotOf(m), l, hot, now, SumFor(_preview, m.index) / cap, SumFor(_short, m.index) / cap);
        }
        else if (m.index < 0 || m.index >= _genome.genes.Count) // an empty DNA slot: a dashed spoke where a strand would go
            Dashes(dir * Rim, -dir, 0.02f, Len * reveal, 0.035f, 0f, 0.012f, Alpha(Line, hot || m == _outMount && _job != null ? 0.7f : 0.3f), true);
        else
        {
            int selected = _genome.Selected;
            float highlight = hot || m == _pressed ? 1f : m.index == selected ? 0.5f + 0.4f * Mathf.Sin(now * 5f) : 0f;
            float bright = !hot && m != _pressed && m.index != selected && selected >= 0 ? 0.4f : 1f;
            float grown = m.index == _injecting ? 0f : reveal, pushed = (now - l.dispenseAt) / DispenseTime, inset = 0f, poked = now - l.jiggleAt;
            Color c = Tint(Saturated(_genome.genes[m.index].color), bright * (1f + 0.5f * highlight));
            if (pushed >= 0f && pushed < 1f) // freshly made: pushed out of the nozzle, its front easing out to the base
            {
                grown *= Smooth(pushed);
                inset = Len * (1f - grown);
                c = Tint(c, 1f + 0.6f * (1f - Smooth(pushed)));
            }
            var spine = new Spine { root = dir * Rim, along = -dir, across = across, stretch = 1f, scale = 1f, inset = inset, poked = poked,
                                    shake = poked < 1.2f ? Jiggle * Mathf.Exp(-poked * 5f) : 0f };
            Helix(spine, 0f, Len * grown, amp, m.index, c); // away down the drill while injected
        }
    }

    static float SumFor(List<(int slot, float amount)> list, int slot)
    {
        float sum = 0f;
        foreach (var p in list) if (p.slot == slot) sum += p.amount;
        return sum;
    }

    // A store slot: an outlined bar filling from the base inward, lip at the front, quarter ticks, flashing as it fills.
    // 'take' / 'missing' (shares of capacity): what the recipe pointed at would use (stripes crawling toward the hub, boxed
    // green / red: a pattern, not a shade, since a dimmer fill read as more level) and is short of (red dashes past the fill).
    void Bar(Vector2 dir, float amp, float reveal, StoreSlot slot, Look l, bool hot, float now, float take, float missing)
    {
        bool empty = slot == null || slot.Empty;
        Vector2 root = dir * Rim, along = -dir, across = Perp(dir);
        float len = Len * reveal, hw = amp * 0.95f, glow = hot ? 1.4f : 1f;
        Vector2 inner = root + along * len;
        Color c = empty ? Line : Saturated(slot.color), frame = empty ? Alpha(Line, hot ? 0.8f : 0.4f) : Tint(c, 0.9f * glow);
        Quad(root + across * hw, inner + across * hw, Frame, frame, frame);
        Quad(root - across * hw, inner - across * hw, Frame, frame, frame);
        Quad(inner + across * (hw + Frame * 0.5f), inner - across * (hw + Frame * 0.5f), Frame, frame, frame);
        for (int q = 1; q <= 3; q++)
        {
            Vector2 p = root + along * (len * q * 0.25f);
            Quad(p + across * hw, p + across * (hw + 0.022f), Frame, frame, frame);
        }
        float f = l.fill * reveal;
        if (empty || f <= 0.002f) return;
        float flash = Mathf.Clamp01(1f - (now - l.flashAt) / 0.35f), pulse = 0.5f + 0.5f * Mathf.Sin(now * 7f);
        float inside = hw - Frame * 1.5f, kept = Mathf.Max(0f, f - take * reveal);
        Color fill = Alpha(Tint(c, (0.75f + 0.5f * flash) * glow), 0.85f), lip = Color.Lerp(c, Color.white, 0.5f + 0.3f * Mathf.Sin(now * 9f));
        Vector2 front = root + along * (len * f), level = root + along * (len * kept);
        if (kept > 0f) Quad(root, level, 2f * inside, fill, fill);
        if (take > 0f)
        {
            Dashes(root, along, len * kept, len * f, 0.03f, Mathf.Repeat(now * 0.12f, 0.06f) - 0.06f, 2f * inside, fill);
            Color box = Alpha(_previewCan ? Live : TerminalUI.Blood, 0.75f + 0.25f * pulse), mark = new Color(1f, 1f, 1f, 0.8f + 0.2f * pulse);
            Quad(level + across * inside, front + across * inside, Frame, box, box);
            Quad(level - across * inside, front - across * inside, Frame, box, box);
            Quad(level + across * (hw + 0.02f), level - across * (hw + 0.02f), Frame * 1.8f, mark, mark); // the level it would leave
            lip = Tint(lip, 0.6f);
        }
        Quad(front + across * (hw - Frame), front - across * (hw - Frame), Frame * 1.6f, lip, lip);
        if (missing <= 0f) return;
        // Short of: red dashes from the fill's front as far as it would have to reach (past the bar's end: an arrow).
        Color red = Alpha(TerminalUI.Blood, 0.55f + 0.45f * pulse);
        float reach = len * Mathf.Min(1f, f + missing);
        Dashes(root, along, len * f, reach, 0.022f, 0f, 2f * inside, red);
        Vector2 end = root + along * reach;
        Quad(end + across * (hw + 0.02f), end - across * (hw + 0.02f), Frame * 1.8f, red, red);
        if (f + missing > 1f) Taper(end + along * 0.01f, end + along * 0.05f, hw, 0f, red);
    }

    // Dashes 'dash' long every 2 'dash' along a spoke from 'from' + 'phase' to 'to' (whole: only whole dashes, else clipped).
    static void Dashes(Vector2 root, Vector2 along, float from, float to, float dash, float phase, float width, Color c, bool whole = false)
    {
        for (float s = from + phase; s < to; s += 2f * dash)
        {
            float a = Mathf.Max(s, from), b = Mathf.Min(s + dash, to);
            if (whole && s + dash > to) break;
            if (b > a) Quad(root + along * a, root + along * b, width, c, c);
        }
    }

    // Each mount's label, just outside the outline where it starts.
    void PlaceLabels(float open)
    {
        List<Genome.Gene> genes = _genome.genes;
        for (int i = 0; i < _order.Count; i++)
        {
            Mount m = _order[i];
            Look l = LookOf(m);
            Text label = l.label;
            if (label.gameObject.activeSelf != open > 0f) label.gameObject.SetActive(open > 0f);
            if (open <= 0f) continue;
            bool hot = i == _hover;
            Color c = Alpha(Line, 0.75f);
            string s = m == _free ? "+" : "--";
            if (m.kind == Kind.Gene && m.index >= 0 && m.index < genes.Count)
            {
                s = genes[m.index].code;
                if (hot || m.index == _genome.Selected) c = Saturated(genes[m.index].color);
            }
            else if (SlotOf(m) is StoreSlot slot && !slot.Empty)
            {
                int amount = Mathf.FloorToInt(l.shown);
                if (amount != l.labelAmount || (object)slot.code != l.labelCode) // rebuilt only on change: no string a frame
                {
                    l.labelAmount = amount;
                    l.labelCode = slot.code;
                    l.labelText = slot.code + " " + amount;
                }
                s = l.labelText;
                c = Color.Lerp(c, Saturated(slot.color), hot ? 1f : 0.6f);
            }
            label.text = s;
            label.color = Alpha(c, (hot ? 1f : c.a) * open);
            Vector2 dir = Spoke(m);
            RectTransform r = label.rectTransform;
            r.sizeDelta = new Vector2(label.preferredWidth + 4f, 16f);
            r.pivot = new Vector2(0.5f - 0.5f * dir.x, 0.5f - 0.5f * dir.y); // leaning away from the sphere
            r.anchoredPosition = _sphere + dir * (_sphereR + 8f);
        }
    }

    // ---------------- strands ----------------

    // Where a strand's spine is 's' along it (radii from its outline end): straight (a mount, a glyph: root + along x
    // (s + inset) x stretch, wobbling across while 'shake') or down the injection path (_path, see Travel). A struct, so
    // drawing a strand allocates nothing (a closure per strand per frame did). A new spine shape = a case in SpineAt.
    struct Spine
    {
        public bool path;
        public Vector2 root, along, across;
        public float stretch, scale, inset, shake, poked;
        public float front, length, R, tip, mouth, drill, total, thin, floor; // path
    }

    void SpineAt(in Spine p, float s, out Vector2 at, out Vector2 across, out float scale)
    {
        if (!p.path)
        {
            at = p.root + p.along * ((s + p.inset) * p.stretch) + p.across * (p.shake > 0f ? p.shake * (s / Len) * Mathf.Sin(p.poked * 40f - s * 18f) : 0f);
            across = p.across;
            scale = p.scale;
            return;
        }
        float a = p.front - (Len - s) * p.length;
        at = _path.At(a);
        Vector2 d = _path.At(a + 3f) - _path.At(a - 3f);
        across = d.sqrMagnitude > 1e-8f ? new Vector2(d.y, -d.x).normalized : Vector2.up;
        // Thick in the sphere, squeezed toward the tube's width past its mouth (never under the floor), a thread down the drill.
        float w = a <= p.tip ? 1f : a < p.mouth ? Mathf.Lerp(1f, p.thin, Smooth((a - p.tip) / (p.mouth - p.tip)))
                : Mathf.Lerp(p.thin, p.thin * 0.7f, Mathf.Clamp01((a - p.mouth) / Mathf.Max(p.total - p.mouth, 1f)));
        scale = p.R * Mathf.Max(p.floor, w) * (a > p.drill ? Mathf.Lerp(1f, 0.3f, Mathf.Clamp01((a - p.drill) / Mathf.Max(p.total - p.drill, 1f))) : 1f);
    }

    static readonly Vector2[] s_a = new Vector2[Samples]; // static-ok: scratch
    static readonly float[] s_w = new float[Samples];     // static-ok: scratch

    // A flat double helix along a spine from 'from' to 'to': two plain backbones crossing, base-pair rungs between (five a
    // turn, colour-coded A-T / G-C, skipped where the backbones cross; each keeps its pair wherever the strand goes).
    void Helix(in Spine spine, float from, float to, float amp, int gene, Color color)
    {
        if (to - from <= 1e-4f) return;
        float k = Mathf.PI * 2f / Pitch, step = Pitch / 5f, phase = gene * 1.3f;
        for (int j = Mathf.Max(0, Mathf.CeilToInt(from / step - 0.5f)); (j + 0.5f) * step <= to; j++)
        {
            float s = (j + 0.5f) * step, wave = Mathf.Sin(s * k + phase);
            if (Mathf.Abs(wave) < 0.3f) continue;
            uint h = (uint)j * 73856093u ^ (uint)gene * 19349663u;
            h ^= h >> 13; h *= 0x5bd1e995; h ^= h >> 15;
            bool gc = (h & 2u) != 0, flip = (h & 1u) != 0;
            Color a = gc ? (flip ? BaseC : BaseG) : (flip ? BaseT : BaseA), b = gc ? (flip ? BaseG : BaseC) : (flip ? BaseA : BaseT);
            SpineAt(spine, s, out Vector2 at, out Vector2 across, out float scale);
            Vector2 off = across * (amp * wave * scale);
            Quad(at + off, at, RungWidth * scale, a, a);
            Quad(at, at - off, RungWidth * scale, b, b);
        }
        for (int side = -1; side <= 1; side += 2) // backbones over the rungs
        {
            for (int i = 0; i < Samples; i++)
            {
                float s = Mathf.Lerp(from, to, i / (float)(Samples - 1));
                SpineAt(spine, s, out Vector2 at, out Vector2 across, out float scale);
                s_a[i] = at + across * (side * amp * Mathf.Sin(s * k + phase) * scale);
                s_w[i] = BackboneWidth * scale;
            }
            Ribbon(s_a, s_w, Samples, color);
        }
    }

    // ---------------- injection ----------------

    void Inject(int gene, float now) // only from Click: Interact ignores the pointer while one is injecting
    {
        _genome.Select(gene);
        _injecting = gene;
        _injectAt = now;
        _delivered = _pushed = false;
        _stage = InjectStage.None;
        _lastFront = float.NaN;
        Reach(InjectStage.Started);
        if (!_organism) _organism = _genome.GetComponentInParent<Organism>();
        _impactDelay = _organism ? _organism.grounded.focus.pump.ImpactDelay : 0.3f;
    }

    // Down the tube: from the sphere's edge at the mouth, past the head's edge on the sphere's side, to the head's centre.
    void AddTube(List<Vector2> pts, Vector2 headAt, float headR, float R)
    {
        pts.Add(_sphere + _entry * R);
        if ((_sphere - headAt).sqrMagnitude > 1e-4f) pts.Add(headAt + (_sphere - headAt).normalized * headR);
        pts.Add(headAt);
    }

    // The injected strand on the canvas, slid like a rope along its spoke, across to the tube's mouth, down the tube,
    // through the body to the top of the drill; there it waits, the virus pumps (Intent.Inject), the push shoots it down.
    void Travel(Camera cam, Vector2 headAt, float headR, float tube, float now)
    {
        List<Genome.Gene> genes = _genome.genes;
        if (_injecting < 0 || _injecting >= genes.Count) { StopInjecting(); return; }
        int gene = _injecting, at = -1;
        for (int i = 0; i < _order.Count; i++) if (_order[i].kind == Kind.Gene && _order[i].index == gene) at = i;
        if (at < 0) { _injecting = -1; return; }
        float R = Mathf.Max(_sphereR, 1f), L = Len, amp = Amp();
        Vector2 dir = Spoke(_order[at]), tip = _sphere + dir * ((Rim - L) * R), mouth = _sphere + _entry * R;
        Color color = Saturated(genes[gene].color);

        // The path: its spoke straight, then the rest rounded off.
        List<Vector2> pts = _path.points;
        pts.Clear();
        pts.Add(_sphere + dir * (Rim * R));
        pts.Add(tip);
        pts.Add(tip - dir * (0.12f * R));
        pts.Add(_sphere + _entry * (0.55f * R));
        AddTube(pts, headAt, headR, R);
        if (!_drill) _drill = _genome.GetComponentInChildren<InjectionDrill>();
        if (ToCanvas(cam, _genome.transform.position, out Vector2 body)) pts.Add(body);
        Vector2 drillAt = default, drillEnd = default;
        bool drill = _drill && _drill.Span(out Vector3 drillStart, out Vector3 drillTip) && ToCanvas(cam, drillStart, out drillAt) && ToCanvas(cam, drillTip, out drillEnd);
        if (drill) { pts.Add(drillAt); pts.Add(drillEnd); }
        _path.Smooth();
        float total = _path.Length, atTip = L * R, atMouth = Mathf.Max(atTip + 1f, _path.Nearest(mouth));
        float atHead = Mathf.Clamp(_path.Nearest(headAt), atMouth, total), atDrill = drill ? Mathf.Clamp(_path.Nearest(drillAt), atHead, total) : total;

        // Legs (expo in-out): into the head, to the top of the drill, a creeping pause, pulled back as the body rises, then
        // shot down (cubic out). It shrinks to 45% on the first leg, then to a set length: the drill is often a few pixels
        // on screen, and sized to it the strand became a dot.
        float t = now - _injectAt, t1 = ToHeadTime, t2 = t1 + ToDrillTime, t3 = t2 + DrillPause, t4 = t3 + _impactDelay;
        float fit = Mathf.Min(0.45f * R, Mathf.Max(total - atDrill, 0.5f * R) * 0.6f / L), front, length;
        const float Creep = 5f, Pull = 12f;
        if (t < t1)
        {
            float x = ExpoInOut(t / t1);
            front = Mathf.Lerp(atTip, atHead, x);
            length = R * Mathf.Lerp(1f, 0.45f, x);
        }
        else if (t < t2)
        {
            float x = ExpoInOut((t - t1) / ToDrillTime);
            front = Mathf.Lerp(atHead, atDrill, x);
            length = Mathf.Lerp(0.45f * R, fit, x);
        }
        else if (t < t3)
        {
            float x = (t - t2) / DrillPause;
            front = atDrill + Creep * (1f - (1f - x) * (1f - x));
            length = fit * (1f - 0.1f * x); // bunching up
            Reach(InjectStage.AtDrill);
        }
        else if (t < t4)
        {
            if (!_pushed) { _pushed = true; if (_organism) _organism.Press(Intent.Inject); Reach(InjectStage.Pushed); }
            float x = (t - t3) / Mathf.Max(_impactDelay, 1e-3f);
            front = atDrill + Creep - Pull * (x < 0.8f ? Smooth(x / 0.8f) : 1f - (x - 0.8f) / 0.2f); // drawn up with the body, then shoved
            length = fit * 0.9f;
        }
        else
        {
            if (_pulseTime < _injectAt) { _pulseTime = now; _pulseAt = drillAt; Reach(InjectStage.Shot); } // the push lands
            float x = Mathf.Clamp01((t - t4) / ZoomTime);
            front = Mathf.Lerp(atDrill + Creep, total + L * fit, CubicOut(x));
            length = fit * (1f + 0.5f * Mathf.Sin(Mathf.PI * Mathf.Min(x * 1.5f, 1f))); // stretched by the rush
            Color streak = Alpha(color, 0.8f * (1f - x)); // a streak down the drill behind the front, fading as it slows
            if (drill && front > atDrill) Quad(drillAt, _path.At(Mathf.Min(front, total)), Mathf.Max(MinInjectWidth * 0.35f, 3f), streak, streak);
        }
        if (front >= atMouth) Reach(InjectStage.IntoTube);
        float dt = Time.unscaledDeltaTime;
        InjectSpeed = float.IsNaN(_lastFront) || dt <= 0f ? 0f : Mathf.Abs(front - _lastFront) / (dt * R);
        _lastFront = front;

        float half = Mathf.Max((amp + BackboneWidth) * R, 1e-3f), floor = Mathf.Min(1f, MinInjectWidth * 0.5f / half); // full-size half height
        var spine = new Spine { path = true, front = front, length = length, R = R, tip = atTip, mouth = atMouth, drill = atDrill,
                                total = total, floor = floor, thin = Mathf.Clamp(tube / half, floor, 1f) };
        Helix(spine, Mathf.Max(0f, L - front / length), Mathf.Min(L, L - (front - total) / length), amp, gene, color);

        if (!_delivered && front >= total)
        {
            _delivered = true;
            _burstTime = now;
            _burstAt = _path.At(total);
            _burstColor = color;
            _took = false;
            if (_drill)
            {
                if (_drill.Site(out Vector3 site, out Vector3 siteNormal))
                    _took = ImmuneSystem.Deliver(_drill.Cell, genes[gene], site, siteNormal); // takes effect if it works on this cell
                _drill.Deliver(_took ? 1.6f : 1f); // the cell heaves where it went in
            }
            _deliveredName = genes[gene].code + "  ·  " + genes[gene].name;
            Reach(InjectStage.Delivered, _took);
        }
        if (t < t4 + ZoomTime + 0.15f) return;
        StopInjecting();
        Spend(gene);
    }

    // One use: the strand is spent, its mount left an empty DNA slot.
    void Spend(int gene)
    {
        if (Inv) Inv.GeneRemoved(gene);
        _genome.Consume(gene);
    }

    // Expanding rings: where the push lands at the top of the drill, and the delivery at its tip (three shockwaves, the
    // first widest, a white one inside, spikes (red: didn't take), a flash).
    void Rings(float now)
    {
        float p = (now - _pulseTime) / 0.35f, since = now - _burstTime, b = since / 0.6f, s = since / 0.8f;
        if (p >= 0f && p < 1f) Ring(_pulseAt, Mathf.Lerp(6f, 36f, CubicOut(p)), 3f, Alpha(_outline, (1f - p) * 0.9f), 40);
        if (since < 0f || since >= 1.2f) return;
        for (int i = 0; i < 3; i++)
        {
            float x = (since - i * 0.13f) / 0.9f;
            if (x > 0f && x < 1f) Ring(_burstAt, Mathf.Lerp(6f, 170f - 40f * i, CubicOut(x)), (6f - 1.5f * i) * (1f - x) + 1f, Alpha(_burstColor, 1f - x), 64);
        }
        if (b < 1f) Ring(_burstAt, Mathf.Lerp(2f, 48f, CubicOut(b)), 3f, new Color(1f, 1f, 1f, (1f - b) * 0.85f), 40);
        Color spike = Alpha(_took ? _burstColor : TerminalUI.Blood, 1f - s);
        float near = Mathf.Lerp(10f, 120f, CubicOut(s)), far = near + 26f * (1f - s) + 4f;
        for (int k = 0; k < 12 && s < 1f; k++)
        {
            float a = (k + 0.5f * (k & 1)) * Mathf.PI * 2f / 12f, reach = (k & 1) == 0 ? 1f : 0.7f;
            Vector2 d = new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * reach;
            Quad(_burstAt + d * near, _burstAt + d * far, 3f * (1f - s) + 1f, spike, spike);
        }
        if (since < 0.25f) Disc(_burstAt, 18f * (1f - since / 0.25f), new Color(1f, 1f, 1f, 1f - since / 0.25f), 24);
    }

    // ---------------- extraction flow ----------------

    // One chunk's stream: when it started, and which store it has fed since when. Drops share a trunk (chunk, head, tube,
    // into the sphere) and take the branch of the store current as they pass its end (swinging the whole line over to the
    // next bar looked like a spill).
    class Stream
    {
        public float startedAt, seenAt;
        public readonly List<Mount> targets = new List<Mount>();
        public readonly List<float> since = new List<float>();
    }
    readonly Dictionary<ResourceChunk, Stream> _streams = new Dictionary<ResourceChunk, Stream>();
    readonly List<ResourceChunk> _ended = new List<ResourceChunk>();
    readonly Polyline _trunk = new Polyline();
    readonly Dictionary<Mount, Polyline> _branches = new Dictionary<Mount, Polyline>();

    // A polyline rounded by three Chaikin passes (the ends and the second point kept), measured along its length.
    sealed class Polyline
    {
        public readonly List<Vector2> points = new List<Vector2>();
        readonly List<Vector2> _temp = new List<Vector2>();
        readonly List<float> _arc = new List<float>();
        public float builtAt = -1f;
        public float Length => _arc.Count > 0 ? _arc[_arc.Count - 1] : 0f;

        public void Smooth()
        {
            for (int pass = 0; pass < 3; pass++)
            {
                _temp.Clear();
                for (int i = 0; i <= 1 && i < points.Count; i++) _temp.Add(points[i]);
                for (int i = 1; i < points.Count - 1; i++)
                {
                    _temp.Add(Vector2.Lerp(points[i], points[i + 1], 0.25f));
                    _temp.Add(Vector2.Lerp(points[i], points[i + 1], 0.75f));
                }
                if (points.Count > 2) _temp.Add(points[points.Count - 1]);
                points.Clear();
                points.AddRange(_temp);
            }
            _arc.Clear();
            _arc.Add(0f);
            for (int i = 1; i < points.Count; i++) _arc.Add(_arc[i - 1] + Vector2.Distance(points[i - 1], points[i]));
        }

        public Vector2 At(float a)
        {
            int lo = 0, hi = _arc.Count - 1;
            if (hi <= 0) return points.Count > 0 ? points[0] : Vector2.zero;
            a = Mathf.Clamp(a, 0f, _arc[hi]);
            while (hi - lo > 1) { int mid = (lo + hi) / 2; if (_arc[mid] <= a) lo = mid; else hi = mid; }
            float span = _arc[hi] - _arc[lo];
            return Vector2.Lerp(points[lo], points[hi], span > 1e-5f ? (a - _arc[lo]) / span : 0f);
        }

        public float Nearest(Vector2 p)
        {
            int best = 0;
            for (int i = 1; i < points.Count; i++) if ((points[i] - p).sqrMagnitude < (points[best] - p).sqrMagnitude) best = i;
            return _arc.Count > best ? _arc[best] : 0f;
        }
    }

    // From the end of the trunk to a store's bar: in at its inner end, down to the fill. Built once a frame.
    Polyline Branch(Mount m, float now)
    {
        if (!_branches.TryGetValue(m, out Polyline b)) _branches[m] = b = new Polyline();
        if (b.builtAt == now) return b;
        b.builtAt = now;
        float R = Mathf.Max(_sphereR, 1f), L = Len;
        Vector2 dir = Spoke(m);
        b.points.Clear();
        b.points.Add(_sphere + _entry * (0.45f * R));
        b.points.Add(_sphere + _entry * (0.3f * R)); // still heading in, so the join is smooth
        b.points.Add(_sphere + dir * ((Rim - L - 0.12f) * R));
        b.points.Add(_sphere + dir * ((Rim - L) * R));
        b.points.Add(_sphere + dir * ((Rim - L * Mathf.Max(LookOf(m).fill, 0.02f)) * R)); // down onto the fill
        b.Smooth();
        return b;
    }

    // Drops from each chunk extracted into this virus: chunk on screen -> head -> tube -> its store's bar.
    void Flow(Camera cam, Vector2 headAt, float headR, float tube, float now, float open)
    {
        VirusInventory inv = Inv;
        ResourceField field = ResourceField.Any ? ResourceField.Instance : null;
        if (!inv || !field) { _streams.Clear(); return; }
        float R = Mathf.Max(_sphereR, 1f);
        IReadOnlyList<ResourceChunk> chunks = field.Extracting;
        for (int c = 0; c < chunks.Count; c++)
        {
            ResourceChunk chunk = chunks[c];
            if (!chunk || chunk.Extractor != inv || chunk.Blocked) continue;
            Mount target = StoreMount(inv.SlotFor(chunk.substance));
            if (target == null || !ToCanvas(cam, chunk.Centre, out Vector2 source)) continue;
            // Timed from when it started (after the view was shut, it grows in again).
            if (!_streams.TryGetValue(chunk, out Stream st)) _streams[chunk] = st = new Stream { startedAt = now };
            if (now - st.seenAt > 0.25f && st.seenAt > 0f) { st.startedAt = now; st.targets.Clear(); st.since.Clear(); }
            st.seenAt = now;
            if (st.targets.Count == 0 || st.targets[st.targets.Count - 1] != target) { st.targets.Add(target); st.since.Add(now); }
            for (int i = st.targets.Count - 1; i >= 0; i--)
                if (!_order.Contains(st.targets[i])) { st.targets.RemoveAt(i); st.since.RemoveAt(i); } // slot freed
            while (st.since.Count > 1 && st.since[1] < now - 5f) { st.targets.RemoveAt(0); st.since.RemoveAt(0); } // long landed

            List<Vector2> pts = _trunk.points; // the trunk: the tube backwards, from the chunk
            pts.Clear();
            pts.Add(source);
            AddTube(pts, headAt, headR, R);
            pts.Reverse(1, pts.Count - 1);
            pts.Add(_sphere + _entry * (0.45f * R));
            _trunk.Smooth();
            float trunk = _trunk.Length, atHead = _trunk.Nearest(headAt), atMouth = _trunk.Nearest(_sphere + _entry * R);
            // Chunk to head is timed, not paced: 'cross' seconds on a curve (Cross), then FlowSpeed on.
            float cross = Mathf.Clamp(atHead / CrossSpeed, CrossMin, CrossMax), toBranch = cross + (trunk - atHead) / FlowSpeed;

            // How far the drops can be: the front, and no further than the longest branch in use.
            float longest = 0f;
            for (int i = 0; i < st.targets.Count; i++)
            {
                float bl = Branch(st.targets[i], now).Length, travel = toBranch + bl / FlowSpeed;
                longest = Mathf.Max(longest, bl);
                if (i < st.targets.Count - 1 && now - st.since[i + 1] >= travel) continue;
                Look tl = LookOf(st.targets[i]);
                tl.delay = Mathf.Min(travel, 3f); // drops still on their way to it
                tl.fedAt = now;
            }

            Color col = Alpha(Saturated(chunk.substance.color), open);
            // Drops leave a fixed time apart, none older than the stream: a new one grows out on the same curve.
            float every = FlowSpacing / FlowSpeed, oldest = now - st.startedAt, done = toBranch + longest / FlowSpeed;
            for (float age = Mathf.Repeat(now, every); age <= oldest && age <= done; age += every)
            {
                float a = age < cross ? Cross(age / cross, atHead, cross) : atHead + (age - cross) * FlowSpeed, size = FlowSize;
                Vector2 p;
                if (a <= trunk)
                {
                    p = _trunk.At(a);
                    if (a > atHead && a < atMouth) size = Mathf.Min(FlowSize, Mathf.Max(tube * 0.8f, 2f)); // squeezed through the tube
                    size *= Mathf.Clamp01(a / 30f);
                }
                else // past the branch: whichever store was being fed when this drop got there
                {
                    float passed = now - (age - toBranch), along = (age - toBranch) * FlowSpeed;
                    int t = st.since.Count - 1;
                    while (t > 0 && st.since[t] > passed) t--;
                    Polyline b = Branch(st.targets[t], now);
                    if (along > b.Length) continue; // landed
                    p = b.At(along);
                    size *= Mathf.Clamp01((b.Length - along) / 24f); // swallowed by the fill
                }
                if (size > 0.2f) Disc(p, size, col);
            }
        }
        _ended.Clear();
        foreach (KeyValuePair<ResourceChunk, Stream> kv in _streams) if (!kv.Key || kv.Value.seenAt != now) _ended.Add(kv.Key);
        foreach (ResourceChunk c in _ended) _streams.Remove(c);
    }

    // Distance along the chunk-to-head stretch at u (0..1): Hermite, leaving at a quarter of the average speed, arriving at
    // FlowSpeed (both under 3x the average, so it never runs backwards).
    static float Cross(float u, float length, float time)
    {
        float avg = length / time, v0 = avg * 0.25f * time, v1 = Mathf.Min(FlowSpeed, avg * 2.5f) * time, u2 = u * u, u3 = u2 * u;
        return (u3 - 2f * u2 + u) * v0 + (-2f * u3 + 3f * u2) * length + (u3 - u2) * v1;
    }

    // The overlay is screen-sized: only kept while something is moving.
    void ReleaseTravel()
    {
        if (_traveller) { _traveller.enabled = false; _traveller.texture = null; }
        Release(ref _travelTexture);
        Release(ref _travelDisplay);
    }

    // ---------------- building ----------------

    bool Build()
    {
        if (_canvas) return true;
        Shader bubble = Shader.Find("Hidden/GenomeBubble"), strand = strandShader ? strandShader : Shader.Find("Hidden/GenomeStrand");
        if (!bubble || !strand) { Debug.LogError("GenomeView: Hidden/GenomeBubble / Hidden/GenomeStrand missing (ViralBuildAssets).", this); return false; }
        _bubbleMat = new Material(bubble) { hideFlags = HideFlags.DontSave };
        _strandMat = new Material(strand) { hideFlags = HideFlags.DontSave };
        _font = TerminalUI.Font(TerminalUI.DefaultFonts);
        _canvas = TerminalUI.Canvas("Genome View Canvas", transform, 590); // under the rope menu
        _canvasRect = (RectTransform)_canvas.transform;
        _group = _canvas.gameObject.AddComponent<CanvasGroup>();
        _group.interactable = _group.blocksRaycasts = false; // clicks are hit-tested here (Covers, Pick), never by the EventSystem
        _bubble = FullScreen("Bubble"); // draws only its shape
        _bubble.material = _bubbleMat;
        _traveller = FullScreen("Overlay"); // the injected strand and material flowing in, over the bubble
        _traveller.enabled = false;
        _title = Label(12, Alpha(Line, 0.65f), 0f);
        _title.full = "HEAD";
        _code = Label(20, Ink, 0.1f);
        _state = Label(13, Ink, 0.2f);
        _canvas.gameObject.SetActive(false);
        return Ready();
    }

    RawImage FullScreen(string name)
    {
        RawImage image = TerminalUI.Graphic<RawImage>(name, _canvasRect, Vector2.zero, Vector2.zero);
        TerminalUI.Stretch(image.rectTransform);
        image.raycastTarget = false;
        return image;
    }

    // Positioned in canvas units from the bottom left, like the bubble's own maths.
    static void BottomLeft(RectTransform r) { r.anchorMin = r.anchorMax = Vector2.zero; r.pivot = new Vector2(0.5f, 0.5f); }

    Typed Label(int fontSize, Color color, float delay)
    {
        Text t = TerminalUI.Label("Label", _canvasRect, Vector2.zero, new Vector2(Size + 200f, fontSize + 8f), _font, fontSize, color, TextAnchor.MiddleCenter);
        t.verticalOverflow = VerticalWrapMode.Overflow; // a Big() amount is taller than the line
        BottomLeft(t.rectTransform);
        var typed = new Typed { text = t, delay = delay, start = Time.unscaledTime };
        _typed.Add(typed);
        return typed;
    }

    // Everything drawing needs, made or remade (a script reload drops the plain C# parts).
    bool Ready()
    {
        _commands ??= new CommandBuffer { name = "Genome View" };
        if (!_texture || !_display)
        {
            Release(ref _texture);
            Release(ref _display);
            MakeTargets(ref _texture, ref _display, Resolution, Resolution, 24, "Genome View");
        }
        if (_bubble && _bubble.texture != _display) _bubble.texture = _display;
        return _bubbleMat && _strandMat;
    }

    void OnDestroy()
    {
        if (_bubbleMat) Destroy(_bubbleMat);
        if (_strandMat) Destroy(_strandMat);
        Release(ref _texture);
        Release(ref _display);
        ReleaseTravel();
        if (_ringMesh) Destroy(_ringMesh);
        if (_travelMesh) Destroy(_travelMesh);
        _commands?.Release();
        _commands = null;
    }

    // ---------------- synthesizer ----------------
    // A hub in the sphere's middle with a nozzle; its menu of recipes (Crafting); a job: the nozzle turns to each store,
    // sucks its share (taken as it goes), turns to the output and dispenses the strand.

    static void Say(CraftStage stage, Crafting.Recipe r = null) => Synthesis?.Invoke(stage, r);

    Crafting _crafting;
    bool _menu, _onHub, _previewCan, _menuWas;
    float _menuShown;
    int _option = -1, _optionWas = -1;
    readonly List<bool> _optionCan = new List<bool>();
    readonly List<string> _optionWhy = new List<string>();
    readonly List<(int slot, float amount)> _preview = new List<(int, float)>(), _plan = new List<(int, float)>(), _short = new List<(int, float)>();
    float _nozzle = float.NaN, _nozzleVel, _nozzleOut = 1f, _idle, _spin, _work, _pop; // nozzle in degrees from _entry
    Color _glow;
    readonly List<Vector3> _places = new List<Vector3>(); // menu discs (centre, radius) laid out for _placesFor recipes
    int _placesFor = -1;
    enum Phase { Turn, Suck, Dispense }
    [System.NonSerialized] Crafting.Recipe _job; // references (recipes, the inventory's ring): never copies from a reload
    [System.NonSerialized] Mount _outMount;
    Phase _phase;
    int _step;
    float _stepAt, _taken, _hubFill, _jobTotal;
    bool _deliveredJob;
    Color _hubColor, _suckColor;

    Crafting Recipes => _crafting ? _crafting : _genome ? _crafting = Crafting.Of(_genome) : null;

    // The menu's discs for 'n' recipes: rings round the hub (innermost first, clockwise from the top, alternate rings
    // staggered) out to the pulled-back mounts, shrunk (down to 45%) to fit; returns how many show (those that fit).
    const float LabelRoom = 0.17f; // radii: a recipe's name + cost under / over its disc

    int Options(int n)
    {
        if (_placesFor != n || _places.Count == 0)
        {
            _placesFor = n;
            const float Outer = Rim - StrandLength * MenuStrands - 0.03f;
            // Each disc's label sits outside it, away from the hub (PlaceCraftLabels): rings leave LabelRoom for it.
            for (float r = OptionSize; ; r *= 0.92f)
            {
                bool smallest = r < OptionSize * 0.45f;
                _places.Clear();
                float gap = r * 0.3f, rho = HubSize + gap * 1.5f + r;
                for (int ring = 0; rho + r + LabelRoom <= Outer && (smallest || _places.Count < n); ring++, rho += 2f * r + gap + LabelRoom)
                {
                    int fit = Mathf.FloorToInt(2f * Mathf.PI * rho / (2f * r + gap));
                    if (!smallest) fit = Mathf.Min(fit, n - _places.Count);
                    float step = 360f / Mathf.Max(fit, 1), turn = ring % 2 == 1 ? step * 0.5f : 0f;
                    for (int j = 0; j < fit; j++) _places.Add((Vector3)(Rotate(Vector2.up, -(j * step + turn)) * rho) + new Vector3(0f, 0f, r));
                }
                if (_places.Count >= n || smallest) break;
            }
            if (_places.Count == 0) _places.Add(new Vector3(0f, HubSize * 2f, HubSize)); // no room at all: one
        }
        return Mathf.Min(n, _places.Count);
    }

    // Recipe 'i''s disc (centre and radius, radii), popping out from the hub one after another, inner ring first.
    void OptionPlace(int i, out Vector2 c, out float r)
    {
        Vector3 p = _places[i];
        float pop = Mathf.Clamp01(_pop * 1.8f - i / (float)_places.Count * 0.8f);
        c = (Vector2)p * Mathf.LerpUnclamped(0.25f, 1f, BackOut(pop));
        r = p.z * Smooth(pop);
    }

    // What the pointer is on: the hub or a recipe (and what that recipe would use / is short of, for the bars).
    void PointCrafter(Vector2 pointer, VirusInventory inv)
    {
        _onHub = false;
        _option = -1;
        Crafting crafting = Recipes;
        if (!crafting) { _preview.Clear(); return; }
        List<Crafting.Recipe> recipes = crafting.recipes;
        _optionCan.Clear();
        _optionWhy.Clear();
        foreach (Crafting.Recipe r in recipes)
        {
            _optionCan.Add(Crafting.Can(r, inv, _genome, _preview, out string why));
            _optionWhy.Add(why);
        }
        _preview.Clear();
        _short.Clear();
        if (!ToLocal(pointer, out Vector2 at)) return;
        Vector2 q = (at - _sphere) / Mathf.Max(_sphereR, 1e-3f);
        if (_menu)
            for (int i = 0, n = Options(recipes.Count); i < n && _option < 0; i++)
            {
                OptionPlace(i, out Vector2 c, out float r);
                if ((q - c).magnitude < r * 1.1f) _option = i;
            }
        if (_option < 0) { _onHub = q.magnitude < HubSize * 1.25f; return; }
        Crafting.Plan(recipes[_option], inv, _preview);
        _previewCan = _optionCan[_option];
        foreach (Crafting.Cost c in recipes[_option].costs) // each shortfall on the store of that substance with the most room
        {
            float missing = Crafting.Short(c, inv), room = -1f;
            int best = -1;
            for (int s = 0; s < inv.Slots.Count && missing > 1e-3f; s++)
            {
                StoreSlot slot = inv.Slots[s];
                if (slot.Empty || slot.substance != c.substance.name || inv.capacity - slot.amount <= room) continue;
                best = s;
                room = inv.capacity - slot.amount;
            }
            if (best >= 0) _short.Add((best, missing)); // (none held: only the text says it)
        }
    }

    void StartCraft(Crafting.Recipe r, float now)
    {
        VirusInventory inv = Inv;
        if (_job != null || !Crafting.Can(r, inv, _genome, _plan, out _)) return;
        int output = Crafting.Output(r, inv, _genome);
        if (output == -1) { inv.AddMount(Kind.Gene); output = inv.ring.Count - 1; }
        _outMount = inv.ring[output];
        _job = r;
        _step = 0;
        _phase = Phase.Turn;
        _stepAt = now;
        _taken = _hubFill = _jobTotal = 0f;
        _deliveredJob = false;
        foreach (var p in _plan) _jobTotal += p.amount;
        Gather();
        Say(CraftStage.Started, r);
    }

    Mount StoreMount(int slot)
    {
        VirusInventory inv = Inv;
        int at = inv ? inv.Find(Kind.Store, slot) : -1;
        return at >= 0 ? inv.ring[at] : null;
    }

    // The menu and the nozzle ease (it points at the store the job draws from next, then its output; idle, it turns
    // slowly); the job steps: turn to a store, suck its share, ..., turn to the output, dispense.
    void Craft(float dt, float now)
    {
        if (_menu != _menuWas) Say(_menu ? CraftStage.MenuOpened : CraftStage.MenuClosed);
        _menuWas = _menu;
        Drawing = _job != null && _phase == Phase.Suck;
        _menuShown = Mathf.MoveTowards(_menuShown, _menu ? 1f : 0f, dt / 0.22f);
        _pop = _menu ? Mathf.MoveTowards(_pop, 1f, dt / 0.3f) : _menuShown;
        bool working = _job != null && _phase != Phase.Turn;
        _work = Mathf.MoveTowards(_work, working ? 1f : 0f, dt / (working ? 0.1f : 0.35f)); // the glow fades, not snaps
        if (_job != null) _glow = Saturated(_hubFill > 0f ? _hubColor : _job.color);
        _spin = Mathf.Repeat(_spin + dt * (_job != null ? 220f : 25f), 360f);
        _idle = Mathf.Repeat(_idle + dt * 14f, 360f);
        Mount to = _job == null ? null : _step < _plan.Count ? StoreMount(_plan[_step].slot) : _outMount;
        float goal = _job == null ? _idle : to != null && _looks.TryGetValue(to, out Look l) && !float.IsNaN(l.angle) ? l.angle : _nozzle;
        if (float.IsNaN(_nozzle)) _nozzle = goal;
        _nozzle = Mathf.SmoothDampAngle(_nozzle, goal, ref _nozzleVel, TurnTime, 1080f, Mathf.Max(dt, 1e-4f));
        // Tucked in while the menu is out; drawn in a little while turning, out to suck or dispense.
        _nozzleOut = Mathf.MoveTowards(_nozzleOut, _menu || _menuShown > 0.02f ? 0f : _job != null && _phase == Phase.Turn ? 0.8f : 1f, dt / 0.15f);
        if (_job == null) return;
        VirusInventory inv = Inv;
        if (!inv) { _job = null; return; }
        if (_phase == Phase.Turn)
        {
            if (now - _stepAt < 0.15f || Mathf.Abs(Mathf.DeltaAngle(_nozzle, goal)) > 2f || Mathf.Abs(_nozzleVel) > 40f) return;
            _stepAt = now;
            _taken = 0f;
            Say(CraftStage.Docked, _job);
            if (_step < _plan.Count)
            {
                _phase = Phase.Suck;
                int slot = _plan[_step].slot;
                _suckColor = slot < inv.slots.Count && !inv.slots[slot].Empty ? inv.slots[slot].color : Line;
                return;
            }
            _phase = Phase.Dispense;
            Say(CraftStage.Dispensing, _job);
            Crafting.Deliver(_job, inv, _genome, inv.ring.IndexOf(_outMount));
            _deliveredJob = true;
            if (_outMount != null) LookOf(_outMount).dispenseAt = now;
        }
        else if (_phase == Phase.Suck)
        {
            (int slot, float amount) = _plan[_step];
            float got = inv.TakeFrom(slot, Mathf.Min(amount - _taken, amount * dt / SuckTime)), had = _hubFill * _jobTotal;
            _taken += got;
            _hubFill += got / Mathf.Max(_jobTotal, 1e-3f);
            _hubColor = had <= 1e-4f ? _suckColor : Color.Lerp(_hubColor, _suckColor, got / (had + got)); // the mix, by amount
            if (_taken < amount - 1e-3f && now - _stepAt <= SuckTime * 1.5f) return; // (or the store ran dry)
            _step++;
            _phase = Phase.Turn;
            _stepAt = now;
        }
        else
        {
            _hubFill = Mathf.Max(0f, _hubFill - dt / DispenseTime);
            if (now - _stepAt >= DispenseTime) FinishCraft();
        }
    }

    // Whatever's left of the job, at once (the view shut, a reload, or it's done).
    void FinishCraft()
    {
        if (_job == null) return;
        Say(CraftStage.Made, _job);
        Drawing = false;
        VirusInventory inv = Inv;
        if (inv && _genome)
        {
            for (int i = _step; i < _plan.Count; i++) inv.TakeFrom(_plan[i].slot, _plan[i].amount - (i == _step && _phase == Phase.Suck ? _taken : 0f));
            if (!_deliveredJob) Crafting.Deliver(_job, inv, _genome, _outMount != null ? inv.ring.IndexOf(_outMount) : -1);
        }
        _job = null;
        _outMount = null;
        _hubFill = 0f;
        if (!float.IsNaN(_nozzle)) _idle = _nozzle; // the idle drift carries on from where it stopped (it used to whip round)
        _nozzleVel = 0f;
    }

    void DrawCrafter(float e, float now)
    {
        Crafting crafting = Recipes;
        float k = Smooth(Mathf.Clamp01(e * 1.4f));
        if (!crafting || k <= 0f || float.IsNaN(_nozzle)) return;
        float hub = HubSize * k, pulse = 0.5f + 0.5f * Mathf.Sin(now * 10f);
        Color body = Alpha(Tint(Line, 0.2f), 1f);

        // The nozzle, under the hub (flush with the mounts' inner ends when out): a tapered arm, a channel, a lip at the tip.
        Vector2 nd = Rotate(_entry, _nozzle), across = Perp(nd);
        float reach = hub * 0.9f + (Rim - Len - 0.012f - HubSize * 0.9f) * _nozzleOut * k;
        Taper(nd * (hub * 0.5f), nd * reach, 0.036f * k, 0.024f * k, _outline);
        Color channel = Color.Lerp(body, Tint(_glow, 0.8f + 0.4f * pulse), _work), lip = Color.Lerp(_outline, Color.Lerp(_glow, Color.white, pulse), _work);
        Quad(nd * (hub * 0.5f), nd * (reach - 0.008f), 0.02f * k, channel, channel);
        Quad(nd * reach + across * 0.032f * k, nd * reach - across * 0.032f * k, 0.013f * k, lip, lip);

        // Material sucked from a bar down the spoke into the hub.
        Mount flowing = _job != null && _phase == Phase.Suck && _step < _plan.Count ? StoreMount(_plan[_step].slot) : null;
        if (flowing != null)
        {
            Vector2 d = Spoke(flowing), side = Perp(d);
            float outer = Rim - Len * Mathf.Max(LookOf(flowing).fill, 0.02f), inner = hub * 0.6f;
            for (float a = Mathf.Repeat(now * 0.9f, 0.045f); a <= outer - inner; a += 0.045f)
            {
                float x = outer - a, edge = Mathf.Min(Mathf.Clamp01((x - inner) / 0.04f + 0.2f), Mathf.Clamp01(a / 0.04f + 0.2f));
                Disc(d * x + side * (Mathf.Sin(x * 60f + now * 6f) * 0.006f), 0.016f * edge, Saturated(_suckColor), 12);
            }
        }

        // The hub: dark body, the mix it's drawn up filling it, a dial of ticks turning, its rim.
        Disc(Vector2.zero, hub, body, 40);
        if (_hubFill > 1e-3f) Disc(Vector2.zero, hub * 0.58f * Mathf.Sqrt(Mathf.Clamp01(_hubFill)), Alpha(Saturated(_hubColor), 0.9f), 32);
        Color tick = Alpha(Line, _job != null && _phase != Phase.Turn ? 0.95f : 0.6f);
        for (int t = 0; t < 12; t++)
        {
            Vector2 d = Rotate(Vector2.up, _spin + t * 30f);
            Quad(d * (hub * 0.64f), d * (hub * (t % 3 == 0 ? 0.86f : 0.78f)), 0.009f * k, tick, tick);
        }
        Ring(Vector2.zero, hub, 0.012f * k, _onHub || _menu ? Live : _outline, 48);
        if (_onHub && _job == null) Ring(Vector2.zero, hub * 1.2f, 0.006f, Alpha(Live, 0.5f + 0.4f * pulse), 48);
        if (_menuShown <= 0f) return;

        // The menu: discs with the recipe's glyph and cost pips (lit for what you have). Makeable: lit in its colour with
        // a breathing green ring. Not: dark, grey, slashed red, missing pips as hollow red rings.
        VirusInventory inv = Inv;
        List<Crafting.Recipe> recipes = crafting.recipes;
        for (int i = 0, n = Options(recipes.Count); i < n; i++)
        {
            OptionPlace(i, out Vector2 c, out float r);
            if (r <= 0.003f) continue;
            Crafting.Recipe rec = recipes[i];
            bool can = i < _optionCan.Count && _optionCan[i], hot = i == _option;
            if (hot) r *= 1.12f;
            Color col = can ? Saturated(rec.color) : Color.Lerp(Saturated(rec.color), body, 0.5f); // can't: its own colour, dimmed (still recognizable)
            float sc = r / 0.085f, breathe = 0.5f + 0.5f * Mathf.Sin(now * 4f + i);
            Disc(c, r, can ? Color.Lerp(body, col, hot ? 0.4f : 0.22f) : Tint(body, 0.6f), 32);
            Ring(c, r, (hot ? 0.012f : 0.008f) * Mathf.Min(sc, 1f), hot && can ? Color.white : col, 40);
            if (can) Ring(c, r * (1.1f + 0.03f * breathe), 0.005f, Alpha(Live, 0.45f + 0.4f * breathe), 40);
            DrawGlyph(rec.glyph, c + Vector2.up * (r * 0.12f), r * 0.5f, col, i, hot ? now : 0f);
            int pips = 0, pip = 0; // one per quarter bar
            foreach (Crafting.Cost cost in rec.costs) pips += Pips(cost);
            pips = Mathf.Min(pips, 8);
            float step = 0.017f * sc, x0 = -(pips - 1) * 0.5f * step;
            foreach (Crafting.Cost cost in rec.costs)
            {
                float have = inv ? inv.Total(cost.substance.name) : 0f;
                for (int p = 0, count = Pips(cost); p < count && pip < pips; p++, pip++)
                {
                    Vector2 pp = c + new Vector2(x0 + pip * step, -0.058f * sc);
                    if (have >= Mathf.Min((p + 1) * PipUnits, cost.amount) - 1e-3f) Disc(pp, 0.0065f * sc, Saturated(cost.substance.color), 10);
                    else Ring(pp, 0.0058f * sc, 0.0022f * sc, TerminalUI.Blood, 12);
                }
            }
        }
    }

    // Words on the synthesizer (the user: "I don't even know what I could craft"): "CRAFT" under the hub while its menu
    // is shut, and under every recipe disc its name and cost, each amount in its substance's colour (red when short).
    [System.NonSerialized] List<Text> _craftLabels;
    [System.NonSerialized] Text _hubLabel;
    float _labelsAt;

    void PlaceCraftLabels(float open, float now)
    {
        Crafting crafting = Recipes;
        _craftLabels ??= new List<Text>();
        if (!_hubLabel) _hubLabel = CraftLabel(11);
        bool hubShown = crafting && _job == null && _menuShown < 0.5f && open > 0.01f;
        _hubLabel.enabled = hubShown;
        if (hubShown)
        {
            _hubLabel.text = "CRAFT";
            _hubLabel.color = Alpha(_onHub ? Live : Line, open * (1f - _menuShown * 2f));
            _hubLabel.rectTransform.anchoredPosition = _sphere + Vector2.down * ((HubSize + 0.06f) * _sphereR);
        }
        int n = crafting && _menuShown > 0f ? Options(crafting.recipes.Count) : 0;
        while (_craftLabels.Count < n) _craftLabels.Add(CraftLabel(12));
        bool rebuild = now >= _labelsAt;
        if (rebuild) _labelsAt = now + 0.25f;
        VirusInventory inv = Inv;
        for (int i = 0; i < _craftLabels.Count; i++)
        {
            Text t = _craftLabels[i];
            bool on = i < n;
            t.enabled = on;
            if (!on) continue;
            OptionPlace(i, out Vector2 c, out float r);
            Crafting.Recipe rec = crafting.recipes[i];
            if (rebuild || string.IsNullOrEmpty(t.text))
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("<b>").Append(rec.name).Append("</b>\n");
                for (int k = 0; k < rec.costs.Length; k++)
                {
                    Crafting.Cost cost = rec.costs[k];
                    bool enough = inv && inv.Total(cost.substance.name) >= cost.amount - 1e-3f;
                    Color cc = enough ? Saturated(cost.substance.color) : TerminalUI.Blood;
                    if (k > 0) sb.Append("  ");
                    sb.Append("<color=#").Append(ColorUtility.ToHtmlStringRGB(cc)).Append('>')
                      .Append(Big(Stores.Bars(cost.amount), t)).Append(' ').Append(cost.substance.code).Append("</color>");
                }
                t.text = sb.ToString();
            }
            float shown = Mathf.Clamp01(r / Mathf.Max(_places[i].z, 1e-4f)) * _menuShown * open;
            t.color = Alpha(i == _option ? Live : Ink, shown);
            // Outside the disc, away from the hub: over it in the upper half, under it in the lower (hung below every
            // disc, the upper one's label lay across the next disc: "hard to read and bad overlap").
            bool above = c.y > 1e-4f;
            t.alignment = above ? TextAnchor.LowerCenter : TextAnchor.UpperCenter;
            t.rectTransform.pivot = new Vector2(0.5f, above ? 0f : 1f);
            t.rectTransform.anchoredPosition = _sphere + (c + (above ? Vector2.up : Vector2.down) * (r + 0.03f)) * _sphereR;
        }
    }

    Text CraftLabel(int size)
    {
        Text t = TerminalUI.Label("Craft Label", _canvasRect, Vector2.zero, new Vector2(140f, size * 2.6f + 6f), _font, size, Ink, TextAnchor.UpperCenter);
        BottomLeft(t.rectTransform);
        t.rectTransform.pivot = new Vector2(0.5f, 1f);
        t.supportRichText = true;
        t.raycastTarget = false;
        t.verticalOverflow = VerticalWrapMode.Overflow;
        return t;
    }

    const float PipUnits = Stores.Bar / 4f; // a cost pip = a quarter bar
    static int Pips(Crafting.Cost cost) => Mathf.Max(1, Mathf.CeilToInt(cost.amount / PipUnits - 1e-3f));

    // An amount in bars set bigger than the text round it (the user: fractions should read bigger).
    static string Big(string bars, Text around) => "<size=" + Mathf.RoundToInt(around.fontSize * 1.35f) + ">" + bars + "</size>";

    // A recipe's picture (Crafting.Glyph) on 'c', 's' its half size (radii), flat in one colour so each reads by shape;
    // 't' runs while pointed at (it comes alive a little). A new glyph = one case; anything without one is a strand.
    void DrawGlyph(Crafting.Glyph glyph, Vector2 c, float s, Color col, int seed, float t)
    {
        switch (glyph)
        {
            case Crafting.Glyph.Burst: // lysis: a core blown apart, rays long and short
                Disc(c, s * 0.26f * (1f + 0.15f * Mathf.Sin(t * 9f)), col, 16);
                for (int j = 0; j < 8; j++)
                {
                    Vector2 d = Rotate(Vector2.up, j * 45f + t * 40f);
                    Taper(c + d * (s * 0.42f), c + d * (s * (j % 2 == 0 ? 1f : 0.72f)), s * 0.12f, 0f, col);
                }
                break;
            case Crafting.Glyph.Tendrils: // blight: a blot with roots branching out, creeping when pointed at
                float creep = 1f + 0.12f * Mathf.Sin(t * 4f);
                Disc(c, s * 0.24f, col, 14);
                for (int j = 0; j < 5; j++)
                {
                    float a0 = j * 72f + 15f * Mathf.Sin(j * 2.3f);
                    Vector2 d0 = Rotate(Vector2.up, a0), d1 = Rotate(Vector2.up, a0 + (j % 2 == 0 ? 28f : -24f)), knee = c + d0 * (s * 0.55f);
                    Taper(c + d0 * (s * 0.15f), knee, s * 0.13f, s * 0.08f, col);
                    Taper(knee, knee + d1 * (s * 0.42f * creep), s * 0.08f, 0f, col);
                    Taper(knee, knee + Rotate(d1, j % 2 == 0 ? -62f : 58f) * (s * 0.3f * creep), s * 0.06f, 0f, col); // a side root
                }
                break;
            default: // a plain strand
                float sc = s / 0.042f;
                var spine = new Spine { root = c - Vector2.up * (0.15f * 0.285f * sc), along = Vector2.up, across = Vector2.right,
                                        stretch = 0.285f * sc, scale = 0.5f * sc };
                Helix(spine, 0f, 0.3f, 0.06f, 17 + seed, col);
                break;
        }
    }
}
