using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Autonomous virus: the AI counterpart of VirusMovement, writing the same Organism intent (its Brain). Chases a target
/// (the player by default) through PathManager in the air, onto its cell (left out of the field so it lands), then the
/// shortest way round via SurfaceField; crowds ease apart and queue (shared spatial hash). Command-mode orders
/// (<see cref="Order"/>) replace the target. Notes: Creatures/CLAUDE.md (VirusAI).
/// </summary>
[RequireComponent(typeof(Organism))]
public class VirusAI : OrganismBrain, ICommandable
{
    [Tooltip("Who to chase. Empty: the player (the VirusMovement in the scene).")]
    public Organism target;

    // Tuning (AutoVirus.prefab). Distances in m, times in s.
    const float AirStop = 20f, GroundStop = 2f;   // stop this far from a flying target / one on the same cell
    const float SlowDown = 4f;                    // ease off over this distance before stopping
    const float BurstDistance = 999f;             // dash (Charge) toward a goal farther than this
    const float AirRadius = 2.5f, AirStrength = 0f, GroundRadius = 1.5f, GroundStrength = 1.5f; // crowd spacing, ease-apart rate
    const float SettleTime = 0.5f;                // an overlap eases apart over this (well above the think interval, or crowds vibrate)
    const float Regroup = 1f;                     // once stopped, the goal must get this much farther before it sets off
    const float SteerSmoothing = 0.2f;
    const float QueueReach = 1.25f;               // stay queued a little farther than it takes to join
    const float CellSize = AirRadius * QueueReach; // hash bucket = the largest reach, so 3x3x3 buckets cover every query

    protected override float ThinkInterval => 0.1f;

    // The command board's order: chase it if it's a creature, else go to it / onto it. Serialized so it outlives a
    // mid-play script reload (Init orders it again).
    [SerializeField, HideInInspector] Transform _order;
    [SerializeField, HideInInspector] CommandBoard.Job _job;
    Organism _orderOrganism, _chase;
    Transform _orderCell; // the cell it is or is part of (null: floating free)
    int _orderId, _targetId, _goalId;
    bool _settled;        // not heading for the goal (there, or queued): others queue behind it
    Transform _groundCell; // cell stood on at the last think; null in the air
    bool _inAir;
    Vector3 _gridPos;      // position when the hash was built
    Transform _cellOf;     // cached goal cell: its Surface and flow-field id
    Surface _cell;
    int _cellId;

    // Every AI virus in one coarse spatial hash, rebuilt at most every half think interval: a crowd query touches only
    // nearby buckets however many there are.
    static readonly List<VirusAI> s_agents = new List<VirusAI>();
    static readonly Dictionary<Vector3Int, List<VirusAI>> s_grid = new Dictionary<Vector3Int, List<VirusAI>>();
    static readonly Stack<List<VirusAI>> s_pool = new Stack<List<VirusAI>>();
    static float s_gridBuilt = float.NegativeInfinity;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        s_agents.Clear();
        s_grid.Clear();
        s_pool.Clear();
        s_gridBuilt = float.NegativeInfinity;
    }

    protected override void Init()
    {
        // A copy of the player keeps its VirusMovement, which would read the player's input and switch its camera.
        if (TryGetComponent(out VirusMovement leftover) && leftover.enabled)
        {
            Debug.LogWarning($"{name}: VirusAI and VirusMovement on one virus; disabling VirusMovement.", this);
            leftover.enabled = false;
        }
        base.Init();
        Transform order = _order;
        _order = null;
        if (order) Order(order, _job);
    }

    protected override void OnEnable() { base.OnEnable(); s_agents.Add(this); }

    protected override void OnDisable()
    {
        base.OnDisable();
        s_agents.Remove(this);
        _groundCell = null;
        _inAir = _settled = false;
    }

    public void Order(Transform goal, CommandBoard.Job job)
    {
        _job = job; // how it goes about it: the same for now (attack = chase, extract / move = go there and stay)
        if (goal == _order) return;
        _order = goal;
        _orderOrganism = goal ? goal.GetComponentInParent<Organism>() : null;
        Surface cell = goal && !_orderOrganism ? goal.GetComponentInParent<Surface>() : null;
        _orderCell = cell ? cell.transform : null;
        _orderId = goal ? PathManager.Id(goal) : 0;
        ThinkNow();
    }

    public override void BrainTick(float dt)
    {
        if (_order && !_order.gameObject.activeInHierarchy) Order(null, _job); // gone
        if (!_order && !ResolveTarget()) { _o.Move = Vector3.zero; return; }
        if (ThinkDue()) Think();
        _o.Move = Steer(dt, SteerSmoothing);
        if (_move == Vector3.zero && _steer.sqrMagnitude < 1e-4f) _o.Move = _steer = Vector3.zero;
        if (_move.sqrMagnitude > 1e-4f) _o.aimForward = _move.normalized; // Burst dashes along aim
    }

    bool ResolveTarget()
    {
        if (target) return target.isActiveAndEnabled;
        VirusMovement player = VirusMovement.Local;
        if (!player) return false;
        target = player.Organism;
        return true;
    }

    void Think()
    {
        if (_targetId == 0 && target) _targetId = PathManager.Id(target);
        Vector3 pos = transform.position;
        bool grounded = _o.InState(_o.grounded);
        _groundCell = grounded ? _o.Surface : null;
        _inAir = !grounded;

        // The goal: a creature to chase (the order's, else the default target), or the ordered place.
        // hold: ordered onto a cell itself, so anywhere on it will do.
        _chase = _order ? _orderOrganism : target;
        Vector3 goal = _chase ? _chase.transform.position : _order.position;
        Transform goalCell = _chase ? (_chase.OnSurface ? _chase.Surface : null) : _orderCell;
        bool hold = !_chase && _orderCell == _order;
        _goalId = _order ? _orderId : _targetId;

        if (grounded)
        {
            if (goalCell && SameBody(_o.Surface, goalCell))
            {
                _move = hold ? Hold(pos) : GroundMove(pos, goal, _chase ? _chase.transform : _order);
                return;
            }
            _move = Vector3.zero; // the goal is flying, or on another cell: take off
            _settled = false;
            _o.Press(Intent.Jump);
            return;
        }

        Vector3 seek;
        if (goalCell) // onto the surface under the goal (or under itself, holding): that cell, and the creature on it, aren't obstacles
        {
            if (_cellOf != goalCell) { _cellOf = goalCell; _cell = goalCell.GetComponentInParent<Surface>(); _cellId = PathManager.Id(goalCell); }
            Vector3 onCell = _cell ? SurfacePoint(_cell, hold ? pos : goal) : goal;
            seek = Approach(pos, onCell, 0f, _cellId, _chase ? _goalId : 0);
        }
        else seek = Approach(pos, goal, AirStop + (_settled ? Regroup : 0f), _goalId);

        Vector3 clear = Crowd(pos, Vector3.zero, true, seek, goal, out bool queued) * AirStrength;
        if (queued) seek = Vector3.zero;
        if (!hold) clear += KeepClear(pos, goal, AirStop, Vector3.zero);
        _settled = seek == Vector3.zero;
        _move = Settle(seek + Resolve(clear));

        if (_o.InState(_o.flying) && _move.sqrMagnitude > 0.8f && (goal - pos).sqrMagnitude > BurstDistance * BurstDistance)
            _o.Press(Intent.Charge); // far away and heading there: dash
    }

    // On the ordered cell: stay, just spreading out from the others there.
    Vector3 Hold(Vector3 pos)
    {
        Vector3 n = _o.SurfaceNormal;
        Vector3 clear = Crowd(pos, n, false, Vector3.zero, pos, out _) * GroundStrength;
        _settled = true;
        return Settle(Vector3.ProjectOnPlane(Resolve(clear), n));
    }

    // Crawl toward the goal the shortest way round, easing apart from others on the same cell and queueing behind
    // stopped ones. In the shown frame (tangent to Organism.up, which Crawl expects; it eases round hard edges).
    Vector3 GroundMove(Vector3 pos, Vector3 goal, Transform goalTransform)
    {
        Vector3 n = _o.SurfaceNormal, seek = Vector3.zero;
        float dist = Vector3.Distance(pos, goal);
        if (dist > GroundStop + (_settled ? Regroup : 0f))
            seek = SurfaceDirection(pos, goal, goalTransform) * Mathf.Clamp01((dist - GroundStop) / SlowDown);
        Vector3 clear = Crowd(pos, n, false, seek, goal, out bool queued) * GroundStrength;
        if (queued) seek = Vector3.zero;
        clear += KeepClear(pos, goal, GroundStop, n);
        _settled = seek == Vector3.zero;
        return Settle(Vector3.ProjectOnPlane(seek + Resolve(clear), n));
    }

    // Unit direction toward the goal along the surface. Far: SurfaceField (shortest way round, any shape).
    // Near, or without a graph: straight at it, flattened; nearly straight through (a thin part's far side): keep going.
    Vector3 SurfaceDirection(Vector3 pos, Vector3 goal, Transform goalTransform)
    {
        NavSurface nav = _o.grounded.surface.nav;
        Vector3 up = nav.Normal;
        if (nav.Surface && goalTransform)
        {
            NavSurface goalNav = _chase && _chase.OnSurface ? _chase.grounded.surface.nav : null;
            SurfaceField field = SurfaceField.For(nav.Surface, goalTransform.GetInstanceID(), goal,
                                                  goalNav != null && goalNav.Surface == nav.Surface ? goalNav.Node : null);
            if (field != null && field.Direction(nav.Node, nav.GraphPosition, out Vector3 route))
            {
                Vector3 along = Vector3.ProjectOnPlane(route, up);
                if (along.sqrMagnitude > 1e-6f) return along.normalized;
            }
        }
        Vector3 chord = goal - pos, flat = Vector3.ProjectOnPlane(chord, up);
        return flat.magnitude < chord.magnitude * 0.35f ? nav.Heading : flat.normalized;
    }

    // Through the flow field toward a point, easing off over SlowDown before 'stop'.
    Vector3 Approach(Vector3 pos, Vector3 goal, float stop, int ignore, int ignore2 = 0)
    {
        float dist = Vector3.Distance(pos, goal);
        return dist <= stop ? Vector3.zero : Fly(pos, goal, ignore, ignore2) * Mathf.Clamp01((dist - stop) / SlowDown);
    }

    // Distance to back off if closer than 'stop' to the goal (overshoot, or it came to us), so the crowd doesn't shove
    // it. n: surface normal to stay on, or zero in the air.
    static Vector3 KeepClear(Vector3 pos, Vector3 goal, float stop, Vector3 n)
    {
        Vector3 away = n != Vector3.zero ? Vector3.ProjectOnPlane(pos - goal, n) : pos - goal;
        float d = away.magnitude;
        return d < stop && d > 1e-4f ? away / d * (stop - d) : Vector3.zero;
    }

    // A distance to cover -> a Move that covers it in SettleTime (at this state's top speed).
    Vector3 Resolve(Vector3 distance) => distance / (SettleTime * Mathf.Max(_o.totalSpeed, 0.5f));

    // Drop tiny nudges with hysteresis (starting takes a real push, stopping a near-zero one): no shuffling on and off.
    Vector3 Settle(Vector3 move)
    {
        float min = _move != Vector3.zero ? 0.03f : 0.1f;
        return move.sqrMagnitude < min * min ? Vector3.zero : Vector3.ClampMagnitude(move, 1f);
    }

    // Nearby viruses: in 3D among those in the air, along the surface among those on the same cell. Returns how far to
    // move to clear them (each side takes half of every overlap). queued: a stopped virus is touching, ahead along
    // 'seek' and nearer the goal, so this one should stop too.
    Vector3 Crowd(Vector3 pos, Vector3 n, bool air, Vector3 seek, Vector3 goal, out bool queued)
    {
        BuildGrid();
        queued = false;
        Vector3 clear = Vector3.zero;
        float r = air ? AirRadius : GroundRadius, touch = r * (_settled ? QueueReach : 1f);
        bool seeking = seek != Vector3.zero;
        Vector3 ahead = seeking ? seek.normalized : Vector3.zero;
        float mine = (pos - goal).sqrMagnitude;
        Vector3Int c = Key(pos);
        for (int dx = -1; dx <= 1; dx++)
        for (int dy = -1; dy <= 1; dy++)
        for (int dz = -1; dz <= 1; dz++)
        {
            if (!s_grid.TryGetValue(c + new Vector3Int(dx, dy, dz), out List<VirusAI> list)) continue;
            foreach (VirusAI other in list)
            {
                if (other == this || (air ? !other._inAir : other._groundCell != _groundCell)) continue;
                Vector3 away = pos - other._gridPos;
                float d = away.magnitude;
                if (d >= touch && d >= r) continue;
                if (seeking && !queued && d < touch && other._settled &&
                    Vector3.Dot(-away, ahead) > 0.5f * d && (other._gridPos - goal).sqrMagnitude < mine)
                    queued = true;
                if (d >= r) continue;
                Vector3 t = air ? away : Vector3.ProjectOnPlane(away, n);
                if (t.sqrMagnitude < 1e-8f) // same spot: split them by id
                    t = (air ? transform.right : Vector3.ProjectOnPlane(transform.right, n)) * (GetInstanceID() < other.GetInstanceID() ? 1f : -1f);
                if (t.sqrMagnitude >= 1e-8f) clear += t.normalized * ((r - d) * 0.5f);
            }
        }
        return clear;
    }

    void BuildGrid()
    {
        if (Time.time - s_gridBuilt < ThinkInterval * 0.5f) return;
        s_gridBuilt = Time.time;
        foreach (List<VirusAI> list in s_grid.Values) { list.Clear(); s_pool.Push(list); }
        s_grid.Clear();
        foreach (VirusAI a in s_agents)
        {
            if (!a._groundCell && !a._inAir) continue;
            a._gridPos = a.transform.position;
            Vector3Int k = Key(a._gridPos);
            if (!s_grid.TryGetValue(k, out List<VirusAI> list)) s_grid[k] = list = s_pool.Count > 0 ? s_pool.Pop() : new List<VirusAI>();
            list.Add(a);
        }
    }

    static Vector3Int Key(Vector3 p) => Vector3Int.FloorToInt(p / CellSize);

    static bool SameBody(Transform a, Transform b)
    {
        if (!a || !b) return false;
        if (a == b || a.IsChildOf(b) || b.IsChildOf(a)) return true;
        Rigidbody ra = a.GetComponentInParent<Rigidbody>();
        return ra && ra == b.GetComponentInParent<Rigidbody>();
    }
}
