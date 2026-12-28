using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using UI = TerminalUI;
using Typed = TerminalUI.Typed;
using Job = CommandBoard.Job;
using Group = CommandBoard.Group;
using Squad = CommandBoard.Squad;
using Task = CommandBoard.Task;
using Link = CommandBoard.Link;

/// <summary>
/// RTS-style command mode (Q toggles, Escape leaves): the cursor comes free and the mouse selects and commands. Boxes
/// fitted to shapes (hovered blue, selected yellow, group members in their group's colour); a radial menu on the
/// selection saves it as a squad / task; each group gets a world tag; dragging links squads to tasks (or straight onto
/// things) and chains tasks; the link menu sets the job and mode; the tasking board along the bottom shows the web.
/// Everything is drawn on one screen-space canvas (TerminalUI) and hit-tested here, not by the EventSystem. The plan
/// itself is CommandBoard. Creates itself on play.
/// </summary>
public class CommandMode : MonoBehaviour, ISerializationCallbackReceiver
{
    const Key ToggleKey = Key.Q;
    // Drag vs click (pixels); radial menus' entry distance; boxes' least size and padding (1080p pixels); typing speed.
    const float DragThreshold = 6f, MenuRadius = 130f, MinBox = 10f, BoxPadding = 3f, TypeSpeed = 120f,
                DoubleClickTime = 0.32f, DoubleClickSlop = 14f;
    const float ChipW = 150f, ChipH = 36f, ColumnGap = 70f, RowGap = 14f, BoardPad = 18f, TitleH = 26f,
                MinBoardW = 560f, MinBoardH = 110f, EntryW = 210f, EntryH = 50f, LinkEntryW = 132f, LinkEntryH = 30f,
                TagH = 24f, TagX = 18f, LineReach = 7f, SegmentGap = 3f;
    // The link menu's entries: one per job, then spread, focus, unlink (a new Job gets its segment by itself).
    static readonly int Jobs = CommandBoard.AllJobs.Length, SplitEntry = Jobs, OneEntry = Jobs + 1, UnlinkEntry = Jobs + 2,
                        LinkEntries = Jobs + 3;
    static readonly Color Selected = new Color(1f, 0.92f, 0.2f, 1f), Unavailable = new Color(0.55f, 0.58f, 0.62f, 0.45f),
                          HotFill = new Color(UI.Panel.r + 0.05f, UI.Panel.g + 0.12f, UI.Panel.b + 0.1f, UI.Panel.a);
    static readonly string[] LinkLabels = MakeLinkLabels(); // static-ok: constant table, by job * 2 + one at a time

    static string[] MakeLinkLabels()
    {
        var l = new string[Jobs * 2];
        for (int i = 0; i < l.Length; i++) l[i] = CommandBoard.Name(CommandBoard.AllJobs[i / 2]) + "  //  " + CommandBoard.ModeName(i % 2 == 1);
        return l;
    }

    static Color JobColor(Job j) => j == Job.Attack ? UI.Blood : j == Job.Extract ? UI.Live : UI.Line;

    /// <summary>The command mode is on: the mouse selects and commands (VirusMovement leaves it alone).</summary>
    public static bool Active { get; private set; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => Active = false;

    Camera _cam;
    readonly List<Selectable> _selection = new List<Selectable>();
    readonly HashSet<Selectable> _chosen = new HashSet<Selectable>(); // _selection, for lookups
    Selectable _hovered, _labelled;
    float _nextScan;

    // The current press. Group: a board node or world tag; Close: a tag's X; Agents: a selected agent in the world (a
    // drag from it links the selected agents straight onto something).
    enum Press { None, World, Menu, Group, Close, Line, Agents }
    Press _press;
    Vector2 _pressAt, _lastClickPos;
    bool _dragging, _pressOnTag, _doubleCandidate;
    Radial _pressRadial;
    int _pressEntry = -1;
    float _lastClickAt = -10f;
    object _pressEdge;
    // References into CommandBoard (serializable classes): never serialized, or a script reload would hand back copies.
    [System.NonSerialized] Group _pressGroup, _lastClickTagGroup;
    [System.NonSerialized] Selectable _lastClickSelectable;
    [System.NonSerialized] Link _link;    // the link menu's
    [System.NonSerialized] Squad _noTask; // the link menu, open on a squad with no links

    class Entry
    {
        public string kind;
        public readonly List<Selectable> members = new List<Selectable>();
        public Group saved; // the group it was saved as
        public RectTransform rect;
        public Image fill, frame, leader;
        public Typed title, action;
    }
    // A radial menu: the selection by kind (_pick), or a link's settings (_linkMenu, compact: one centred line per
    // entry, in rows when all of them are open).
    class Radial
    {
        public RectTransform root, dial;
        public readonly List<Entry> entries = new List<Entry>();
        public int count;
        public bool open, compact;
        public float openedAt;
        public Vector2 at; // canvas units
        public Typed header;
        public Vector2 Size => compact ? new Vector2(LinkEntryW, LinkEntryH) : new Vector2(EntryW, EntryH);
        public bool Rows => compact && count == LinkEntries;
    }
    Radial _pick, _linkMenu;

    // A link (squad -> task) or chain (task -> task) line, on the board (board units) or in the world (canvas units).
    struct Edge
    {
        public object key; // the CommandBoard.Link or CommandBoard.Then (chain)
        public Vector2 a, b;
    }
    // Pooled line images for one view (the board or the world).
    class Lines
    {
        public RectTransform parent;
        public readonly List<Edge> edges = new List<Edge>();
        public readonly List<Image> bars = new List<Image>(), dots = new List<Image>();
        public readonly List<Text> labels = new List<Text>(); // world only
    }
    Lines _boardLines, _worldLines;

    // A group's board node (glides toward 'goal', board units from its bottom left) or world tag (name + count and an X,
    // in its colour, on the middle of its members).
    class Marker
    {
        public Group group;
        public RectTransform rect, x;
        public Image frame, fill, xFrame;
        public Text name, number, xText;
        public int count = int.MinValue; // on show (-1: done)
        public Vector2 goal;
        public float born;
        public bool shown;
    }
    readonly List<Marker> _chips = new List<Marker>(), _tags = new List<Marker>(), _shownTags = new List<Marker>();
    readonly Dictionary<Selectable, int> _rings = new Dictionary<Selectable, int>();
    readonly Dictionary<Group, int> _rank = new Dictionary<Group, int>();
    readonly Dictionary<Selectable, Rect> _boxes = new Dictionary<Selectable, Rect>(); // this frame's, on screen only
    readonly List<Image> _brackets = new List<Image>();
    int _bracketsUsed;
    bool _boardDirty = true;
    Vector2 _boardGoal = new Vector2(MinBoardW, MinBoardH);

    Canvas _canvas;
    RectTransform _canvasRect, _board, _boxRect, _boxLayer, _tagLayer;
    Image _dragLine;
    Text _hoverLabel, _boardHint;
    Typed _banner, _boardTitle;
    Font _font;
    Sprite _thin, _bold, _chamfer, _frame, _disc, _dialSprite;
    List<Object> _made = new List<Object>(); // not readonly: serialized, so a script reload keeps what to destroy

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        CommandBoard.Clear();
        Active = false;
        if (!FindAnyObjectByType<CommandMode>()) new GameObject("Command Mode").AddComponent<CommandMode>();
    }

    // The board is static (a script reload wipes it): kept here over the reload.
    [SerializeReference, HideInInspector] CommandBoard.Kept _keptBoard;
    void ISerializationCallbackReceiver.OnBeforeSerialize() { if (ScriptReload.Pending) _keptBoard = CommandBoard.Keep(); }
    void ISerializationCallbackReceiver.OnAfterDeserialize() { }

    void OnEnable()
    {
        CommandBoard.Changed += MarkBoard;
        if (_keptBoard != null) CommandBoard.Unkeep(_keptBoard); // back from a script reload
        _keptBoard = null;
    }

    void OnDisable()
    {
        CommandBoard.Changed -= MarkBoard;
        SetActive(false);
    }

    void MarkBoard() => _boardDirty = true;

    void OnDestroy()
    {
        foreach (Object o in _made) if (o) Destroy(o);
    }

    // ---------------- per frame ----------------

    void Update()
    {
        if (_canvas && _banner == null) // a play-mode script reload dropped the plain parts: build again on opening
        {
            Destroy(_canvas.gameObject);
            _canvas = null;
            _boardDirty = true;
        }
        if (TerminalMenu.AnyOpen) return;
        Mouse m = Mouse.current;
        Keyboard k = CommandLine.Keys;
        if (k != null && k[ToggleKey].wasPressedThisFrame) SetActive(!Active);
        if (Active && k != null && k.escapeKey.wasPressedThisFrame)
        {
            if (_linkMenu != null && _linkMenu.open) CloseRadial(_linkMenu);
            else if (_pick != null && _pick.open) CloseRadial(_pick);
            else SetActive(false);
        }
        if (Time.unscaledTime >= _nextScan) // now and then: new agents / cells, and finished work moved on
        {
            _nextScan = Time.unscaledTime + 1f;
            CommandBoard.Dispatch();
            if (Active) Scan();
        }

        if (!_canvas) return;
        if (_canvas.gameObject.activeSelf != Active) _canvas.gameObject.SetActive(Active);
        if (!Active) return;
        _cam = Camera.main;
        if (!_cam || m == null) return;

        float now = Time.unscaledTime;
        Vector2 mouse = m.position.ReadValue(), at = ToCanvas(mouse);
        bool shift = k != null && k.shiftKey.isPressed;
        if (_link != null && !CommandBoard.Has(_link) || _noTask != null && !CommandBoard.Squads.Contains(_noTask))
            CloseRadial(_linkMenu); // gone (a group removed, moved on)
        if (_boardDirty) SyncMarkers();
        FitBoxes();
        PlaceTags(mouse, now);
        CollectEdges();

        // What's under the cursor, top first: a menu entry, a board node, a world tag, a line, the world.
        Radial radial = null;
        int entry = EntryAt(_linkMenu, mouse);
        if (entry >= 0) radial = _linkMenu;
        else if ((entry = EntryAt(_pick, mouse)) >= 0) radial = _pick;
        Marker chip = radial == null ? MarkerAt(_chips, mouse) : null;
        Marker tag = radial == null && chip == null ? MarkerAt(_tags, mouse) : null;
        bool onX = tag != null && Over(tag.x, mouse);
        Group group = chip != null ? chip.group : tag?.group;
        bool overBoard = Over(_board, mouse);
        object edge = radial != null || group != null ? null
                    : overBoard ? EdgeAt(_boardLines.edges, at - BoardOrigin) : EdgeAt(_worldLines.edges, at);
        _hovered = radial == null && !overBoard && tag == null && edge == null ? Pick(mouse) : null;

        if (m.leftButton.wasPressedThisFrame)
        {
            _pressAt = mouse;
            _dragging = false;
            _doubleCandidate = !overBoard && !onX && now - _lastClickAt <= DoubleClickTime && (mouse - _lastClickPos).sqrMagnitude <= DoubleClickSlop * DoubleClickSlop;
            _press = radial != null ? Press.Menu : onX ? Press.Close : group != null ? Press.Group
                   : edge != null ? Press.Line : overBoard ? Press.None
                   : _hovered && _hovered.category == Selectable.Category.Agent && _chosen.Contains(_hovered) ? Press.Agents
                   : Press.World;
            _pressRadial = radial;
            _pressEntry = entry;
            _pressGroup = group;
            _pressOnTag = tag != null;
            _pressEdge = edge;
        }
        if (_press != Press.None && m.leftButton.isPressed && !_dragging && (mouse - _pressAt).magnitude > DragThreshold)
            _dragging = _press == Press.World || _press == Press.Group || _press == Press.Agents;

        if (m.leftButton.wasReleasedThisFrame)
        {
            if (_doubleCandidate && !_dragging)
            {
                _lastClickAt = -10f;
                _doubleCandidate = false;
                if (PingAt(mouse, _hovered ? _hovered : _lastClickSelectable, tag != null ? tag.group : _lastClickTagGroup))
                    CloseRadial(_pick);
            }
            else
            {
                switch (_press)
                {
                    case Press.Menu:
                        if (radial == _pressRadial && entry == _pressEntry) Activate(radial, entry);
                        break;
                    case Press.Close:
                        if (onX && tag.group == _pressGroup) CommandBoard.Remove(_pressGroup);
                        break;
                    case Press.Agents:
                        if (!_dragging) goto case Press.World;
                        Drop(CommandBoard.FindOrSave(SelectedOf(Selectable.Category.Agent, null)), group);
                        break;
                    case Press.Group:
                        if (_dragging) Drop(_pressGroup, group);
                        else if (group != null && group == _pressGroup)
                        {
                            if (group is Squad squad) OpenSquadMenu(squad);
                            else Select(group.members, shift);
                        }
                        break;
                    case Press.Line:
                        if (edge == _pressEdge && edge is Link l) OpenLinkMenu(l);
                        break;
                    case Press.World:
                        var picked = new List<Selectable>();
                        Rect area = Span(_pressAt, mouse); // a drag selects every box whose centre is inside it
                        if (_dragging) foreach (var pair in _boxes) { if (area.Contains(pair.Value.center)) picked.Add(pair.Key); }
                        else if (_hovered) picked.Add(_hovered);
                        Select(picked, shift);
                        break;
                }
                if (!_dragging && !overBoard && !onX && (_press == Press.World || _press == Press.Agents || (_press == Press.Group && tag != null)))
                {
                    _lastClickAt = now;
                    _lastClickPos = mouse;
                    _lastClickSelectable = _hovered;
                    _lastClickTagGroup = tag?.group;
                }
                else
                {
                    _lastClickAt = -10f;
                }
            }
            _doubleCandidate = false;
            _press = Press.None;
            _dragging = false;
        }

        // Right click: on a group deletes it; on a line, the link or chain.
        if (m.rightButton.wasPressedThisFrame)
        {
            if (group != null) CommandBoard.Remove(group);
            else if (edge is Link rl) CommandBoard.Disconnect(rl);
            else if (edge is CommandBoard.Then rc) CommandBoard.Chain(rc.from, rc.to); // toggles it off
        }

        DrawBoxes(group, mouse, now);
        bool boxing = _press == Press.World && _dragging; // the box being dragged out
        Show(_boxRect, boxing);
        if (boxing)
        {
            Vector2 a = ToCanvas(_pressAt);
            _boxRect.anchoredPosition = (a + at) * 0.5f;
            _boxRect.sizeDelta = new Vector2(Mathf.Abs(a.x - at.x), Mathf.Abs(a.y - at.y));
        }
        DrawEdges(_worldLines, overBoard ? null : edge, now);
        DrawPick(radial == _pick ? entry : -1, now);
        DrawLinkMenu(radial == _linkMenu ? entry : -1, now);
        DrawBoard(group, overBoard ? edge : null, now, Time.unscaledDeltaTime);
        DrawLinking(group, mouse);
        _banner.Tick(now, TypeSpeed);
        _boardTitle.Tick(now, TypeSpeed);
    }

    void SetActive(bool on)
    {
        if (Active == on) return;
        Active = on;
        UniversalCamera.FreeCursor = on;
        _press = Press.None;
        _dragging = false;
        _doubleCandidate = false;
        _lastClickAt = -10f;
        _lastClickSelectable = null;
        _lastClickTagGroup = null;
        _hovered = null;
        if (!on)
        {
            CloseRadial(_pick);
            CloseRadial(_linkMenu);
            return;
        }
        if (!_canvas) Build();
        Scan();
        _banner.Set("COMMAND  [" + ToggleKey.ToString().ToUpperInvariant() + "] EXIT", retype: true);
        _banner.start = Time.unscaledTime;
        _boardTitle.Set("TASKING", retype: true);
        _boardTitle.start = Time.unscaledTime + 0.15f;
        _boardDirty = true;
    }

    // Viruses with an AI become agents, surfaces become cells (unless they already say otherwise).
    void Scan()
    {
        foreach (VirusAI ai in FindObjectsByType<VirusAI>(FindObjectsSortMode.None))
            if (!ai.TryGetComponent(out Selectable _)) Selectable.Add(ai.gameObject, Selectable.Category.Agent, "Virus");
        foreach (Surface s in FindObjectsByType<Surface>(FindObjectsSortMode.None))
            if (s.isCell && !s.GetComponent<Selectable>() && !s.GetComponentInParent<VirusMovement>())
                Selectable.Add(s.gameObject, Selectable.Category.Target, "Cell", CommandBoard.Jobs.MoveTo);
    }

    // Sends a ping at the double-clicked selectable, group tag, physics collider hit, or world point along the ray.
    bool PingAt(Vector2 mouse, Selectable sel, Group tagGroup)
    {
        if (!_cam) return false;
        Ray ray = _cam.ScreenPointToRay(mouse);
        Transform localPlayer = VirusMovement.Local ? VirusMovement.Local.transform : null;
        RaycastHit[] hits = Physics.RaycastAll(ray, 2500f, ~0, QueryTriggerInteraction.Ignore);
        bool hasHit = false;
        RaycastHit nearest = default;
        float bestDist = float.MaxValue;
        for (int i = 0; i < hits.Length; i++)
        {
            Transform ht = hits[i].collider.transform;
            if (localPlayer && ht.IsChildOf(localPlayer)) continue;
            if (hits[i].distance < bestDist) { bestDist = hits[i].distance; nearest = hits[i]; hasHit = true; }
        }

        if (sel != null)
        {
            Vector3 worldPt = sel.WorldBounds.center;
            float bestSel = float.MaxValue;
            for (int i = 0; i < hits.Length; i++)
                if (hits[i].collider.transform.IsChildOf(sel.transform) && hits[i].distance < bestSel)
                { bestSel = hits[i].distance; worldPt = hits[i].point; }
            long uid = NetIds.Of(sel);
            Transform host = uid != 0 ? NetIds.Find(uid) : sel.transform;
            if (!host) host = sel.transform;
            string label = uid != 0 && (uid & NetIds.Players) != 0
                ? RemotePlayers.NameOf(uid).ToUpperInvariant()
                : string.IsNullOrEmpty(sel.kind) ? "TARGET" : sel.kind.ToUpperInvariant();
            NetSession.SendPing(new NetPing
            {
                targetUid = uid, position = worldPt,
                localOffset = host.InverseTransformPoint(worldPt), label = label,
            }, host);
            return true;
        }

        if (tagGroup != null)
        {
            Vector3 sum = Vector3.zero;
            int count = 0;
            Selectable sole = null;
            foreach (Selectable m in tagGroup.members)
                if (m) { sum += m.WorldBounds.center; count++; sole = count == 1 ? m : null; }
            if (count == 0) return false;
            Vector3 centre = sum / count;
            long uid = sole ? NetIds.Of(sole) : 0;
            Transform host = uid != 0 ? NetIds.Find(uid) : sole ? sole.transform : null;
            Vector3 localOff = host ? host.InverseTransformPoint(centre) : Vector3.zero;
            NetSession.SendPing(new NetPing
            {
                targetUid = uid, position = centre,
                localOffset = localOff, label = tagGroup.name.ToUpperInvariant(),
            }, host);
            return true;
        }

        if (hasHit)
        {
            Transform colT = nearest.collider.transform;
            Selectable hitSel = colT.GetComponentInParent<Selectable>();
            WorldEntity we = colT.GetComponentInParent<WorldEntity>();
            Organism org = colT.GetComponentInParent<Organism>();
            Surface surf = colT.GetComponentInParent<Surface>();
            Transform host = we ? we.T : org ? org.transform : colT;
            long uid = NetIds.Of(host);
            Transform netHost = uid != 0 ? NetIds.Find(uid) : null;
            if (netHost) host = netHost;
            string label = uid != 0 && (uid & NetIds.Players) != 0 ? RemotePlayers.NameOf(uid).ToUpperInvariant()
                : hitSel && !string.IsNullOrEmpty(hitSel.kind) ? hitSel.kind.ToUpperInvariant()
                : we && !string.IsNullOrEmpty(we.key) ? we.key.ToUpperInvariant()
                : surf && surf.isCell ? "CELL" : org ? "ORGANISM" : "SIGNAL";
            NetSession.SendPing(new NetPing
            {
                targetUid = uid, position = nearest.point,
                localOffset = host.InverseTransformPoint(nearest.point), label = label,
            }, host);
            return true;
        }

        NetSession.SendPing(new NetPing { position = ray.GetPoint(80f), label = "PING" });
        return true;
    }

    // ---------------- selecting ----------------

    // The selectable under the cursor: the smallest box containing it.
    Selectable Pick(Vector2 mouse)
    {
        Selectable best = null;
        float bestArea = float.MaxValue;
        foreach (var pair in _boxes)
        {
            Rect r = pair.Value;
            if (r.Contains(mouse) && r.width * r.height < bestArea) { bestArea = r.width * r.height; best = pair.Key; }
        }
        return best;
    }

    static Rect Span(Vector2 a, Vector2 b) =>
        Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y));

    // Plain: replace the selection. Shift: add what's picked, or take it off if all of it was already selected. Then the
    // menu for what's selected.
    void Select(List<Selectable> picked, bool toggle)
    {
        if (toggle && picked.Count > 0 && picked.TrueForAll(s => !s || _chosen.Contains(s)))
        {
            foreach (Selectable s in picked) _chosen.Remove(s);
            _selection.RemoveAll(s => !_chosen.Contains(s));
        }
        else
        {
            if (!toggle) { _selection.Clear(); _chosen.Clear(); }
            foreach (Selectable s in picked)
                if (s && _chosen.Add(s)) _selection.Add(s);
        }
        _selection.RemoveAll(s => !s);
        _chosen.RemoveWhere(s => !s);
        CloseRadial(_linkMenu);
        if (_selection.Count > 0) OpenPick();
        else CloseRadial(_pick);
    }

    // The selected things of a category (and kind, unless null).
    List<Selectable> SelectedOf(Selectable.Category category, string kind) =>
        _selection.FindAll(s => s && s.category == category && (kind == null || s.kind == kind));

    // Every selectable's box on screen this frame (pixels): fitted to its shape, padded, grown to the least size; off
    // screen or behind the camera: none. Cost: Selectable.ScreenRect per selectable per frame while the mode is open.
    void FitBoxes()
    {
        _boxes.Clear();
        float least = MinBox * Scale, pad = BoxPadding * Scale;
        foreach (Selectable s in Selectable.All)
        {
            if (!s || !s.ScreenRect(_cam, out Rect r)) continue;
            Vector2 size = new Vector2(Mathf.Max(least, r.width + pad * 2f), Mathf.Max(least, r.height + pad * 2f));
            r = new Rect(r.center - size * 0.5f, size);
            if (r.xMax > 0f && r.yMax > 0f && r.xMin < Screen.width && r.yMin < Screen.height) _boxes[s] = r;
        }
    }

    float Scale => _canvas ? _canvas.scaleFactor : 1f; // screen pixels per canvas unit
    Vector2 ToCanvas(Vector2 screen) => screen / Scale;
    static bool Over(RectTransform r, Vector2 mouse) => RectTransformUtility.RectangleContainsScreenPoint(r, mouse, null);

    // The middle of these (world) on the canvas, even when some or all are off screen (kept inside it); false if there
    // are none or it's behind the camera.
    bool CentreOnCanvas(List<Selectable> things, float margin, out Vector2 at, bool agentsOnly = false)
    {
        at = default;
        Vector3 c = Vector3.zero;
        int n = 0;
        foreach (Selectable s in things)
            if (s && (!agentsOnly || s.category == Selectable.Category.Agent)) { c += s.WorldBounds.center; n++; }
        if (n == 0) return false;
        Vector3 screen = _cam.WorldToScreenPoint(c / n);
        if (screen.z <= 0f) return false;
        Vector2 size = _canvasRect.rect.size;
        at = ToCanvas(screen);
        at.x = Mathf.Clamp(at.x, margin, Mathf.Max(margin, size.x - margin));
        at.y = Mathf.Clamp(at.y, TagH, Mathf.Max(TagH, size.y - TagH));
        return true;
    }

    // ---------------- radial menus ----------------

    // The selection by kind, agents first.
    void OpenPick()
    {
        Radial r = _pick;
        foreach (Entry e in r.entries) e.members.Clear();
        int used = 0;
        _selection.Sort((a, b) => a.category != b.category ? a.category.CompareTo(b.category) : string.CompareOrdinal(a.kind, b.kind));
        foreach (Selectable s in _selection)
        {
            Entry e = null;
            for (int i = 0; i < used && e == null; i++)
                if (r.entries[i].kind == s.kind && r.entries[i].members[0].category == s.category) e = r.entries[i];
            if (e == null)
            {
                e = Use(r, used++);
                e.kind = s.kind;
                e.saved = null;
            }
            e.members.Add(s);
        }
        for (int i = 0; i < used; i++)
        {
            Entry e = r.entries[i];
            e.title.Set(e.kind.ToUpperInvariant() + "  x" + e.members.Count, retype: true);
            e.action.Set(SaveAs(e), retype: true);
        }
        OpenRadial(r, used);
    }

    static string SaveAs(Entry e) => "[>] SAVE AS " + CommandBoard.NextName(e.members[0].GroupName).ToUpperInvariant();

    void OpenLinkMenu(Link link)
    {
        _link = link;
        _noTask = null;
        CloseRadial(_pick);
        for (int i = 0; i < LinkEntries; i++) Use(_linkMenu, i);
        RefreshLinkMenu(retype: true);
        OpenRadial(_linkMenu, LinkEntries);
    }

    // A squad's tag or node clicked: its link's menu; clicked again, the next link's. No links: how to make one.
    void OpenSquadMenu(Squad squad)
    {
        List<Link> links = CommandBoard.LinksOf(squad);
        if (links.Count > 0)
        {
            int at = _linkMenu.open && _link != null ? links.IndexOf(_link) : -1;
            OpenLinkMenu(links[(at + 1) % links.Count]);
            return;
        }
        CloseRadial(_pick);
        CloseRadial(_linkMenu);
        _noTask = squad;
        Use(_linkMenu, 0).title.Set("NO TASK: DRAG ME ONTO TARGETS");
        _linkMenu.header.Set(squad.name.ToUpperInvariant());
        OpenRadial(_linkMenu, 1);
    }

    void RefreshLinkMenu(bool retype)
    {
        List<Entry> e = _linkMenu.entries;
        for (int i = 0; i < Jobs; i++) e[i].title.Set(CommandBoard.Name(CommandBoard.AllJobs[i]), retype);
        e[SplitEntry].title.Set(CommandBoard.ModeName(false), retype);
        e[OneEntry].title.Set(CommandBoard.ModeName(true), retype);
        e[UnlinkEntry].title.Set("UNLINK", retype);
        List<Link> links = CommandBoard.LinksOf(_link.squad);
        string head = _link.squad.name.ToUpperInvariant() + "  >  " + _link.task.name.ToUpperInvariant();
        if (links.Count > 1) head += "  (" + (links.IndexOf(_link) + 1) + "/" + links.Count + ": CLICK TAG FOR NEXT)";
        _linkMenu.header.Set(head, retype);
    }

    void Activate(Radial r, int i)
    {
        if (r == _pick)
        {
            Entry e = _pick.entries[i];
            if (e.saved != null || (e.saved = CommandBoard.Save(e.members)) == null) return;
            e.action.Set("[#] SAVED  " + e.saved.name.ToUpperInvariant());
            for (int j = 0; j < _pick.count; j++) // the other entries' names may have moved on
                if (_pick.entries[j].saved == null) _pick.entries[j].action.Set(SaveAs(_pick.entries[j]));
            return;
        }
        if (_link == null) return;
        if (i == UnlinkEntry)
        {
            CommandBoard.Disconnect(_link);
            CloseRadial(_linkMenu);
            return;
        }
        if (i >= SplitEntry) CommandBoard.Set(_link, _link.job, i == OneEntry);
        else if (_link.task.Affords(CommandBoard.AllJobs[i])) CommandBoard.Set(_link, CommandBoard.AllJobs[i], _link.oneAtATime);
        RefreshLinkMenu(retype: false);
    }

    // Entry i of a menu, made if it's new.
    Entry Use(Radial r, int i)
    {
        while (r.entries.Count <= i) r.entries.Add(NewEntry(r));
        return r.entries[i];
    }

    void OpenRadial(Radial r, int count)
    {
        r.count = count;
        for (int i = 0; i < r.entries.Count; i++)
        {
            r.entries[i].rect.gameObject.SetActive(i < count);
            r.entries[i].leader.gameObject.SetActive(i < count);
        }
        if (r.open) return;
        r.open = true;
        r.openedAt = r.header.start = Time.unscaledTime;
        for (int i = 0; i < count; i++)
        {
            r.entries[i].title.start = r.openedAt + i * 0.05f;
            r.entries[i].action.start = r.openedAt + i * 0.05f + 0.08f;
        }
    }

    void CloseRadial(Radial r)
    {
        if (r == null) return;
        r.open = false;
        if (r.root) r.root.gameObject.SetActive(false);
        if (r == _linkMenu) { _link = null; _noTask = null; }
    }

    // Entry i's direction from the menu's centre: evenly round, starting up and to the right (a compact menu's only
    // entry: below).
    static Vector2 EntryDir(Radial r, int i)
    {
        float a = (r.count == 1 ? (r.compact ? 270f : 30f) : 90f - i * 360f / r.count) * Mathf.Deg2Rad;
        return new Vector2(Mathf.Cos(a), Mathf.Sin(a));
    }

    // Entry i's centre at radius 'rad' and its width. The link menu reads top to bottom like a form: the jobs as one
    // segmented row over the dial, spread | focus under it, unlink at the bottom.
    static Vector2 Slot(Radial r, int i, float rad, out float width)
    {
        if (r.Rows)
        {
            float w = LinkEntryW, half = (w * Jobs + SegmentGap) * 0.5f, modesY = -rad * 0.6f;
            width = i == SplitEntry || i == OneEntry ? half : w;
            if (i < SplitEntry) return new Vector2((i - (Jobs - 1) * 0.5f) * (w + SegmentGap), rad * 0.75f);
            if (i == UnlinkEntry) return new Vector2(0f, modesY - LinkEntryH - 6f);
            return new Vector2((i == SplitEntry ? -1f : 1f) * (half + SegmentGap) * 0.5f, modesY);
        }
        width = r.compact ? Mathf.Max(LinkEntryW, r.entries[i].title.text.preferredWidth + 24f) : EntryW;
        Vector2 dir = EntryDir(r, i);
        return dir * rad + new Vector2(dir.x * width * 0.5f, 0f);
    }

    static int EntryAt(Radial r, Vector2 mouse)
    {
        if (r == null || !r.open) return -1;
        for (int i = 0; i < r.count; i++)
            if (Over(r.entries[i].rect, mouse)) return i;
        return -1;
    }

    // Place a menu (kept on screen, above the board) and pop its entries out; false if it's closed.
    bool LayoutRadial(Radial r, Vector2 centre, float now, out float ease)
    {
        ease = 0f;
        Show(r.root, r.open);
        if (!r.open) return false;
        float h = r.Size.y, reach = 0f, roof = 72f, floor = 0f; // roof: the dial + header
        for (int i = 0; i < r.count; i++) // measured from where the entries will sit
        {
            Vector2 p = Slot(r, i, MenuRadius, out float w);
            reach = Mathf.Max(reach, Mathf.Abs(p.x) + w * 0.5f + 12f);
            roof = Mathf.Max(roof, p.y + h * 0.5f + 34f);
            floor = Mathf.Max(floor, -p.y + h * 0.5f + 12f);
        }
        floor += _board.sizeDelta.y + 30f;
        Vector2 size = _canvasRect.rect.size;
        r.at = new Vector2(Mathf.Clamp(centre.x, reach, Mathf.Max(reach, size.x - reach)),
                           Mathf.Clamp(centre.y, floor, Mathf.Max(floor, size.y - roof)));
        float k = Mathf.Clamp01((now - r.openedAt) / 0.18f);
        ease = 1f - (1f - k) * (1f - k) * (1f - k);
        r.root.anchoredPosition = r.at;
        r.dial.localScale = Vector3.one * Mathf.Lerp(0.4f, 1f, ease);
        r.dial.localRotation = Quaternion.Euler(0f, 0f, -now * 30f);
        float top = 38f; // over the highest entry (or the dial)
        for (int i = 0; i < r.count; i++)
        {
            Entry e = r.entries[i];
            Vector2 p = Slot(r, i, MenuRadius * ease, out float w);
            e.rect.sizeDelta = new Vector2(w, h);
            e.rect.anchoredPosition = p;
            e.rect.localScale = Vector3.one * Mathf.Lerp(0.6f, 1f, ease);
            e.title.Tick(now, TypeSpeed);
            e.action.Tick(now, TypeSpeed);
            top = Mathf.Max(top, p.y + h * 0.5f);
        }
        r.header.text.rectTransform.anchoredPosition = new Vector2(0f, top + 16f);
        r.header.Tick(now, TypeSpeed);
        return true;
    }

    // 'on': the setting in force (filled a little in its colour).
    void Paint(Radial r, int i, Color frame, bool hot, Color title, Color action, float ease, bool on = false)
    {
        Entry e = r.entries[i];
        e.frame.color = hot ? UI.Live : frame;
        e.fill.color = hot ? HotFill : on ? Color.Lerp(UI.Panel, UI.Alpha(frame, UI.Panel.a), 0.3f) : UI.Panel;
        e.title.text.color = hot ? UI.Live : title;
        e.action.text.color = hot ? UI.Live : action;
        if (r.Rows) // one leader straight up / down from the dial to each row, drawn by its first entry
        {
            float y = e.rect.anchoredPosition.y, edge = y - Mathf.Sign(y) * r.Size.y * 0.5f;
            bool first = i == 0 || i == SplitEntry;
            UI.Bar(e.leader, new Vector2(0f, Mathf.Sign(edge) * 38f), new Vector2(0f, edge), 1.5f, first ? UI.Alpha(UI.Line, 0.5f * ease) : Color.clear);
            return;
        }
        Vector2 dir = EntryDir(r, i);
        UI.Bar(e.leader, dir * 38f, dir * (MenuRadius * ease - 4f), 1.5f, UI.Alpha(frame, 0.6f * ease));
    }

    // The selection menu, on the middle of what's selected.
    void DrawPick(int hover, float now)
    {
        Vector2 centre = _pick.at;
        if (_pick.open) CentreOnCanvas(_selection, 60f, out centre);
        if (!LayoutRadial(_pick, centre, now, out float ease)) return;
        for (int i = 0; i < _pick.count; i++)
        {
            Entry e = _pick.entries[i];
            bool saved = e.saved != null;
            Color kind = e.members[0].category == Selectable.Category.Agent ? UI.Line : UI.Task;
            Paint(_pick, i, saved ? e.saved.color : kind, i == hover && !saved, kind, saved ? e.saved.color : UI.Text, ease);
        }
    }

    // The link menu, on the middle of its line in the world (the drop point if neither end shows).
    void DrawLinkMenu(int hover, float now)
    {
        Vector2 centre = _linkMenu.at;
        Marker a = Of(_tags, _link != null ? _link.squad : _noTask), b = _link != null ? Of(_tags, _link.task) : null;
        bool sa = a != null && a.shown, sb = b != null && b.shown;
        if (sa || sb) centre = sa && sb ? (a.rect.anchoredPosition + b.rect.anchoredPosition) * 0.5f : (sa ? a : b).rect.anchoredPosition;
        if (!LayoutRadial(_linkMenu, centre, now, out float ease)) return;
        _linkMenu.header.text.color = _link != null ? _link.squad.color : _noTask != null ? _noTask.color : UI.Text;
        if (_link == null)
        {
            if (_linkMenu.count > 0) Paint(_linkMenu, 0, Unavailable, false, UI.Text, UI.Text, ease);
            return;
        }
        Color dim = UI.Alpha(UI.Line, 0.5f);
        for (int i = 0; i < Jobs; i++)
        {
            Job job = CommandBoard.AllJobs[i];
            bool can = _link.task.Affords(job), on = _link.job == job;
            Color c = !can ? Unavailable : on ? JobColor(job) : dim;
            Paint(_linkMenu, i, c, i == hover && can && !on, can && !on ? UI.Text : c, UI.Text, ease, on);
        }
        for (int i = SplitEntry; i <= OneEntry; i++)
        {
            bool on = _link.oneAtATime == (i == OneEntry);
            Paint(_linkMenu, i, on ? UI.Task : dim, i == hover && !on, on ? UI.Task : UI.Text, UI.Text, ease, on);
        }
        Paint(_linkMenu, UnlinkEntry, UI.Alpha(UI.Blood, 0.6f), hover == UnlinkEntry, UI.Blood, UI.Text, ease);
    }

    // ---------------- links ----------------

    // A link line let go: on a group (tag or node): squad and task (either way round) links them and opens the link's
    // menu, task onto task chains the second after the first (or undoes it). On a thing in the world: that thing is
    // saved on the way (with the rest of the selection of its kind if it's selected; an existing group of exactly
    // those is reused) and dropped on as a group.
    void Drop(Group from, Group onto)
    {
        if (from == null) return;
        if (onto == null)
        {
            Selectable thing = _hovered;
            if (!thing || from.members.Contains(thing)) return;
            if (from is Squad && thing.category == Selectable.Category.Agent) return; // agents onto agents
            onto = CommandBoard.FindOrSave(_chosen.Contains(thing) ? SelectedOf(thing.category, thing.kind) : new List<Selectable> { thing });
        }
        if (from is Squad s && onto is Task t) OpenLinkMenu(CommandBoard.Connect(s, t));
        else if (from is Task t2 && onto is Squad s2) OpenLinkMenu(CommandBoard.Connect(s2, t2));
        else if (from is Task a && onto is Task b) CommandBoard.Chain(a, b);
    }

    // The line nearest a point (in the list's units) within reach: its key, or null.
    static object EdgeAt(List<Edge> edges, Vector2 p)
    {
        object hit = null;
        float best = LineReach;
        foreach (Edge e in edges)
        {
            Vector2 ab = e.b - e.a;
            float t = Mathf.Clamp01(Vector2.Dot(p - e.a, ab) / Mathf.Max(ab.sqrMagnitude, 1e-4f));
            float d = (e.a + ab * t - p).magnitude;
            if (d < best) { best = d; hit = e.key; }
        }
        return hit;
    }

    // This frame's lines, board and world, ends on the nodes' / tags' edges.
    void CollectEdges()
    {
        _boardLines.edges.Clear();
        _worldLines.edges.Clear();
        foreach (Link l in CommandBoard.Links) AddEdge(l, l.squad, l.task);
        foreach (CommandBoard.Then c in CommandBoard.Chains) AddEdge(c, c.from, c.to);
    }

    void AddEdge(object key, Group from, Group to)
    {
        Marker ca = Of(_chips, from), cb = Of(_chips, to), ta = Of(_tags, from), tb = Of(_tags, to);
        if (ca != null && cb != null) _boardLines.edges.Add(Between(key, ca.rect, cb.rect));
        if (ta != null && ta.shown && tb != null && tb.shown) _worldLines.edges.Add(Between(key, ta.rect, tb.rect));
    }

    // From box to box, ends where the line leaves each box.
    static Edge Between(object key, RectTransform a, RectTransform b)
    {
        Vector2 pa = a.anchoredPosition, pb = b.anchoredPosition;
        return new Edge { key = key, a = Exit(pa, pb, a.sizeDelta * 0.5f), b = Exit(pb, pa, b.sizeDelta * 0.5f) };
    }

    static Vector2 Exit(Vector2 centre, Vector2 toward, Vector2 half)
    {
        Vector2 d = toward - centre;
        float k = Mathf.Min(half.x / Mathf.Max(Mathf.Abs(d.x), 1e-4f), half.y / Mathf.Max(Mathf.Abs(d.y), 1e-4f));
        return centre + d * Mathf.Min(k, 1f);
    }

    // Lines with dots running the way the work flows: links in their job's colour, chains in the task colour. In the
    // world (between the tags) they're labelled with what they do.
    void DrawEdges(Lines v, object hover, float now)
    {
        bool world = v == _worldLines;
        for (int n = 0; n < v.edges.Count; n++)
        {
            Edge e = v.edges[n];
            if (n == v.bars.Count)
            {
                v.bars.Add(Mark("Line", v.parent, Vector2.zero, null, Color.white));
                v.dots.Add(Mark("Flow", v.parent, new Vector2(7f, 7f), _disc, UI.Live));
                if (!world) v.bars[n].transform.SetSiblingIndex(2); // over the board's fill and frame, under the nodes
                else v.labels.Add(BottomLeft(UI.Label("Label", v.parent, Vector2.zero, new Vector2(240f, 14f), _font, 10, UI.Text, TextAnchor.MiddleCenter)));
            }
            Link link = e.key as Link;
            bool hot = e.key == hover;
            Color c = link != null ? JobColor(link.job) : UI.Task;
            Show(v.bars[n], true);
            Show(v.dots[n], true);
            UI.Bar(v.bars[n], e.a, e.b, hot ? 3f : 2f, UI.Alpha(c, hot ? 1f : world ? 0.75f : link != null ? 0.8f : 0.6f));
            v.dots[n].rectTransform.anchoredPosition = Vector2.Lerp(e.a, e.b, Mathf.Repeat(now * (world ? 0.5f : 0.7f) + n * 0.37f, 1f));
            v.dots[n].color = c;
            if (!world) continue;
            Text t = v.labels[n];
            Show(t, true);
            t.text = link != null ? LinkLabels[(int)link.job * 2 + (link.oneAtATime ? 1 : 0)] : "THEN";
            t.color = UI.Alpha(c, hot ? 1f : 0.8f);
            t.rectTransform.anchoredPosition = (e.a + e.b) * 0.5f + new Vector2(0f, 10f);
        }
        for (int i = v.edges.Count; i < v.bars.Count; i++)
        {
            Show(v.bars[i], false);
            Show(v.dots[i], false);
            if (world) Show(v.labels[i], false);
        }
    }

    static void Show(Component g, bool on)
    {
        if (g.gameObject.activeSelf != on) g.gameObject.SetActive(on);
    }

    // ---------------- board ----------------

    // A node and a world tag for every group (kept for groups still there, so nodes glide), then lay the board out.
    void SyncMarkers()
    {
        _boardDirty = false;
        Prune(_chips);
        Prune(_tags);
        int old = _chips.Count;
        for (int i = 0; i < CommandBoard.GroupCount; i++)
        {
            Group g = CommandBoard.GroupAt(i);
            if (Of(_chips, g) == null) _chips.Add(NewChip(g));
            if (Of(_tags, g) == null) _tags.Add(NewTag(g));
        }
        Layout();
        for (int i = old; i < _chips.Count; i++) _chips[i].rect.anchoredPosition = _chips[i].goal; // new ones appear in place
        _boardHint.gameObject.SetActive(_chips.Count == 0);
    }

    // Layered, flowing left to right: tasks by how far down a chain they are, each squad one column before its earliest
    // task, unlinked squads first; each column in the order the groups were made, centred.
    void Layout()
    {
        _rank.Clear();
        foreach (Task t in CommandBoard.Tasks) _rank[t] = 1;
        int cap = CommandBoard.Tasks.Count + 1; // chains may loop: stop them climbing forever
        for (bool moved = true; moved;)
        {
            moved = false;
            foreach (CommandBoard.Then c in CommandBoard.Chains)
                if (_rank[c.from] + 1 > _rank[c.to] && _rank[c.from] + 1 <= cap) { _rank[c.to] = _rank[c.from] + 1; moved = true; }
        }
        foreach (Squad s in CommandBoard.Squads)
        {
            int first = int.MaxValue;
            foreach (Link l in CommandBoard.LinksOf(s)) first = Mathf.Min(first, _rank[l.task]);
            _rank[s] = first == int.MaxValue ? 0 : first - 1;
        }

        var ranks = new List<int>(new HashSet<int>(_rank.Values)); // the columns in use
        ranks.Sort();
        var inColumn = new int[ranks.Count];
        foreach (Marker c in _chips) inColumn[ranks.IndexOf(_rank[c.group])]++;
        int rows = 1;
        foreach (int n in inColumn) rows = Mathf.Max(rows, n);
        float contentW = ranks.Count * ChipW + Mathf.Max(0, ranks.Count - 1) * ColumnGap, contentH = rows * ChipH + (rows - 1) * RowGap;
        _boardGoal = new Vector2(Mathf.Max(MinBoardW, contentW + BoardPad * 2f), Mathf.Max(MinBoardH, contentH + BoardPad * 2f + TitleH));
        float left = (_boardGoal.x - contentW) * 0.5f + ChipW * 0.5f, middle = BoardPad + (_boardGoal.y - TitleH - BoardPad * 2f) * 0.5f;
        var row = new int[ranks.Count];
        foreach (Marker c in _chips)
        {
            int col = ranks.IndexOf(_rank[c.group]);
            c.goal = new Vector2(left + col * (ChipW + ColumnGap), middle + ((inColumn[col] - 1) * 0.5f - row[col]++) * (ChipH + RowGap));
        }
    }

    static Marker MarkerAt(List<Marker> markers, Vector2 mouse)
    {
        for (int i = markers.Count - 1; i >= 0; i--) // the one drawn on top
            if (markers[i].rect.gameObject.activeSelf && Over(markers[i].rect, mouse)) return markers[i];
        return null;
    }

    static Marker Of(List<Marker> markers, Group g)
    {
        if (g != null) foreach (Marker m in markers) if (m.group == g) return m;
        return null;
    }

    // Drop markers whose group is gone.
    static void Prune(List<Marker> markers)
    {
        for (int i = markers.Count - 1; i >= 0; i--)
        {
            Group g = markers[i].group;
            if (g is Squad s ? CommandBoard.Squads.Contains(s) : CommandBoard.Tasks.Contains((Task)g)) continue;
            Destroy(markers[i].rect.gameObject);
            markers.RemoveAt(i);
        }
    }

    // The count a node / tag shows: -1 once its task is complete.
    static int Shown(Group g) => g is Task t && t.Complete ? -1 : g.Count;

    Vector2 BoardOrigin => _board.anchoredPosition - new Vector2(_board.sizeDelta.x * 0.5f, 0f);

    void DrawBoard(Group hover, object hoverEdge, float now, float dt)
    {
        float glide = 1f - Mathf.Exp(-10f * dt);
        _board.anchoredPosition = new Vector2(_canvasRect.rect.size.x * 0.5f, 20f);
        _board.sizeDelta = Vector2.Lerp(_board.sizeDelta, _boardGoal, glide);
        Vector2 grew = _board.sizeDelta - _boardGoal; // nodes ride the board's size while it eases
        foreach (Marker c in _chips)
        {
            c.rect.anchoredPosition = Vector2.Lerp(c.rect.anchoredPosition, c.goal + new Vector2(grew.x * 0.5f, 0f), glide);
            int count = Shown(c.group);
            bool done = count < 0, hot = c.group == hover || c.group == _pressGroup && _press == Press.Group;
            Color col = c.group.color;
            c.frame.color = hot ? UI.Live : done ? UI.Alpha(col, 0.45f) : col;
            c.fill.color = hot ? HotFill : UI.Panel;
            c.name.color = done ? UI.Alpha(col, 0.5f) : col;
            if (count != c.count) c.number.text = (c.count = count) < 0 ? "DONE" : "x" + count;
            c.number.color = done ? UI.Live : UI.Text;
        }
        DrawEdges(_boardLines, hoverEdge, now);
    }

    // Linking: a line from the pressed group (its world tag if the drag started there), or from the middle of the
    // selected agents, to the cursor; lit while it's over something it would link to.
    void DrawLinking(Group hover, Vector2 mouse)
    {
        bool linking = false;
        Vector2 start = default;
        Color color = Selected;
        if (_press == Press.Group && _dragging)
        {
            Marker tag = _pressOnTag ? Of(_tags, _pressGroup) : null, chip = _pressOnTag ? null : Of(_chips, _pressGroup);
            if (tag != null && tag.shown) { start = tag.rect.anchoredPosition; linking = true; }
            else if (chip != null) { start = chip.rect.anchoredPosition + BoardOrigin; linking = true; }
            color = _pressGroup.color;
        }
        else if (_press == Press.Agents && _dragging)
            linking = CentreOnCanvas(_selection, 0f, out start, agentsOnly: true);
        Show(_dragLine, linking);
        if (!linking) return;
        bool fromAgents = _press == Press.Agents || _pressGroup is Squad;
        bool onto = hover != null && hover != _pressGroup || _hovered && !(fromAgents && _hovered.category == Selectable.Category.Agent);
        UI.Bar(_dragLine, start, ToCanvas(mouse), onto ? 3f : 2f, onto ? UI.Live : color);
    }

    // ---------------- world tags ----------------

    // Each group's tag on the middle of all its members (off screen ones too; kept on screen), hidden when that's
    // behind the camera, popping in when saved, pushed apart where tags would overlap. O(tags^2): groups are few.
    void PlaceTags(Vector2 mouse, float now)
    {
        _shownTags.Clear();
        foreach (Marker t in _tags)
        {
            t.shown = CentreOnCanvas(t.group.members, t.rect.sizeDelta.x * 0.5f, out Vector2 at);
            Show(t.rect, t.shown);
            if (!t.shown) continue;
            Color c = t.group.color;
            int count = Shown(t.group);
            if (count != t.count) t.name.text = t.group.name.ToUpperInvariant() + ((t.count = count) < 0 ? "  DONE" : "  x" + count);
            t.name.color = t.frame.color = c;
            bool overX = Over(t.x, mouse);
            t.xFrame.color = overX ? c : UI.Alpha(c, 0.5f);
            t.xText.color = overX ? UI.Text : c;
            t.rect.sizeDelta = new Vector2(t.name.preferredWidth + TagX + 22f, TagH);
            float k = Mathf.Clamp01((now - t.born) / 0.25f); // pops in
            t.rect.localScale = Vector3.one * (Mathf.Min(1f, k * 3f + 0.2f) + 0.25f * Mathf.Sin(k * Mathf.PI));
            t.rect.anchoredPosition = at;
            _shownTags.Add(t);
        }
        _shownTags.Sort((a, b) => b.rect.anchoredPosition.y.CompareTo(a.rect.anchoredPosition.y)); // top first
        for (int i = 1; i < _shownTags.Count; i++)
        {
            RectTransform ri = _shownTags[i].rect;
            for (int j = 0; j < i; j++)
            {
                RectTransform rj = _shownTags[j].rect;
                Vector2 d = ri.anchoredPosition - rj.anchoredPosition;
                if (Mathf.Abs(d.x) < (ri.sizeDelta.x + rj.sizeDelta.x) * 0.5f && Mathf.Abs(d.y) < TagH + 2f)
                    ri.anchoredPosition = new Vector2(ri.anchoredPosition.x, rj.anchoredPosition.y - TagH - 2f);
            }
        }
    }

    // ---------------- boxes ----------------

    // Boxes only where they mean something: every saved group's members in its colour, a ring per group they're in,
    // stacked outward (bold while the group is pointed at); on top, blue under the cursor or inside the box being
    // dragged out, yellow when selected (even under the cursor: it only grows a little).
    void DrawBoxes(Group hoverGroup, Vector2 mouse, float now)
    {
        _bracketsUsed = 0;
        _rings.Clear();
        for (int g = 0; g < CommandBoard.GroupCount; g++)
        {
            Group group = CommandBoard.GroupAt(g);
            bool hot = group == hoverGroup;
            Color c = hot ? group.color : UI.Alpha(group.color, 0.8f);
            foreach (Selectable s in group.members)
            {
                if (!s || !_boxes.TryGetValue(s, out Rect r)) continue;
                _rings.TryGetValue(s, out int ring);
                _rings[s] = ring + 1;
                Frame(r, c, hot ? _bold : _thin, 3f + ring * 3f);
            }
        }
        Color hover = UI.Alpha(UI.Target, 0.7f + 0.3f * Mathf.Sin(now * 8f));
        bool dragging = _press == Press.World && _dragging;
        Rect drag = Span(_pressAt, mouse);
        foreach (var pair in _boxes)
        {
            bool picked = dragging ? drag.Contains(pair.Value.center) : pair.Key == _hovered; // what it would select
            bool chosen = _chosen.Contains(pair.Key);
            if (picked || chosen) Frame(pair.Value, chosen ? Selected : hover, _bold, picked ? 1f : 0f);
        }
        for (int i = _bracketsUsed; i < _brackets.Count; i++) Show(_brackets[i], false);

        Rect hr = default;
        bool labelled = _hovered && _boxes.TryGetValue(_hovered, out hr);
        Show(_hoverLabel, labelled);
        if (!labelled) return;
        if (_labelled != _hovered)
        {
            _labelled = _hovered;
            _hoverLabel.text = _hovered.kind.ToUpperInvariant() + (_hovered.category == Selectable.Category.Agent ? "  // AGENT" : "  // TARGET");
        }
        _hoverLabel.rectTransform.anchoredPosition = ToCanvas(new Vector2(hr.xMin, hr.yMax)) + new Vector2(0f, 10f);
    }

    void Frame(Rect r, Color c, Sprite sprite, float grow)
    {
        if (_bracketsUsed == _brackets.Count) // drawn in the order used
            _brackets.Add(Sliced("Box", _boxLayer, null, Color.white, stretch: false));
        Image b = _brackets[_bracketsUsed++];
        Show(b, true);
        b.sprite = sprite;
        b.color = c;
        b.rectTransform.anchoredPosition = ToCanvas(r.center);
        b.rectTransform.sizeDelta = r.size / Scale + Vector2.one * (grow * 2f);
    }

    // ---------------- building ----------------

    void Build()
    {
        _font = UI.Font(UI.DefaultFonts);
        _canvas = UI.Canvas("Command Mode Canvas", transform, 570);
        Destroy(_canvas.GetComponent<GraphicRaycaster>()); // hit-tested here
        _canvasRect = (RectTransform)_canvas.transform;
        _thin = Keep(UI.BoxSprite(1.1f));
        _bold = Keep(UI.BoxSprite(2f));
        _chamfer = Keep(UI.ChamferSprite(frame: false));
        _frame = Keep(UI.ChamferSprite(frame: true));
        _disc = Keep(UI.DiscSprite(frame: false));
        _dialSprite = Keep(UI.DialSprite(outer: true));

        // Boxes, then the world lines and the groups' tags, under everything else.
        _boxLayer = UI.Stretch(UI.Rect("Boxes", _canvasRect, Vector2.zero, Vector2.zero));
        _worldLines = new Lines { parent = UI.Stretch(UI.Rect("Lines", _canvasRect, Vector2.zero, Vector2.zero)) };
        _tagLayer = UI.Stretch(UI.Rect("Tags", _canvasRect, Vector2.zero, Vector2.zero));

        _boxRect = BottomLeft(UI.Rect("Box Select", _canvasRect, Vector2.zero, Vector2.zero));
        Sliced("Fill", _boxRect, null, UI.Alpha(UI.Target, 0.08f));
        Sliced("Frame", _boxRect, _thin, UI.Target);
        _boxRect.gameObject.SetActive(false);

        _hoverLabel = BottomLeft(UI.Label("Hover", _canvasRect, Vector2.zero, new Vector2(260f, 16f), _font, 11, UI.Target, TextAnchor.MiddleLeft));
        _hoverLabel.rectTransform.pivot = new Vector2(0f, 0.5f);

        Text banner = UI.Label("Banner", _canvasRect, new Vector2(0f, -28f), new Vector2(600f, 20f), _font, 14, UI.Target, TextAnchor.MiddleCenter);
        banner.rectTransform.anchorMin = banner.rectTransform.anchorMax = new Vector2(0.5f, 1f); // top middle
        _banner = new Typed { text = banner };

        _board = UI.Rect("Board", _canvasRect, Vector2.zero, _boardGoal);
        _board.anchorMin = _board.anchorMax = Vector2.zero;
        _board.pivot = new Vector2(0.5f, 0f);
        _boardLines = new Lines { parent = _board };
        Panel(_board, out _).color = UI.Alpha(UI.Line, 0.6f);
        _boardTitle = new Typed { text = BoardText("Title", new Vector2(16f, -16f), 11, UI.Alpha(UI.Line, 0.75f), TextAnchor.MiddleLeft) };
        BoardText("Legend", new Vector2(-16f, -16f), 10, UI.Alpha(UI.Text, 0.45f), TextAnchor.MiddleRight).text = "DRAG  AGENTS > TARGETS: LINK   TASK > TASK: THEN   2xCLICK: PING";
        _boardHint = BoardText("Hint", Vector2.zero, 11, UI.Alpha(UI.Text, 0.5f), TextAnchor.MiddleCenter);
        _boardHint.text = "SELECT AGENTS, DRAG FROM THEM ONTO A TARGET";

        // Radial menus, over the board.
        _pick = NewRadial("Selection Menu", compact: false);
        _linkMenu = NewRadial("Link Menu", compact: true);

        _dragLine = Mark("Linking", _canvasRect, Vector2.zero, null, Color.white);
        _dragLine.gameObject.SetActive(false);
        _canvas.gameObject.SetActive(false);
    }

    Radial NewRadial(string name, bool compact)
    {
        var r = new Radial { root = BottomLeft(UI.Rect(name, _canvasRect, Vector2.zero, Vector2.zero)), compact = compact };
        r.dial = UI.Img("Dial", r.root, Vector2.zero, new Vector2(76f, 76f), _dialSprite, UI.Alpha(UI.Line, 0.8f)).rectTransform;
        r.header = new Typed { text = UI.Label("Header", r.root, Vector2.zero, new Vector2(520f, 18f), _font, 12, UI.Text, TextAnchor.MiddleCenter) };
        r.root.gameObject.SetActive(false);
        return r;
    }

    // Text on the board, placed from the corner its alignment names (left: top left, right: top right, centre: the
    // middle), so it stays put as the board resizes.
    Text BoardText(string name, Vector2 at, int size, Color color, TextAnchor anchor)
    {
        Text t = UI.Label(name, _board, at, new Vector2(420f, 16f), _font, size, color, anchor);
        RectTransform r = t.rectTransform;
        Vector2 corner = anchor == TextAnchor.MiddleLeft ? new Vector2(0f, 1f) : anchor == TextAnchor.MiddleRight ? Vector2.one : new Vector2(0.5f, 0.5f);
        r.anchorMin = r.anchorMax = corner;
        r.pivot = new Vector2(corner.x, 0.5f);
        return t;
    }

    Entry NewEntry(Radial r)
    {
        var e = new Entry { leader = Mark("Leader", r.root, Vector2.zero, null, Color.white) };
        e.leader.transform.SetSiblingIndex(0);
        Vector2 size = r.Size;
        e.rect = UI.Rect("Entry", r.root, Vector2.zero, size);
        e.frame = Panel(e.rect, out e.fill);
        // Compact: one centred line, stretched (the entry may widen to fit); the action text is kept, hidden.
        int titleSize = r.compact ? 12 : 14;
        Text title = UI.Label("Text", e.rect, new Vector2(0f, r.compact ? 0f : 9f), new Vector2(size.x - 20f, titleSize + 6f), _font,
                              titleSize, UI.Text, r.compact ? TextAnchor.MiddleCenter : TextAnchor.MiddleLeft);
        if (r.compact) UI.Stretch(title.rectTransform);
        e.title = new Typed { text = title };
        e.action = new Typed { text = UI.Label("Text", e.rect, new Vector2(0f, -11f), new Vector2(size.x - 20f, 16f), _font, 10, UI.Text, TextAnchor.MiddleLeft) };
        if (r.compact) e.action.text.gameObject.SetActive(false);
        return e;
    }

    Marker NewChip(Group g)
    {
        var c = new Marker { group = g, rect = BottomLeft(UI.Rect("Chip", _board, Vector2.zero, new Vector2(ChipW, ChipH))) };
        c.frame = Panel(c.rect, out c.fill);
        c.name = UI.Label("Name", c.rect, new Vector2(-12f, 0f), new Vector2(ChipW - 40f, 18f), _font, 12, UI.Line, TextAnchor.MiddleLeft);
        c.name.text = g.name.ToUpperInvariant();
        c.number = UI.Label("Count", c.rect, new Vector2(ChipW * 0.5f - 24f, 0f), new Vector2(40f, 18f), _font, 11, UI.Text, TextAnchor.MiddleRight);
        return c;
    }

    Marker NewTag(Group g)
    {
        var t = new Marker { group = g, born = Time.unscaledTime, rect = BottomLeft(UI.Rect("Tag", _tagLayer, Vector2.zero, new Vector2(120f, TagH))) };
        t.frame = Panel(t.rect, out t.fill);
        t.name = UI.Label("Name", t.rect, new Vector2(8f, 0f), new Vector2(10f, 16f), _font, 11, g.color, TextAnchor.MiddleLeft);
        RectTransform nr = t.name.rectTransform;
        nr.anchorMin = nr.anchorMax = nr.pivot = new Vector2(0f, 0.5f);
        t.x = UI.Rect("X", t.rect, new Vector2(-3f, 0f), new Vector2(TagX, TagX));
        t.x.anchorMin = t.x.anchorMax = t.x.pivot = new Vector2(1f, 0.5f);
        t.xFrame = Sliced("Frame", t.x, _thin, Color.white);
        t.xText = UI.Label("Text", t.x, Vector2.zero, new Vector2(TagX, TagX), _font, 12, g.color, TextAnchor.MiddleCenter);
        t.xText.text = "X";
        return t;
    }

    // A chamfered panel filling its parent: the fill, and the frame over it (returned).
    Image Panel(RectTransform parent, out Image fill)
    {
        fill = Sliced("Fill", parent, _chamfer, UI.Panel);
        return Sliced("Frame", parent, _frame, Color.white);
    }

    Image Sliced(string name, Transform parent, Sprite sprite, Color color, bool stretch = true)
    {
        Image img = UI.Img(name, parent, Vector2.zero, Vector2.zero, sprite, color, sliced: true);
        if (stretch) UI.Stretch(img.rectTransform);
        else BottomLeft(img);
        return img;
    }

    // An image placed from the bottom left (lines, flow dots).
    static Image Mark(string name, Transform parent, Vector2 size, Sprite sprite, Color color) =>
        BottomLeft(UI.Img(name, parent, Vector2.zero, size, sprite, color));

    static T BottomLeft<T>(T g) where T : Component
    {
        var r = (RectTransform)g.transform;
        r.anchorMin = r.anchorMax = Vector2.zero;
        r.pivot = new Vector2(0.5f, 0.5f);
        return g;
    }

    Sprite Keep(Sprite s)
    {
        _made.Add(s);
        _made.Add(s.texture);
        return s;
    }
}
