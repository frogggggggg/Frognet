using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>A body that draws itself (not a MeshRenderer with a cell-family shader) and can burst (<see cref="CellBurst"/>).
/// WhiteBloodCell is one. A new kind of burstable body implements this.</summary>
public interface IBurstable
{
    /// <summary>What it breaks into: 'mesh' (null = a unit sphere) placed by 'pose' (mesh -> world), shaded like 'look' (a
    /// cell-family material); 'seed' = its shader's BurstSwell seed, so the pieces take over its swollen shape exactly.</summary>
    void BurstShape(out Mesh mesh, out Matrix4x4 pose, out Material look, out float seed);
    /// <summary>World velocity of the body (the pieces keep drifting with it).</summary>
    Vector3 BurstVelocity { get; }
    /// <summary>Start its own swelling (CellBurst.hlsl) from 'entry' (world) at 'start' (Time.time), vanishing at
    /// <see cref="CellBurst.Swell"/>; it stops acting. CellBurst switches its colliders off and destroys it.</summary>
    void Burst(Vector3 entry, float start);
}

/// <summary>
/// Cell death: a large cell-like body bursts from a point. Its own shader (CellBurst.hlsl) swells it for <see cref="Swell"/>
/// s, then it vanishes and an exact copy broken into thick shell pieces (<see cref="CellShards"/>, Hidden/CellDebris, the
/// body's material copied) takes its place: cracks open from the entry round to the far side, pieces are thrown over
/// <see cref="Break"/> s, tumble, drift with the body and dissolve. Bodies: a Surface whose MeshRenderer has a CELL_BURST
/// shader (per-renderer _Burst), or an <see cref="IBurstable"/>. At the tear riders are thrown off and colliders go; then
/// the object is destroyed (streamed: gone for good).
/// Cost: CPU O(bursts) a frame. GPU: one instanced draw per look x shape x detail with visible bursts, all motion from the
/// clock in the vertex stage. A shape is broken once per mesh (first kill).
/// </summary>
public class CellBurst : MonoBehaviour
{
    // Seconds (CellBurst.hlsl has the same: keep them alike).
    public const float Swell = 0.30f, Break = 0.35f, Spread = 0.20f;
    const float MaxLife = 3.0f; // a piece's longest life after it's thrown (CellDebris.shader)
    const float Gone = Swell + Break + Spread + 0.05f, Total = Gone + MaxLife + 0.1f; // body destroyed (hidden since Swell); done
    const float DrawDistance = 900f;
    const float ThrowOff = 4f;          // m/s riders are thrown off at, on top of the body's own
    const float FullDetailPixels = 150f; // pixels across the radius below which pieces draw coarse

    // Per burst on the GPU: pose rows (mesh -> world, at the kill), centre (mesh space) + radius (mesh units), entry (body
    // radii from the centre) + start time, velocity + radius (world), info (swell seed, -, -, -).
    struct Gpu { public Vector4 m0, m1, m2, centre, entry, velocity, info; }
    const int GpuStride = 7 * 16;

    class Death
    {
        public GameObject root;
        public Surface surface;
        public float start, radius;
        public bool broken, gone;
        public Kind kind;
        public int detail; // this frame: 0 fine, 1 coarse, -1 not drawn
        public Gpu gpu;
        public Vector3 centre, velocity; // world, at the kill
    }

    // A look (the source material) on a shape: one debris material, a draw per detail (fine, coarse).
    class Kind
    {
        public Material source, debris;
        public Mesh[] shape;
        public readonly MaterialPropertyBlock[] props = { new MaterialPropertyBlock(), new MaterialPropertyBlock() };
        public readonly int[] first = new int[2], count = new int[2];
        public readonly Bounds[] bounds = new Bounds[2];
    }

    // Plain fields: a script reload drops them (Prepare remakes them; OnDisable cleans up the bursts in flight).
    List<Death> _deaths;
    List<Kind> _kinds;
    Dictionary<int, Mesh[]> _shapes; // mesh instance id (negative: unreadable, its bounds' ellipsoid; 0 = sphere) -> fine, coarse
    Gpu[] _gpu;
    GraphicsBuffer _buffer;
    Shader _shader;

    static CellBurst s_instance;
    static MaterialPropertyBlock s_rendererProps;
    static readonly int BurstId = Shader.PropertyToID("_Burst"), BurstInfoId = Shader.PropertyToID("_BurstInfo"),
                        BurstsId = Shader.PropertyToID("_Bursts"), OffsetId = Shader.PropertyToID("_BurstOffset"),
                        PhongId = Shader.PropertyToID("_PhongStrength");

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { s_instance = null; s_rendererProps = null; }

    static CellBurst Instance
    {
        get
        {
            if (!s_instance) s_instance = FindAnyObjectByType<CellBurst>();
            if (!s_instance) s_instance = new GameObject("Cell Bursts").AddComponent<CellBurst>();
            s_instance.Prepare();
            return s_instance;
        }
    }

    void Prepare()
    {
        _deaths ??= new List<Death>();
        _kinds ??= new List<Kind>();
        _shapes ??= new Dictionary<int, Mesh[]>();
    }

    /// <summary>Bursts the body 'body' belongs to from 'at' (world, on its surface). False if it can't (no Surface /
    /// IBurstable, no cell-family look) or it's already bursting.</summary>
    public static bool Kill(Transform body, Vector3 at)
    {
        if (!body) return false;
        // A world change (WorldEvents): a client asks the host; the host bursts it and tells everyone.
        if (WorldEvents.Intercept(new NetWorldEvent { kind = (byte)WorldEvents.Kind.Burst, uid = WorldEvents.UidOf(body), point = at })) return false;
        Surface surface = body.GetComponentInParent<Surface>();
        IBurstable custom = body.GetComponentInParent<IBurstable>();
        GameObject root = RootOf(body, surface, custom);
        if (!root) return false;
        CellBurst m = Instance;
        if (m.Find(root) != null) return false;

        Mesh mesh;
        Matrix4x4 pose;
        Material look;
        Vector3 velocity;
        float seed, start = Mathf.Max(Time.time, 1e-3f); // w 0 = whole
        MeshRenderer renderer = null;
        if (custom != null)
        {
            custom.BurstShape(out mesh, out pose, out look, out seed);
            velocity = custom.BurstVelocity;
        }
        else
        {
            renderer = surface ? surface.Renderer : null;
            MeshFilter filter = renderer ? renderer.GetComponent<MeshFilter>() : null;
            if (!filter || !filter.sharedMesh) return false;
            mesh = filter.sharedMesh;
            pose = renderer.localToWorldMatrix;
            look = renderer.sharedMaterial;
            Rigidbody rb = renderer.GetComponentInParent<Rigidbody>();
            velocity = rb ? rb.linearVelocity : Vessel.FlowAt(renderer.transform.position);
            seed = (start * 0.618034f) % 1f * 50f; // BloodCellCore's BurstSeed
        }
        // The blood round it is blown out as it tears (World/Stir: specks, motes and agents nearby scatter).
        Bounds blast = mesh.bounds;
        float blastR = blast.extents.magnitude * pose.lossyScale.x;
        Stir.Pulse(pose.MultiplyPoint3x4(blast.center), blastR * 3f, Mathf.Min(blastR * 0.4f, 2f), 15f, 0.8f, Swell);
        Kind kind = m.KindOf(look, mesh);
        if (kind == null) return false;

        Bounds b = mesh ? mesh.bounds : new Bounds(Vector3.zero, Vector3.one * 2f);
        Vector3 c = b.center;
        float rl = Mathf.Max(Mathf.Max(b.extents.x, b.extents.y), Mathf.Max(b.extents.z, 1e-4f));
        Vector3 q = (pose.inverse.MultiplyPoint3x4(at) - c) / rl; // entry, body radii
        float radius = rl * (((Vector3)pose.GetColumn(0)).magnitude + ((Vector3)pose.GetColumn(1)).magnitude + ((Vector3)pose.GetColumn(2)).magnitude) / 3f;

        if (custom != null) custom.Burst(at, start);
        else
        {
            s_rendererProps ??= new MaterialPropertyBlock();
            renderer.GetPropertyBlock(s_rendererProps); // keeps the ripples' and tendrils' values
            s_rendererProps.SetVector(BurstId, new Vector4(q.x, q.y, q.z, start));
            s_rendererProps.SetVector(BurstInfoId, new Vector4(c.x, c.y, c.z, rl));
            renderer.SetPropertyBlock(s_rendererProps);
        }
        m._deaths.Add(new Death
        {
            root = root, surface = surface, start = start, radius = radius, kind = kind,
            centre = pose.MultiplyPoint3x4(c), velocity = velocity,
            gpu = new Gpu
            {
                m0 = pose.GetRow(0), m1 = pose.GetRow(1), m2 = pose.GetRow(2),
                centre = new Vector4(c.x, c.y, c.z, rl),
                entry = new Vector4(q.x, q.y, q.z, start),
                velocity = new Vector4(velocity.x, velocity.y, velocity.z, radius),
                info = new Vector4(seed, 0f, 0f, 0f),
            },
        });
        return true;
    }

    /// <summary>Whether the object 'body' belongs to is bursting. Free while nothing bursts.</summary>
    public static bool Bursting(Transform body)
    {
        if (!s_instance || s_instance._deaths == null || s_instance._deaths.Count == 0 || !body) return false;
        return s_instance.Find(RootOf(body, body.GetComponentInParent<Surface>(), body.GetComponentInParent<IBurstable>())) != null;
    }

    Death Find(GameObject root)
    {
        if (root) foreach (Death d in _deaths) if (d.root == root) return d;
        return null;
    }

    // What gets destroyed: the streamed object, else the body's Rigidbody, else the Surface / IBurstable itself.
    static GameObject RootOf(Transform body, Surface surface, IBurstable custom)
    {
        WorldEntity e = body.GetComponentInParent<WorldEntity>();
        if (e) return e.gameObject;
        Rigidbody rb = body.GetComponentInParent<Rigidbody>();
        if (rb && (!surface || surface.transform.IsChildOf(rb.transform))) return rb.gameObject;
        if (custom is Component c && c) return c.gameObject;
        return surface ? surface.gameObject : null;
    }

    void Update()
    {
        Prepare();
        float now = Time.time;
        for (int i = _deaths.Count - 1; i >= 0; i--)
        {
            Death d = _deaths[i];
            float age = now - d.start;
            if (!d.broken && age >= Swell) { d.broken = true; Tear(d, age); }
            if (!d.gone && age >= Gone)
            {
                d.gone = true;
                if (d.root) Destroy(d.root);
                if (PathManager.I) PathManager.I.Rescan(); // it was an obstacle for flying AI
            }
            if (age < Total) continue;
            _deaths[i] = _deaths[_deaths.Count - 1];
            _deaths.RemoveAt(_deaths.Count - 1);
        }
    }

    // The membrane gives: whatever stands on it is thrown off, and nothing can touch it any more.
    void Tear(Death d, float age)
    {
        Vector3 centre = d.centre + d.velocity * age;
        if (d.surface)
        {
            foreach (Organism o in Organism.All)
            {
                if (!o || o.grounded.surface.nav.Surface != d.surface) continue;
                if (o.TryGetComponent(out VirusMovement player)) player.ExitFocusMode();
                o.Hold(Intent.Focus, 0f);
                o.Hold(Intent.Drill, 0f);
                o.Hold(Intent.Tether, 0f);
                o.grounded.surface.Detach(d.velocity + (o.transform.position - centre).normalized * ThrowOff);
            }
            d.surface.RemoveColliders();
        }
        if (d.root) foreach (Collider c in d.root.GetComponentsInChildren<Collider>()) c.enabled = false;
    }

    void LateUpdate()
    {
        if (_deaths == null || _deaths.Count == 0) return;
        if (_gpu == null || _gpu.Length < _deaths.Count) _gpu = new Gpu[Mathf.NextPowerOfTwo(_deaths.Count)];

        // Detail by pixels across the radius (pixels per metre at 1 m: one camera read a frame).
        Camera cam = Camera.main;
        bool ortho = cam && cam.orthographic;
        float pixelsPerMetre = !cam ? 1000f : ortho ? Screen.height / (2f * Mathf.Max(cam.orthographicSize, 1e-3f))
                             : Screen.height / (2f * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad));
        Vector3 camPos = SimulationTicker.CameraPosition;
        float now = Time.time;
        foreach (Death d in _deaths)
        {
            float age = now - d.start;
            d.detail = -1;
            if (age < Swell) continue; // still the body
            Vector3 c = d.centre + d.velocity * age;
            float dist = Vector3.Distance(c, camPos);
            if (dist > DrawDistance + d.radius * 4f || !SimulationTicker.OnScreen(c, d.radius * 4f)) continue;
            d.detail = d.radius * pixelsPerMetre / (ortho ? 1f : Mathf.Max(dist, 0.1f)) >= FullDetailPixels ? 0 : 1;
        }

        // Packed by kind and detail, so each draw's bursts are contiguous.
        int n = 0;
        foreach (Kind kind in _kinds)
            for (int detail = 0; detail < 2; detail++)
            {
                kind.first[detail] = n;
                foreach (Death d in _deaths)
                {
                    if (d.kind != kind || d.detail != detail) continue;
                    _gpu[n] = d.gpu;
                    var bounds = new Bounds(d.centre + d.velocity * (now - d.start), Vector3.one * d.radius * 8f);
                    if (n == kind.first[detail]) kind.bounds[detail] = bounds; else kind.bounds[detail].Encapsulate(bounds);
                    n++;
                }
                kind.count[detail] = n - kind.first[detail];
            }
        if (n == 0) return;
        if (_buffer == null || !_buffer.IsValid() || _buffer.count < _gpu.Length)
        {
            _buffer?.Release();
            _buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _gpu.Length, GpuStride);
        }
        _buffer.SetData(_gpu, 0, 0, n);

        foreach (Kind kind in _kinds)
            for (int detail = 0; detail < 2; detail++)
            {
                Mesh mesh = kind.shape[detail];
                if (kind.count[detail] == 0 || !kind.debris || !mesh) continue;
                MaterialPropertyBlock props = kind.props[detail];
                props.SetBuffer(BurstsId, _buffer);
                props.SetInt(OffsetId, kind.first[detail]);
                var rp = new RenderParams(kind.debris)
                {
                    worldBounds = kind.bounds[detail], matProps = props,
                    shadowCastingMode = ShadowCastingMode.Off, receiveShadows = false,
                };
                Graphics.RenderMeshPrimitives(rp, mesh, 0, kind.count[detail]);
            }
    }

    // Hidden/CellDebris with the source's values (refreshed per kill: live edits to the source show on the next burst)
    // on the mesh broken into pieces once (rounded like the first look that breaks it).
    Kind KindOf(Material source, Mesh mesh)
    {
        if (!source) return null;
        if (!_shader) _shader = Shader.Find("Hidden/CellDebris");
        if (!_shader) { Debug.LogWarning("CellBurst: Hidden/CellDebris not found (add it to ViralBuildAssets)."); return null; }
        int key = !mesh ? 0 : mesh.isReadable ? mesh.GetInstanceID() : -mesh.GetInstanceID();
        if (!_shapes.TryGetValue(key, out Mesh[] shape) || !shape[0])
        {
            float phong = source.HasProperty(PhongId) ? Mathf.Clamp01(source.GetFloat(PhongId)) : 0f;
            CellShards.Build(mesh, phong, out Mesh fine, out Mesh coarse);
            if (shape != null) { shape[0] = fine; shape[1] = coarse; } // kinds hold the array
            else _shapes[key] = shape = new[] { fine, coarse };
        }
        Kind kind = null;
        foreach (Kind k in _kinds) if (k.source == source && k.shape == shape) kind = k;
        if (kind == null)
            _kinds.Add(kind = new Kind
            {
                source = source, shape = shape,
                debris = new Material(_shader) { name = source.name + " (debris)", hideFlags = HideFlags.DontSave },
            });
        kind.debris.CopyMatchingPropertiesFromMaterial(source);
        bool cel = source.IsKeywordEnabled("_SHADING_CEL");
        kind.debris.SetKeyword(new LocalKeyword(_shader, "_SHADING_CEL"), cel);
        kind.debris.SetKeyword(new LocalKeyword(_shader, "_SHADING_SMOOTH"), !cel);
        return kind;
    }

    // A script reload drops the bursts in flight (plain classes): their bodies (hidden since Swell) go now, not never.
    void OnDisable()
    {
        _buffer?.Release();
        _buffer = null;
        if (!ScriptReload.Pending || _deaths == null) return;
        foreach (Death d in _deaths) if (!d.gone && d.root) DestroyImmediate(d.root);
        _deaths.Clear();
    }

    void OnDestroy()
    {
        if (_shapes != null) foreach (Mesh[] s in _shapes.Values) foreach (Mesh m in s) if (m) Destroy(m);
        if (_kinds != null) foreach (Kind k in _kinds) if (k.debris) Destroy(k.debris);
        if (s_instance == this) s_instance = null;
    }
}

/// <summary>
/// A body's mesh broken into thick shell pieces for <see cref="CellBurst"/> (Hidden/CellDebris): a weighted Voronoi of the
/// source triangles (area-stratified seeds; distance + normal bend so a piece doesn't jump a thin middle; per-seed noise
/// and weight: wandering cracks, varied sizes). Each piece is a closed solid (outer surface, the same sunk
/// <see cref="Thickness"/> reversed, walls on its broken edges) so the shader can round it into a ball.
/// Per vertex: position = outer surface point (mesh space, undisplaced), normal; uv0 = displacement direction (Surface's
/// UV3, else the normal) + face (0 outside, 1 inside, 2 broken edge); uv1 = piece pivot (mid shell) + depth; uv2 = the
/// piece's outward normal + radius of a ball of its volume (mesh units).
/// Two meshes, same pieces (fine triangles inherit their source triangle's piece: separate assignments flickered on a
/// detail switch): fine (Phong-subdivided once) and coarse (the source). Unreadable / missing mesh = an icosphere in its bounds.
/// </summary>
public static class CellShards
{
    const int Pieces = 96;
    const float Thickness = 0.08f; // shell depth, body radii

    /// <summary>Breaks 'mesh' (null = a unit sphere) into pieces; 'phong' is the body's Phong rounding (0..1).</summary>
    public static void Build(Mesh mesh, float phong, out Mesh fine, out Mesh coarse)
    {
        var v = new List<Vector3>(); var n = new List<Vector3>(); var d = new List<Vector3>(); var t = new List<int>();
        Bounds bounds = Source(mesh, v, n, d, t);
        float rl = Mathf.Max(Mathf.Max(bounds.extents.x, bounds.extents.y), Mathf.Max(bounds.extents.z, 1e-4f));
        Seed[] seeds = Seeds(v, n, t, rl);
        var piece = new int[t.Count / 3];
        for (int i = 0; i < piece.Length; i++)
        {
            int a = t[i * 3], b = t[i * 3 + 1], c = t[i * 3 + 2];
            piece[i] = PieceOf(seeds, (v[a] + v[b] + v[c]) / (3f * rl), (n[a] + n[b] + n[c]).normalized);
        }
        string name = (mesh ? mesh.name : "Sphere") + " shards";
        coarse = Assemble(v, n, d, t, piece, rl, bounds, name + " (coarse)");
        Subdivide(v, n, d, t, phong);
        var finer = new int[piece.Length * 4]; // triangle i became 4i .. 4i + 3
        for (int i = 0; i < finer.Length; i++) finer[i] = piece[i >> 2];
        fine = Assemble(v, n, d, t, finer, rl, bounds, name);
    }

    static Bounds Source(Mesh mesh, List<Vector3> v, List<Vector3> n, List<Vector3> d, List<int> t)
    {
        if (mesh && mesh.isReadable)
        {
            mesh.GetVertices(v);
            mesh.GetNormals(n);
            for (int s = 0; s < mesh.subMeshCount; s++)
                if (mesh.GetTopology(s) == MeshTopology.Triangles) t.AddRange(mesh.GetTriangles(s));
            if (n.Count != v.Count) // face normals summed onto the vertices
            {
                n.Clear();
                for (int i = 0; i < v.Count; i++) n.Add(Vector3.zero);
                for (int i = 0; i < t.Count; i += 3)
                {
                    Vector3 f = Vector3.Cross(v[t[i + 1]] - v[t[i]], v[t[i + 2]] - v[t[i]]);
                    n[t[i]] += f; n[t[i + 1]] += f; n[t[i + 2]] += f;
                }
                for (int i = 0; i < n.Count; i++) n[i] = n[i].normalized;
            }
            mesh.GetUVs(Surface.DisplacementChannel, d);
            if (d.Count != v.Count) { d.Clear(); d.AddRange(n); }
            for (int i = 0; i < d.Count; i++) if (d[i].sqrMagnitude < 0.01f) d[i] = n[i];
            return mesh.bounds;
        }
        Bounds bounds = mesh ? mesh.bounds : new Bounds(Vector3.zero, Vector3.one * 2f); // the ellipsoid in its bounds
        Icosphere(v, t, 3);
        Vector3 e = Vector3.Max(bounds.extents, Vector3.one * 1e-4f);
        for (int i = 0; i < v.Count; i++)
        {
            Vector3 u = v[i];
            v[i] = bounds.center + Vector3.Scale(u, e);
            n.Add(new Vector3(u.x / e.x, u.y / e.y, u.z / e.z).normalized);
        }
        d.AddRange(n);
        return bounds;
    }

    /// <summary>A unit icosphere: the icosahedron subdivided 'levels' times, Unity's winding.</summary>
    public static void Icosphere(List<Vector3> v, List<int> t, int levels)
    {
        float g = (1f + Mathf.Sqrt(5f)) * 0.5f;
        v.AddRange(new[]
        {
            new Vector3(-1, g, 0), new Vector3(1, g, 0), new Vector3(-1, -g, 0), new Vector3(1, -g, 0),
            new Vector3(0, -1, g), new Vector3(0, 1, g), new Vector3(0, -1, -g), new Vector3(0, 1, -g),
            new Vector3(g, 0, -1), new Vector3(g, 0, 1), new Vector3(-g, 0, -1), new Vector3(-g, 0, 1),
        });
        int[] faces =
        {
            0, 11, 5, 0, 5, 1, 0, 1, 7, 0, 7, 10, 0, 10, 11, 1, 5, 9, 5, 11, 4, 11, 10, 2, 10, 7, 6, 7, 1, 8,
            3, 9, 4, 3, 4, 2, 3, 2, 6, 3, 6, 8, 3, 8, 9, 4, 9, 5, 2, 4, 11, 6, 2, 10, 8, 6, 7, 9, 8, 1,
        };
        // The list is counter-clockwise seen from outside; Unity's front faces are clockwise.
        for (int i = 0; i < faces.Length; i += 3) { t.Add(faces[i]); t.Add(faces[i + 2]); t.Add(faces[i + 1]); }
        for (int i = 0; i < v.Count; i++) v[i] = v[i].normalized;
        var n = new List<Vector3>(v);
        var d = new List<Vector3>(v);
        for (int l = 0; l < levels; l++) Subdivide(v, n, d, t, 0f);
        for (int i = 0; i < v.Count; i++) v[i] = v[i].normalized;
    }

    // Every triangle into four; new points pulled toward the corners' tangent planes ('phong', as the body's tessellation
    // does), so a low-poly body rounds out.
    static void Subdivide(List<Vector3> v, List<Vector3> n, List<Vector3> d, List<int> t, float phong)
    {
        var mids = new Dictionary<long, int>();
        int Mid(int a, int b)
        {
            long k = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
            if (mids.TryGetValue(k, out int m)) return m;
            Vector3 flat = (v[a] + v[b]) * 0.5f;
            Vector3 projected = (flat - Vector3.Dot(flat - v[a], n[a]) * n[a] + flat - Vector3.Dot(flat - v[b], n[b]) * n[b]) * 0.5f;
            v.Add(Vector3.Lerp(flat, projected, phong));
            n.Add((n[a] + n[b]).normalized);
            d.Add((d[a] + d[b]).normalized);
            return mids[k] = v.Count - 1;
        }
        var result = new List<int>(t.Count * 4);
        for (int i = 0; i < t.Count; i += 3)
        {
            int a = t[i], b = t[i + 1], c = t[i + 2];
            int ab = Mid(a, b), bc = Mid(b, c), ca = Mid(c, a);
            result.AddRange(new[] { a, ab, ca, ab, b, bc, ca, bc, c, ab, bc, ca });
        }
        t.Clear();
        t.AddRange(result);
    }

    struct Seed { public Vector3 position, normal, noise; public float weight; }

    // Area-weighted, stratified (one per equal slice of the area), so they cover the surface evenly.
    static Seed[] Seeds(List<Vector3> v, List<Vector3> n, List<int> t, float rl)
    {
        var random = new System.Random(4217);
        float R() => (float)random.NextDouble();
        int tris = t.Count / 3;
        var cumulative = new float[Mathf.Max(tris, 1)];
        float total = 0f;
        for (int i = 0; i < tris; i++)
            cumulative[i] = total += Vector3.Cross(v[t[i * 3 + 1]] - v[t[i * 3]], v[t[i * 3 + 2]] - v[t[i * 3]]).magnitude * 0.5f;
        var seeds = new Seed[Pieces];
        for (int s = 0; s < Pieces; s++)
        {
            float pick = (s + R()) / Pieces * total;
            int lo = 0, hi = tris - 1;
            while (lo < hi) { int mid = (lo + hi) >> 1; if (cumulative[mid] < pick) lo = mid + 1; else hi = mid; }
            int a = t[lo * 3], b = t[lo * 3 + 1], c = t[lo * 3 + 2];
            float r1 = Mathf.Sqrt(R()), r2 = R(), wa = 1f - r1, wb = r1 * (1f - r2), wc = r1 * r2;
            seeds[s].position = (v[a] * wa + v[b] * wb + v[c] * wc) / rl;
            seeds[s].normal = (n[a] * wa + n[b] * wb + n[c] * wc).normalized;
            seeds[s].weight = 0.55f + 0.9f * R(); // bigger and smaller pieces
            float nx = R(), ny = R(), nz = R();
            seeds[s].noise = new Vector3(nx, ny, nz) * 100f;
        }
        return seeds;
    }

    // Nearest seed; bending round the body costs extra (a thin middle's two faces stay apart), each seed's noise makes
    // its border wander.
    static int PieceOf(Seed[] seeds, Vector3 q, Vector3 normal)
    {
        int best = 0;
        float bestScore = float.MaxValue;
        for (int k = 0; k < seeds.Length; k++)
        {
            Seed s = seeds[k];
            float score = ((q - s.position).sqrMagnitude + 0.6f * (1f - Vector3.Dot(normal, s.normal))) / s.weight;
            Vector3 p = q * 2.6f + s.noise;
            score *= 0.6f + 0.8f * (Mathf.PerlinNoise(p.x, p.y) + Mathf.PerlinNoise(p.y, p.z) + Mathf.PerlinNoise(p.z, p.x)) / 3f;
            if (score < bestScore) { bestScore = score; best = k; }
        }
        return best;
    }

    static Mesh Assemble(List<Vector3> v, List<Vector3> n, List<Vector3> d, List<int> t, int[] piece, float rl, Bounds bounds, string name)
    {
        int tris = t.Count / 3;
        float depth = Thickness * rl;

        // Each piece's middle and outward normal (area-weighted), and its area (for the ball of its volume).
        var middle = new Vector3[Pieces];
        var facing = new Vector3[Pieces];
        var area = new float[Pieces];
        var byPiece = new List<int>[Pieces];
        for (int k = 0; k < Pieces; k++) byPiece[k] = new List<int>();
        for (int i = 0; i < tris; i++)
        {
            int a = t[i * 3], b = t[i * 3 + 1], c = t[i * 3 + 2], k = piece[i];
            float w = Vector3.Cross(v[b] - v[a], v[c] - v[a]).magnitude * 0.5f;
            middle[k] += (v[a] + v[b] + v[c]) / 3f * w;
            facing[k] += (n[a] + n[b] + n[c]) * w;
            area[k] += w;
            byPiece[k].Add(i);
        }

        // Welded positions (seams split vertices): an edge is broken where the same piece doesn't hold it both ways.
        var weldOf = new Dictionary<Vector3Int, int>();
        var weld = new int[v.Count];
        for (int i = 0; i < v.Count; i++)
        {
            var key = Vector3Int.RoundToInt(v[i] / (rl * 1e-4f));
            if (!weldOf.TryGetValue(key, out int w)) weldOf[key] = w = weldOf.Count;
            weld[i] = w;
        }
        long Edge(int a, int b) => ((long)weld[a] << 32) | (uint)weld[b];

        var P = new List<Vector3>(); var N = new List<Vector3>();
        var U0 = new List<Vector4>(); var U1 = new List<Vector4>(); var U2 = new List<Vector4>();
        var I = new List<int>();
        var outer = new Dictionary<int, int>();
        var inner = new Dictionary<int, int>();
        var edges = new HashSet<long>();
        Vector4 pivot = default, info = default;
        int Add(int i, Vector3 normal, float face, float sunk)
        {
            P.Add(v[i]);
            N.Add(normal);
            U0.Add(new Vector4(d[i].x, d[i].y, d[i].z, face));
            U1.Add(new Vector4(pivot.x, pivot.y, pivot.z, sunk));
            U2.Add(info);
            return P.Count - 1;
        }
        int Outer(int i) => outer.TryGetValue(i, out int o) ? o : outer[i] = Add(i, n[i], 0f, 0f);
        int Inner(int i) => inner.TryGetValue(i, out int o) ? o : inner[i] = Add(i, -n[i], 1f, depth);

        for (int k = 0; k < Pieces; k++)
        {
            if (byPiece[k].Count == 0) continue;
            outer.Clear(); inner.Clear(); edges.Clear();
            Vector3 f = facing[k].sqrMagnitude > 1e-12f ? facing[k].normalized : Vector3.up;
            pivot = middle[k] / Mathf.Max(area[k], 1e-12f) - f * depth * 0.5f; // mid shell
            info = new Vector4(f.x, f.y, f.z, Mathf.Pow(3f * area[k] * depth / (4f * Mathf.PI), 1f / 3f));
            foreach (int tri in byPiece[k])
            {
                int a = t[tri * 3], b = t[tri * 3 + 1], c = t[tri * 3 + 2];
                I.Add(Outer(a)); I.Add(Outer(b)); I.Add(Outer(c));
                I.Add(Inner(a)); I.Add(Inner(c)); I.Add(Inner(b));
                edges.Add(Edge(a, b)); edges.Add(Edge(b, c)); edges.Add(Edge(c, a));
            }
            // Walls along the broken edges, facing away from the piece.
            foreach (int tri in byPiece[k])
                for (int e = 0; e < 3; e++)
                {
                    int a = t[tri * 3 + e], b = t[tri * 3 + (e + 1) % 3], c = t[tri * 3 + (e + 2) % 3];
                    if (edges.Contains(Edge(b, a))) continue;
                    Vector3 wn = Vector3.Cross(v[b] - v[a], n[a] + n[b]).normalized;
                    if (Vector3.Dot(wn, v[c] - v[a]) > 0f) wn = -wn;
                    int oa = Add(a, wn, 2f, 0f), ob = Add(b, wn, 2f, 0f), ib = Add(b, wn, 2f, depth), ia = Add(a, wn, 2f, depth);
                    Vector3 front = Vector3.Cross(v[b] - v[a], (v[b] - d[b] * depth) - v[a]); // Unity: cross(b-a, c-a) faces the front
                    if (Vector3.Dot(front, wn) >= 0f) { I.Add(oa); I.Add(ob); I.Add(ib); I.Add(oa); I.Add(ib); I.Add(ia); }
                    else { I.Add(oa); I.Add(ib); I.Add(ob); I.Add(oa); I.Add(ia); I.Add(ib); }
                }
        }

        var mesh = new Mesh { name = name, hideFlags = HideFlags.DontSave };
        if (P.Count > 65535) mesh.indexFormat = IndexFormat.UInt32;
        mesh.SetVertices(P);
        mesh.SetNormals(N);
        mesh.SetUVs(0, U0);
        mesh.SetUVs(1, U1);
        mesh.SetUVs(2, U2);
        mesh.SetTriangles(I, 0, false);
        bounds.Expand(rl);
        mesh.bounds = bounds; // RenderMeshPrimitives culls by the draw's world bounds, not this
        mesh.UploadMeshData(true);
        return mesh;
    }
}
