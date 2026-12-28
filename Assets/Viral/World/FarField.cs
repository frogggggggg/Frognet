using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Jobs;
using UnityEngine.Rendering;

/// <summary>
/// The world past the loaded bubble, drawn from records: WorldStreamer generates every sector within
/// <see cref="distance"/>; each record is an instance in a GPU buffer drawn with a stand-in mesh per prefab (its meshes
/// shrink-wrapped onto an icosphere, two LODs; chunks their own ChunkMesh shape), drifted with the blood on the GPU. Crossover: a
/// live object dissolves by StreamFade and its stand-in takes exactly the dropped pixels; live objects in the band and
/// loaded records not spawned yet are a per-frame dynamic list. Records sit in 32-slot pages owned per sector; a sector
/// change rewrites only its pages. FarField.compute culls every slot and appends; one indirect draw per (look, LOD).
/// Cost: CPU O(changed sectors' records) + a Burst job over the live transforms; GPU a thread per slot (~40k at
/// 1600 m) + visible instances' vertices (320 / 80 tris). Notes: World/CLAUDE.md (Far field).
/// </summary>
[DefaultExecutionOrder(1000)] // after the cameras' LateUpdate: culls against this frame's view
public class FarField : MonoBehaviour
{
    [Min(0f), Tooltip("Sectors within this (m) are generated and drawn from records. Match the fog (gone by ~1.9 / density).")]
    public float distance = 1600f;
    [Min(0.05f), Tooltip("Milliseconds a frame spent generating far sectors (at least one a frame while any wait).")]
    public float generateBudgetMs = 0.5f;
    [Min(0.1f), Tooltip("Seconds between far sector scans (also on every sector crossed).")]
    public float scanInterval = 1f;
    public Shader shader;
    public ComputeShader cull;

    // The far field's fade rules (Platelets follows them too): faded out over EdgeFade before the distance; not drawn
    // under MinPixels (bounding radius), fading in to twice that; past ThinStart a shrinking share (stable per-record
    // hash) draws, ThinKeep at the distance (against confetti); the low mesh under LodPixels; new sectors fade in.
    internal const float EdgeFade = 350f, MinPixels = 2f, ThinStart = 500f, ThinKeep = 0.25f;
    const float LodPixels = 14f, BornFade = 1.5f, LongAgo = -1e6f;
    // Writing changed sectors' records into pages: at most this long a frame (at least one sector); the rest wait.
    // All at once, flying into new space was a 37 ms frame; 1 ms was still most of a frame at ~800 fps.
    const float RebuildBudgetMs = 0.5f;
    const int Stride = 64, PosedStride = 48, Page = 32;

    struct FarInstance
    {
        public Vector4 position; // xyz, w = band turn rate
        public Vector4 rotation;
        public Vector4 scale;    // xyz, w = bounding radius
        public Vector4 time;     // pose time, frame angle (from the epoch), born, look (-1 empty)
    }

    sealed class Look
    {
        public Mesh near, far;
        public float reach; // farthest vertex at scale 1
        public bool ownsMeshes; // false for shared ChunkMesh assets and cached shrinkwrap meshes
        public Material material;
        public MaterialPropertyBlock nearProps = new MaterialPropertyBlock(), farProps = new MaterialPropertyBlock();
    }

    static FarField s_active;
    static readonly Dictionary<(GameObject prefab, int detail), (Mesh mesh, float reach)> s_wrapCache = new(); // static-ok: deterministic shrinkwrap LOD meshes reused across scene swaps; checked for !mesh

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => s_active = null;

    sealed class Block
    {
        public readonly List<int> pages = new List<int>();
        public float born;
    }

    // Runtime only: released in OnDisable, rebuilt by Init (a script reload re-dirties from the streamer's far set).
    [NonSerialized] WorldStreamer _streamer;
    [NonSerialized] Look[] _looks;
    NativeArray<FarInstance> _mirror; // the static slots (native: growing it makes no garbage)
    NativeArray<FarInstance> _dynamic;
    NativeArray<float> _lookReach; // per look: its mesh's reach at scale 1 (0: no look)
    int _pages, _dynCount, _posedCapacity, _kernel = -1;
    // Sized for a full far field (~2-3k sectors at 1600 m): filling it grew them a dozen times over.
    readonly Stack<int> _free = new Stack<int>(2048);
    readonly Dictionary<long, Block> _blocks = new Dictionary<long, Block>(4096);
    readonly Stack<Block> _blockPool = new Stack<Block>();
    readonly Dictionary<long, bool> _dirty = new Dictionary<long, bool>(4096); // value: freshly generated
    readonly List<long> _dirtyKeys = new List<long>(4096);
    NativeList<int> _touched; // pages to upload (NativeList: its Sort makes no garbage)
    readonly System.Diagnostics.Stopwatch _rebuildClock = new System.Diagnostics.Stopwatch();
    readonly List<WorldStreamer.EntityRecord> _pending = new List<WorldStreamer.EntityRecord>();
    GraphicsBuffer _static, _dyn, _posed, _visible, _args;
    [NonSerialized] uint[] _argsData; // fixed per (look, LOD); re-uploaded each frame to zero the instance counts
    double _epoch, _epochFrame;
    bool _ready, _broken, _initStarted;
    int _buildIndex;
    Shader _cellShader;
    readonly System.Diagnostics.Stopwatch _warmupClock = new System.Diagnostics.Stopwatch();
    Camera _camera;
    VirusMovement _player;
    float _nextFind;
    readonly Plane[] _planes = new Plane[6];
    readonly Vector4[] _planeVectors = new Vector4[6];

    static readonly ProfilerMarker UpdateMarker = new ProfilerMarker("FarField.Update");
    static readonly int SourceId = Shader.PropertyToID("_Source"), PosedId = Shader.PropertyToID("_Posed"),
                        VisibleId = Shader.PropertyToID("_Visible"), ArgsId = Shader.PropertyToID("_Args"),
                        SourceCountId = Shader.PropertyToID("_SourceCount"), PosedOffsetId = Shader.PropertyToID("_PosedOffset"),
                        GroupCapacityId = Shader.PropertyToID("_GroupCapacity"), PlanesId = Shader.PropertyToID("_Planes"),
                        CameraPosId = Shader.PropertyToID("_CameraPos"), VesselCId = Shader.PropertyToID("_VesselC"),
                        VesselAId = Shader.PropertyToID("_VesselA"), ClockId = Shader.PropertyToID("_Clock"),
                        RangeId = Shader.PropertyToID("_Range"), ThinId = Shader.PropertyToID("_Thin"),
                        StreamFadeId = Shader.PropertyToID("_StreamFade"), StreamFadeEndId = Shader.PropertyToID("_StreamFadeEnd"),
                        FarPosedId = Shader.PropertyToID("_FarPosed"), FarVisibleId = Shader.PropertyToID("_FarVisible"),
                        GroupBaseId = Shader.PropertyToID("_FarGroupBase"), ColorId = Shader.PropertyToID("_Color"),
                        DeepColorId = Shader.PropertyToID("_DeepColor"), RimId = Shader.PropertyToID("_Rim"),
                        NoiseScaleId = Shader.PropertyToID("_NoiseScale");

    /// <summary>Drawing and generating (the streamer scans and generates far sectors only while this is on).</summary>
    public bool On => isActiveAndEnabled && distance > 0f && !_broken;

    /// <summary>A sector's records changed, or it came into or left the far set (fresh: just generated).</summary>
    internal void Changed(long key, bool fresh)
    {
        _dirty.TryGetValue(key, out bool was);
        _dirty[key] = was | fresh;
    }

    /// <summary>Everything changed (a save was loaded): forget every sector, restart the clock's epoch.</summary>
    internal void Clear()
    {
        if (!_ready) return;
        foreach (Block b in _blocks.Values) FreePages(b);
        _blocks.Clear();
        _dirty.Clear();
        _epoch = Vessel.Clock;
        _epochFrame = Vessel.FrameAngle;
        UploadTouched();
    }

    void OnEnable() => s_active = this;
    void OnDisable() { if (s_active == this) s_active = null; Release(); }
    void OnDestroy() { if (s_active == this) s_active = null; Release(); }

    void Release()
    {
        _static?.Release(); _dyn?.Release(); _posed?.Release(); _visible?.Release(); _args?.Release();
        _static = _dyn = _posed = _visible = _args = null;
        if (_dynamic.IsCreated) _dynamic.Dispose();
        if (_lookReach.IsCreated) _lookReach.Dispose();
        if (_mirror.IsCreated) _mirror.Dispose();
        if (_touched.IsCreated) _touched.Dispose();
        if (_looks != null)
            foreach (Look l in _looks)
            {
                if (l == null) continue;
                Destroy(l.material);
                if (l.ownsMeshes)
                {
                    Destroy(l.near);
                    if (l.far != l.near) Destroy(l.far);
                }
            }
        _looks = null;
        _blocks.Clear();
        _free.Clear();
        _pages = 0;
        _ready = _initStarted = false; // re-dirtied from the streamer's far set when back on
        _buildIndex = 0;
        _cellShader = null;
    }

    /// <summary>Incrementally builds far-field stand-in meshes within budgetMs; true once ready.</summary>
    public static bool StepWarmup(float budgetMs)
    {
        FarField ff = s_active ? s_active : FindAnyObjectByType<FarField>();
        if (!ff || !ff.On || ff._ready) return true;
        return ff.InitStep(budgetMs);
    }

    bool Init() => InitStep(float.PositiveInfinity);

    bool InitStep(float budgetMs)
    {
        if (!_initStarted)
        {
            _streamer = WorldStreamer.Instance;
            if (!_streamer || !_streamer.Ready) return false;
            if (!shader) shader = Shader.Find("Custom/FarField");
            if (!cull && ViralBuildAssets.Instance) cull = ViralBuildAssets.Instance.farField;
            if (!shader || !cull || !SystemInfo.supportsComputeShaders)
            {
                Debug.LogWarning("FarField: no shader / compute shader (or no compute support); the far field is off.", this);
                _broken = true; // the streamer stops generating for it
                return false;
            }
            _kernel = cull.FindKernel("Cull");
            _looks = new Look[_streamer.FarPrefabs.Count];
            _buildIndex = 0;
            _cellShader = Shader.Find("Custom/FarFieldCell");
            _initStarted = true;
        }

        IReadOnlyList<GameObject> prefabs = _streamer.FarPrefabs;
        _warmupClock.Restart();
        while (_buildIndex < _looks.Length)
        {
            _looks[_buildIndex] = BuildOneLook(prefabs[_buildIndex], _cellShader);
            _buildIndex++;
            if (_buildIndex < _looks.Length && _warmupClock.Elapsed.TotalMilliseconds >= budgetMs)
                return false;
        }

        if (_lookReach.IsCreated) _lookReach.Dispose();
        _lookReach = new NativeArray<float>(_looks.Length, Allocator.Persistent);
        for (int i = 0; i < _looks.Length; i++) _lookReach[i] = _looks[i]?.reach ?? 0f;
        _posedCapacity = 0;

        _epoch = Vessel.Clock;
        _epochFrame = Vessel.FrameAngle;
        _dynamic = new NativeArray<FarInstance>(256, Allocator.Persistent);
        _touched = new NativeList<int>(256, Allocator.Persistent);
        _dyn = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _dynamic.Length, Stride);
        Grow(64);
        foreach (long key in _streamer.FarSectors) Changed(key, false);
        _ready = true;
        return true;
    }

    void LateUpdate()
    {
        if (!On || (!_ready || _static == null) && !Init()) return;
        using var _ = UpdateMarker.Auto();
        Rebuild();
        FillDynamic();
        Draw();
    }

    // ---------------- far records ----------------

    // Sectors that left the far set (loaded, out of range) are freed at once (cheap, and a loaded sector's records
    // must not draw twice); sectors to (re)write go within RebuildBudgetMs a frame, at least one, the rest next frame.
    void Rebuild()
    {
        if (_dirty.Count == 0) return;
        _rebuildClock.Restart();
        _dirtyKeys.Clear();
        _dirtyKeys.AddRange(_dirty.Keys); // no garbage (the key collection is an ICollection: one CopyTo)
        bool spent = false;
        foreach (long key in _dirtyKeys)
        {
            List<WorldStreamer.EntityRecord> records = _streamer.IsFar(key) ? _streamer.RecordsOf(key) : null;
            bool write = records != null && records.Count > 0;
            if (write && spent) continue; // waits, still dirty (its old pages still drawn)
            bool fresh = _dirty[key];
            _dirty.Remove(key);
            float born = fresh ? Now : LongAgo;
            if (_blocks.TryGetValue(key, out Block block))
            {
                if (!fresh) born = block.born; // re-written (swept into...): keep its fade-in
                FreePages(block);
                _blocks.Remove(key);
                _blockPool.Push(block);
            }
            if (!write) continue;

            block = _blockPool.Count > 0 ? _blockPool.Pop() : new Block();
            block.born = born;
            int n = 0;
            foreach (WorldStreamer.EntityRecord r in records)
            {
                if (!Make(r, born, out FarInstance f)) continue;
                if (n % Page == 0) block.pages.Add(Allocate());
                _mirror[block.pages[n / Page] * Page + n % Page] = f;
                n++;
            }
            if (n == 0) _blockPool.Push(block);
            else _blocks[key] = block;
            spent = _rebuildClock.Elapsed.TotalMilliseconds >= RebuildBudgetMs;
        }
        UploadTouched();
    }

    float Now => (float)(Vessel.Clock - _epoch);

    bool Make(WorldStreamer.EntityRecord r, float born, out FarInstance f)
    {
        f = default;
        int look = _streamer.FarLookOf(r);
        if (look < 0 || look >= _looks.Length || _looks[look] == null) return false;
        Vector3 s = r.scale;
        Quaternion q = r.rotation;
        f.position = new Vector4(r.position.x, r.position.y, r.position.z, _streamer.DriftRate(r.position));
        f.rotation = new Vector4(q.x, q.y, q.z, q.w);
        f.scale = new Vector4(s.x, s.y, s.z, _looks[look].reach * MaxAbs(s));
        f.time = new Vector4((float)(r.time - _epoch), (float)(r.frame - _epochFrame), born, look);
        return true;
    }

    static float MaxAbs(Vector3 s) => Mathf.Max(Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.y)), Mathf.Abs(s.z));

    int Allocate()
    {
        if (_free.Count == 0) Grow(_pages * 2);
        int page = _free.Pop();
        _touched.Add(page);
        return page;
    }

    void FreePages(Block block)
    {
        foreach (int page in block.pages)
        {
            for (int i = page * Page, end = i + Page; i < end; i++)
            {
                FarInstance f = _mirror[i];
                f.time.w = -1f;
                _mirror[i] = f;
            }
            _free.Push(page);
            _touched.Add(page);
        }
        block.pages.Clear();
    }

    // Page capacity doubled: a new buffer holding everything (a rare hitch of one upload).
    void Grow(int pages)
    {
        int old = _pages;
        pages = Mathf.Max(pages, 64);
        var mirror = new NativeArray<FarInstance>(pages * Page, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
        if (_mirror.IsCreated)
        {
            NativeArray<FarInstance>.Copy(_mirror, mirror, _mirror.Length);
            _mirror.Dispose();
        }
        var empty = new FarInstance { time = new Vector4(0f, 0f, 0f, -1f) };
        for (int i = old * Page; i < mirror.Length; i++) mirror[i] = empty;
        _mirror = mirror;
        for (int p = pages - 1; p >= old; p--) _free.Push(p);
        _pages = pages;
        _static?.Release();
        _static = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _mirror.Length, Stride);
        _static.SetData(_mirror);
        _touched.Clear();
        ResizeOutputs();
    }

    // The changed pages, merged into runs.
    void UploadTouched()
    {
        if (!_touched.IsCreated || _touched.Length == 0 || _static == null) return;
        _touched.Sort();
        int count = _touched.Length, start = _touched[0], end = start;
        for (int i = 1; i <= count; i++)
        {
            if (i < count && _touched[i] <= end + 1) { end = Mathf.Max(end, _touched[i]); continue; }
            _static.SetData(_mirror, start * Page, start * Page, (end - start + 1) * Page);
            if (i < count) start = end = _touched[i];
        }
        _touched.Clear();
    }

    // ---------------- the crossover band ----------------

    // One slot per live object (look -1 outside the band), posed by one Burst job over WorldStreamer.LiveTransforms (on
    // the main thread it was ~0.7 ms of transform reads), then loaded records waiting to spawn.
    void FillDynamic()
    {
        _streamer.FadeBand(out Vector3 centre, out float fadeStart);
        TransformAccessArray transforms = WorldStreamer.LiveTransforms;
        int live = transforms.isCreated ? transforms.length : 0;
        _streamer.PendingRecords(_pending);
        Reserve(live + _pending.Count);
        _dynCount = live;
        if (live > 0)
            new PoseJob
            {
                looks = WorldStreamer.LiveLooks.AsArray(), reach = _lookReach, output = _dynamic, centre = centre,
                start2 = fadeStart * fadeStart, now = Now, frame = (float)(Vessel.FrameAngle - _epochFrame),
            }.ScheduleReadOnly(transforms, 64).Complete();
        foreach (WorldStreamer.EntityRecord r in _pending)
            if (Make(r, LongAgo, out FarInstance f)) _dynamic[_dynCount++] = f;
        _pending.Clear();
        if (_dynCount > 0) _dyn.SetData(_dynamic, 0, 0, _dynCount);
    }

    [BurstCompile]
    struct PoseJob : IJobParallelForTransform
    {
        [ReadOnly] public NativeArray<int> looks;
        [ReadOnly] public NativeArray<float> reach;
        [WriteOnly] public NativeArray<FarInstance> output;
        public Vector3 centre;
        public float start2, now, frame;

        public void Execute(int i, TransformAccess t)
        {
            var f = new FarInstance { time = new Vector4(0f, 0f, 0f, -1f) };
            int look = looks[i];
            if (t.isValid && look >= 0 && look < reach.Length && reach[look] > 0f)
            {
                Vector3 p = t.position;
                if ((p - centre).sqrMagnitude >= start2)
                {
                    Quaternion q = t.rotation;
                    Vector3 s = t.localScale;
                    f.position = new Vector4(p.x, p.y, p.z, 0f);
                    f.rotation = new Vector4(q.x, q.y, q.z, q.w);
                    f.scale = new Vector4(s.x, s.y, s.z, reach[look] * MaxAbs(s));
                    f.time = new Vector4(now, frame, LongAgo, look);
                }
            }
            output[i] = f;
        }
    }

    // Room for n dynamic slots (doubling; the GPU buffer and the outputs follow).
    /// <summary>Whether this far field can draw a stand-in for far look 'look' (built, with a mesh). The streamer only
    /// hides a live object's renderers past its render distance when it can: else it vanished.</summary>
    internal bool CanStandIn(int look) => _ready && _lookReach.IsCreated && look >= 0 && look < _lookReach.Length && _lookReach[look] > 0f;

    void Reserve(int n)
    {
        if (n <= _dynamic.Length) return;
        int size = _dynamic.Length;
        while (size < n) size *= 2;
        _dynamic.Dispose();
        _dynamic = new NativeArray<FarInstance>(size, Allocator.Persistent);
        _dyn.Release();
        _dyn = new GraphicsBuffer(GraphicsBuffer.Target.Structured, size, Stride);
        ResizeOutputs();
    }

    // Posed = every static slot then every dynamic slot; each group (look g / 2, near even / far odd) can list them all.
    void ResizeOutputs()
    {
        if (_looks == null || !_dynamic.IsCreated || !_mirror.IsCreated) return;
        int capacity = _mirror.Length + _dynamic.Length;
        if (capacity == _posedCapacity && _posed != null) return;
        _posedCapacity = capacity;
        int groups = Mathf.Max(1, _looks.Length * 2);
        _posed?.Release();
        _visible?.Release();
        _args?.Release();
        _posed = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, PosedStride);
        _visible = new GraphicsBuffer(GraphicsBuffer.Target.Structured, groups * capacity, sizeof(uint));
        _args = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, groups * 5, sizeof(uint));
        _argsData = new uint[groups * 5];
        for (int l = 0; l < _looks.Length; l++)
        {
            Look look = _looks[l];
            if (look == null) continue;
            for (int k = 0; k < 2; k++)
            {
                Mesh mesh = k == 0 ? look.near : look.far;
                int g = (l * 2 + k) * 5;
                _argsData[g] = mesh.GetIndexCount(0);
                _argsData[g + 2] = mesh.GetIndexStart(0);
                _argsData[g + 3] = (uint)mesh.GetBaseVertex(0);
            }
            look.material.SetBuffer(FarPosedId, _posed);
            look.material.SetBuffer(FarVisibleId, _visible);
            look.nearProps.SetInteger(GroupBaseId, l * 2 * capacity);
            look.farProps.SetInteger(GroupBaseId, (l * 2 + 1) * capacity);
        }
    }

    // ---------------- cull + draw ----------------

    /// <summary>The camera's frustum planes as float4s for a cull kernel; returns its pixels per metre at 1 m.</summary>
    internal static float CullView(Camera camera, Plane[] planes, Vector4[] into)
    {
        GeometryUtility.CalculateFrustumPlanes(camera, planes);
        for (int i = 0; i < 6; i++) into[i] = new Vector4(planes[i].normal.x, planes[i].normal.y, planes[i].normal.z, planes[i].distance);
        return camera.pixelHeight / (2f * Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad));
    }

    void Draw()
    {
        if (!_camera || !_camera.isActiveAndEnabled) _camera = Camera.main;
        if (!_camera || _camera.orthographic) return;
        if (_player != VirusMovement.Local)
        {
            _nextFind = Time.unscaledTime + 1f;
            _player = VirusMovement.Local;
        }
        if (_player && _player.IsFocusMode) return; // focus mode's sweep is about the planet under you
        if (!cull.IsSupported(_kernel)) return;      // failed to compile (the import logs why)

        _args.SetData(_argsData);
        float pixelScale = CullView(_camera, _planes, _planeVectors);
        Vector3 cam = _camera.transform.position;
        Vessel vessel = Vessel.Active;
        Vector4 fade = Shader.GetGlobalVector(StreamFadeId);
        if (fade.w <= 0f) fade.w = 1000f; // no fade band: the stand-in takes over right at the edge

        cull.SetVectorArray(PlanesId, _planeVectors);
        cull.SetVector(CameraPosId, new Vector4(cam.x, cam.y, cam.z, pixelScale));
        cull.SetVector(VesselCId, vessel ? (Vector4)vessel.LoopCentre + new Vector4(0f, 0f, 0f, 1f) : Vector4.zero);
        cull.SetVector(VesselAId, vessel ? (Vector4)vessel.Axis : Vector4.zero);
        cull.SetVector(ClockId, new Vector4(Now, (float)(Vessel.FrameAngle - _epochFrame), BornFade, 0f));
        cull.SetVector(RangeId, new Vector4(distance, Mathf.Min(EdgeFade, distance), MinPixels, LodPixels));
        cull.SetVector(ThinId, new Vector4(ThinStart, 1f / Mathf.Max(distance - ThinStart, 1f), ThinKeep, 0.08f));
        cull.SetVector(StreamFadeId, fade);
        cull.SetFloat(StreamFadeEndId, Shader.GetGlobalFloat(StreamFadeEndId));
        cull.SetInt(GroupCapacityId, _posedCapacity);
        cull.SetBuffer(_kernel, PosedId, _posed);
        cull.SetBuffer(_kernel, VisibleId, _visible);
        cull.SetBuffer(_kernel, ArgsId, _args);
        Dispatch(_static, _mirror.Length, 0);
        if (_dynCount > 0) Dispatch(_dyn, _dynCount, _mirror.Length);

        var bounds = new Bounds(cam, Vector3.one * (distance * 2f + 200f));
        for (int l = 0; l < _looks.Length; l++)
        {
            Look look = _looks[l];
            if (look == null) continue;
            Graphics.DrawMeshInstancedIndirect(look.near, 0, look.material, bounds, _args, l * 2 * 5 * sizeof(uint),
                                               look.nearProps, ShadowCastingMode.Off, false, 0, _camera);
            Graphics.DrawMeshInstancedIndirect(look.far, 0, look.material, bounds, _args, (l * 2 + 1) * 5 * sizeof(uint),
                                               look.farProps, ShadowCastingMode.Off, false, 0, _camera);
        }
    }

    void Dispatch(GraphicsBuffer source, int count, int offset)
    {
        cull.SetBuffer(_kernel, SourceId, source);
        cull.SetInt(SourceCountId, count);
        cull.SetInt(PosedOffsetId, offset);
        cull.Dispatch(_kernel, (count + 63) / 64, 1, 1);
    }

    // ---------------- looks ----------------

    // A look per far prefab. Cell-family prefabs (material has _NoiseScale: red cells; white cells via
    // WhiteBloodCells.Look) draw with Custom/FarFieldCell on a copy of that material, so the crossover matches; the
    // rest Custom/FarField in colours from the prefab (Colours).
    Look BuildOneLook(GameObject prefab, Shader cellShader)
    {
        if (!prefab) return null;
        var look = new Look();
        if (prefab.TryGetComponent(out ResourceChunk chunk))
        {
            // Its own shape (ChunkMesh's far LOD, unit radius like the live chunk), so a protein coil reads as beads
            // from any distance: a lumpy ball for every chunk was a plain orange disc until it streamed in.
            Mesh shape = ChunkMesh.Get(chunk.shape, false);
            look.near = look.far = shape ? shape : Lumpy(Hash(prefab.name));
            look.ownsMeshes = !shape;
            look.reach = shape ? Mathf.Max(1.15f, shape.bounds.extents.magnitude) : 1.15f;
        }
        // 1280 / 320 tris: at 320 / 80 the stand-in read blobby at the crossover, where it's still ~40 px across.
        else if (look.near = CachedShrinkWrap(prefab, 3, out look.reach))
        {
            look.far = CachedShrinkWrap(prefab, 2, out _);
            look.ownsMeshes = false;
        }
        else
        {
            float radius = WorldStreamer.PrefabRadius(prefab);
            look.near = look.far = Lumpy(0, radius);
            look.ownsMeshes = true;
            look.reach = 1.15f * radius;
        }

        Material cell = cellShader && cellShader.isSupported ? CellMaterial(prefab) : null;
        look.material = new Material(cell ? cellShader : shader)
            { name = "Far " + prefab.name, hideFlags = HideFlags.DontSave, enableInstancing = true };
        if (cell) look.material.CopyPropertiesFromMaterial(cell); // lumps, mottle, bands, rim
        else
        {
            Colours(prefab, out Color color, out Color shade, out float rim);
            look.material.SetColor(ColorId, color);
            look.material.SetColor(DeepColorId, shade);
            look.material.SetFloat(RimId, rim);
        }
        return look;
    }

    static Mesh CachedShrinkWrap(GameObject prefab, int detail, out float reach)
    {
        if (s_wrapCache.TryGetValue((prefab, detail), out var cached) && cached.mesh)
        {
            reach = cached.reach;
            return cached.mesh;
        }
        Mesh m = ShrinkWrap(prefab, detail, out reach);
        if (m) s_wrapCache[(prefab, detail)] = (m, reach);
        return m;
    }

    // White cells' renderers are hidden (WhiteBloodCells draws them): their shared material.
    static Material CellMaterial(GameObject prefab)
    {
        Material m = prefab.GetComponent<WhiteBloodCell>() ? WhiteBloodCells.Look : MaterialOf(prefab);
        return m && m.HasProperty(NoiseScaleId) ? m : null;
    }

    static void Colours(GameObject prefab, out Color color, out Color shade, out float rim)
    {
        rim = 0.35f;
        if (prefab.TryGetComponent(out ResourceChunk chunk))
        {
            color = chunk.substance.color;
            shade = color * 0.45f;
            rim = 0.6f;
        }
        else if (prefab.GetComponent<WhiteBloodCell>())
        {
            color = new Color(0.93f, 0.9f, 1f);
            shade = new Color(0.55f, 0.5f, 0.72f);
        }
        else
        {
            Material m = MaterialOf(prefab);
            color = m && m.HasProperty(ColorId) ? m.GetColor(ColorId) : m && m.HasProperty("_BaseColor") ? m.GetColor("_BaseColor") : Color.grey;
            Color deep = m && m.HasProperty(DeepColorId) ? m.GetColor(DeepColorId) : color * 0.3f;
            shade = Color.Lerp(color * 0.3f, deep, 0.35f);
        }
        color.a = shade.a = 1f;
    }

    static Material MaterialOf(GameObject prefab)
    {
        Renderer r = prefab.GetComponentInChildren<Renderer>(true);
        return r ? r.sharedMaterial : null;
    }

    static int Hash(string s)
    {
        int h = 17;
        foreach (char c in s) h = unchecked(h * 31 + c);
        return h;
    }

    // A ball with a few soft lumps (resource chunks at radius 1, and anything without a readable mesh).
    static Mesh Lumpy(int seed, float radius = 1f)
    {
        ChunkMesh.Icosphere(1, out List<Vector3> dirs, out List<int> tris);
        float a = (seed & 1023) * 0.37f, b = ((seed >> 10) & 1023) * 0.23f;
        var v = new Vector3[dirs.Count];
        for (int i = 0; i < v.Length; i++)
        {
            Vector3 d = dirs[i];
            float lump = 0.07f * Mathf.Sin(d.x * 3.1f + a) * Mathf.Sin(d.y * 2.7f + b) + 0.05f * Mathf.Sin(d.z * 4.3f + a + b);
            v[i] = d * (radius * (1f + lump));
        }
        return Build("Far lumpy", v, tris);
    }

    // The prefab's meshes (root space) seen from its origin: an icosphere whose every vertex is pushed out to the
    // farthest surface along its direction (the star-shaped hull; a red cell's dimples stay). Null without a readable mesh.
    internal static Mesh ShrinkWrap(GameObject prefab, int detail, out float reach)
    {
        reach = 0f;
        var pts = new List<Vector3>();
        var idx = new List<int>();
        Matrix4x4 toRoot = prefab.transform.worldToLocalMatrix;
        foreach (MeshFilter f in prefab.GetComponentsInChildren<MeshFilter>(true))
        {
            Mesh m = f.sharedMesh;
            if (!m || !m.isReadable) continue;
            Matrix4x4 mat = toRoot * f.transform.localToWorldMatrix;
            int start = pts.Count;
            foreach (Vector3 v in m.vertices) pts.Add(mat.MultiplyPoint3x4(v));
            for (int s = 0; s < m.subMeshCount; s++)
                if (m.GetTopology(s) == MeshTopology.Triangles)
                    foreach (int i in m.GetTriangles(s)) idx.Add(start + i);
        }
        if (idx.Count == 0) return null;

        ChunkMesh.Icosphere(detail, out List<Vector3> dirs, out List<int> tris);
        var dist = new float[dirs.Count];
        float sum = 0f;
        int hits = 0;
        for (int d = 0; d < dirs.Count; d++)
        {
            for (int t = 0; t < idx.Count; t += 3) dist[d] = Mathf.Max(dist[d], Ray(dirs[d], pts[idx[t]], pts[idx[t + 1]], pts[idx[t + 2]]));
            if (dist[d] > 0f) { sum += dist[d]; hits++; }
        }
        if (hits == 0) return null;
        var verts = new Vector3[dirs.Count];
        for (int d = 0; d < dirs.Count; d++)
        {
            verts[d] = dirs[d] * (dist[d] > 0f ? dist[d] : sum / hits); // a missed ray (origin off the solid): the mean
            reach = Mathf.Max(reach, verts[d].magnitude);
        }
        return Build("Far " + prefab.name, verts, tris);
    }

    // Distance along a ray from the origin to a triangle (either side), 0 on a miss.
    static float Ray(Vector3 dir, Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 e1 = b - a, e2 = c - a, p = Vector3.Cross(dir, e2);
        float det = Vector3.Dot(e1, p);
        if (Mathf.Abs(det) < 1e-12f) return 0f;
        float inv = 1f / det;
        Vector3 s = -a;
        float u = Vector3.Dot(s, p) * inv;
        if (u < 0f || u > 1f) return 0f;
        Vector3 q = Vector3.Cross(s, e1);
        float v = Vector3.Dot(dir, q) * inv;
        if (v < 0f || u + v > 1f) return 0f;
        return Mathf.Max(0f, Vector3.Dot(e2, q) * inv);
    }

    static Mesh Build(string name, Vector3[] verts, List<int> tris)
    {
        var mesh = new Mesh { name = name, hideFlags = HideFlags.DontSave, vertices = verts };
        mesh.SetTriangles(tris, 0);
        mesh.RecalculateNormals();
        mesh.UploadMeshData(true);
        return mesh;
    }
}
