using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Jobs;
using static Unity.Mathematics.math;

/// <summary>
/// Every Surface (cells, chunks, white cells) as data for Burst jobs: swarm agents land on and walk them. A stable slot
/// per surface (pose read each tick by a transform job, its velocity, bounding radius, its walk field) and every mesh's
/// SurfaceSdf grid copied into one array (meshes are few: the atlas only grows). A freed slot bumps its generation, so
/// an agent holding (slot, generation) notices its cell left. Main thread: <see cref="Sync"/>, O(surfaces) dictionary
/// lookups; then <see cref="ReadPoses"/> schedules the pose job on the workers. Notes: Cells/CLAUDE.md (CellField).
/// </summary>
public sealed class CellField : System.IDisposable
{
    /// <summary>One mesh's walk field: a SurfaceSdf grid in <see cref="nodes"/> from 'offset'.</summary>
    public struct Grid { public float3 origin; public float inv; public int nx, ny, nz, offset; }

    public struct Cell
    {
        public float3 position, velocity, scale;
        public quaternion rotation;
        public float radius;     // world bounding radius (the renderer's bounds when registered)
        public float meshScale;  // mesh units -> metres (mean of the scale)
        public int grid;         // walk field (-1: none yet: not landable)
        public int generation;   // bumped when the slot is freed
        public byte alive;
    }

    public NativeList<float> nodes;
    public NativeList<Grid> grids;
    public NativeList<Cell> cells;

    TransformAccessArray _transforms;
    readonly List<Surface> _bySlot = new List<Surface>();
    readonly Dictionary<Surface, int> _slots = new Dictionary<Surface, int>();
    readonly Dictionary<SurfaceSdf, int> _gridOf = new Dictionary<SurfaceSdf, int>();
    readonly Stack<int> _free = new Stack<int>();
    readonly List<int> _waitingGrid = new List<int>(); // slots whose field wasn't built when they joined
    int[] _seen = new int[256];
    int _stamp;

    public CellField()
    {
        nodes = new NativeList<float>(1 << 16, Allocator.Persistent);
        grids = new NativeList<Grid>(16, Allocator.Persistent);
        cells = new NativeList<Cell>(1024, Allocator.Persistent);
        _transforms = new TransformAccessArray(1024);
    }

    public void Dispose()
    {
        if (nodes.IsCreated) nodes.Dispose();
        if (grids.IsCreated) grids.Dispose();
        if (cells.IsCreated) cells.Dispose();
        if (_transforms.isCreated) _transforms.Dispose();
    }

    /// <summary>The surface in a slot (null if it's free).</summary>
    public Surface SurfaceOf(int slot) => slot >= 0 && slot < _bySlot.Count ? _bySlot[slot] : null;

    /// <summary>The surface's mesh-space transform for a slot (null if it's free).</summary>
    public Transform TransformOf(int slot) => slot >= 0 && slot < _bySlot.Count && _bySlot[slot] ? _bySlot[slot].Space : null;

    /// <summary>New surfaces get a slot, gone ones are freed, fields built since get attached. Main thread.</summary>
    public void Sync()
    {
        _stamp++;
        foreach (Surface s in Surface.All)
        {
            if (!s || !s.Renderer) continue;
            if (!_slots.TryGetValue(s, out int slot)) slot = Add(s);
            _seen[slot] = _stamp;
        }
        for (int slot = 0; slot < _bySlot.Count; slot++)
            if (_bySlot[slot] is not null && (_seen[slot] != _stamp || !_bySlot[slot])) Free(slot);
        for (int k = _waitingGrid.Count - 1; k >= 0; k--)
        {
            int slot = _waitingGrid[k];
            Surface s = _bySlot[slot];
            int grid = s ? GridOf(s.Sdf) : -1;
            if (s && grid < 0) continue;
            _waitingGrid.RemoveAt(k);
            if (!s) continue;
            Cell c = cells[slot];
            c.grid = grid;
            cells[slot] = c;
        }
    }

    int Add(Surface s)
    {
        int slot;
        Transform t = s.Space;
        if (_free.Count > 0)
        {
            slot = _free.Pop();
            _transforms[slot] = t;
            _bySlot[slot] = s;
        }
        else
        {
            slot = _bySlot.Count;
            _bySlot.Add(s);
            _transforms.Add(t);
            cells.Add(default);
            if (_seen.Length <= slot) System.Array.Resize(ref _seen, _seen.Length * 2);
        }
        _slots[s] = slot;
        Vector3 scale = t.lossyScale;
        int grid = GridOf(s.Sdf);
        if (grid < 0) _waitingGrid.Add(slot);
        cells[slot] = new Cell
        {
            position = t.position, rotation = t.rotation, scale = scale, radius = s.Renderer.bounds.extents.magnitude,
            meshScale = (Mathf.Abs(scale.x) + Mathf.Abs(scale.y) + Mathf.Abs(scale.z)) / 3f, grid = grid,
            generation = cells[slot].generation, alive = 1,
        };
        return slot;
    }

    void Free(int slot)
    {
        Surface s = _bySlot[slot];
        if (s is not null) _slots.Remove(s);
        _bySlot[slot] = null;
        Cell c = cells[slot];
        c.alive = 0;
        c.grid = -1;
        c.generation++;
        cells[slot] = c;
        _waitingGrid.Remove(slot);
        _free.Push(slot);
    }

    // The mesh's field in the atlas (appended once built); -1 while it isn't.
    int GridOf(SurfaceSdf sdf)
    {
        if (sdf == null) return -1;
        if (_gridOf.TryGetValue(sdf, out int grid)) return grid;
        if (!sdf.Export(out Vector3 origin, out float cell, out int nx, out int ny, out int nz, out float[] data) || data == null) return -1;
        int offset = nodes.Length;
        nodes.ResizeUninitialized(offset + data.Length);
        NativeArray<float>.Copy(data, 0, nodes.AsArray(), offset, data.Length);
        grid = grids.Length;
        grids.Add(new Grid { origin = origin, inv = 1f / cell, nx = nx, ny = ny, nz = nz, offset = offset });
        _gridOf[sdf] = grid;
        return grid;
    }

    /// <summary>Every live slot's pose (and velocity over 'dt') read on the workers.</summary>
    public JobHandle ReadPoses(float dt, JobHandle after = default) =>
        new PoseJob { cells = cells.AsArray(), dt = max(dt, 1e-4f) }.ScheduleReadOnly(_transforms, 64, after);

    [BurstCompile]
    struct PoseJob : IJobParallelForTransform
    {
        public NativeArray<Cell> cells;
        public float dt;

        public void Execute(int i, TransformAccess t)
        {
            Cell c = cells[i];
            if (c.alive == 0 || !t.isValid) return;
            float3 p = t.position;
            c.velocity = (p - c.position) / dt;
            c.position = p;
            c.rotation = t.rotation;
            cells[i] = c;
        }
    }

    // ---------------- sampling (Burst) ----------------

    /// <summary>World point -> the cell's mesh space.</summary>
    public static float3 ToLocal(in Cell c, float3 p) => rotate(inverse(c.rotation), p - c.position) / c.scale;
    /// <summary>Mesh space -> world.</summary>
    public static float3 ToWorld(in Cell c, float3 local) => c.position + rotate(c.rotation, local * c.scale);
    /// <summary>A mesh-space direction (a gradient) -> a world normal.</summary>
    public static float3 NormalToWorld(in Cell c, float3 g) => normalizesafe(rotate(c.rotation, g / c.scale), float3(0f, 1f, 0f));

    /// <summary>SurfaceSdf.Sample on the atlas (same tricubic B-spline): value (mesh units, + outside) and gradient at a
    /// mesh-space point. False outside the grid.</summary>
    public static bool Sample(in Grid g, NativeArray<float> nodes, float3 p, out float value, out float3 gradient)
    {
        value = 0f;
        gradient = 0f;
        float3 u = (p - g.origin) * g.inv;
        int3 i = (int3)floor(u);
        if (i.x < 1 || i.y < 1 || i.z < 1 || i.x > g.nx - 3 || i.y > g.ny - 3 || i.z > g.nz - 3) return false;
        float3 t = u - i;
        Weights(t.x, out float4 wx, out float4 dx);
        Weights(t.y, out float4 wy, out float4 dy);
        Weights(t.z, out float4 wz, out float4 dz);
        int nxy = g.nx * g.ny;
        int b = g.offset + ((i.z - 1) * g.ny + i.y - 1) * g.nx + i.x - 1;
        float v = 0f, gx = 0f, gy = 0f, gz = 0f;
        for (int z = 0; z < 4; z++)
        for (int y = 0; y < 4; y++)
        {
            int at = b + z * nxy + y * g.nx;
            float4 s = float4(nodes[at], nodes[at + 1], nodes[at + 2], nodes[at + 3]);
            float sx = dot(wx, s), w = wy[y] * wz[z];
            v += w * sx;
            gx += w * dot(dx, s);
            gy += dy[y] * wz[z] * sx;
            gz += wy[y] * dz[z] * sx;
        }
        value = v;
        gradient = float3(gx, gy, gz) * g.inv;
        return true;
    }

    static void Weights(float t, out float4 w, out float4 d)
    {
        float s = 1f - t, t2 = t * t, t3 = t2 * t;
        w = float4(s * s * s, 3f * t3 - 6f * t2 + 4f, -3f * t3 + 3f * t2 + 3f * t + 1f, t3) / 6f;
        d = float4(-0.5f * s * s, 1.5f * t2 - 2f * t, -1.5f * t2 + t + 0.5f, 0.5f * t2);
    }
}
