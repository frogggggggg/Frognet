using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Simulates and draws every SpiderLegWalker's legs at once on the GPU. Each walker keeps a slot of GPU state (gait,
/// feet, springs); each frame a walker in view sends one record (Walker), LegSimulation.compute steps them all in one
/// dispatch (one thread per walker, feet planted with the support's SurfaceMap) and writes the leg records, drawn as
/// instances of one tube mesh with Custom/BloodCellLegs: one draw per (material, tube resolution) group. Footsteps come
/// back a frame or two later (AsyncGPUReadback) to the walker. Created on demand. Cost: CPU O(walkers in view) records
/// of 432 B a frame; GPU one thread per walker, then the instanced draws. Notes: Creatures/CLAUDE.md (Legs).
/// </summary>
[DefaultExecutionOrder(1150)] // after SimulationTickerLate (1100), where walkers submit this frame's legs, and before UniversalCamera (1200)
public class LegRenderer : MonoBehaviour
{
    /// <summary>One walker's frame. Layout matches Walker in LegSimulation.compute (27 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Walker
    {
        public Vector4 pos, normal, right, fwd, planar, bodyUp;
        public Vector4 m0, m1, m2, i0, i1, i2;
        public Vector4 carry, shape0, shape1, gait;
        public Vector4 airAxis, orbitRef, trail, land, landUp, toLand, grabAxis, grabRef, look;
        public int legBase, legCount, outBase, flags;
        public int map, seed, walkerState, pad;
    }

    const int WalkerStride = 27 * 16, LegStateStride = 392, LegDataStride = 16 * 8, EventStride = 16, WalkerStateStride = 8;

    static readonly int WalkersId = Shader.PropertyToID("_Walkers"), LegStateId = Shader.PropertyToID("_LegState"),
                        WalkerStateId = Shader.PropertyToID("_WalkerState"), LegsOutId = Shader.PropertyToID("_LegsOut"),
                        EventsId = Shader.PropertyToID("_Events"), LegSrcId = Shader.PropertyToID("_LegSrc"),
                        WalkerSrcId = Shader.PropertyToID("_WalkerSrc"), SimTimeId = Shader.PropertyToID("_SimTime"),
                        WalkerCountId = Shader.PropertyToID("_WalkerCount"), CopyCountId = Shader.PropertyToID("_CopyCount"),
                        MapInfosId = Shader.PropertyToID("_MapInfos"), MapTrisId = Shader.PropertyToID("_MapTris"),
                        MapCellsId = Shader.PropertyToID("_MapCells"), MapIndicesId = Shader.PropertyToID("_MapIndices"),
                        LegsId = Shader.PropertyToID("_Legs"), LegBaseId = Shader.PropertyToID("_LegBase");

    /// <summary>Changes whenever the GPU state is dropped (disabled, script reload): a walker holding an older one
    /// allocates again (and re-inits its legs). Odd, so never a walker's unset 0.</summary>
    public static int Generation => s_generation;
    static int s_generation = Environment.TickCount | 1;
    static LegRenderer s_instance;

    // No domain reload on play: a HideAndDontSave renderer outlives play mode; destroy it (OnDisable releases its buffers).
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        PlayObjects.DestroyLeftovers<LegRenderer>();
        s_instance = null;
        s_generation = Environment.TickCount | 1;
    }

    class Group
    {
        public Material source, material;
        public Mesh mesh;
        public readonly List<int> records = new List<int>(); // this frame's walkers (indices into _frame)
        public int legs, first, layer;
        public Bounds bounds;
        public MaterialPropertyBlock props;
    }

    // A frame's footstep events on their way back from the GPU.
    class Readback
    {
        public AsyncGPUReadbackRequest request;
        public SpiderLegWalker[] owners = new SpiderLegWalker[64];
        public int count;
    }

    // Plain state: a script reload brings it back as these initializers; OnDisable empties it to match.
    readonly Dictionary<(int material, int rings, int sides, int layer), Group> _groups = new Dictionary<(int, int, int, int), Group>();
    readonly Dictionary<(int rings, int sides), Mesh> _meshes = new Dictionary<(int, int), Mesh>();
    readonly List<Group> _active = new List<Group>();
    Walker[] _frame = new Walker[64], _sorted = new Walker[64];
    SpiderLegWalker[] _owners = new SpiderLegWalker[64], _ownersSorted = new SpiderLegWalker[64];
    int _count;

    GraphicsBuffer _walkers, _legState, _walkerState, _legsOut, _events, _mapInfos, _mapTris, _mapCells, _mapIndices;
    int _mapVersion = -1;
    ComputeShader _cs;
    int _simulate = -1, _copyLegs, _copyWalkers;
    bool _warned;

    // Slots: a walker index (its walker state) and a block of leg states, freed on disable.
    int _walkerTop, _legTop;
    readonly Stack<int> _freeWalkers = new Stack<int>();
    readonly Dictionary<int, Stack<int>> _freeLegs = new Dictionary<int, Stack<int>>();
    readonly Queue<Readback> _pending = new Queue<Readback>(), _spare = new Queue<Readback>();

    // AddComponent's OnEnable sets s_instance.
    static LegRenderer Instance => s_instance ? s_instance
        : new GameObject("Leg Renderer") { hideFlags = HideFlags.HideAndDontSave }.AddComponent<LegRenderer>(); // static-ok: its ResetStatics destroys the leftover

    /// <summary>Worth drawing: inside the main camera's view give or take 'pad' metres. The shared view is sampled
    /// before the camera's LateUpdate, so it trails a frame: pad it, or legs at the edge blink on fast camera moves.</summary>
    public static bool Visible(Bounds bounds, float pad = 0f) => SimulationTicker.OnScreen(bounds.center, bounds.extents.magnitude + pad);

    /// <summary>GPU state for a walker with 'legs' legs: its walker slot and first leg slot.</summary>
    public static void Allocate(int legs, out int walker, out int legBase)
    {
        LegRenderer r = Instance;
        walker = r._freeWalkers.Count > 0 ? r._freeWalkers.Pop() : r._walkerTop++;
        legBase = r._freeLegs.TryGetValue(legs, out Stack<int> free) && free.Count > 0 ? free.Pop() : (r._legTop += legs) - legs;
    }

    public static void Free(int walker, int legBase, int legs)
    {
        LegRenderer r = s_instance;
        if (!r) return;
        r._freeWalkers.Push(walker);
        if (!r._freeLegs.TryGetValue(legs, out Stack<int> free)) r._freeLegs[legs] = free = new Stack<int>();
        free.Push(legBase);
    }

    /// <summary>Queue a walker's frame. 'material' null = simulate only (off screen but kept walking).</summary>
    public static void Submit(SpiderLegWalker owner, in Walker frame, Material material, Shader shader, int rings, int sides, Bounds bounds)
    {
        LegRenderer r = Instance;
        if (!r.isActiveAndEnabled) return; // switched off (the profiler's "legs hidden"): nothing would take them
        if (r._count == r._frame.Length)
        {
            Array.Resize(ref r._frame, r._count * 2);
            Array.Resize(ref r._sorted, r._count * 2);
            Array.Resize(ref r._owners, r._count * 2);
            Array.Resize(ref r._ownersSorted, r._count * 2);
        }
        int index = r._count++;
        r._frame[index] = frame;
        r._owners[index] = owner;
        r._frame[index].outBase = -1;
        if (!material || !shader) return;

        // Layer 9 (organism) is physics-only and excluded from URP's opaque layer mask (m_OpaqueLayerMask: 55); custom cameras (e.g. menu preview) keep their rendered layer.
        int layer = owner && owner.gameObject.layer != 9 ? owner.gameObject.layer : 0;
        var key = (material.GetInstanceID(), rings, sides, layer);
        if (!r._groups.TryGetValue(key, out Group g))
        {
            g = new Group { source = material, layer = layer, mesh = r.TubeMesh(rings, sides), material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave, enableInstancing = true } };
            g.material.CopyPropertiesFromMaterial(material);
            g.material.shaderKeywords = material.shaderKeywords;
            r._groups.Add(key, g);
        }
        if (g.records.Count == 0) { g.bounds = bounds; r._active.Add(g); }
        else g.bounds.Encapsulate(bounds);
        g.records.Add(index);
        g.legs += frame.legCount;
        r._frame[index].outBase = 0; // placed in LateUpdate
    }

    void LateUpdate()
    {
        DeliverEvents();
        if (_count == 0) return;
        if (!_cs && ViralBuildAssets.Instance) _cs = ViralBuildAssets.Instance.legSimulation;
        if (_cs && _simulate < 0)
        {
            _simulate = _cs.FindKernel("Simulate");
            _copyLegs = _cs.FindKernel("CopyLegs");
            _copyWalkers = _cs.FindKernel("CopyWalkers");
        }
        if (!_cs || !SystemInfo.supportsComputeShaders || !_cs.IsSupported(_simulate))
        {
            if (!_warned) Debug.LogWarning("LegRenderer: no LegSimulation.compute (ViralBuildAssets.legSimulation) or no compute support; legs aren't drawn.");
            _warned = true;
            Clear();
            return;
        }

        // Each group's walkers together (their legs are one contiguous range of the output), then the simulate-only ones.
        int n = 0, legs = 0;
        foreach (Group g in _active)
        {
            g.first = legs;
            foreach (int i in g.records)
            {
                _sorted[n] = _frame[i];
                _sorted[n].outBase = legs;
                _ownersSorted[n++] = _owners[i];
                legs += _frame[i].legCount;
            }
        }
        for (int i = 0; i < _count; i++)
            if (_frame[i].outBase < 0) { _sorted[n] = _frame[i]; _ownersSorted[n++] = _owners[i]; }
        if (n == 0) { Clear(); return; } // never dispatch 0 groups

        Grow(ref _walkers, n, WalkerStride, 64);
        Grow(ref _legsOut, Mathf.Max(legs, 1), LegDataStride, 64);
        Grow(ref _events, n, EventStride, 64);
        GrowKeeping(ref _legState, _legTop, LegStateStride, _copyLegs, LegSrcId, LegStateId);
        GrowKeeping(ref _walkerState, _walkerTop, WalkerStateStride, _copyWalkers, WalkerSrcId, WalkerStateId);
        if (_mapVersion != SurfaceMap.Version || _mapInfos == null) // every registered SurfaceMap, again when one joins (rare)
        {
            _mapVersion = SurfaceMap.Version;
            SurfaceMap.Pack(s_infos, s_tris, s_cells, s_indices);
            Upload(ref _mapInfos, s_infos, SurfaceMap.InfoStride);
            Upload(ref _mapTris, s_tris, SurfaceMap.TriStride);
            Upload(ref _mapCells, s_cells, SurfaceMap.CellStride);
            Upload(ref _mapIndices, s_indices, 4);
        }

        _walkers.SetData(_sorted, 0, 0, n);
        _cs.SetFloat(SimTimeId, Time.time);
        _cs.SetInt(WalkerCountId, n);
        _cs.SetBuffer(_simulate, WalkersId, _walkers);
        _cs.SetBuffer(_simulate, LegStateId, _legState);
        _cs.SetBuffer(_simulate, WalkerStateId, _walkerState);
        _cs.SetBuffer(_simulate, LegsOutId, _legsOut);
        _cs.SetBuffer(_simulate, EventsId, _events);
        _cs.SetBuffer(_simulate, MapInfosId, _mapInfos);
        _cs.SetBuffer(_simulate, MapTrisId, _mapTris);
        _cs.SetBuffer(_simulate, MapCellsId, _mapCells);
        _cs.SetBuffer(_simulate, MapIndicesId, _mapIndices);
        _cs.Dispatch(_simulate, (n + 63) / 64, 1, 1);

#if UNITY_EDITOR
        bool refreshKeywords = Time.frameCount % 60 == 0; // keywords rarely change; skip the allocation
#endif
        foreach (Group g in _active)
        {
            if (!g.source) continue;
            g.material.CopyPropertiesFromMaterial(g.source); // follow its source (a player's colours change it; live edits)
            g.material.renderQueue = g.source.renderQueue;   // and its queue (the menu's preview draws over the sweep)
#if UNITY_EDITOR
            if (refreshKeywords) g.material.shaderKeywords = g.source.shaderKeywords;
#endif
            g.props ??= new MaterialPropertyBlock();
            g.props.SetBuffer(LegsId, _legsOut);
            g.props.SetInteger(LegBaseId, g.first);
            Graphics.DrawMeshInstancedProcedural(g.mesh, 0, g.material, g.bounds, g.legs, g.props, ShadowCastingMode.Off, true, g.layer, null, LightProbeUsage.Off);
            // Spinning legs' blur fans (LegBlur), while one of the group's walkers spins (its spin rate in pad).
            foreach (int w in g.records)
                if (_frame[w].pad != 0) { LegBlur.Draw(g.legs, g.bounds, g.props, g.source); break; }
        }

        RequestEvents(n);
        Clear();
    }

    void Clear()
    {
        foreach (Group g in _active) { g.records.Clear(); g.legs = 0; }
        _active.Clear();
        Array.Clear(_owners, 0, _count);
        Array.Clear(_ownersSorted, 0, _count);
        _count = 0;
    }

    static void Grow(ref GraphicsBuffer buffer, int count, int stride, int min)
    {
        if (buffer != null && buffer.IsValid() && buffer.count >= count) return;
        buffer?.Release();
        buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.NextPowerOfTwo(Mathf.Max(count, min)), stride);
    }

    // State that must survive growing: copied over on the GPU.
    void GrowKeeping(ref GraphicsBuffer buffer, int count, int stride, int kernel, int srcId, int dstId)
    {
        if (buffer != null && buffer.IsValid() && buffer.count >= count) return;
        GraphicsBuffer old = buffer;
        buffer = null;
        Grow(ref buffer, count, stride, 256);
        if (old == null || !old.IsValid()) return;
        _cs.SetInt(CopyCountId, old.count);
        _cs.SetBuffer(kernel, srcId, old);
        _cs.SetBuffer(kernel, dstId, buffer);
        _cs.Dispatch(kernel, (old.count + 63) / 64, 1, 1);
        old.Release();
    }

    static readonly List<SurfaceMap.Info> s_infos = new List<SurfaceMap.Info>(); // static-ok: scratch, SurfaceMap.Pack clears it before filling
    static readonly List<SurfaceMap.Tri> s_tris = new List<SurfaceMap.Tri>(); // static-ok: scratch, SurfaceMap.Pack clears it before filling
    static readonly List<Vector2Int> s_cells = new List<Vector2Int>(); // static-ok: scratch, SurfaceMap.Pack clears it before filling
    static readonly List<int> s_indices = new List<int>(); // static-ok: scratch, SurfaceMap.Pack clears it before filling

    static void Upload<T>(ref GraphicsBuffer buffer, List<T> data, int stride) where T : struct
    {
        buffer?.Release();
        buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.Max(1, data.Count), stride);
        if (data.Count > 0) buffer.SetData(data);
    }

    // ---------------- footsteps ----------------

    void RequestEvents(int count)
    {
        if (!SystemInfo.supportsAsyncGPUReadback || _pending.Count > 4) return;
        Readback r = _spare.Count > 0 ? _spare.Dequeue() : new Readback();
        if (r.owners.Length < count) r.owners = new SpiderLegWalker[Mathf.NextPowerOfTwo(count)];
        Array.Copy(_ownersSorted, r.owners, count);
        r.count = count;
        r.request = AsyncGPUReadback.Request(_events, count * EventStride, 0);
        _pending.Enqueue(r);
    }

    void DeliverEvents()
    {
        while (_pending.Count > 0 && _pending.Peek().request.done)
        {
            Readback r = _pending.Dequeue();
            if (!r.request.hasError)
            {
                NativeArray<uint> data = r.request.GetData<uint>(); // per walker: xyz last planted foot (float bits), w legs planted (bits)
                for (int i = 0; i < r.count; i++)
                {
                    uint planted = data[i * 4 + 3];
                    SpiderLegWalker owner = r.owners[i];
                    if (planted == 0 || !owner) continue;
                    var at = new Vector3(BitConverter.Int32BitsToSingle((int)data[i * 4]), BitConverter.Int32BitsToSingle((int)data[i * 4 + 1]),
                                         BitConverter.Int32BitsToSingle((int)data[i * 4 + 2]));
                    for (; planted != 0; planted &= planted - 1) owner.Planted(at);
                }
            }
            Array.Clear(r.owners, 0, r.count);
            _spare.Enqueue(r);
        }
    }

    // One leg's tube: rings along it, a vertex per side around each, plus a root and a tip cap. Vertices only carry
    // where they sit on the leg (x along, yz round; uv.x -1 root cap, 1 tip cap); the shader does the rest.
    Mesh TubeMesh(int rings, int sides)
    {
        if (_meshes.TryGetValue((rings, sides), out Mesh cached)) return cached;
        int rootCap = rings * sides, tipCap = rootCap + 1, last = (rings - 1) * sides;
        var shape = new Vector3[rootCap + 2];
        var cap = new Vector2[rootCap + 2];
        var tris = new int[(rings - 1) * sides * 6 + sides * 6];
        for (int r = 0; r < rings; r++)
            for (int s = 0; s < sides; s++)
            {
                float a = s / (float)sides * Mathf.PI * 2f;
                shape[r * sides + s] = new Vector3(r / (float)(rings - 1), Mathf.Cos(a), Mathf.Sin(a));
            }
        shape[tipCap] = new Vector3(1f, 0f, 0f);
        cap[rootCap] = new Vector2(-1f, 0f);
        cap[tipCap] = new Vector2(1f, 0f);

        int ti = 0; // winding a->b->c gives outward faces for the ring frame (side, up, tangent)
        for (int s = 0; s < sides; s++)
        {
            int ns = (s + 1) % sides;
            for (int r = 0; r < rings - 1; r++)
            {
                int a0 = r * sides + s, a1 = r * sides + ns;
                tris[ti++] = a0; tris[ti++] = a1; tris[ti++] = a0 + sides;
                tris[ti++] = a1; tris[ti++] = a1 + sides; tris[ti++] = a0 + sides;
            }
            tris[ti++] = rootCap; tris[ti++] = ns; tris[ti++] = s;
            tris[ti++] = tipCap; tris[ti++] = last + s; tris[ti++] = last + ns;
        }

        var mesh = new Mesh { name = $"Leg Tube {rings}x{sides}", hideFlags = HideFlags.HideAndDontSave };
        mesh.SetVertices(shape);
        mesh.SetUVs(0, cap);
        mesh.SetTriangles(tris, 0, false);
        mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 1e4f); // placed by the shader; culled by the draw's bounds
        return _meshes[(rings, sides)] = mesh;
    }

    // A script reload empties s_instance, not this hidden object: take it back (else a second renderer was made beside
    // it). New generation: every walker allocates again.
    void OnEnable()
    {
        if (!s_instance) s_instance = this;
        s_generation += 2;
    }

    // Everything is dropped (GPU buffers can't outlive a script reload, which calls this first) and rebuilt lazily.
    void OnDisable()
    {
        foreach (GraphicsBuffer b in new[] { _walkers, _legState, _walkerState, _legsOut, _events, _mapInfos, _mapTris, _mapCells, _mapIndices })
            b?.Release();
        _walkers = _legState = _walkerState = _legsOut = _events = _mapInfos = _mapTris = _mapCells = _mapIndices = null;
        foreach (Group g in _groups.Values) Kill(g.material);
        foreach (Mesh m in _meshes.Values) Kill(m);
        _groups.Clear();
        _meshes.Clear();
        Clear();
        _freeWalkers.Clear();
        _freeLegs.Clear();
        _pending.Clear();
        _walkerTop = _legTop = 0;
        _mapVersion = -1;
        s_generation += 2;
    }

    static void Kill(UnityEngine.Object o)
    {
        if (!o) return;
        if (Application.isPlaying) Destroy(o);
        else DestroyImmediate(o);
    }

    void OnDestroy() { if (s_instance == this) s_instance = null; }
}
