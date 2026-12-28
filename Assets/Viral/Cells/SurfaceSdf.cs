using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// The smooth surface crawlers walk (NavSurface): a signed distance field of a mesh (mesh space, + outside) sampled on
/// a grid and read through a tricubic B-spline, so the zero level set is C2 everywhere (no facets, no creases: hard
/// edges come out rounded over about a cell) with an analytic gradient for the normal. The B-spline reproduces linear
/// fields exactly, so flat faces stay flat. Shared per mesh, built once on a worker thread after the mesh's SurfaceMap
/// (which gives each node its nearest point + sign). Cost: a sample reads 64 nodes (~0.2 us); memory 4 B per node.
/// </summary>
public sealed class SurfaceSdf
{
    const int Resolution = 40; // cells across the mesh's longest side (a cube's edges round off over ~1 of them)
    const int Pad = 4;         // cells of grid past the bounds (the kernel reads 2)
    const int Blur = 2;        // [1 2 1] passes over the grid before the B-spline (each keeps flats flat)

    Vector3 _origin;           // node (0,0,0)
    float _cell, _inv;
    int _nx, _ny, _nz, _nxy;
    float[] _d;
    volatile bool _ready;

    /// <summary>Built (samples before this fail).</summary>
    public bool Ready => _ready;
    /// <summary>Grid spacing, mesh units: the smoothing radius and the most a crawler steps between samples x 2.</summary>
    public float Cell => _cell;
    /// <summary>Bytes held (the report / notes).</summary>
    public int Bytes => _d != null ? _d.Length * 4 : 0;
    /// <summary>Build time on the worker, ms.</summary>
    public float BuildMs { get; private set; }

    static readonly Dictionary<Mesh, SurfaceSdf> Cache = new Dictionary<Mesh, SurfaceSdf>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => Cache.Clear();

    /// <summary>The field of a mesh, started on first ask (after its SurfaceMap, on a worker). Null without a map.</summary>
    public static SurfaceSdf For(Mesh mesh, SurfaceMap map)
    {
        if (!mesh || map == null) return null;
        if (Cache.TryGetValue(mesh, out SurfaceSdf sdf)) return sdf;
        return Cache[mesh] = Start(mesh, map);
    }

    // Apart from For (a lambda's captures are allocated where their scope starts: every cache hit would pay).
    static SurfaceSdf Start(Mesh mesh, SurfaceMap map)
    {
        Bounds b = mesh.bounds;
        var sdf = new SurfaceSdf();
        Task after = map.Build ?? Task.CompletedTask;
        after.ContinueWith(_ =>
        {
            try { sdf.Fill(map, b.min, b.max); }
            catch (System.Exception e) { Debug.LogException(e); }
        }, TaskScheduler.Default);
        return sdf;
    }

    void Fill(SurfaceMap map, Vector3 min, Vector3 max)
    {
        if (!map.Ready) return; // nothing to read: never ready
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Vector3 size = max - min;
        float cell = Mathf.Max(1e-5f, Mathf.Max(size.x, Mathf.Max(size.y, size.z))) / Resolution;
        int nx = Mathf.CeilToInt(size.x / cell) + 2 * Pad + 1, ny = Mathf.CeilToInt(size.y / cell) + 2 * Pad + 1,
            nz = Mathf.CeilToInt(size.z / cell) + 2 * Pad + 1;
        Vector3 origin = min - Vector3.one * (Pad * cell);
        var d = new float[nx * ny * nz];
        Parallel.For(0, nz, z =>
        {
            for (int y = 0; y < ny; y++)
            for (int x = 0; x < nx; x++)
                d[(z * ny + y) * nx + x] = map.SmoothDistance(origin + new Vector3(x, y, z) * cell);
        });
        if (Blur > 0)
        {
            var scratch = new float[d.Length];
            for (int pass = 0; pass < Blur; pass++)
            {
                Smooth(d, scratch, nx, ny, nz, 1);
                Smooth(scratch, d, nx, ny, nz, nx);
                Smooth(d, scratch, nx, ny, nz, nx * ny);
                System.Array.Copy(scratch, d, d.Length);
            }
        }
        _origin = origin; _cell = cell; _inv = 1f / cell;
        _nx = nx; _ny = ny; _nz = nz; _nxy = nx * ny;
        _d = d;
        BuildMs = (float)watch.Elapsed.TotalMilliseconds;
        _ready = true;
    }

    // One [1 2 1] / 4 pass along an axis (stride); the grid's faces keep their values (linear extrapolation would do too).
    static void Smooth(float[] from, float[] to, int nx, int ny, int nz, int stride)
    {
        int n = nx * ny * nz, size = stride == 1 ? nx : stride == nx ? ny : nz;
        for (int i = 0; i < n; i++)
        {
            int c = stride == 1 ? i % nx : stride == nx ? i / nx % ny : i / (nx * ny);
            to[i] = c == 0 || c == size - 1 ? from[i] : 0.25f * (from[i - stride] + 2f * from[i] + from[i + stride]);
        }
    }

    /// <summary>The grid for a copy elsewhere (CellField's Burst mirror; same layout: x fastest, then y, then z).</summary>
    internal bool Export(out Vector3 origin, out float cell, out int nx, out int ny, out int nz, out float[] nodes)
    {
        origin = _origin; cell = _cell; nx = _nx; ny = _ny; nz = _nz; nodes = _d;
        return _ready;
    }

    /// <summary>Field value at 'p' (mesh space; mesh units, + outside) and its gradient (mesh space, ~unit near the
    /// surface). False when not built or 'p' is outside the grid (no surface there).</summary>
    public bool Sample(Vector3 p, out float value, out Vector3 gradient)
    {
        value = 0f; gradient = default;
        if (!_ready) return false;
        float ux = (p.x - _origin.x) * _inv, uy = (p.y - _origin.y) * _inv, uz = (p.z - _origin.z) * _inv;
        int ix = (int)System.Math.Floor(ux), iy = (int)System.Math.Floor(uy), iz = (int)System.Math.Floor(uz);
        if (ix < 1 || iy < 1 || iz < 1 || ix > _nx - 3 || iy > _ny - 3 || iz > _nz - 3) return false;

        Weights(ux - ix, out float x0, out float x1, out float x2, out float x3, out float dx0, out float dx1, out float dx2, out float dx3);
        Weights(uy - iy, out float y0, out float y1, out float y2, out float y3, out float dy0, out float dy1, out float dy2, out float dy3);
        Weights(uz - iz, out float z0, out float z1, out float z2, out float z3, out float dz0, out float dz1, out float dz2, out float dz3);

        float v = 0f, gx = 0f, gy = 0f, gz = 0f;
        int b = ((iz - 1) * _ny + iy - 1) * _nx + ix - 1;
        Plane(b, z0, dz0); Plane(b + _nxy, z1, dz1); Plane(b + 2 * _nxy, z2, dz2); Plane(b + 3 * _nxy, z3, dz3);
        value = v;
        gradient = new Vector3(gx, gy, gz) * _inv;
        return true;

        void Plane(int at, float wz, float dz)
        {
            Row(at, wz * y0, wz * dy0, dz * y0); Row(at + _nx, wz * y1, wz * dy1, dz * y1);
            Row(at + 2 * _nx, wz * y2, wz * dy2, dz * y2); Row(at + 3 * _nx, wz * y3, wz * dy3, dz * y3);
        }

        // One row of 4 nodes along x: weight w (value, x gradient), wy (y gradient), wz (z gradient).
        void Row(int at, float w, float wy, float wz)
        {
            float s0 = _d[at], s1 = _d[at + 1], s2 = _d[at + 2], s3 = _d[at + 3];
            float sx = x0 * s0 + x1 * s1 + x2 * s2 + x3 * s3;
            v += w * sx;
            gx += w * (dx0 * s0 + dx1 * s1 + dx2 * s2 + dx3 * s3);
            gy += wy * sx;
            gz += wz * sx;
        }
    }

    // Uniform cubic B-spline weights for the 4 nodes round t in [0, 1), and their derivatives.
    static void Weights(float t, out float w0, out float w1, out float w2, out float w3, out float d0, out float d1, out float d2, out float d3)
    {
        float s = 1f - t, t2 = t * t, t3 = t2 * t;
        w0 = s * s * s / 6f;
        w1 = (3f * t3 - 6f * t2 + 4f) / 6f;
        w2 = (-3f * t3 + 3f * t2 + 3f * t + 1f) / 6f;
        w3 = t3 / 6f;
        d0 = -0.5f * s * s;
        d1 = 1.5f * t2 - 2f * t;
        d2 = -1.5f * t2 + t + 0.5f;
        d3 = 0.5f * t2;
    }
}
