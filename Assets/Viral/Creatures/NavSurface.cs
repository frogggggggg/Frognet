using System;
using UnityEngine;
using Pathfinding;

/// <summary>
/// Attachment to a Surface for anything that crawls it: walks the zero level set of the mesh's smooth signed distance
/// field (<see cref="SurfaceSdf"/>), C2 everywhere, so the normal and the path turn smoothly over every facet and edge.
/// Position and heading are kept in the surface's mesh space, so the crawler rides it as it moves, turns and scales
/// (non-uniform too: the walk runs in world space through the transform's matrices). Notes: Creatures/CLAUDE.md.
/// </summary>
[Serializable]
public class NavSurface
{
    public float hoverHeight = 0.5f;

    const float SnapDistance = 2f;  // most contact-to-surface distance (world) that counts as attaching
    const float StepCells = 0.5f;   // longest sub-step, in field cells
    const int MaxSubsteps = 64;
    const float Settled = 1e-4f;    // |field| under this x a cell is on the surface (no more Newton steps)
    const float Lost = 0.25f;       // still this far off (cells) after projecting = no surface there
    const int Newton = 3;           // most field samples per projection (2 in practice: quadratic convergence)

    [NonSerialized] bool _attached;
    [NonSerialized] Vector3 _pos;          // on the smooth surface, mesh space
    [NonSerialized] Vector3 _grad;         // the field's gradient there, mesh space
    [NonSerialized] Vector3 _fwd;          // heading, mesh space (a tangent: maps exactly under any affine transform)
    [NonSerialized] Vector3 _world;        // last world point (a destroyed surface keeps it)
    [NonSerialized] TriangleMeshNode _node; // nearest graph triangle, found when asked (SurfaceField)
    [NonSerialized] Vector3 _nodeAt;
    [NonSerialized] NNConstraint _nn;

    public bool Attached => _attached;
    /// <summary>The smooth surface's normal under us (world), as of the last pose or crawl.</summary>
    public Vector3 Normal { get; private set; } = Vector3.up;
    public Surface Surface { get; private set; }
    public Vector3 Heading => Tangent(Surface ? Surface.Space.TransformVector(_fwd) : _fwd);
    /// <summary>Our point in graph space (mesh space x GraphScale), for SurfaceField.</summary>
    public Vector3 GraphPosition => Surface ? _pos * Surface.GraphScale : _pos;

    /// <summary>The graph triangle under us, for SurfaceField: one A* GetNearest when asked after moving.</summary>
    public TriangleMeshNode Node
    {
        get
        {
            if (!_attached || !Surface || Surface.Graph == null || AstarPath.active == null) return null;
            if (_node != null && _nodeAt == _pos) return _node;
            _nn ??= NNConstraint.Default;
            _nn.graphMask = Surface.Mask;
            _node = AstarPath.active.GetNearest(GraphPosition, _nn).node as TriangleMeshNode;
            _nodeAt = _pos;
            return _node;
        }
    }

    /// <summary>Attach at the smooth surface nearest 'point' (world). False while the surface's field is building or
    /// if it's farther than the snap distance.</summary>
    public bool TryAttach(Vector3 point, Surface on, Vector3 forward)
    {
        if (!on) return false;
        if (on.isVesselWall) return TryAttachWall(point, on, forward);
        SurfaceSdf sdf = on.Sdf;
        SurfaceMap map = on.Map;
        if (sdf == null || !sdf.Ready || !map.Ready) return false;
        Transform space = on.Space;
        Matrix4x4 m = space.localToWorldMatrix, w = space.worldToLocalMatrix;
        // From the mesh itself (exact from anywhere round it), then onto the smooth surface.
        Vector3 start = w.MultiplyPoint3x4(point);
        if (map.Nearest(start, Vector3.zero, -2f, out Vector3 onMesh, out _, out _)) start = onMesh;
        Vector3 x = m.MultiplyPoint3x4(start);
        if (!Project(sdf, w, ref x, out Vector3 local, out Vector3 grad) || (x - point).sqrMagnitude > SnapDistance * SnapDistance)
            return false;

        Surface = on;
        _attached = true;
        _pos = local; _grad = grad; _world = x;
        _node = null;
        Normal = WorldNormal(w, grad);
        SetHeading(forward);
        return true;
    }

    public void Release() { _attached = false; Surface = null; _node = null; }

    /// <summary>The walk, both ways (prediction): the cell by its network uid (NetIds; a cell without one, hand-placed,
    /// can't be restored: it lets go), the point, field gradient and heading in its mesh space.</summary>
    public void Sync(NetSync s)
    {
        long on = _attached && Surface ? NetIds.Of(Surface) : 0;
        bool attached = _attached && (on != 0 || !s.Reading);
        s.Value(ref attached); s.Value(ref on);
        s.Value(ref _pos); s.Value(ref _grad); s.Value(ref _fwd); s.Value(ref _world);
        Vector3 normal = Normal; s.Value(ref normal);
        if (!s.Reading) return;
        Normal = normal;
        _node = null;
        if (attached && Surface && NetIds.Of(Surface) == on) { _attached = true; return; } // the same cell (a rollback)
        Transform t = attached && on != 0 ? NetIds.Find(on) : null;
        Surface surface = t ? t.GetComponentInChildren<Surface>() : null;
        _attached = surface;
        Surface = surface;
    }

    public void SetHeading(Vector3 worldDirection)
    {
        Vector3 h = Tangent(worldDirection);
        _fwd = Surface ? Surface.Space.InverseTransformVector(h) : h;
    }

    /// <summary>Step along the heading: sub-steps of at most half a field cell along the tangent plane, each projected
    /// back onto the surface (Newton) and the heading carried along by the turn of the normal (parallel transport).
    /// False = no surface there (fell off).</summary>
    public bool Crawl(float distance, out float moved)
    {
        moved = 0f;
        if (!_attached || !Surface) return false;
        if (Surface.isVesselWall) return CrawlWall(distance, out moved);
        SurfaceSdf sdf = Surface.Sdf;
        if (sdf == null || !sdf.Ready) return false;
        if (distance <= 0f) return true;
        Transform space = Surface.Space;
        Matrix4x4 m = space.localToWorldMatrix, w = space.worldToLocalMatrix;
        Vector3 x = m.MultiplyPoint3x4(_pos), n = WorldNormal(w, _grad), h = Flat(m.MultiplyVector(_fwd), n);
        float cell = sdf.Cell * MinScale(m);
        int steps = Mathf.Clamp(Mathf.CeilToInt(distance / (StepCells * cell)), 1, MaxSubsteps);
        float ds = distance / steps;
        for (int i = 0; i < steps; i++)
        {
            Vector3 next = x + h * ds;
            if (!Project(sdf, w, ref next, out Vector3 local, out Vector3 grad)) return false;
            moved += (next - x).magnitude;
            Vector3 up = WorldNormal(w, grad);
            h = Flat(Quaternion.FromToRotation(n, up) * h, up);
            x = next; n = up;
            _pos = local; _grad = grad;
        }
        _world = x;
        _fwd = w.MultiplyVector(h);
        Normal = n;
        return true;
    }

    /// <summary>World pose for the current frame, riding the surface's current transform.</summary>
    public void Pose(out Vector3 position, out Quaternion rotation)
    {
        if (!Surface)
        {
            position = _world + Normal * hoverHeight;
            rotation = Quaternion.LookRotation(Tangent(_fwd), Normal);
            return;
        }
        Transform space = Surface.Space;
        Matrix4x4 m = space.localToWorldMatrix, w = space.worldToLocalMatrix;
        Vector3 n = WorldNormal(w, _grad);
        Normal = n;
        _world = m.MultiplyPoint3x4(_pos);
        position = _world + n * hoverHeight;
        rotation = Quaternion.LookRotation(Flat(m.MultiplyVector(_fwd), n), n);
    }

    bool TryAttachWall(Vector3 point, Surface on, Vector3 forward)
    {
        Vessel vessel = Vessel.Active;
        if (!vessel || vessel.InOpenBreach(point, 0.5f)) return false;
        Transform space = on.Space;
        Matrix4x4 m = space.localToWorldMatrix, w = space.worldToLocalMatrix;
        Vector3 localIn = w.MultiplyPoint3x4(point);
        vessel.ProjectToWallLocal(localIn, out _, out _, out Vector3 localSurf, out Vector3 localNorm);
        Vector3 x = m.MultiplyPoint3x4(localSurf);
        if ((x - point).sqrMagnitude > 64f) return false;

        Surface = on;
        _attached = true;
        _pos = localSurf;
        _grad = localNorm;
        _world = x;
        _node = null;
        Normal = WorldNormal(w, localNorm);
        SetHeading(forward);
        return true;
    }

    bool CrawlWall(float distance, out float moved)
    {
        moved = 0f;
        Vessel vessel = Vessel.Active;
        if (!vessel) return false;
        if (distance <= 0f) return !vessel.InOpenBreach(_world, 0.5f);
        Transform space = Surface.Space;
        Matrix4x4 m = space.localToWorldMatrix, w = space.worldToLocalMatrix;
        Vector3 x = m.MultiplyPoint3x4(_pos), n = WorldNormal(w, _grad), h = Flat(m.MultiplyVector(_fwd), n);
        int steps = Mathf.Clamp(Mathf.CeilToInt(distance / 2f), 1, MaxSubsteps);
        float ds = distance / steps;
        for (int i = 0; i < steps; i++)
        {
            Vector3 cand = x + h * ds;
            if (vessel.InOpenBreach(cand, 0.5f)) return false;
            vessel.ProjectToWallLocal(w.MultiplyPoint3x4(cand), out _, out _, out Vector3 local, out Vector3 grad);
            Vector3 next = m.MultiplyPoint3x4(local);
            moved += (next - x).magnitude;
            Vector3 up = WorldNormal(w, grad);
            h = Flat(Quaternion.FromToRotation(n, up) * h, up);
            x = next; n = up;
            _pos = local; _grad = grad;
        }
        _world = x;
        _fwd = w.MultiplyVector(h);
        Normal = n;
        return true;
    }

    internal void NudgeOnWall(Vector3 worldDelta)
    {
        if (!_attached || !Surface || !Surface.isVesselWall) return;
        Vessel vessel = Vessel.Active;
        if (!vessel) return;
        Transform space = Surface.Space;
        Matrix4x4 m = space.localToWorldMatrix, w = space.worldToLocalMatrix;
        Vector3 cand = m.MultiplyPoint3x4(_pos) + worldDelta;
        vessel.ProjectToWallLocal(w.MultiplyPoint3x4(cand), out _, out _, out Vector3 local, out Vector3 grad);
        _pos = local;
        _grad = grad;
        _world = m.MultiplyPoint3x4(local);
        Normal = WorldNormal(w, grad);
    }

    // World point 'x' onto the field's zero set by Newton steps along the world gradient (the shortest world move: right
    // under non-uniform scale). 'local' / 'grad': where it landed, mesh space. False off the grid or nowhere near.
    static bool Project(SurfaceSdf sdf, in Matrix4x4 w, ref Vector3 x, out Vector3 local, out Vector3 grad)
    {
        local = w.MultiplyPoint3x4(x);
        grad = default;
        float f = float.MaxValue, settled = Settled * sdf.Cell;
        for (int k = 0; k < Newton; k++)
        {
            if (!sdf.Sample(local, out f, out grad)) return false;
            if (Mathf.Abs(f) <= settled) return true;
            Vector3 g = WorldGradient(w, grad);
            float gg = g.sqrMagnitude;
            if (gg < 1e-12f) return false;
            x -= g * (f / gg);
            local = w.MultiplyPoint3x4(x);
        }
        // The last step's gradient is from just before it (off by |f| x curvature: nothing).
        return Mathf.Abs(f) < Lost * sdf.Cell || sdf.Sample(local, out f, out grad) && Mathf.Abs(f) < Lost * sdf.Cell;
    }

    // The field's gradient in world space: W^T g (W = world -> mesh), so the normal stays perpendicular when stretched.
    static Vector3 WorldGradient(in Matrix4x4 w, Vector3 g) =>
        new Vector3(w.m00 * g.x + w.m10 * g.y + w.m20 * g.z, w.m01 * g.x + w.m11 * g.y + w.m21 * g.z, w.m02 * g.x + w.m12 * g.y + w.m22 * g.z);

    static Vector3 WorldNormal(in Matrix4x4 w, Vector3 g)
    {
        Vector3 n = WorldGradient(w, g);
        return n.sqrMagnitude > 1e-20f ? n.normalized : Vector3.up;
    }

    static float MinScale(in Matrix4x4 m)
    {
        float a = new Vector3(m.m00, m.m10, m.m20).sqrMagnitude, b = new Vector3(m.m01, m.m11, m.m21).sqrMagnitude,
              c = new Vector3(m.m02, m.m12, m.m22).sqrMagnitude;
        return Mathf.Sqrt(Mathf.Min(a, Mathf.Min(b, c)));
    }

    Vector3 Tangent(Vector3 v) => Flat(v, Normal);

    static Vector3 Flat(Vector3 v, Vector3 n)
    {
        Vector3 h = Vector3.ProjectOnPlane(v, n);
        return h.sqrMagnitude > 1e-8f ? h.normalized : Organism.AnyPerpendicular(n);
    }
}
