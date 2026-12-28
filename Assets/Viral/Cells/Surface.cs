using System.Collections.Generic;
using Pathfinding;
using UnityEngine;

/// <summary>
/// Makes a MeshRenderer walkable, however it moves, turns or scales; also ripples (Surface.Ripples.cs), a concave
/// body's collider (Surface.Collider.cs) and tendrils (Surface.Tendrils.cs). Per mesh, shared, mesh space: the
/// SurfaceMap (legs), the smooth SurfaceSdf crawlers walk (NavSurface), and an A* NavMeshGraph for AI routing
/// (SurfaceField; queries go through the renderer's Transform). Meshes need Read/Write.
/// </summary>
[DisallowMultipleComponent]
public partial class Surface : MonoBehaviour
{
    [Tooltip("The walkable mesh. Empty = this object's own MeshRenderer.")]
    public MeshRenderer meshRenderer;
    [Tooltip("A cell: raises immune signals, a command-mode \"Cell\" target, a spawn anchor. Off for chunks, white cells.")]
    public bool isCell = true;
    [Tooltip("Procedural blood vessel inner wall: walkable analytically; skips mesh bake, collider split, SDF and A* graph.")]
    public bool isVesselWall;

    // Graphs are baked scaled up to this size: A* stores millimetres, so a radius-0.5 mesh would be 500 steps across.
    const float GraphSize = 100f;
    public const int DisplacementChannel = 3; // UV3: crack-free displacement direction (BloodCellTriplanar)

    NavMeshGraph _graph; // a script reload drops it: Graph finds / re-adds it
    Mesh _mesh;
    [SerializeField, HideInInspector] Mesh _bakedFrom; // source of the baked copy in use (Baked, after a reload)
    float _scale = 1f; // mesh -> graph space
    SurfaceMap _map;
    SurfaceSdf _sdf;
    int _allIndex = -1;
    Transform _listedAs;
    [System.NonSerialized] bool _awake;

    /// <summary>Every enabled Surface (the command line's "all"). Swap-removed.</summary>
    public static readonly List<Surface> All = new List<Surface>();
    static readonly Dictionary<Transform, Surface> BySpace = new Dictionary<Transform, Surface>();
    static readonly Dictionary<Mesh, Mesh> Baked = new Dictionary<Mesh, Mesh>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { All.Clear(); BySpace.Clear(); Baked.Clear(); }

    public MeshRenderer Renderer => meshRenderer ? meshRenderer : meshRenderer = GetComponent<MeshRenderer>();
    /// <summary>The Transform the surface moves with (the renderer's).</summary>
    public Transform Space => Renderer ? Renderer.transform : transform;
    public Mesh Mesh => _mesh || !Renderer || !Renderer.TryGetComponent(out MeshFilter f) ? _mesh : _mesh = f.sharedMesh;
    /// <summary>Nearest-point map of the mesh (legs plant with it); null for an unreadable mesh or the vessel wall.</summary>
    public SurfaceMap Map => isVesselWall ? null : _map ??= SurfaceMap.For(Mesh);
    /// <summary>The smooth walk surface (NavSurface): null for an unreadable mesh or the vessel wall.</summary>
    public SurfaceSdf Sdf => isVesselWall ? null : _sdf ??= SurfaceSdf.For(Mesh, Map);
    /// <summary>Mesh space -> graph space (A*'s scaled-up copy; SurfaceField).</summary>
    public float GraphScale => Scale;
    public GraphMask Mask => Graph != null ? GraphMask.FromGraph(_graph) : GraphMask.everything;
    float Scale => Graph != null ? _scale : 1f; // makes sure the graph (and its scale) exist

    /// <summary>This mesh's graph, built on first use. Null without a mesh or on the vessel wall.</summary>
    public NavMeshGraph Graph
    {
        get
        {
            if (isVesselWall) return null;
            if (Live(_graph)) return _graph;
            if (!Mesh) return null;
            Vector3 e = _mesh.bounds.extents;
            _scale = GraphSize / Mathf.Max(1e-5f, Mathf.Max(e.x, Mathf.Max(e.y, e.z)));
            return _graph = GraphFor(_mesh, _scale);
        }
    }

    void Awake()
    {
        _awake = true;
        if (isVesselWall) return;
        BakeDisplacement();
        SplitCollider(); // Surface.Collider.cs
    }

    // After every Awake, so a scene Pathfinder has its graphs; the walk field (worker) and the graph now, not as a
    // hitch on the first touchdown / chase.
    void Start() { if (!isVesselWall) { _ = Sdf; _ = Graph; } }

    void OnEnable()
    {
        _allIndex = All.Count;
        All.Add(this);
        // After a script reload (statics empty, no Awake): the baked copy known again, the LOD list rejoined, and
        // Start redone (Graph revives AstarPath and re-adds this mesh's graph) before creatures re-land.
        if (_bakedFrom && Mesh && !Baked.ContainsKey(_bakedFrom)) Baked[_bakedFrom] = Baked[_mesh] = _mesh;
        ListForLod();
        EnsureTick();
        if (!_awake) { _awake = true; Start(); }
    }

    void OnDisable()
    {
        if (_allIndex < 0 || _allIndex >= All.Count || All[_allIndex] != this) _allIndex = All.IndexOf(this);
        if (_allIndex < 0) return;
        Surface last = All[All.Count - 1];
        All[_allIndex] = last;
        last._allIndex = _allIndex;
        All.RemoveAt(All.Count - 1);
        _allIndex = -1;
    }

    /// <summary>The Surface whose Space is 't' (what ISurfaceContact.Surface reports), or null.</summary>
    public static Surface Of(Transform t)
    {
        if (!t) return null;
        if (BySpace.TryGetValue(t, out Surface s) && s) return s;
        s = t.GetComponentInParent<Surface>();
        if (s && s.Space == t) { BySpace[t] = s; s._listedAs = t; }
        return s;
    }

    // World <-> graph (SurfaceField). Directions carry rotation only.
    public Vector3 ToGraph(Vector3 world) => Space.InverseTransformPoint(world) * Scale;
    public Vector3 ToWorldDir(Vector3 graph) => Space.TransformDirection(graph);

    // ---------------- displacement direction ----------------

    // Displacing along normals tears a mesh where one position has several normals (a cube's edges): every mesh gets a
    // copy with one direction per position in UV3.xyz (angle-weighted face average, so a cube corner is the diagonal),
    // and in .w the longest edge touching that position (mesh units): the shader eases the relief off where those edges
    // need more pieces than tessellation gives (a cylinder's long sides went spiky); negative where the position has
    // copies with different normals (a hard edge: no Phong rounding there). Per position, so copies agree.
    void BakeDisplacement()
    {
        if (!Renderer || !Renderer.TryGetComponent(out MeshFilter filter) || !filter.sharedMesh) return;
        Mesh source = filter.sharedMesh;
        if (!Baked.TryGetValue(source, out Mesh baked) || !baked)
        {
            if (!source.isReadable) return; // can't read it in a build: displace along normals
            baked = Instantiate(source);
            baked.name = source.name;
            baked.SetUVs(DisplacementChannel, DisplacementDirections(source));
            Baked[source] = Baked[baked] = baked; // (a filter may already hold the copy)
        }
        if (baked != source) _bakedFrom = source;
        filter.sharedMesh = _mesh = baked;
    }

    static List<Vector4> DisplacementDirections(Mesh mesh)
    {
        Vector3[] vertices = mesh.vertices, meshNormals = mesh.normals;
        int[] triangles = mesh.triangles;
        var sums = new Dictionary<Vector3Int, Vector3>();
        var edges = new Dictionary<Vector3Int, float>();
        var firstNormal = new Dictionary<Vector3Int, Vector3>();
        var hard = new HashSet<Vector3Int>();
        for (int i = 0; i < vertices.Length && i < meshNormals.Length; i++)
        {
            Vector3Int k = Key(vertices[i]);
            if (!firstNormal.TryGetValue(k, out Vector3 first)) firstNormal[k] = meshNormals[i];
            else if (Vector3.Dot(first, meshNormals[i]) < 0.9998f) hard.Add(k); // > ~1 degree apart
        }
        Vector3Int Key(Vector3 p) => Vector3Int.RoundToInt(p * 1e4f);
        for (int t = 0; t < triangles.Length; t += 3)
        {
            Vector3 a = vertices[triangles[t]], b = vertices[triangles[t + 1]], c = vertices[triangles[t + 2]];
            float longest = Mathf.Max(Mathf.Max((b - a).magnitude, (c - b).magnitude), (a - c).magnitude);
            Edge(a); Edge(b); Edge(c);
            void Edge(Vector3 p) => edges[Key(p)] = Mathf.Max(edges.TryGetValue(Key(p), out float e) ? e : 0f, longest);
            Vector3 n = Vector3.Cross(b - a, c - a);
            if (n.sqrMagnitude < 1e-16f) continue;
            n.Normalize();
            Add(a, Vector3.Angle(b - a, c - a));
            Add(b, Vector3.Angle(c - b, a - b));
            Add(c, Vector3.Angle(a - c, b - c));
            void Add(Vector3 p, float angle) => sums[Key(p)] = (sums.TryGetValue(Key(p), out Vector3 s) ? s : Vector3.zero) + n * angle;
        }
        var directions = new List<Vector4>(vertices.Length);
        for (int i = 0; i < vertices.Length; i++)
        {
            Vector3 d = sums.TryGetValue(Key(vertices[i]), out Vector3 s) && s.sqrMagnitude > 1e-12f ? s.normalized
                      : i < meshNormals.Length ? meshNormals[i] : Vector3.up;
            float edge = edges.TryGetValue(Key(vertices[i]), out float e) ? e : 0f;
            directions.Add(new Vector4(d.x, d.y, d.z, hard.Contains(Key(vertices[i])) ? -Mathf.Max(edge, 1e-6f) : edge));
        }
        return directions;
    }

    // ---------------- graphs ----------------

    static bool Live(NavMeshGraph graph)
    {
        NavGraph[] graphs = AstarPath.active != null ? AstarPath.active.data.graphs : null;
        return graph != null && graphs != null && graph.graphIndex < graphs.Length && graphs[graph.graphIndex] == graph;
    }

    // The shared graph for a mesh: found if any Surface has built it, else added and scanned.
    static NavMeshGraph GraphFor(Mesh mesh, float scale)
    {
        AstarPath astar = Pathfinder();
        if (astar.data.graphs != null)
            foreach (NavGraph g in astar.data.graphs)
                if (g is NavMeshGraph n && n.sourceMesh == mesh && Mathf.Approximately(n.scale, scale)
                    && n.offset == Vector3.zero && n.rotation == Vector3.zero && !n.recalculateNormals)
                    return n;
        if (!mesh.isReadable)
            Debug.LogError($"Surface: mesh '{mesh.name}' isn't walkable: turn on Read/Write in its import settings.", mesh);
        var graph = (NavMeshGraph)astar.data.AddGraph(typeof(NavMeshGraph));
        graph.name = mesh.name;
        graph.sourceMesh = mesh;
        graph.scale = scale;
        graph.recalculateNormals = false; // it rewinds triangles to face up: wrong on a closed 3D shape
        astar.Scan(graph);
        SurfaceField.Forget(graph);
        return graph;
    }

    static AstarPath Pathfinder()
    {
        if (AstarPath.active != null) return AstarPath.active;
        AstarPath astar = FindAnyObjectByType<AstarPath>();
        if (!astar)
        {
            astar = new GameObject("Pathfinder").AddComponent<AstarPath>();
            astar.scanOnStartup = false;
            return astar;
        }
        // A script reload cleared A*'s singleton and graphs and doesn't re-run its Awake: redo what Awake set up
        // (the scene's graphs; ours are re-added by GraphFor on first use).
        astar.ConfigureReferencesInternal();
        astar.data.FindGraphTypes();
        astar.data.Awake();
        astar.data.UpdateShortcuts();
        if (astar.scanOnStartup && (!astar.data.cacheStartup || astar.data.file_cachedStartup == null)) astar.Scan();
        return astar;
    }
}
