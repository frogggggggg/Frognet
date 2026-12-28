using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;

/// <summary>
/// Player controller: input -> Organism intent, camera modes, the grounded WorldButton (hold F: drill -> focus), the
/// rope's mouse controls, and focus mode's clicks (one pick list: rope bases -> RopeRadialMenu, the head -> GenomeView,
/// chunk cores -> extraction, the nucleus -> NucleusView). The mouse belongs to CommandMode while it's on.
/// Notes: Creatures/CLAUDE.md (VirusMovement), Player/CLAUDE.md.
/// </summary>
[DefaultExecutionOrder(-10)] // write intent before Organism reads it
[RequireComponent(typeof(Organism))]
public class VirusMovement : MonoBehaviour
{
    [Tooltip("Movement is relative to this. Falls back to Camera.main.")] public Transform cameraTransform;
    public UniversalCamera[] cameraRigs;
    public UnityEvent onFocusModeEnter, onFocusModeExit;
    [Tooltip("Hold source for drilling. Shown only while grounded and not in Focus.")] public WorldButton groundedWorldButton;
    [Tooltip("Rope spool driven by the mouse. Empty: found on this object or a child.")] public VirusRope rope;
    // Screens made on first use (serialized: a script reload keeps them instead of making seconds).
    [HideInInspector] public RopeRadialMenu ropeMenu;
    [HideInInspector] public GenomeView headView;
    [HideInInspector] public InventoryView inventoryView;
    [HideInInspector] public CellReadout cellReadout;
    [HideInInspector] public NucleusView nucleusView;

    const string FlyingMode = "Flying", GroundedMode = "Grounded", FocusMode = "Focus"; // UniversalCamera modes
    const Key InventoryKey = Key.E, FocusKey = Key.F; // F only leaves focus (entering is the WorldButton's hold)
    const float ButtonGrace = 0.3f;     // s off the ground before the button hides (a hop or edge doesn't flicker it)
    const float DoubleClickTime = 0.3f; // s between two RMB clicks that make a tug
    const float ClickTime = 0.25f;      // RMB released within this is a click (cut at your end); held longer it reels
    // Focus picks, pixels from the thing's centre (the head: or its on-screen radius, if bigger).
    const float RopeBasePick = 40f, HeadPick = 40f, CorePick = 26f, NucleusPick = 30f;

    Organism _o;
    Transform _cam;
    Camera _view;
    Transform _viewFrom; // the _cam _view was looked up on (a miss isn't asked again every frame)
    string _cameraMode;
    Genome _genome;
    VirusInventory _inventory;
    int _pressedBase = -1; // rope base the current LMB press started on
    float _lastRmbClick = float.NegativeInfinity, _rmbDownAt, _groundedAt = -10f;
    bool _rmbTugged;   // this RMB press was a double click's second: not a click of its own
    bool _cutPending;  // an RMB click: cut once it's clearly not the first of a double
    bool _lmbConsumed; // this LMB press took a rope end: no paying out, raising or anchoring
    bool _freedCursor; // the open inventory freed the cursor (out of focus)
    [System.NonSerialized] bool _awake;

    public Organism Organism => _o ? _o : _o = GetComponent<Organism>();
    public VirusInventory Inventory => _inventory ? _inventory : _inventory = VirusInventory.Of(this);
    public bool IsGrounded => Organism.InState(Organism.grounded);

    /// <summary>Editor tests (LegShot): a world-space move that replaces the keys while non-zero.</summary>
    public static Vector3 DebugMove;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetDebugMove() => DebugMove = Vector3.zero;
    public bool IsFocusMode => Organism.InState(Organism.grounded.focus);
    /// <summary>Escape would close something of ours (focus, the rope menu, the head view): the pause menu waits.</summary>
    public bool ClaimsEscape => IsFocusMode || MenuOpen || ViewOpen;
    /// <summary>A strand is going down the drill: the virus stays in focus until it's delivered.</summary>
    public bool Injecting => headView && headView.Injecting;
    public float speed => Organism.speed;
    public float totalSpeed => Organism.totalSpeed;

    bool MenuOpen => ropeMenu && ropeMenu.IsOpen;
    bool ViewOpen => headView && headView.IsOpen;
    bool NucleusOpen => nucleusView && nucleusView.IsOpen;
    // Extracting holds the head view open (the flow into the stores shows there): a click off it, a rope base or a
    // nucleus can't shut it; closing it on purpose (E, Escape, leaving focus) does, and stops extracting.
    bool Extracting => ResourceField.Any && ResourceField.Instance && ResourceField.Instance.IsExtractingInto(Inventory);
    bool HeldOpen => ViewOpen && Extracting;

    void Awake()
    {
        _awake = true;
        if (!rope) rope = GetComponentInChildren<VirusRope>(true);
        RefreshButton();
    }

    void Start() => EnsureViews(); // the corner readout is always up

    // Subscribed here: a script reload drops subscribers and re-runs only OnEnable (the states come back as new objects).
    /// <summary>The local player's controller: the enabled one (the scene's; in a session your own PlayerNet, the scene
    /// one inactive). Use this, never a cached FindAnyObjectByType: a cache kept the deactivated scene player in a
    /// session (the wake, shoals and specks parted round where it was left).</summary>
    public static VirusMovement Local { get; private set; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetLocal() => Local = null;

    void OnEnable()
    {
        Local = this;
        VirusLook.Apply(gameObject, VirusLook.Mine); // your colours (the menu's CUSTOMIZE)
        _o = GetComponent<Organism>();
        _o.StateChanged += OnStateChanged;
        _o.grounded.tethering.slam.Impact += OnTetherImpact;
        if (_awake) return;
        _awake = true;
        EnsureViews(); // after a reload: the views lost their binding
    }

    void OnDisable()
    {
        if (Local == this) Local = null;
        _o.StateChanged -= OnStateChanged;
        _o.grounded.tethering.slam.Impact -= OnTetherImpact;
        UniversalCamera.PointerCaptured = false;
        if (_freedCursor && !CommandMode.Active) UniversalCamera.FreeCursor = false;
        _freedCursor = false;
        if (rope) { rope.HoveredBase = -1; rope.ShowBaseCores = false; }
        _pressedBase = -1;
    }

    void OnTetherImpact() { if (rope) rope.PlaceAnchor(); }

    void Update()
    {
        if (TerminalMenu.AnyOpen) return; // a menu's clicks and keys aren't ours
        if (!_cam) _cam = cameraTransform ? cameraTransform : Camera.main ? Camera.main.transform : null;
        RefreshButton(); // toggles only on mismatch, so an active hold is never reset
        bool focus = IsFocusMode, commanding = CommandMode.Active;
        // Injecting holds it in focus until the strand is in: no leaving, jumping, menus or clicks (only leaving the
        // surface, the cell bursting or dying ends focus, which cancels it: OnStateChanged).
        bool injecting = focus && Injecting;
        if (!injecting) UpdateInventoryKey(focus, commanding);
        if (!focus && !commanding) UpdateEmoteKeys();
        bool captured = UpdatePicks(focus, commanding, injecting);
        if (!ViewOpen && Extracting) ResourceField.Instance.StopExtracting(Inventory); // closing the head view stops it
        UpdateCursor(focus);
        UniversalCamera.PointerCaptured = commanding || !injecting && captured;

        if (focus)
        {
            SetRope(false, false);
            if (rope) rope.PhantomEnd = -1;
            if (commanding || injecting) return;
            Keyboard k = CommandLine.Keys;
            if (ActionPressed()) { ExitFocusMode(); _o.Press(Intent.Jump); } // the quick way out: Jumping outranks Grounded
            else if (k != null && k[FocusKey].wasPressedThisFrame) ExitFocusMode();
            else if (k != null && k.escapeKey.wasPressedThisFrame) // closes the menu or a view first
            {
                if (MenuOpen) ropeMenu.Close();
                else if (ViewOpen) headView.Close();
                else if (NucleusOpen) nucleusView.Close();
                else ExitFocusMode();
            }
            return;
        }

        bool grounded = IsGrounded;
        Vector3 forward = _cam ? _cam.forward : Vector3.forward, up = _cam ? _cam.up : Vector3.up, right = _cam ? _cam.right : Vector3.right;
        _o.aimForward = forward;
        _o.aimUp = up;
        if (grounded)
        {
            // Screen-relative on the surface's tangent plane. Right from the camera's own right, NOT Cross(normal,
            // forward): that flips left/right whenever the surface faces away (the far side of a cell).
            Vector3 n = _o.grounded.surface.Normal, f = Vector3.ProjectOnPlane(forward, n);
            if (f.sqrMagnitude < 1e-4f) f = Vector3.ProjectOnPlane(up, n); // looking straight down the normal
            f.Normalize();
            Vector3 r = Vector3.ProjectOnPlane(right, n);
            right = r.sqrMagnitude > 1e-4f ? r.normalized : Vector3.Cross(n, f);
            forward = f;
        }
        Vector2 input = ReadMove();
        _o.Move = forward * input.y + right * input.x; // Move clamps to length 1: diagonals aren't faster
        if (DebugMove != Vector3.zero) _o.Move = DebugMove;
        WorldButton b = groundedWorldButton;
        _o.Hold(Intent.Drill, !OnVesselWall && b && b.IsHolding ? Mathf.Max(b.HoldProgress, 1e-4f) : 0f);
        if (ActionPressed()) _o.Press(grounded ? Intent.Jump : Intent.Charge);
        UpdateRope(grounded, commanding);
    }

    // LMB: with nothing held and an end in reach (loose, or anchored from closer in; shown as a phantom) takes it;
    // otherwise pays out (grounded: raises too, a tap slams + anchors). RMB held reels in, an RMB click cuts the rope at
    // your end, double RMB tugs. Reeling / paying out leans the body so the mouth follows the rope.
    void UpdateRope(bool grounded, bool commanding)
    {
        Mouse m = commanding || ViewOpen ? null : Mouse.current; // command mode / the open inventory has the mouse
        bool lmb = m != null && m.leftButton.isPressed, rmb = m != null && m.rightButton.isPressed;
        if (!lmb) _lmbConsumed = false;
        float now = Time.time;
        if (rope)
        {
            bool held = rope.HasRopeAttachedToPlayer;
            int phantom = held ? -1 : rope.LooseEndInReach();
            if (!held && phantom < 0) phantom = rope.BaseEndInReach();
            rope.PhantomEnd = phantom;
            if (phantom >= 0 && m != null && m.leftButton.wasPressedThisFrame) { rope.GrabEnd(phantom); _lmbConsumed = true; }

            if (m != null && m.rightButton.wasPressedThisFrame)
            {
                _rmbDownAt = now;
                _rmbTugged = now - _lastRmbClick <= DoubleClickTime;
                if (_rmbTugged)
                {
                    _cutPending = false; // the first click was half of this double, not a cut
                    rope.Tug();
                    _lastRmbClick = float.NegativeInfinity; // a third click starts a new pair
                }
            }
            if (m != null && m.rightButton.wasReleasedThisFrame && !_rmbTugged && now - _rmbDownAt <= ClickTime) { _lastRmbClick = now; _cutPending = true; }
            if (_cutPending && now - _lastRmbClick > DoubleClickTime) { _cutPending = false; rope.ReleaseHeld(); }
        }

        _o.Hold(Intent.Tether, grounded && lmb && !_lmbConsumed ? 1f : 0f);
        bool payOut = lmb && !_lmbConsumed && (!grounded || _o.grounded.tethering.slam.Committed);
        if (rope && payOut) rope.StartFromSpool();
        SetRope(rmb, payOut);
        if (rope && rope.LeanRequest(out Vector3 mouth, out Vector3 toward, out float pull)) _o.Lean(mouth, toward, pull);
    }

    void SetRope(bool reel, bool feed)
    {
        if (!rope) return;
        rope.reel = reel;
        rope.feed = feed;
    }

    // Focus clicks as one pick list, highest first: rope bases, the head, chunk cores, the nucleus. The first under the
    // pointer is hovered and takes the click; a click elsewhere (not on UI) closes what's open (but HeldOpen). The
    // menu, head view and nucleus view close each other. Returns whether the pointer is ours (no drag-to-look).
    bool UpdatePicks(bool focus, bool commanding, bool injecting)
    {
        bool picking = focus && !commanding && !injecting;
        Mouse m = Mouse.current;
        Camera cam = ViewCamera;
        bool clicked = m != null && m.leftButton.wasPressedThisFrame, held = m != null && m.leftButton.isPressed;
        bool overUI = PointerOverUI(), click = clicked && !overUI;
        Vector2 at = m != null ? m.position.ReadValue() : default;
        bool free = picking && m != null && cam && !overUI && (!held || clicked);
        if (!_genome) _genome = Genome.Of(this); // not ??=: Unity's fake null
        ResourceField field = ResourceField.Any ? ResourceField.Instance : null;

        int baseAt = free && rope && !HeldOpen ? rope.BaseAt(cam, at, RopeBasePick) : -1;
        bool head = free && baseAt < 0 && OverHead(cam, at);
        ResourceChunk core = free && baseAt < 0 && !head && field ? field.CoreAt(cam, at, CorePick) : null;

        if (!injecting) // rope bases: hover grows one; a click opens the rope menu there
        {
            if (rope) rope.ShowBaseCores = focus && !commanding; // a glowing core in each says it can be clicked
            if (!held || !picking) _pressedBase = -1;
            if (click && baseAt >= 0)
            {
                if (!ropeMenu) ropeMenu = RopeRadialMenu.Create();
                if (ViewOpen) headView.Close();
                ropeMenu.Open(rope, baseAt, cam);
                _pressedBase = baseAt;
            }
            else if (MenuOpen && (!picking || click)) ropeMenu.Close();
            if (rope) rope.HoveredBase = baseAt >= 0 ? baseAt : _pressedBase >= 0 ? _pressedBase : MenuOpen ? ropeMenu.Handle : -1;

            // The head: a click opens the head view (out of focus only E does: there's no drill, strands only load).
            if (headView) headView.CanInject = focus && !commanding;
            if (click && head)
            {
                EnsureViews();
                if (MenuOpen) ropeMenu.Close();
                headView.Open(_genome, cam);
            }
            else if (click && ViewOpen && !(picking && HeldOpen)) headView.Close();
            if (_genome) _genome.Hovered = head || ViewOpen; // grows while pointed at, stays grown while open
        }

        if (field) // chunk cores in reach show in focus; a click starts (or stops) extracting, opening the head view
        {
            if (picking || injecting) field.ShowCores(_o);
            field.Hovered = core;
            if (click && core)
            {
                field.ToggleExtract(core, Inventory, _o);
                if (core.Extractor == Inventory) OpenInventory();
            }
        }

        // The cell stood on shows its insides and its stats; a click on its nucleus opens it (again, or elsewhere, closes).
        CellInterior cell = focus ? CellInterior.For(_o.Surface) : null, nucleus = null;
        if (NucleusOpen && (nucleusView.Cell != cell || ViewOpen || MenuOpen)) nucleusView.Close();
        if (cell) CellInteriorView.Show(cell);
        if (cell || cellReadout)
        {
            if (!cellReadout) cellReadout = CellReadout.Create();
            cellReadout.Show(NucleusOpen ? null : cell, cam);
        }
        if (cell)
        {
            CellInteriorView view = CellInteriorView.Instance;
            bool open = free && baseAt < 0 && !head && !core && !HeldOpen;
            if (open) nucleus = view.NucleusAt(cam, at, NucleusPick);
            if (click && picking && !HeldOpen && baseAt < 0 && !head && !core)
            {
                if (nucleus && !(NucleusOpen && nucleusView.Cell == nucleus))
                {
                    if (ViewOpen) headView.Close();
                    if (MenuOpen) ropeMenu.Close();
                    if (!nucleusView) nucleusView = NucleusView.Create();
                    nucleusView.Open(nucleus, cam);
                }
                else if (NucleusOpen) nucleusView.Close();
            }
            view.Hovered = nucleus;
            view.Opened = NucleusOpen ? nucleusView.Cell : null;
        }

        return baseAt >= 0 || _pressedBase >= 0 || head || core || nucleus || headView && headView.Dragging ||
               (MenuOpen || ViewOpen || NucleusOpen) && PointerOverUI();
    }

    bool OverHead(Camera cam, Vector2 pointer)
    {
        Vector3 centre = _genome.HeadSphere(out float radius), screen = cam.WorldToScreenPoint(centre);
        if (screen.z <= 0f) return false;
        float reach = Mathf.Max(HeadPick, Vector2.Distance(screen, cam.WorldToScreenPoint(centre + cam.transform.right * radius)));
        return Vector2.Distance(screen, pointer) <= reach;
    }

    // ---------------- inventory (the head view) ----------------

    void UpdateInventoryKey(bool focus, bool commanding)
    {
        Keyboard k = CommandLine.Keys;
        if (k == null) return;
        if (commanding) { if (ViewOpen && !focus) headView.Close(); return; } // the command mode takes the cursor
        if (k[InventoryKey].wasPressedThisFrame && !ViewOpen) OpenInventory();
        else if (ViewOpen && (k[InventoryKey].wasPressedThisFrame || !focus && k.escapeKey.wasPressedThisFrame)) headView.Close();
    }

    /// <summary>Debug (ShotRequest "head"): open the head view, with the synthesizer's menu out.</summary>
    public void DebugOpenHead() { OpenInventory(); if (headView) headView.DebugMenu(true); }

    void OpenInventory()
    {
        Camera cam = ViewCamera;
        if (ViewOpen || !cam) return;
        EnsureViews();
        if (MenuOpen) ropeMenu.Close();
        headView.CanInject = IsFocusMode;
        headView.Open(_genome, cam);
    }

    void EnsureViews()
    {
        if (!headView) headView = GenomeView.Create();
        if (!inventoryView) inventoryView = InventoryView.Create();
        headView.Inventory = Inventory;
        if (!_genome) _genome = Genome.Of(this);
        inventoryView.Bind(headView, Inventory, _genome);
    }

    // Out of focus the open inventory needs a pointer: freed while it's open (unless the command mode already has it).
    void UpdateCursor(bool focus)
    {
        bool want = ViewOpen && !focus;
        if (want == _freedCursor) return;
        _freedCursor = want;
        if (want) UniversalCamera.FreeCursor = true;
        else if (!CommandMode.Active) UniversalCamera.FreeCursor = false;
    }

    Camera ViewCamera
    {
        get
        {
            // Try*: _cam is usually a rig without a Camera, and a missed GetComponent allocates an error in the editor.
            if (_viewFrom != _cam || ((object)_view != null && !_view)) // another rig, or its Camera destroyed
            {
                _viewFrom = _cam;
                _view = null;
                if (_cam) _cam.TryGetComponent(out _view);
            }
            return _view ? _view : Camera.main;
        }
    }

    // The head / nucleus views are asked directly: their click catchers are invisible images the EventSystem can skip.
    bool PointerOverUI()
    {
        if (EventSystem.current && EventSystem.current.IsPointerOverGameObject()) return true;
        if (Mouse.current == null) return false;
        Vector2 at = Mouse.current.position.ReadValue();
        return ViewOpen && headView.Covers(at) || NucleusOpen && nucleusView.Covers(at);
    }

    static Vector2 ReadMove()
    {
        Keyboard k = CommandLine.Keys;
        Vector2 v = k == null ? Vector2.zero
            : new Vector2((k.dKey.isPressed ? 1f : 0f) - (k.aKey.isPressed ? 1f : 0f), (k.wKey.isPressed ? 1f : 0f) - (k.sKey.isPressed ? 1f : 0f));
        if (Gamepad.current != null) v += Gamepad.current.leftStick.ReadValue();
        return Vector2.ClampMagnitude(v, 1f);
    }

    static bool ActionPressed() =>
        (CommandLine.Keys != null && CommandLine.Keys.spaceKey.wasPressedThisFrame) ||
        (Gamepad.current != null && Gamepad.current.buttonSouth.wasPressedThisFrame);

    // ---------------- focus, button, camera ----------------

    public bool OnVesselWall => _o && _o.OnSurface && _o.grounded.surface.nav.Surface && _o.grounded.surface.nav.Surface.isVesselWall;

    /// <summary>Request Focus; Drilling plays the slam first. Hooked to the WorldButton's completion event (scene).</summary>
    public void EnterFocusMode()
    {
        if (IsGrounded && !OnVesselWall && !IsFocusMode) _o.Press(Intent.Focus);
    }

    public void ExitFocusMode()
    {
        if (_o.Driven) { if (IsFocusMode) _o.Press(Intent.Focus); } // predicted: a press out (the sim owns the hold)
        else _o.Hold(Intent.Focus, 0f);
        _o.grounded.drilling.slam.Cancel();
    }

    // Emotes (Creatures/Emotes.cs): number key n plays Emotes.All[n] (1-9), out of focus and command mode.
    void UpdateEmoteKeys()
    {
        Keyboard k = CommandLine.Keys;
        if (k == null) return;
        for (int i = 1; i < Emotes.All.Length && i <= 9; i++)
            if (k[Key.Digit1 + (i - 1)].wasPressedThisFrame) _o.PlayEmote(i);
    }

    void OnStateChanged(OrganismState previous, OrganismState current)
    {
        OrganismState focus = _o.grounded.focus;
        bool wasFocus = previous != null && previous.Is(focus), isFocus = current != null && current.Is(focus);
        bool grounded = current != null && current.Is(_o.grounded);
        if (!grounded) // nothing focus-related survives leaving the surface
        {
            _o.Hold(Intent.Focus, 0f);
            _o.Hold(Intent.Drill, 0f);
            _o.Hold(Intent.Tether, 0f);
        }
        if (wasFocus && !isFocus && headView) headView.CancelInjection(); // knocked out of focus (cell burst, seized, died)
        if (wasFocus != isFocus && ViewOpen) headView.Close(); // injecting vs loading changes: start over
        if (wasFocus && !isFocus) onFocusModeExit?.Invoke(); // reverse the screen effect before the camera moves
        RefreshButton();
        string mode = isFocus ? FocusMode : grounded ? GroundedMode : FlyingMode;
        if (mode != _cameraMode && cameraRigs != null) // only on a change: substate swaps don't restart rig transitions
        {
            _cameraMode = mode;
            foreach (UniversalCamera rig in cameraRigs) if (rig) rig.SetMode(mode);
        }
        if (isFocus && !wasFocus) onFocusModeEnter?.Invoke();
    }

    // Shown only while grounded and not focused (Show resets a hold: only on a mismatch). Off the ground for a moment
    // (an edge, a hop) keeps it up: hiding re-popped it and reset the hold.
    void RefreshButton()
    {
        WorldButton b = groundedWorldButton;
        if (!b) return;
        bool grounded = IsGrounded && !OnVesselWall;
        if (grounded) _groundedAt = Time.unscaledTime;
        bool want = !IsFocusMode && (grounded || b.IsVisible && Time.unscaledTime - _groundedAt < ButtonGrace);
        if (want != b.IsVisible) b.SetVisible(want);
    }
}
