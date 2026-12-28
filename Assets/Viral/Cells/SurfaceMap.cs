using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// Nearest point on a mesh from anywhere around it, O(1), in mesh space (shared by every copy at any pose / scale):
/// what legs plant with. A grid over the padded bounds; each cell within Band cells of the surface lists every triangle
/// within (nearest distance + the cell's diagonal), so it's exact there (~13% of the longest side); farther cells
/// borrow the nearest banded cell's list. Built on a worker thread (~150 ms, ~1.7 MB for 1500 triangles; Ready until
/// then); a query tests ~15-50 triangles. Packed for the GPU too (SurfaceMap.hlsl; LegRenderer uploads it).
/// </summary>
public sealed class SurfaceMap
{
    /// <summary>One triangle, as the GPU reads it (SurfaceMap.hlsl MapTri): corners, face normal, corner normals.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Tri { public Vector3 a, b, c, n, na, nb, nc; }

    /// <summary>Where a map's data sits in the shared GPU arrays (SurfaceMap.hlsl MapInfo).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Info
    {
        public Vector4 origin; // xyz grid corner, w cell size
        public int nx, ny, nz, cellOffset, triOffset, indexOffset, pad0, pad1;
    }

    public const int TriStride = 7 * 12, InfoStride = 48, CellStride = 8;
    const int Resolution = 40; // cells along the longest side for a ~1300 triangle mesh (scaled by cbrt(triangles))
    const float Pad = 0.35f;   // grid reaches this share of the mesh's size past its bounds
    const float Band = 3f;     // cells from the surface with exact lists

    Vector3 _origin;
    float _cell;
    Vector3Int _dims;
    Tri[] _tris;
    Vector2Int[] _cells; // per grid cell: start and count in _indices
    int[] _indices;
    volatile bool _ready;
    int _gpuIndex = -1;
    Task _build;

    /// <summary>Built (queries before this return false).</summary>
    public bool Ready => _ready;
    /// <summary>The worker build (SurfaceSdf continues from it).</summary>
    internal Task Build => _build;

    static readonly Dictionary<Mesh, SurfaceMap> Cache = new Dictionary<Mesh, SurfaceMap>();
    static readonly List<SurfaceMap> Registered = new List<SurfaceMap>();
    /// <summary>Bumped whenever a map joins the GPU arrays (LegRenderer re-uploads them).</summary>
    public static int Version { get; private set; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { Cache.Clear(); Registered.Clear(); Version = 0; }

    /// <summary>The map of a mesh, started on first ask (built on a worker thread). Null for an unreadable mesh.</summary>
    public static SurfaceMap For(Mesh mesh)
    {
        if (!mesh) return null;
        if (Cache.TryGetValue(mesh, out SurfaceMap map)) return map;
        if (!mesh.isReadable)
        {
            Debug.LogWarning($"SurfaceMap: mesh '{mesh.name}' isn't readable; legs can't plant on it (turn on Read/Write).", mesh);
            return Cache[mesh] = null;
        }
        return Cache[mesh] = Start(mesh);
    }

    // Apart from For: a lambda's captures are allocated where their scope starts, so in For every cache hit paid for it.
    static SurfaceMap Start(Mesh mesh)
    {
        Vector3[] vertices = mesh.vertices, normals = mesh.normals;
        int[] triangles = mesh.triangles;
        var map = new SurfaceMap();
        map._build = Task.Run(() =>
        {
            try { map.Fill(vertices, triangles, normals); }
            catch (System.Exception e) { Debug.LogException(e); }
        });
        return map;
    }

    /// <summary>Nearest point of the mesh to 'p' (mesh space) over the triangles facing 'facing' by at least
    /// 'minFacing' (cosine; below -1 = any). 'normal' = the mesh's normals interpolated there, 'face' = the triangle's.
    /// False when not built or nothing in reach passes the filter.</summary>
    public bool Nearest(Vector3 p, Vector3 facing, float minFacing, out Vector3 point, out Vector3 normal, out Vector3 face)
    {
        point = normal = face = default;
        if (!_ready) return false;
        Vector3 g = (p - _origin) / _cell;
        int x = Mathf.Clamp(Mathf.FloorToInt(g.x), 0, _dims.x - 1), y = Mathf.Clamp(Mathf.FloorToInt(g.y), 0, _dims.y - 1),
            z = Mathf.Clamp(Mathf.FloorToInt(g.z), 0, _dims.z - 1);
        Vector2Int list = _cells[(z * _dims.y + y) * _dims.x + x];
        float best = float.MaxValue;
        for (int i = list.x; i < list.x + list.y; i++)
        {
            ref Tri t = ref _tris[_indices[i]];
            if (Vector3.Dot(t.n, facing) < minFacing) continue;
            Vector3 q = Closest(p, t.a, t.b, t.c, out float u, out float v, out float w);
            if ((q - p).sqrMagnitude >= best) continue;
            best = (q - p).sqrMagnitude;
            point = q;
            face = t.n;
            normal = t.na * u + t.nb * v + t.nc * w;
        }
        if (best == float.MaxValue) return false;
        normal = normal.sqrMagnitude > 1e-12f ? normal.normalized : face;
        return true;
    }

    /// <summary>Signed distance from 'p' (mesh space, + outside) to the smooth surface the mesh stands for: over smooth
    /// shading (the triangles' corner normals agree) to the Phong-tessellated surface (Boubekeur & Alexa, alpha 3/4),
    /// measured along the interpolated normal, so a coarse sphere reads round, not as flats with bends; at hard edges
    /// (split normals) the plain Euclidean distance. Sign by the angle-weighted normal of the nearest feature (right at
    /// edges and corners). What SurfaceSdf samples; any thread once Ready.</summary>
    public float SmoothDistance(Vector3 p)
    {
        if (!_ready) return float.MaxValue;
        Vector3 g = (p - _origin) / _cell;
        int x = Mathf.Clamp(Mathf.FloorToInt(g.x), 0, _dims.x - 1), y = Mathf.Clamp(Mathf.FloorToInt(g.y), 0, _dims.y - 1),
            z = Mathf.Clamp(Mathf.FloorToInt(g.z), 0, _dims.z - 1);
        Vector2Int list = _cells[(z * _dims.y + y) * _dims.x + x];
        float best = float.MaxValue, same = _cell * _cell * 1e-8f; // closest points this near are the same feature
        Vector3 at = default, pseudo = default, smoothNormal = default, phong = default;
        bool smooth = true;
        for (int i = list.x; i < list.x + list.y; i++)
        {
            ref Tri t = ref _tris[_indices[i]];
            Vector3 q = Closest(p, t.a, t.b, t.c, out float u, out float v, out float w);
            float d = (q - p).sqrMagnitude;
            bool tie = best < float.MaxValue && (q - at).sqrMagnitude <= same;
            if (!tie && d >= best) continue;
            // Weight: the face's angle at a vertex, equal along an edge or inside (Baerentzen & Aanaes' pseudo-normal).
            float weight = u >= 1f ? Angle(t.a, t.b, t.c) : v >= 1f ? Angle(t.b, t.c, t.a) : w >= 1f ? Angle(t.c, t.a, t.b) : 1f;
            Vector3 na = t.na.normalized, nb = t.nb.normalized, nc = t.nc.normalized, n = (na * u + nb * v + nc * w).normalized;
            if (tie)
            {
                pseudo += t.n * weight;
                best = Mathf.Min(best, d);
                if (Vector3.Dot(n, smoothNormal) < 0.9995f) smooth = false; // a hard edge / corner
                continue;
            }
            best = d; at = q; pseudo = t.n * weight; smoothNormal = n; smooth = true;
            Vector3 pa = q - Vector3.Dot(q - t.a, na) * na, pb = q - Vector3.Dot(q - t.b, nb) * nb, pc = q - Vector3.Dot(q - t.c, nc) * nc;
            phong = 0.25f * q + 0.75f * (u * pa + v * pb + w * pc);
        }
        if (best == float.MaxValue) return float.MaxValue;
        if (smooth && Vector3.Dot(smoothNormal, pseudo) > 0f) return Vector3.Dot(p - phong, smoothNormal);
        float distance = Mathf.Sqrt(best);
        return Vector3.Dot(p - at, pseudo) < 0f ? -distance : distance;
    }

    static float Angle(Vector3 corner, Vector3 b, Vector3 c)
    {
        Vector3 e1 = b - corner, e2 = c - corner;
        return Mathf.Acos(Mathf.Clamp(Vector3.Dot(e1, e2) / Mathf.Sqrt(e1.sqrMagnitude * e2.sqrMagnitude + 1e-30f), -1f, 1f));
    }

    // Closest point on triangle abc to p, with its barycentric weights (Ericson, Real-Time Collision Detection 5.1.5).
    // SurfaceMap.hlsl has the same function; keep them alike.
    public static Vector3 Closest(Vector3 p, Vector3 a, Vector3 b, Vector3 c, out float u, out float v, out float w)
    {
        Vector3 ab = b - a, ac = c - a, ap = p - a;
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f) { u = 1f; v = w = 0f; return a; }
        Vector3 bp = p - b;
        float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3) { v = 1f; u = w = 0f; return b; }
        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f) { v = d1 / (d1 - d3); u = 1f - v; w = 0f; return a + ab * v; }
        Vector3 cp = p - c;
        float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6) { w = 1f; u = v = 0f; return c; }
        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f) { w = d2 / (d2 - d6); u = 1f - w; v = 0f; return a + ac * w; }
        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f) { w = (d4 - d3) / (d4 - d3 + (d5 - d6)); v = 1f - w; u = 0f; return b + (c - b) * w; }
        float denom = 1f / (va + vb + vc);
        v = vb * denom;
        w = vc * denom;
        u = 1f - v - w;
        return a + ab * v + ac * w;
    }

    void Fill(Vector3[] vertices, int[] triangles, Vector3[] normals)
    {
        bool hasNormals = normals != null && normals.Length == vertices.Length;
        var tris = new List<Tri>(triangles.Length / 3);
        Vector3 min = Vector3.positiveInfinity, max = Vector3.negativeInfinity;
        for (int i = 0; i + 2 < triangles.Length; i += 3)
        {
            int ia = triangles[i], ib = triangles[i + 1], ic = triangles[i + 2];
            Vector3 a = vertices[ia], b = vertices[ib], c = vertices[ic], n = Vector3.Cross(b - a, c - a);
            if (n.sqrMagnitude < 1e-20f) continue;
            n.Normalize();
            tris.Add(new Tri { a = a, b = b, c = c, n = n, na = hasNormals ? normals[ia] : n, nb = hasNormals ? normals[ib] : n, nc = hasNormals ? normals[ic] : n });
            min = Vector3.Min(min, Vector3.Min(a, Vector3.Min(b, c)));
            max = Vector3.Max(max, Vector3.Max(a, Vector3.Max(b, c)));
        }
        _tris = tris.ToArray();
        if (_tris.Length == 0) return; // never ready: queries fail

        Vector3 size = max - min;
        float longest = Mathf.Max(1e-5f, Mathf.Max(size.x, Mathf.Max(size.y, size.z))), pad = longest * Pad;
        min -= Vector3.one * pad;
        size += Vector3.one * (pad * 2f);
        int res = Mathf.Clamp(Mathf.RoundToInt(Resolution * Mathf.Pow(_tris.Length / 1300f, 1f / 3f)), 8, 64);
        float cell = (longest + 2f * pad) / res;
        var dims = new Vector3Int(Mathf.Max(1, Mathf.CeilToInt(size.x / cell)), Mathf.Max(1, Mathf.CeilToInt(size.y / cell)),
                                  Mathf.Max(1, Mathf.CeilToInt(size.z / cell)));
        int count = dims.x * dims.y * dims.z;

        // Candidates: every triangle whose box, grown by the band, reaches the cell. Counted, then filled (CSR).
        float band = Band * cell, halfDiag = cell * 0.8660254f;
        var start = new int[count + 1];
        int[] candidates = null, fill = null;
        ForEachCell(true);
        for (int i = 0; i < count; i++) start[i + 1] += start[i];
        candidates = new int[start[count]];
        fill = (int[])start.Clone();
        ForEachCell(false);

        void ForEachCell(bool counting)
        {
            for (int t = 0; t < _tris.Length; t++)
            {
                ref Tri tri = ref _tris[t];
                Vector3 lo = Vector3.Min(tri.a, Vector3.Min(tri.b, tri.c)) - Vector3.one * band - min;
                Vector3 hi = Vector3.Max(tri.a, Vector3.Max(tri.b, tri.c)) + Vector3.one * band - min;
                for (int z = Mathf.Max(0, Mathf.FloorToInt(lo.z / cell)); z <= Mathf.Min(dims.z - 1, Mathf.FloorToInt(hi.z / cell)); z++)
                for (int y = Mathf.Max(0, Mathf.FloorToInt(lo.y / cell)); y <= Mathf.Min(dims.y - 1, Mathf.FloorToInt(hi.y / cell)); y++)
                for (int x = Mathf.Max(0, Mathf.FloorToInt(lo.x / cell)); x <= Mathf.Min(dims.x - 1, Mathf.FloorToInt(hi.x / cell)); x++)
                {
                    int k = (z * dims.y + y) * dims.x + x;
                    if (counting) start[k + 1]++;
                    else candidates[fill[k]++] = t;
                }
            }
        }

        // Per cell, the triangles that can be nearest to some point in it: within the nearest distance from its centre
        // plus the cell's diagonal, plus a little so a facing filter still finds the next face over. (A tighter bound
        // cut the lists ~10% at 4x the build.)
        var cells = new Vector2Int[count];
        var indices = new List<int>(count * 8);
        var dist = new List<float>(64);
        var banded = new bool[count];
        for (int k = 0; k < count; k++)
        {
            int s = start[k], e = start[k + 1];
            if (s == e) continue;
            Vector3 centre = min + new Vector3(k % dims.x + 0.5f, k / dims.x % dims.y + 0.5f, k / (dims.x * dims.y) + 0.5f) * cell;
            dist.Clear();
            float nearest = float.MaxValue;
            for (int i = s; i < e; i++)
            {
                ref Tri t = ref _tris[candidates[i]];
                dist.Add((Closest(centre, t.a, t.b, t.c, out _, out _, out _) - centre).magnitude);
                nearest = Mathf.Min(nearest, dist[i - s]);
            }
            if (nearest > band) continue; // nothing really near: filled from the band below
            float keep = nearest + 2f * halfDiag + 0.5f * cell;
            int first = indices.Count;
            for (int i = s; i < e; i++) if (dist[i - s] <= keep) indices.Add(candidates[i]);
            cells[k] = new Vector2Int(first, indices.Count - first);
            banded[k] = true;
        }

        // Past the band: the nearest banded cell's list (breadth first from the band).
        var queue = new Queue<int>();
        for (int k = 0; k < count; k++) if (banded[k]) queue.Enqueue(k);
        while (queue.Count > 0)
        {
            int k = queue.Dequeue(), x = k % dims.x, y = k / dims.x % dims.y, z = k / (dims.x * dims.y);
            Visit(x - 1, y, z); Visit(x + 1, y, z); Visit(x, y - 1, z); Visit(x, y + 1, z); Visit(x, y, z - 1); Visit(x, y, z + 1);
            void Visit(int vx, int vy, int vz)
            {
                if (vx < 0 || vy < 0 || vz < 0 || vx >= dims.x || vy >= dims.y || vz >= dims.z) return;
                int n = (vz * dims.y + vy) * dims.x + vx;
                if (banded[n]) return;
                banded[n] = true;
                cells[n] = cells[k];
                queue.Enqueue(n);
            }
        }
        _origin = min;
        _cell = cell;
        _dims = dims;
        _cells = cells;
        _indices = indices.ToArray();
        _ready = true;
    }

    /// <summary>This map's index in the GPU arrays (main thread; registers it on first ask). -1 while building.</summary>
    public int GpuIndex
    {
        get
        {
            if (_gpuIndex >= 0 || !_ready) return _gpuIndex;
            _gpuIndex = Registered.Count;
            Registered.Add(this);
            Version++;
            return _gpuIndex;
        }
    }

    /// <summary>Every registered map, concatenated as the GPU reads them.</summary>
    public static void Pack(List<Info> infos, List<Tri> tris, List<Vector2Int> cells, List<int> indices)
    {
        infos.Clear(); tris.Clear(); cells.Clear(); indices.Clear();
        foreach (SurfaceMap m in Registered)
        {
            infos.Add(new Info
            {
                origin = new Vector4(m._origin.x, m._origin.y, m._origin.z, m._cell), nx = m._dims.x, ny = m._dims.y, nz = m._dims.z,
                cellOffset = cells.Count, triOffset = tris.Count, indexOffset = indices.Count,
            });
            tris.AddRange(m._tris);
            cells.AddRange(m._cells);
            indices.AddRange(m._indices);
        }
    }
}
