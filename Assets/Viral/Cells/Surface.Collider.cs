using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// A dynamic body only takes convex MeshColliders, and a hull lids every dent (a red cell's dimples: the body sank into
/// the lid and shoved its own cell). So a convex MeshCollider over a concave mesh is replaced by convex pieces: the
/// solid cut into boxes, the worst halved until each is convex within Tolerance. Built + cooked once per mesh.
/// Collider LOD: past DetailDistance from every Organism a cell keeps its hull (no piece objects made); pieces are
/// made the first time a creature comes near. Round-robin, a fifteenth of the split surfaces a frame vs every
/// organism: O(surfaces x organisms / 15) (needs a grid at thousands of AIs).
/// </summary>
public partial class Surface
{
    const float Tolerance = 0.012f;    // how far a piece may bridge a dent, x mesh size (Cell prefab)
    const int MaxPieces = 48, MaxDepth = 10;
    const float DetailDistance = 90f, PrewarmDistance = 130f; // metres beyond its own radius

    // Serialized (hidden) so a script reload finds the runtime-made pieces again instead of making them twice.
    [SerializeField, HideInInspector] MeshCollider _hull; // set = split: the hull the pieces replace near creatures
    [SerializeField, HideInInspector] Collider[] _pieces; // made on first need (empty = not yet)
    [SerializeField, HideInInspector] bool _detailed;
    [System.NonSerialized] Collider[] _colliders;
    [System.NonSerialized] int _lodIndex = -1;

    static readonly List<Surface> s_split = new List<Surface>();
    static readonly List<Vector3> s_organisms = new List<Vector3>();
    static readonly List<Collider> s_found = new List<Collider>(), s_gather = new List<Collider>(); // static-ok: scratch, cleared after each use
    static readonly string[] PieceNames = new string[64]; // static-ok: cache of constant names ("Collider Piece i")
    static int s_lodFrame = -1, s_lodCursor;
    // Per mesh: its pieces, or null when convex enough for one hull.
    static readonly Dictionary<Mesh, Mesh[]> PieceCache = new Dictionary<Mesh, Mesh[]>(); // static-ok: keyed by asset meshes; a destroyed entry is rebuilt (pieces[0] check); kept, Play skips re-cutting

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetColliderStatics() { s_split.Clear(); s_organisms.Clear(); s_lodFrame = -1; s_lodCursor = 0; }

    bool PiecesMade => _pieces != null && _pieces.Length > 0;

    /// <summary>Drop cached collider list after runtime MeshColliders are attached or removed.</summary>
    internal void RefreshColliders() => _colliders = null;

    /// <summary>The (solid) colliders this surface's body is made of: its own, plus its pieces once made.</summary>
    public Collider[] Colliders
    {
        get
        {
            if (_colliders != null) return _colliders;
            List<Collider> list = s_gather; // scratch: only the array is kept
            GetComponents(s_found);
            foreach (Collider c in s_found) if (!c.isTrigger) list.Add(c);
            if (Space != transform)
            {
                Space.GetComponents(s_found);
                foreach (Collider c in s_found) if (!c.isTrigger && !list.Contains(c)) list.Add(c);
            }
            if (PiecesMade) list.AddRange(_pieces);
            _colliders = list.ToArray();
            list.Clear();
            s_found.Clear();
            return _colliders;
        }
    }

    /// <summary>Nearest point on this surface's colliders (any shape, pieces included).</summary>
    public Vector3 ClosestPoint(Vector3 point)
    {
        Vector3 best = point;
        float bestSq = float.PositiveInfinity;
        foreach (Collider c in Colliders)
        {
            if (!c || !c.enabled) continue;
            Vector3 p = c is MeshCollider m && !m.convex ? c.bounds.ClosestPoint(point) : c.ClosestPoint(point);
            if ((p - point).sqrMagnitude < bestSq) { bestSq = (p - point).sqrMagnitude; best = p; }
        }
        return best;
    }

    // Awake: a convex MeshCollider over a concave mesh becomes split (pieces cut and cached now, made later).
    void SplitCollider()
    {
        if (_hull) return;
        foreach (Collider c in Colliders)
            if (c is MeshCollider m && m.convex && m.sharedMesh)
            {
                if (m.sharedMesh.isReadable && Pieces(m) != null) { _hull = m; _detailed = false; }
                return;
            }
    }

    // Into the collider LOD's list (OnEnable: after Awake, and after a script reload emptied it).
    void ListForLod()
    {
        if (!_hull || (_lodIndex >= 0 && _lodIndex < s_split.Count && s_split[_lodIndex] == this)) return;
        _lodIndex = s_split.Count;
        s_split.Add(this);
    }

    void OnDestroy()
    {
        if (!ReferenceEquals(_listedAs, null)) BySpace.Remove(_listedAs);
        if (_lodIndex < 0 || _lodIndex >= s_split.Count || s_split[_lodIndex] != this) return;
        Surface last = s_split[s_split.Count - 1];
        s_split[_lodIndex] = last;
        last._lodIndex = _lodIndex;
        s_split.RemoveAt(s_split.Count - 1);
    }

    /// <summary>Every collider off for good (the body is bursting): the collider LOD leaves it alone.</summary>
    public void RemoveColliders()
    {
        _hull = null;
        foreach (Collider c in Colliders) if (c) c.enabled = false;
    }

    /// <summary>Build and cook split convex collider pieces without switching off the hull yet.</summary>
    public void PrewarmPieces()
    {
        if (!_hull || PiecesMade) return;
        Mesh[] meshes = Pieces(_hull);
        if (meshes == null) { _hull = null; return; }
        _pieces = new Collider[meshes.Length];
        for (int i = 0; i < meshes.Length; i++)
        {
            string name = i < PieceNames.Length ? PieceNames[i] ??= "Collider Piece " + i : "Collider Piece " + i;
            var go = new GameObject(name) { layer = _hull.gameObject.layer };
            go.transform.SetParent(_hull.transform, false);
            var mc = go.AddComponent<MeshCollider>();
            mc.enabled = false;
            mc.cookingOptions = _hull.cookingOptions;
            mc.convex = true; // before the mesh, so it's cooked once, as a hull
            mc.sharedMesh = meshes[i];
            mc.sharedMaterial = _hull.sharedMaterial;
            mc.includeLayers = _hull.includeLayers;
            mc.excludeLayers = _hull.excludeLayers;
            mc.layerOverridePriority = _hull.layerOverridePriority;
            _pieces[i] = mc;
        }
        _colliders = null; // the hull stays among them (switched off near creatures)
    }

    /// <summary>Pieces (true) or the one hull (false). Pieces are made the first time they're asked for.</summary>
    public void UseDetailedCollider(bool on)
    {
        if (!_hull || on == _detailed) return;
        if (on && !PiecesMade) PrewarmPieces();
        if (!PiecesMade) return;
        _detailed = on;
        foreach (Collider c in _pieces) if (c) c.enabled = on;
        _hull.enabled = !on;
    }

    // Round-robin collider LOD + immediate per-frame viewer check/prewarm (from TickAll in Surface.Ripples.cs).
    static void StepColliderLod()
    {
        if (s_lodFrame == Time.frameCount || s_split.Count == 0) return;
        s_lodFrame = Time.frameCount;
        s_organisms.Clear();
        foreach (Organism o in Organism.All) if (o) s_organisms.Add(o.transform.position);
        VirusMovement local = VirusMovement.Local;
        bool hasViewer = local || SimulationTicker.HasCamera;
        Vector3 viewer = local ? local.transform.position : SimulationTicker.CameraPosition;
        if (local && local.TryGetComponent(out Rigidbody vrb) && !vrb.isKinematic)
            viewer += vrb.linearVelocity * 0.25f;

        if (hasViewer)
        {
            int prewarmed = 0;
            float prewarmPad = PrewarmDistance - DetailDistance;
            for (int i = 0; i < s_split.Count; i++)
            {
                Surface s = s_split[i];
                if (!s || !s._hull || !s.isActiveAndEnabled) continue;
                Transform t = s._hull.transform;
                Bounds b = s._hull.sharedMesh.bounds;
                Vector3 scale = t.lossyScale, centre = t.TransformPoint(b.center);
                float radius = b.extents.magnitude * Mathf.Max(Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y)), Mathf.Abs(scale.z));
                float detailReach = radius + DetailDistance;
                float sq = (viewer - centre).sqrMagnitude;
                if (sq < detailReach * detailReach) { s.UseDetailedCollider(true); continue; }
                if (prewarmed < 1 && !s.PiecesMade)
                {
                    float preReach = detailReach + prewarmPad;
                    if (sq < preReach * preReach)
                    {
                        s.PrewarmPieces();
                        _ = s.Map;
                        _ = s.Sdf;
                        prewarmed++;
                    }
                }
            }
        }

        for (int n = (s_split.Count + 14) / 15; n > 0; n--)
        {
            if (s_lodCursor >= s_split.Count) s_lodCursor = 0;
            Surface s = s_split[s_lodCursor++];
            if (!s || !s._hull || !s.isActiveAndEnabled) continue;
            // From the mesh, not the collider: a disabled collider's bounds are empty.
            Transform t = s._hull.transform;
            Bounds b = s._hull.sharedMesh.bounds;
            Vector3 scale = t.lossyScale, centre = t.TransformPoint(b.center);
            float reach = b.extents.magnitude * Mathf.Max(Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y)), Mathf.Abs(scale.z)) + DetailDistance;
            bool near = hasViewer && (viewer - centre).sqrMagnitude < reach * reach;
            if (!near)
                foreach (Vector3 p in s_organisms)
                    if ((p - centre).sqrMagnitude < reach * reach) { near = true; break; }
            s.UseDetailedCollider(near);
        }
    }

    static Mesh[] Pieces(MeshCollider hull)
    {
        Mesh mesh = hull.sharedMesh;
        if (PieceCache.TryGetValue(mesh, out Mesh[] pieces) && (pieces == null || pieces.Length == 0 || pieces[0])) return pieces;
        List<Vector3[]> points = Decompose(mesh.vertices, mesh.triangles, mesh.bounds);
        pieces = null;
        if (points != null)
        {
            pieces = new Mesh[points.Count];
            for (int i = 0; i < points.Count; i++)
            {
                Vector3[] p = points[i];
                var tris = new int[(p.Length - 2) * 3]; // a fan: only the points matter, the collider is their hull
                for (int t = 0; t < p.Length - 2; t++) { tris[3 * t + 1] = t + 1; tris[3 * t + 2] = t + 2; }
                pieces[i] = new Mesh { name = $"{mesh.name} piece {i}" };
                pieces[i].SetVertices(p);
                pieces[i].SetTriangles(tris, 0);
                pieces[i].RecalculateBounds();
                Physics.BakeMesh(pieces[i].GetInstanceID(), true, hull.cookingOptions); // cooked once, shared
            }
            Debug.Log($"Surface: '{mesh.name}' is concave; its collider is {pieces.Length} convex pieces.");
        }
        return PieceCache[mesh] = pieces;
    }

    // Split the mesh's box in half along its longest side, worst box first, until the solid inside each box is convex
    // within the tolerance. A piece is the solid inside its box (the mesh clipped to it, plus the box's corners and edge
    // crossings inside), so pieces are volumetric, meet face to face and only split where the shape is concave. Needs a
    // closed mesh (inside told by ray parity); an open one keeps its hull. Null = convex enough, or not closed.
    static List<Vector3[]> Decompose(Vector3[] vertices, int[] tris, Bounds bounds)
    {
        Vector3 e = bounds.extents;
        float size = Mathf.Max(1e-6f, Mathf.Max(e.x, Mathf.Max(e.y, e.z))), tol = Tolerance * size;
        var solid = new Solid(vertices, tris, size);
        if (!solid.Closed) return null;
        var points = new List<Vector3>();
        Vector3 pad = Vector3.one * (1e-4f * size);
        Box root = solid.Measure(bounds.min - pad, bounds.max + pad, 0, points);
        if (root.points == null || root.gap <= tol) return null;
        var open = new List<Box> { root };
        while (open.Count < MaxPieces)
        {
            int worst = -1;
            for (int i = 0; i < open.Count; i++)
                if (open[i].gap > tol && open[i].depth < MaxDepth && (worst < 0 || open[i].gap > open[worst].gap)) worst = i;
            if (worst < 0) break; // all fit
            Box b = open[worst];
            open.RemoveAt(worst);
            Vector3 extent = b.hi - b.lo, hi1 = b.hi, lo2 = b.lo;
            int axis = extent.x >= extent.y && extent.x >= extent.z ? 0 : extent.y >= extent.z ? 1 : 2;
            hi1[axis] = lo2[axis] = 0.5f * (b.lo[axis] + b.hi[axis]);
            Box one = solid.Measure(b.lo, hi1, b.depth + 1, points), two = solid.Measure(lo2, b.hi, b.depth + 1, points);
            if (one.points != null) open.Add(one);
            if (two.points != null) open.Add(two);
        }
        var pieces = new List<Vector3[]>(open.Count);
        foreach (Box b in open) if (!Flat(b.points, 1e-3f * size)) pieces.Add(b.points);
        return pieces;
    }

    struct Box { public Vector3 lo, hi; public int depth; public float gap; public Vector3[] points; }

    // All points (nearly) in one plane: no volume, the hull can't be cooked.
    static bool Flat(Vector3[] p, float eps)
    {
        Vector3 a = p[0], b = a, c = a;
        float best = 0f;
        foreach (Vector3 x in p) if ((x - a).sqrMagnitude > best) { best = (x - a).sqrMagnitude; b = x; }
        if (best < eps * eps) return true;
        best = 0f;
        foreach (Vector3 x in p) if (Vector3.Cross(b - a, x - a).sqrMagnitude > best) { best = Vector3.Cross(b - a, x - a).sqrMagnitude; c = x; }
        Vector3 n = Vector3.Cross(b - a, c - a);
        if (n.sqrMagnitude < 1e-20f) return true;
        n.Normalize();
        foreach (Vector3 x in p) if (Mathf.Abs(Vector3.Dot(n, x - a)) > eps) return false;
        return true;
    }

    // The mesh as a solid: its triangles, their planes, clipping it to a box and measuring the piece there.
    class Solid
    {
        readonly Vector3[] _a, _b, _c, _n, _min, _max;
        readonly Dictionary<Vector3, bool> _inside = new Dictionary<Vector3, bool>();
        readonly List<Vector3> _poly = new List<Vector3>(12), _clip = new List<Vector3>(12), _normals = new List<Vector3>();
        readonly List<Vector3> _dirs = new List<Vector3>();
        readonly List<float> _heights = new List<float>();
        readonly List<int> _faces = new List<int>();
        readonly HashSet<Vector3Int> _seen = new HashSet<Vector3Int>(), _seenDir = new HashSet<Vector3Int>();
        readonly float _weld;
        public readonly bool Closed = true;

        public Solid(Vector3[] v, int[] tris, float size)
        {
            int f = tris.Length / 3;
            _a = new Vector3[f]; _b = new Vector3[f]; _c = new Vector3[f]; _n = new Vector3[f]; _min = new Vector3[f]; _max = new Vector3[f];
            for (int i = 0; i < f; i++)
            {
                Vector3 a = _a[i] = v[tris[3 * i]], b = _b[i] = v[tris[3 * i + 1]], c = _c[i] = v[tris[3 * i + 2]];
                Vector3 n = Vector3.Cross(b - a, c - a);
                _n[i] = n.sqrMagnitude > 1e-24f ? n.normalized : Vector3.zero;
                _min[i] = Vector3.Min(a, Vector3.Min(b, c));
                _max[i] = Vector3.Max(a, Vector3.Max(b, c));
            }
            // Closed: every edge (by welded position) is used an even number of times.
            _weld = 1e4f / size;
            var count = new Dictionary<(Vector3Int, Vector3Int), int>();
            for (int i = 0; i < tris.Length; i += 3)
                for (int e = 0; e < 3; e++)
                {
                    Vector3Int x = Vector3Int.RoundToInt(v[tris[i + e]] * _weld), y = Vector3Int.RoundToInt(v[tris[i + (e + 1) % 3]] * _weld);
                    if (x == y) continue;
                    bool less = x.x != y.x ? x.x < y.x : x.y != y.y ? x.y < y.y : x.z < y.z;
                    var key = less ? (x, y) : (y, x);
                    count[key] = (count.TryGetValue(key, out int k) ? k : 0) + 1;
                }
            foreach (int k in count.Values) if ((k & 1) != 0) { Closed = false; break; }
        }

        // The solid in a box and how far its hull bridges over its surface. Empty box: points null.
        public Box Measure(Vector3 lo, Vector3 hi, int depth, List<Vector3> points)
        {
            int surface = Clip(lo, hi, points);
            var box = new Box { lo = lo, hi = hi, depth = depth };
            if (points.Count < 4) return box;
            box.points = points.ToArray();
            box.gap = Deepest(points, surface);
            return box;
        }

        // How deep the piece's surface sits under the hull of its points, out along each surface normal n, through the
        // support function (an incremental hull broke on a box's many coplanar cut points): p + s n leaves the hull at
        // s = min over u of (h(u) - u.p) / (u.n), over the surface normals in the box and its axes. Over a subset of
        // directions it can only over-measure (more splitting, never a lid). O(points x directions).
        float Deepest(List<Vector3> p, int count)
        {
            _dirs.Clear(); _heights.Clear(); _seenDir.Clear();
            for (int a = 0; a < 3; a++)
            {
                Vector3 axis = Vector3.zero;
                axis[a] = 1f;
                AddDir(axis); AddDir(-axis);
            }
            for (int i = 0; i < count; i++) AddDir(_normals[i]);
            foreach (Vector3 u in _dirs)
            {
                float h = float.MinValue;
                foreach (Vector3 q in p) h = Mathf.Max(h, Vector3.Dot(u, q));
                _heights.Add(h);
            }
            float worst = 0f;
            for (int i = 0; i < count; i++)
            {
                float gap = float.MaxValue;
                for (int d = 0; d < _dirs.Count; d++)
                {
                    float facing = Vector3.Dot(_dirs[d], _normals[i]);
                    if (facing > 1e-3f) gap = Mathf.Min(gap, (_heights[d] - Vector3.Dot(_dirs[d], p[i])) / facing);
                }
                if (gap < float.MaxValue && gap > worst) worst = gap;
            }
            return worst;
        }

        // One direction per ~0.5 degree cell: a face's many clipped points share its normal.
        void AddDir(Vector3 u) { if (_seenDir.Add(Vector3Int.RoundToInt(u * 100f))) _dirs.Add(u); }

        // The solid inside the box as points (no duplicates); the first ones (returned count) are on the mesh's surface,
        // with their outward normals in _normals.
        int Clip(Vector3 lo, Vector3 hi, List<Vector3> points)
        {
            points.Clear(); _faces.Clear(); _seen.Clear(); _normals.Clear();
            for (int i = 0; i < _a.Length; i++)
            {
                Vector3 mn = _min[i], mx = _max[i];
                if (_n[i] == Vector3.zero || mx.x < lo.x || mn.x > hi.x || mx.y < lo.y || mn.y > hi.y || mx.z < lo.z || mn.z > hi.z) continue;
                _poly.Clear(); _poly.Add(_a[i]); _poly.Add(_b[i]); _poly.Add(_c[i]);
                for (int axis = 0; axis < 3 && _poly.Count > 0; axis++)
                {
                    ClipPlane(axis, hi[axis], true);
                    if (_poly.Count > 0) ClipPlane(axis, lo[axis], false);
                }
                if (_poly.Count < 3) continue;
                foreach (Vector3 p in _poly) if (Add(points, p)) _normals.Add(_n[i]);
                _faces.Add(i);
            }
            int surface = points.Count;
            // The box's corners inside the solid, and where its edges cross the surface (each edge from its low end).
            for (int k = 0; k < 8; k++)
                if (Inside(Corner(lo, hi, k))) Add(points, Corner(lo, hi, k));
            for (int k = 0; k < 8; k++)
                for (int axis = 0; axis < 3; axis++)
                {
                    if ((k & (1 << axis)) != 0) continue;
                    Vector3 p = Corner(lo, hi, k), q = Corner(lo, hi, k | (1 << axis));
                    foreach (int i in _faces)
                        if (Ray(p, q - p, i, out float t) && t >= 0f && t <= 1f) Add(points, p + (q - p) * t);
                }
            return surface;
        }

        bool Add(List<Vector3> points, Vector3 p)
        {
            if (!_seen.Add(Vector3Int.RoundToInt(p * _weld))) return false;
            points.Add(p);
            return true;
        }

        static Vector3 Corner(Vector3 lo, Vector3 hi, int k) =>
            new Vector3((k & 1) == 0 ? lo.x : hi.x, (k & 2) == 0 ? lo.y : hi.y, (k & 4) == 0 ? lo.z : hi.z);

        void ClipPlane(int axis, float value, bool keepBelow)
        {
            _clip.Clear();
            for (int i = 0; i < _poly.Count; i++)
            {
                Vector3 a = _poly[i], b = _poly[(i + 1) % _poly.Count];
                bool ia = keepBelow ? a[axis] <= value : a[axis] >= value, ib = keepBelow ? b[axis] <= value : b[axis] >= value;
                if (ia) _clip.Add(a);
                if (ia != ib) _clip.Add(Vector3.Lerp(a, b, (value - a[axis]) / (b[axis] - a[axis])));
            }
            _poly.Clear();
            _poly.AddRange(_clip);
        }

        // Ray parity along a skewed direction (so it doesn't run along edges); shared corners asked once.
        bool Inside(Vector3 p)
        {
            if (_inside.TryGetValue(p, out bool known)) return known;
            Vector3 dir = new Vector3(1f, 0.371f, 0.213f).normalized;
            int hits = 0;
            for (int i = 0; i < _a.Length; i++)
                if (_n[i] != Vector3.zero && Ray(p, dir, i, out float t) && t > 0f) hits++;
            return _inside[p] = (hits & 1) == 1;
        }

        // Möller-Trumbore: t along dir (unnormalised) where it meets triangle i.
        bool Ray(Vector3 o, Vector3 dir, int i, out float t)
        {
            t = 0f;
            Vector3 e1 = _b[i] - _a[i], e2 = _c[i] - _a[i], h = Vector3.Cross(dir, e2);
            float det = Vector3.Dot(e1, h);
            if (Mathf.Abs(det) < 1e-12f) return false;
            float f = 1f / det;
            Vector3 s = o - _a[i], qv = Vector3.Cross(s, e1);
            float u = f * Vector3.Dot(s, h), v = f * Vector3.Dot(dir, qv);
            if (u < 0f || u > 1f || v < 0f || u + v > 1f) return false;
            t = f * Vector3.Dot(e2, qv);
            return true;
        }
    }
}
