using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// The virus's head as its own object: the crystal shell (the body mesh's Custom/AstrophageCrystalTop part) plus every
/// other triangle whose centre is inside the crystal's ellipsoid (the ball), split off the body mesh at start into a child
/// pivoted on the head's bottom. So it grows under the cursor with its bottom on the body, and colour / depth / outlines
/// follow. The body keeps the rest (a per-instance copy). <see cref="Sphere"/> = the ball. Needs the model's Read/Write.
/// </summary>
public class VirusHead : MonoBehaviour
{
    const string CrystalShader = "Custom/AstrophageCrystalTop";
    const float HoverScale = 1.3f, HoverTime = 0.12f; // head size while hovered; seconds to grow to it or back

    /// <summary>Set every frame by whoever points at the head (VirusMovement).</summary>
    public bool Hovered { get; set; }

    Transform _head;   // the split-off head, pivoted on its bottom
    Vector3 _ball;     // the ball's centre, in the head's own space
    float _ballRadius; // and its radius there
    float _grown = 1f;
    // The dash's charge on the core ball: glowing cracks spreading as it recharges, a flare and a blast when spent.
    [System.NonSerialized] Organism _organism;
    [System.NonSerialized] MaterialPropertyBlock _coreProps, _blastProps;
    [System.NonSerialized] float _charge = 1f, _flare, _blastT = 1f, _shatterT = 1f, _age, _seed;
    [System.NonSerialized] Vector4 _origin, _dir, _drift; // the release: where (+ radius), which way, the blood's drift
    const float FlareFade = 3f, BlastLife = 0.55f; // flare lost per second; the release's beams and sparks, seconds
    const float ShatterLife = 0.8f;                // the shell's shards and the shockwave ring, seconds
    const float ShardFollow = 0.75f, ShellScale = 1.35f; // shards keep up 3/4 with the virus; the shell = ~the crystal's size
    const int BlastRays = 40, BlastSparks = 24, Shards = 80, RingSegments = 48; // = RAYS / SPARKS / SHARDS / RING in DashBlast.shader
    const int BlastVertices = (BlastRays + BlastSparks) * 6 + Shards * 3 + RingSegments * 6;
    static readonly int CrackChargeId = Shader.PropertyToID("_CrackCharge"), CrackFlareId = Shader.PropertyToID("_CrackFlare"),
                        BlastTId = Shader.PropertyToID("_BlastT"), BlastColorId = Shader.PropertyToID("_BlastColor"),
                        CentreId = Shader.PropertyToID("_Centre"), LeakId = Shader.PropertyToID("_Leak"), SeedId = Shader.PropertyToID("_Seed"),
                        RotId = Shader.PropertyToID("_Rot"), OriginId = Shader.PropertyToID("_Origin"), DirId = Shader.PropertyToID("_Dir"),
                        DriftId = Shader.PropertyToID("_Drift"), ShatterTId = Shader.PropertyToID("_ShatterT");
    static Material s_blast; // static-ok: shared, re-made if destroyed
    bool _tried;
    List<Object> _made = new List<Object>(); // not readonly: serialized, so a script reload keeps what to destroy

    public static VirusHead Of(Component owner)
    {
        VirusHead h = owner.GetComponentInChildren<VirusHead>(true);
        return h ? h : owner.gameObject.AddComponent<VirusHead>(); // not ??: Unity's fake null
    }

    void Start() => Split();

    void LateUpdate()
    {
        if (Split()) Charge(Time.deltaTime);
        float goal = Hovered ? HoverScale : 1f;
        if (!Split() || _grown == goal) return;
        _grown = Mathf.MoveTowards(_grown, goal, (HoverScale - 1f) * Time.unscaledDeltaTime / HoverTime);
        _head.localScale = Vector3.one * _grown;
    }

    // The charge = how far the dash's cooldown has run (full when it can dash). Spent (a dash began): the cracks flare
    // and go dark, and a shell of light bursts out of the ball.
    void Charge(float dt)
    {
        if (!_organism) _organism = GetComponentInParent<Organism>();
        if (!_organism) return;
        Charging dash = _organism.flying.charging;
        float charge = _organism.InState(dash) ? 0f : Mathf.Clamp01(dash.TimeSinceExit / Mathf.Max(dash.burst.cooldown, 0.01f));
        if (charge < _charge - 0.5f) Released(); // the dash spent it
        else if (charge >= 1f && _charge < 1f && _organism.Feels) CreatureAudio.Charged(Sphere(out _)); // full again: a "ching" from the ball
        _charge = charge;
        _flare = Mathf.Max(0f, _flare - FlareFade * dt);

        Renderer r = _head.GetComponent<Renderer>();
        _coreProps ??= new MaterialPropertyBlock();
        int slots = r.sharedMaterials.Length;
        for (int i = 0; i < slots - 1; i++) // every slot but the crystal (last): the ball
        {
            r.GetPropertyBlock(_coreProps, i);
            _coreProps.SetFloat(CrackChargeId, _charge);
            _coreProps.SetFloat(CrackFlareId, _flare);
            r.SetPropertyBlock(_coreProps, i);
        }

        float leak = Mathf.InverseLerp(0.97f, 1f, _charge); // full: energy flickering out of it
        if (_blastT >= 1f && _shatterT >= 1f && leak <= 0f) return;
        if (_blastT < 1f) _blastT = Mathf.Min(1f, _blastT + dt / BlastLife);
        if (_shatterT < 1f) { _shatterT = Mathf.Min(1f, _shatterT + dt / ShatterLife); _age += dt; }
        if (!s_blast)
        {
            Shader shader = Shader.Find("Hidden/DashBlast"); // in ViralBuildAssets for builds
            if (!shader) return;
            s_blast = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        }
        _blastProps ??= new MaterialPropertyBlock();
        Vector3 c = Sphere(out float radius);
        _blastProps.SetVector(CentreId, new Vector4(c.x, c.y, c.z, radius));
        Quaternion q = _head.rotation; // the beams turn with the head (world-fixed, they slid round it as it turned: jitter)
        _blastProps.SetVector(RotId, new Vector4(q.x, q.y, q.z, q.w));
        _blastProps.SetFloat(BlastTId, _blastT);
        _blastProps.SetFloat(ShatterTId, _shatterT);
        // The shards trail the virus, falling back a quarter of the way to where it broke (left there outright, the
        // camera's own dash took them past the lens at once), the shell sized like the crystal round the ball.
        Vector3 broke = (Vector3)_origin + (Vector3)_drift * _age;
        Vector3 o = Vector3.Lerp(broke, c, ShardFollow);
        _blastProps.SetVector(OriginId, new Vector4(o.x, o.y, o.z, _origin.w * ShellScale));
        _blastProps.SetVector(DirId, new Vector4(_dir.x, _dir.y, _dir.z, _age));
        _blastProps.SetVector(DriftId, Vector4.zero); // the drift is in the origin already
        _blastProps.SetFloat(LeakId, leak);
        _blastProps.SetFloat(SeedId, _seed);
        _blastProps.SetColor(BlastColorId, new Color(1f, 0.72f, 0.45f));
        var bounds = new Bounds(c, Vector3.one * radius * 16f);
        if (_shatterT < 1f) bounds.Encapsulate(new Bounds((Vector3)_origin + (Vector3)_drift * _age, Vector3.one * _origin.w * 40f));
        var rp = new RenderParams(s_blast) { matProps = _blastProps, worldBounds = bounds };
        Graphics.RenderPrimitives(rp, MeshTopology.Triangles, BlastVertices);
    }

    // The dash spent the charge: the cracks flare, beams burst off the ball, and the shell of energy round it shatters
    // where it was (the virus shoots out of it), a shockwave opening behind.
    void Released()
    {
        _flare = 1f;
        _blastT = _shatterT = 0f;
        _age = 0f;
        _seed = Random.value * 100f;
        Vector3 c = Sphere(out float radius);
        _origin = new Vector4(c.x, c.y, c.z, radius);
        Vector3 d = _organism.aimForward.sqrMagnitude > 1e-6f ? _organism.aimForward.normalized : transform.forward;
        _dir = d;
        _drift = Vessel.FlowAt(c);
        if (_organism.Live) CreatureAudio.Shatter(c); // the shell shattering, from the ball (not on a replayed tick)
    }

    /// <summary>The ball inside the crystal, as a sphere in the world (grown with the head).</summary>
    public Vector3 Sphere(out float radius)
    {
        radius = 0.5f;
        if (!Split()) return transform.position;
        // Measured along each axis in the world (the parents' scales differ per axis and are rotated).
        radius = _ballRadius * (_head.TransformVector(Vector3.right).magnitude + _head.TransformVector(Vector3.up).magnitude
                              + _head.TransformVector(Vector3.forward).magnitude) / 3f;
        return _head.TransformPoint(_ball);
    }

    bool Split()
    {
        if (_head || _tried) return _head;
        _tried = true;
        Renderer r = null;
        int crystal = -1;
        foreach (Renderer c in GetComponentsInChildren<Renderer>(true))
        {
            Material[] ms = c.sharedMaterials;
            for (int i = 0; i < ms.Length && crystal < 0; i++)
                if (ms[i] && ms[i].shader && ms[i].shader.name == CrystalShader) { r = c; crystal = i; }
            if (r) break;
        }
        MeshFilter filter = r ? r.GetComponent<MeshFilter>() : null;
        Mesh mesh = filter ? filter.sharedMesh : null;
        if (!mesh || crystal >= mesh.subMeshCount) return false;
        if (!mesh.isReadable) { Debug.LogWarning("VirusHead: turn on Read/Write for " + mesh.name + "'s model.", this); return false; }

        var vertices = new List<Vector3>();
        mesh.GetVertices(vertices);
        int[] shellIndices = mesh.GetIndices(crystal);
        if (shellIndices.Length == 0) return false;
        var shell = new Bounds(vertices[shellIndices[0]], Vector3.zero);
        foreach (int i in shellIndices) shell.Encapsulate(vertices[i]);

        // Each part's triangles into head (inside the crystal, or the crystal itself) and body.
        Material[] slots = r.sharedMaterials;
        var head = new List<int[]>();
        var headSlots = new List<Material>();
        var body = new List<int[]>();
        var bodySlots = new List<Material>();
        var ball = new List<int>(); // every triangle inside the crystal, to find the ball among
        var inside = new List<int>();
        var outside = new List<int>();
        for (int p = 0; p < mesh.subMeshCount; p++)
        {
            Material slot = slots[Mathf.Min(p, slots.Length - 1)];
            int[] indices = mesh.GetIndices(p);
            if (p == crystal) { head.Add(indices); headSlots.Add(slot); continue; }
            inside.Clear();
            outside.Clear();
            for (int t = 0; t + 2 < indices.Length; t += 3)
            {
                Vector3 c = (vertices[indices[t]] + vertices[indices[t + 1]] + vertices[indices[t + 2]]) / 3f;
                List<int> to = InShell(shell, c) < 1f ? inside : outside;
                to.Add(indices[t]); to.Add(indices[t + 1]); to.Add(indices[t + 2]);
            }
            if (inside.Count > 0) { head.Insert(0, inside.ToArray()); headSlots.Insert(0, slot); ball.AddRange(inside); } // opaque before the see-through crystal
            if (outside.Count > 0) { body.Add(outside.ToArray()); bodySlots.Add(slot); }
        }

        // The head's bottom: the crystal's point facing the rest of the body.
        Vector3 down = mesh.bounds.center - shell.center;
        down = down.sqrMagnitude > 1e-10f ? down.normalized : Vector3.down;
        Vector3 e = shell.extents;
        Vector3 pivot = shell.center + down * (Mathf.Abs(down.x) * e.x + Mathf.Abs(down.y) * e.y + Mathf.Abs(down.z) * e.z);

        var go = new GameObject("Head") { layer = r.gameObject.layer };
        _head = go.transform;
        _head.SetParent(r.transform, false);
        _head.localPosition = pivot;
        go.AddComponent<MeshFilter>().sharedMesh = Build(mesh, head, -pivot, " (head)");
        MeshRenderer hr = go.AddComponent<MeshRenderer>();
        hr.sharedMaterials = headSlots.ToArray();
        hr.shadowCastingMode = r.shadowCastingMode;
        hr.receiveShadows = r.receiveShadows;
        if (!FitBall(vertices, ball, shell, out _ball, out _ballRadius))
        {
            _ball = shell.center;
            _ballRadius = Mathf.Min(e.x, Mathf.Min(e.y, e.z));
        }
        _ball -= pivot;
        filter.sharedMesh = Build(mesh, body, Vector3.zero, " (body)");
        r.sharedMaterials = bodySlots.ToArray();
        return true;
    }

    // The ball = the biggest connected piece (vertices welded by position) lying wholly inside the crystal (body parts
    // poking in cross its surface and skewed a bounds box). Fitted as a sphere: its bounds' centre, the mean distance.
    static bool FitBall(List<Vector3> vertices, List<int> triangles, Bounds shell, out Vector3 centre, out float radius)
    {
        centre = Vector3.zero;
        radius = 0f;
        if (triangles.Count < 3) return false;
        var weld = new Dictionary<Vector3Int, int>();
        var parent = new List<int>();
        var ids = new int[triangles.Count];
        for (int i = 0; i < ids.Length; i++)
        {
            var key = Vector3Int.RoundToInt(vertices[triangles[i]] * 1e4f);
            if (!weld.TryGetValue(key, out int id)) { weld[key] = id = parent.Count; parent.Add(id); }
            ids[i] = id;
        }
        int Root(int a) { while (parent[a] != a) a = parent[a] = parent[parent[a]]; return a; }
        for (int i = 0; i + 2 < ids.Length; i += 3)
        {
            parent[Root(ids[i + 1])] = Root(ids[i]);
            parent[Root(ids[i + 2])] = Root(ids[i]);
        }

        // Per piece: triangle count, and whether every corner is inside the crystal; best = enclosed first, then biggest.
        var count = new Dictionary<int, int>();
        var enclosed = new Dictionary<int, bool>();
        for (int i = 0; i < ids.Length; i++)
        {
            int root = Root(ids[i]);
            enclosed[root] = (!enclosed.TryGetValue(root, out bool was) || was) && InShell(shell, vertices[triangles[i]]) <= 1.0001f;
            if (i % 3 == 0) count[root] = (count.TryGetValue(root, out int c) ? c : 0) + 1;
        }
        int best = -1, bestCount = 0;
        bool bestEnclosed = false;
        foreach (var piece in count)
        {
            bool en = enclosed[piece.Key];
            if (en && !bestEnclosed || en == bestEnclosed && piece.Value > bestCount) { best = piece.Key; bestCount = piece.Value; bestEnclosed = en; }
        }

        var points = new List<Vector3>();
        for (int i = 0; i < ids.Length; i++) if (Root(ids[i]) == best) points.Add(vertices[triangles[i]]);
        if (points.Count == 0) return false;
        var bounds = new Bounds(points[0], Vector3.zero);
        foreach (Vector3 v in points) bounds.Encapsulate(v);
        centre = bounds.center;
        foreach (Vector3 v in points) radius += Vector3.Distance(v, centre);
        radius /= points.Count;
        return radius > 0f;
    }

    // Squared distance from the crystal's centre in its ellipsoid's radii (< 1 inside).
    static float InShell(Bounds shell, Vector3 p)
    {
        Vector3 q = p - shell.center, e = Vector3.Max(shell.extents, Vector3.one * 1e-6f);
        return new Vector3(q.x / e.x, q.y / e.y, q.z / e.z).sqrMagnitude;
    }

    // A copy of the mesh (every vertex) with these triangle lists as its parts, vertices shifted.
    Mesh Build(Mesh source, List<int[]> parts, Vector3 shift, string suffix)
    {
        Mesh m = Instantiate(source);
        m.name = source.name + suffix;
        m.hideFlags = HideFlags.DontSave;
        m.subMeshCount = parts.Count;
        for (int i = 0; i < parts.Count; i++) m.SetIndices(parts[i], MeshTopology.Triangles, i, false);
        if (shift != Vector3.zero)
        {
            var v = new List<Vector3>();
            m.GetVertices(v);
            for (int i = 0; i < v.Count; i++) v[i] += shift;
            m.SetVertices(v);
        }
        m.RecalculateBounds();
        _made.Add(m);
        return m;
    }

    void OnDestroy()
    {
        foreach (Object o in _made) if (o) Destroy(o);
    }
}
