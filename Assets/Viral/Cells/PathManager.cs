using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Gridless, trap-free navigation field for flying agents around many obstacles (potential flow):
///   V(x) = sink(x - g) + sum over spheres of a flow-around DOUBLET
///   sink(d)   = -S d / |d|^3
///   doublet_i = (e^3 / 2) [ U/r^3 - 3 (U.d) d / r^5 ],  d = x - c_i,  U = sink(c_i - g) - (v_i - frame)
/// U is the flow the sphere sees relative to itself, so none crosses the sphere (radius e) and moving bodies push
/// agents away. Every term is harmonic: the only stable point is the target. Inside a sphere the field points out.
/// One sphere per obstacle: a creature's colliders merged, a Surface's renderer bounds (cells, chunks, white cells),
/// gathered from the registries. Rigidbodies tracked every physics step (each body read once), the rest fixed.
/// Lazy: Rescan() only flags; gather / refresh run on the first query after a change / physics step. Lookup: two spatial
/// hashes (small spheres: creatures; large: cells), each cell sized to its tier's largest reach, so a query visits
/// 27 buckets per tier: O(spheres within reach).
/// </summary>
[DefaultExecutionOrder(-100)]
public class PathManager : MonoBehaviour
{
    public static PathManager I { get; private set; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { I = null; }

    const float ScanRadius = 250f;   // obstacles gathered within this of each creature (clustered centres)
    const float SinkStrength = 1000f; // flow toward the target is S / d^2 ...
    const float SinkReach = 20f;      // ... and past this distance as strong as here (scaled per query: still trap-free)
    const float Safety = 1.3f, AgentRadius = 0.5f; // sphere safety radius = radius x Safety + AgentRadius
    const float Cutoff = 10f;         // a sphere reaches this many safety radii (faded smoothly to 0)
    const float GuardBand = 1.2f;     // within this x radius the inward flow is removed: agents skim, not bounce
    const float SmallTier = 4f;       // safety radii up to this go in the fine hash (creatures)

    // Per sphere: source (fixed at scan) and per-step state.
    Transform[] tr; Rigidbody[] rb; Vector3[] loc, off, p, u; float[] wr, e; int[] grp; bool[] moving; long[] key; byte[] tier;
    int n;
    readonly List<(Transform t, Rigidbody b, Vector3 local, float r, int id)> found = new(1024);

    sealed class Hash { public int[] start = new int[17], fill = new int[16], order = new int[16]; public int mask = 15; public float inv = 1f; }
    readonly Hash[] _hashes = { new Hash(), new Hash() };

    /// <summary>Id of the obstacle "group" a component belongs to (its Rigidbody, else its transform): pass it to
    /// GetDirection to ignore that body.</summary>
    public static int Id(Component c) { var b = c.GetComponentInParent<Rigidbody>(); return b ? b.GetInstanceID() : c.transform.GetInstanceID(); }

    bool _rescan = true, _stale;

    // Not Awake: a mid-play script reload re-runs OnEnable only (and drops the gather lists: scan afresh).
    void OnEnable() { I = this; _rescan = true; }
    void FixedUpdate() => _stale = true;

    /// <summary>The scene's obstacles changed: they're gathered again before the next query.</summary>
    public void Rescan() => _rescan = true;

    void Ensure()
    {
        if (_stale && !_rescan && Strayed()) _rescan = true;
        if (_rescan) { _rescan = _stale = false; Scan(); }
        else if (_stale) { _stale = false; Refresh(false); }
    }

    // ---------------- gathering ----------------

    // Obstacles = every Organism (one sphere round its colliders) and every Surface (one sphere round its renderer's
    // bounds: cells, chunks, white cells), within ScanRadius of a cluster centre (a creature not within a third of the
    // radius of an earlier one). From the registries, not a physics query: a 250 m OverlapSphere returned ~4k
    // colliders (cells split into up to 48 pieces each) and was 1.7 ms of a ~4 ms spike every streamer rescan, plus an
    // owner lookup per collider. Every collider-bearing prefab is a Surface or an Organism.
    readonly List<Vector3> scanCentres = new();
    readonly List<Collider> _colliders = new(16);
    // Each creature's sphere in its body's space, measured once (its colliders don't change): a GetComponentsInChildren
    // + bounds per creature per scan was most of a 2.8 ms scan with 1000 creatures.
    readonly Dictionary<Organism, (Vector3 local, float radius)> _creatures = new(256);
    // Each Surface's Rigidbody (or none), looked up once: a GetComponentInParent per surface per scan otherwise.
    readonly Dictionary<Surface, Rigidbody> _bodies = new(1024);

    void Scan()
    {
        found.Clear();
        scanCentres.Clear();
        foreach (Organism o in Organism.All)
            if (o && !Near(o.transform.position, ScanRadius / 3f)) scanCentres.Add(o.transform.position);

        if (_creatures.Count > 4 * Organism.All.Count + 256) _creatures.Clear(); // dead ones' entries, dropped now and then
        foreach (Organism o in Organism.All)
        {
            if (!o || !o.isActiveAndEnabled || !Near(o.transform.position, ScanRadius)) continue;
            Transform t = o.Rb ? o.Rb.transform : o.transform;
            if (!_creatures.TryGetValue(o, out var sphere))
            {
                o.GetComponentsInChildren(false, _colliders);
                int before = found.Count;
                AddMerged(o.transform, o.Rb, _colliders);
                if (found.Count == before) continue; // no colliders yet: measured next scan
                var f = found[found.Count - 1];
                _creatures[o] = (f.local, f.r);
                continue;
            }
            found.Add((t, o.Rb, sphere.local, sphere.radius, o.Rb ? o.Rb.GetInstanceID() : t.GetInstanceID()));
        }
        if (_bodies.Count > 8192) _bodies.Clear(); // streamed-out surfaces' entries, dropped wholesale now and then
        foreach (Surface sf in Surface.All)
        {
            if (!sf || !sf.isActiveAndEnabled || !sf.Renderer) continue;
            Bounds b = sf.Renderer.bounds;
            float r = b.extents.magnitude;
            if (!Near(b.center, ScanRadius + r)) continue;
            if (!_bodies.TryGetValue(sf, out Rigidbody body)) _bodies[sf] = body = sf.GetComponentInParent<Rigidbody>();
            AddSphere(body ? body.transform : sf.transform, body, b.center, r);
        }

        int was = n;
        n = found.Count;
        if (tr == null || tr.Length < n)
        {
            int cap = Mathf.Max(64, Mathf.NextPowerOfTwo(n + n / 4));
            tr = new Transform[cap]; rb = new Rigidbody[cap]; loc = new Vector3[cap]; off = new Vector3[cap]; p = new Vector3[cap];
            u = new Vector3[cap]; wr = new float[cap]; e = new float[cap]; grp = new int[cap]; moving = new bool[cap];
            key = new long[cap]; tier = new byte[cap];
        }
        else if (was > n) { Array.Clear(tr, n, was - n); Array.Clear(rb, n, was - n); } // don't hold on to what left
        for (int i = 0; i < n; i++)
        {
            (tr[i], rb[i], loc[i], wr[i], grp[i]) = found[i];
            wr[i] *= MaxScale(tr[i]); // world radius: scale doesn't change
            moving[i] = rb[i] != null;
            if (moving[i]) off[i] = Quaternion.Inverse(rb[i].rotation) * (tr[i].TransformPoint(loc[i]) - rb[i].position);
        }
        Refresh(true);
    }

    bool Near(Vector3 at, float within)
    {
        foreach (Vector3 c in scanCentres) if ((c - at).sqrMagnitude < within * within) return true;
        return false;
    }

    // A creature left the gathered area (two thirds of ScanRadius from every centre): gather again.
    bool Strayed()
    {
        foreach (Organism o in Organism.All) if (o && !Near(o.transform.position, ScanRadius * 2f / 3f)) return true;
        return false;
    }

    static float MaxScale(Transform t) { Vector3 s = t.lossyScale; return Mathf.Max(Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.y)), Mathf.Abs(s.z)); }

    // One sphere around all of a creature's colliders: their bounding spheres merged.
    void AddMerged(Transform owner, Rigidbody body, List<Collider> colliders)
    {
        int count = 0;
        Vector3 centre = Vector3.zero;
        foreach (Collider c in colliders) if (c.enabled && !c.isTrigger) { centre += BoundingSphere(c, out _); count++; }
        if (count == 0) return;
        centre /= count;
        float radius = 0f;
        foreach (Collider c in colliders)
            if (c.enabled && !c.isTrigger) radius = Mathf.Max(radius, Vector3.Distance(centre, BoundingSphere(c, out float r)) + r);
        AddSphere(body ? body.transform : owner, body, centre, radius);
    }

    // A world sphere, kept in t's space (moving with 'body' if it has one).
    void AddSphere(Transform t, Rigidbody body, Vector3 centre, float radius) =>
        found.Add((t, body, t.InverseTransformPoint(centre), radius / Mathf.Max(MaxScale(t), 1e-6f), body ? body.GetInstanceID() : t.GetInstanceID()));

    // World-space sphere that contains a collider.
    static Vector3 BoundingSphere(Collider c, out float r)
    {
        Transform t = c.transform;
        float s = MaxScale(t);
        switch (c)
        {
            case SphereCollider sp: r = sp.radius * s; return t.TransformPoint(sp.center);
            case CapsuleCollider k: r = Mathf.Max(k.radius, k.height * 0.5f) * s; return t.TransformPoint(k.center);
            case BoxCollider b: r = b.size.magnitude * 0.5f * s; return t.TransformPoint(b.center);
            default: r = c.bounds.extents.magnitude; return c.bounds.center;
        }
    }

    // ---------------- per step ----------------

    // Moving spheres placed from their body (each body's pose / velocity read once: its spheres sit together), fixed
    // ones once at scan; then both hashes rebuilt.
    void Refresh(bool all)
    {
        Rigidbody body = null;
        Vector3 bodyPos = default, bodyVel = default, bodySpin = default, bodyCom = default;
        Quaternion bodyRot = Quaternion.identity;
        float maxSmall = 1e-3f, maxLarge = 1e-3f;
        for (int i = 0; i < n; i++)
        {
            e[i] = wr[i] * Safety + AgentRadius;
            tier[i] = (byte)(e[i] > SmallTier ? 1 : 0);
            if (tier[i] == 0) maxSmall = Mathf.Max(maxSmall, e[i]); else maxLarge = Mathf.Max(maxLarge, e[i]);
            if (moving[i])
            {
                if (!ReferenceEquals(rb[i], body))
                {
                    body = rb[i];
                    if (!body) { moving[i] = false; body = null; continue; } // destroyed: stays where it was
                    bodyPos = body.position; bodyRot = body.rotation;
                    bodyVel = body.linearVelocity; bodySpin = body.angularVelocity; bodyCom = body.worldCenterOfMass;
                }
                p[i] = bodyPos + bodyRot * off[i];
                u[i] = bodyVel + Vector3.Cross(bodySpin, p[i] - bodyCom);
            }
            else if (all) { p[i] = tr[i].TransformPoint(loc[i]); u[i] = Vector3.zero; }
        }
        Build(_hashes[0], 0, maxSmall);
        Build(_hashes[1], 1, maxLarge);
    }

    // Cell size = Cutoff x the tier's largest safety radius, so 27 cells cover every sphere's reach.
    void Build(Hash h, byte t, float maxE)
    {
        int count = 0;
        for (int i = 0; i < n; i++) if (tier[i] == t) count++;
        int size = 16;
        while (size < 2 * count) size <<= 1;
        if (h.fill.Length < size) { h.start = new int[size + 1]; h.fill = new int[size]; }
        if (h.order.Length < count) h.order = new int[Mathf.NextPowerOfTwo(count)];
        h.mask = h.fill.Length - 1; // a bigger table than needed is fine (fewer collisions)
        h.inv = 1f / (Cutoff * maxE);
        Array.Clear(h.start, 0, h.start.Length);
        for (int i = 0; i < n; i++) if (tier[i] == t) { key[i] = Key(p[i], h.inv); h.start[Bucket(key[i], h.mask) + 1]++; }
        for (int b = 0; b <= h.mask; b++) h.start[b + 1] += h.start[b];
        Array.Copy(h.start, h.fill, h.mask + 1);
        for (int i = 0; i < n; i++) if (tier[i] == t) h.order[h.fill[Bucket(key[i], h.mask)]++] = i;
    }

    static long Key(Vector3 q, float inv) => Pack(Mathf.FloorToInt(q.x * inv), Mathf.FloorToInt(q.y * inv), Mathf.FloorToInt(q.z * inv));
    static long Pack(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);
    // Hash collisions are harmless: candidates are re-checked by key and distance.
    static int Bucket(long k, int mask) => (int)(((ulong)k * 0x9E3779B97F4A7C15UL) >> 40) & mask;
    static Vector3 Sink(Vector3 d, float s) { float m = d.sqrMagnitude + 1e-6f; return -s * d / (m * Mathf.Sqrt(m)); }

    /// <summary>Unit direction an agent at 'x' should move to reach 'target' around all obstacles. ignoreA/B/C: Ids of
    /// bodies that aren't obstacles for this query (itself, what it wants to hit, the cell that sits on). frame: the
    /// velocity it moves relative to (its blood flow, Organism.Fluid): don't compare world velocities (the sheared flow
    /// made every cell far from the player a fast mover and swamped the pull).</summary>
    public Vector3 GetDirection(Vector3 x, Vector3 target, int ignoreA = 0, int ignoreB = 0, int ignoreC = 0, Vector3 frame = default)
    {
        Ensure();
        // One scale for every sink term of the query keeps it harmonic; never weaker than at SinkReach.
        float s = SinkStrength * Mathf.Max(1f, (x - target).sqrMagnitude / (SinkReach * SinkReach)), guard = 0f;
        const float InvW0 = 1f / (1f - 1f / (Cutoff * Cutoff));
        Vector3 V = Sink(x - target, s), eject = Vector3.zero, nGuard = Vector3.zero;
        bool hit = false;
        foreach (Hash h in _hashes)
        {
            int cx = Mathf.FloorToInt(x.x * h.inv), cy = Mathf.FloorToInt(x.y * h.inv), cz = Mathf.FloorToInt(x.z * h.inv);
            for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++)
            {
                long k = Pack(cx + dx, cy + dy, cz + dz);
                int b = Bucket(k, h.mask);
                for (int j = h.start[b]; j < h.start[b + 1]; j++)
                {
                    int i = h.order[j];
                    if (key[i] != k || grp[i] == ignoreA || grp[i] == ignoreB || grp[i] == ignoreC) continue;
                    Vector3 d = x - p[i];
                    float r2 = d.sqrMagnitude, ei = e[i], D2 = Cutoff * Cutoff * ei * ei;
                    if (r2 < ei * ei) { eject += d / Mathf.Sqrt(r2 + 1e-9f); hit = true; continue; } // solid inside: push out
                    if (r2 > D2) continue;
                    Vector3 U = Sink(p[i] - target, s) - (u[i] - frame);
                    // w: smooth fade to zero at the cutoff, exactly 1 on the surface (keeps zero flux there).
                    float r = Mathf.Sqrt(r2), w = (1f - r2 / D2) * InvW0;
                    V += w * w * 0.5f * ei * ei * ei / (r2 * r) * (U - 3f * Vector3.Dot(U, d) / r2 * d);
                    float g = (GuardBand * ei - r) / ((GuardBand - 1f) * ei); // 1 on the surface -> 0 at the band's edge
                    if (g > guard) { guard = g; nGuard = d / r; }
                }
            }
        }
        if (hit) V = eject.normalized * V.magnitude;
        else if (guard > 0f && Vector3.Dot(V, nGuard) < 0f) V -= nGuard * (Vector3.Dot(V, nGuard) * guard); // slide along
        float m = V.magnitude;
        return m > 1e-8f ? V / m : Vector3.zero;
    }
}
