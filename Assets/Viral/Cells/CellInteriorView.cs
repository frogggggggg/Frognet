using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Draws the insides of the cells in focus (VirusMovement calls <see cref="Show"/> each frame): nucleus, organelles,
/// energy rings / honey streams off working ones, and the stores as motes (CellInteriorView.Motes.cs). Data from
/// CellInterior; motion is the shaders' (CellInterior.hlsl); the CPU only lays things out from the cell's seed and
/// sends motes on trips. Frame per cell: a unit ball stretched over the mesh bounds, z = its thin side; nucleus in the
/// middle, organelles on a golden-angle spiral (adding one never moves the rest), each snapped to a home deep enough
/// in the mesh. Cost: four instanced draws for every shown cell together (256 mote quads per cell, honey streams,
/// bodies, 3 ring quads per working organelle); ~a hundred small structs a frame per cell, 20 KB of motes when changed.
/// </summary>
[DefaultExecutionOrder(100)] // after VirusMovement shows this frame's cells
public partial class CellInteriorView : MonoBehaviour
{
    // Layout, in shares of the cell's radius.
    const float Inset = 0.8f, ThinInset = 0.55f; // how far into the bounds things go, across / through the thin side
    const float NucleusSize = 0.24f, WaveReach = 0.3f;
    const float AppearTime = 0.9f; // seconds the insides take to grow out
    public static readonly Color NucleusColor = new Color(0.62f, 0.64f, 1f);

    /// <summary>The cell whose nucleus is pointed at / open (NucleusView): it lights up.</summary>
    [field: SerializeField, HideInInspector] public CellInterior Hovered { get; set; } // serialized: kept by a script reload
    [field: SerializeField, HideInInspector] public CellInterior Opened { get; set; }

    const int MaxCells = 4, MaxBodies = 64, MaxWaves = 64, RingsPerWave = 3;
    const int FrameStride = 64, BodyStride = 64, WaveStride = 80;

    struct Frame { public Vector4 centre, axisX, axisY, axisZ; }
    struct Body { public Vector4 position, color, info, axis; }
    struct Wave { public Vector4 from, to, color, info, shape; } // to: honey stream's pool point, w 1 = drawn (span in info.xy)
    struct Placed { public OrganelleType type; public float activity; public Vector4 at; public int group; }

    sealed class Shown
    {
        public CellInterior cell;
        public MeshFilter mesh;
        public int frame, slot;
        public float appear, highlight, unit;
        public Vector3 centre;
        public readonly Motes motes = new Motes();
    }

    static CellInteriorView s_instance;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => s_instance = null;

    static readonly int FramesId = Shader.PropertyToID("_CellFrames"), BodiesId = Shader.PropertyToID("_CellBodies"),
                        WavesId = Shader.PropertyToID("_CellWaves"), MotesId = Shader.PropertyToID("_CellMotes"),
                        HoneyId = Shader.PropertyToID("_CellHoney"), ModeId = Shader.PropertyToID("_MoteMode"),
                        WaveCountId = Shader.PropertyToID("_CellWaveCount"), NucleusSizeId = Shader.PropertyToID("_NucleusSize");

    readonly List<Shown> _shown = new List<Shown>();
    readonly bool[] _slotUsed = new bool[MaxCells];
    readonly Frame[] _frames = new Frame[MaxCells];
    readonly Body[] _bodies = new Body[MaxBodies];
    readonly Placed[] _placed = new Placed[MaxBodies];
    readonly Wave[] _waves = new Wave[MaxWaves];
    int _bodyCount, _waveCount;
    GraphicsBuffer _frameBuffer, _bodyBuffer, _waveBuffer, _moteBuffer, _honeyBuffer;
    readonly MaterialPropertyBlock[] _props = new MaterialPropertyBlock[3]; // per draw mode: motes, rings, streams
    Material _bodyMat, _moteMat, _waveMat;

    public static CellInteriorView Instance
    {
        get
        {
            if (!s_instance) s_instance = FindAnyObjectByType<CellInteriorView>();
            if (!s_instance) s_instance = new GameObject("Cell Interior View").AddComponent<CellInteriorView>();
            return s_instance;
        }
    }

    /// <summary>Draw this cell's insides this frame (call every frame it should show).</summary>
    public static void Show(CellInterior cell)
    {
        if (!cell) return;
        CellInteriorView v = Instance;
        cell.MarkShown();
        foreach (Shown s in v._shown)
            if (s.cell == cell) { s.frame = Time.frameCount; return; }
        int slot = System.Array.IndexOf(v._slotUsed, false);
        if (slot < 0) return;
        v._slotUsed[slot] = true;
        v._shown.Add(new Shown { cell = cell, frame = Time.frameCount, slot = slot, mesh = cell.GetComponentInChildren<MeshFilter>() });
    }

    /// <summary>The shown cell whose nucleus is under a screen point: within its size on screen, or 'minPixels'.</summary>
    public CellInterior NucleusAt(Camera cam, Vector2 pointer, float minPixels)
    {
        if (!cam) return null;
        CellInterior best = null;
        float bestD = float.MaxValue;
        foreach (Shown s in _shown)
        {
            if (!s.cell || !s.cell.HasNucleus || s.appear < 0.5f) continue;
            Vector3 c = cam.WorldToScreenPoint(s.centre);
            if (c.z <= 0f) continue;
            float reach = Mathf.Max(minPixels, Vector2.Distance(c, cam.WorldToScreenPoint(s.centre + cam.transform.right * (s.unit * NucleusSize))));
            float d = Vector2.Distance(c, pointer);
            if (d <= reach && d < bestD) { bestD = d; best = s.cell; }
        }
        return best;
    }

    /// <summary>Where a shown cell's nucleus is (world) and its radius; false if it isn't shown.</summary>
    public bool Nucleus(CellInterior cell, out Vector3 centre, out float radius)
    {
        foreach (Shown s in _shown)
            if (s.cell == cell) { centre = s.centre; radius = s.unit * NucleusSize; return true; }
        centre = default;
        radius = 0f;
        return false;
    }

    void LateUpdate()
    {
        for (int i = _shown.Count - 1; i >= 0; i--)
        {
            Shown s = _shown[i];
            if (s.cell && s.frame >= Time.frameCount - 1) continue;
            _slotUsed[s.slot] = false;
            if (_moteBuffer != null && _moteBuffer.IsValid()) _moteBuffer.SetData(s_noMotes, 0, s.slot * MotesPerCell, MotesPerCell);
            _shown.RemoveAt(i);
        }
        if (_shown.Count == 0 || !Ready()) return;

        _bodyCount = _waveCount = 0;
        float dt = Time.deltaTime, k = 1f - Mathf.Exp(-dt / 0.15f);
        var bounds = new Bounds();
        bool any = false;
        foreach (Shown s in _shown)
        {
            s.appear = Mathf.Min(1f, s.appear + dt / AppearTime);
            s.highlight += ((Opened == s.cell ? 1f : Hovered == s.cell ? 0.7f : 0f) - s.highlight) * k;
            if (!s.mesh || !s.mesh.sharedMesh) continue;
            Matrix4x4 toFrame = FrameOf(s, out Matrix4x4 meshToFrame);
            Homes(s, meshToFrame);
            Lay(s, toFrame);
            var b = new Bounds(s.centre, Vector3.one * s.unit * 3f);
            if (!any) bounds = b; else bounds.Encapsulate(b);
            any = true;
        }
        if (any) Draw(bounds);
    }

    // The cell's frame from its mesh bounds. Returns cell-local directions -> frame; 'meshToFrame' the mesh's points.
    Matrix4x4 FrameOf(Shown s, out Matrix4x4 meshToFrame)
    {
        Transform t = s.mesh.transform;
        Bounds b = s.mesh.sharedMesh.bounds;
        Vector3 e = b.extents;
        int thin = e.x <= e.y && e.x <= e.z ? 0 : e.y <= e.z ? 1 : 2, a1 = (thin + 1) % 3, a2 = (thin + 2) % 3;
        if (e[a2] > e[a1]) (a1, a2) = (a2, a1);
        // Mesh-local -> per-axis over the frame's extents.
        Matrix4x4 pick = Matrix4x4.zero;
        pick[0, a1] = 1f / Mathf.Max(e[a1] * Inset, 1e-5f);
        pick[1, a2] = 1f / Mathf.Max(e[a2] * Inset, 1e-5f);
        pick[2, thin] = 1f / Mathf.Max(e[thin] * ThinInset, 1e-5f);
        pick[3, 3] = 1f;
        Vector3 ax = t.TransformVector(Axis(a1) * (e[a1] * Inset)), ay = t.TransformVector(Axis(a2) * (e[a2] * Inset)),
                az = t.TransformVector(Axis(thin) * (e[thin] * ThinInset));
        s.centre = t.TransformPoint(b.center);
        s.unit = ax.magnitude;
        _frames[s.slot] = new Frame
        {
            centre = Pack(s.centre, s.appear), axisX = Pack(ax, s.unit), axisY = Pack(ay, s.highlight),
            axisZ = Pack(az, HoneyCount(s)), // w: honey motes (+0.25: nucleus; Draw keeps it current)
        };
        meshToFrame = pick * Matrix4x4.Translate(-b.center);
        return pick * (t.worldToLocalMatrix * s.cell.transform.localToWorldMatrix);
    }

    static Vector3 Axis(int i) => i == 0 ? Vector3.right : i == 1 ? Vector3.up : Vector3.forward;
    static Vector4 Pack(Vector3 p, float w) => new Vector4(p.x, p.y, p.z, w);

    // One cell's bodies, rings and motes, from its data.
    void Lay(Shown s, Matrix4x4 toFrame)
    {
        CellInterior cell = s.cell;
        uint seed = (uint)cell.Seed;
        if (cell.HasNucleus)
            AddBody(new Body
            {
                position = new Vector4(0f, 0f, 0f, NucleusSize), color = Pack((Vector4)NucleusColor, 0f),
                info = new Vector4(0f, Rand(seed, 1u), s.slot, 1f), axis = new Vector4(1f, 0f, 0f, 0f),
            });

        float turn = Rand(seed, 2u) * Mathf.PI * 2f;
        int j = 0, firstWave = _waveCount;
        for (int g = 0; g < cell.organelles.Count; g++)
        {
            CellInterior.Organelles group = cell.organelles[g];
            OrganelleType type = group.type;
            if (!type) continue;
            for (int n = 0; n < group.count && j < MaxBodies - 1; n++, j++)
            {
                uint h = (uint)j * 16u + 100u;
                float angle = turn + j * 2.39996f + (Rand(seed, h) - 0.5f) * 0.5f, r = 0.5f + 0.2f * Rand(seed, h + 1u);
                Vector3 pos = s.motes.Snap(new Vector3(Mathf.Cos(angle) * r, Mathf.Sin(angle) * r, (Rand(seed, h + 2u) - 0.5f) * 0.5f), type.size * 1.2f);
                float lean = angle + Mathf.PI * 0.5f + (Rand(seed, h + 3u) - 0.5f), bodySeed = Rand(seed, h + 4u);
                bool mito = type.shape == OrganelleType.Shape.Mitochondrion;
                AddBody(new Body
                {
                    position = Pack(pos, type.size), color = Pack((Vector4)type.color, group.activity),
                    info = new Vector4(1f + (float)type.shape, bodySeed, s.slot, mito ? 2.1f : 1f),
                    axis = new Vector4(Mathf.Cos(lean), Mathf.Sin(lean), 0f, mito ? (Rand(seed, h + 5u) - 0.5f) * 0.5f : 0f),
                });
                _placed[j] = new Placed { type = type, activity = group.activity, at = Pack(pos, bodySeed), group = g };
                // Rings of what it makes (and, for honey with a nucleus, its stream into the pool).
                if (type.outputs.Length == 0 || _waveCount >= MaxWaves) continue;
                Substance sub = SubstanceCatalog.Find(type.outputs[0].substance);
                _waves[_waveCount++] = new Wave
                {
                    from = Pack(pos, bodySeed), to = Pack(PoolPoint(pos), sub.look == SubstanceLook.Honey && cell.HasNucleus ? 1f : 0f),
                    color = Pack((Vector4)sub.color, group.activity), info = new Vector4(0f, 0f, s.slot, Rand(seed, h + 14u)),
                    shape = new Vector4(0f, 0.55f, WaveReach, 0f),
                };
            }
        }
        UpdateMotes(s, j, toFrame);
        StreamSpans(s, firstWave);
    }

    // 0..1 from the cell's seed and an index (the same hash on every run: the layout never shuffles).
    static float Rand(uint seed, uint i)
    {
        uint v = seed ^ (i * 0x9e3779b9u);
        v = (v ^ (v >> 16)) * 0x7feb352du;
        v = (v ^ (v >> 15)) * 0x846ca68bu;
        return ((v ^ (v >> 16)) & 0xffffff) / 16777216f;
    }

    void AddBody(Body b) { if (_bodyCount < MaxBodies) _bodies[_bodyCount++] = b; }

    // Materials and buffers, made on first use (buffers again after OnDisable: a script reload drops them).
    bool Ready()
    {
        if (!_bodyMat || !_moteMat || !_waveMat)
        {
            Shader bodyShader = Shader.Find("Custom/CellInterior"), moteShader = Shader.Find("Custom/CellInteriorMotes");
            if (!bodyShader || !moteShader) return false;
            _bodyMat = new Material(bodyShader) { name = "Cell Interior", hideFlags = HideFlags.DontSave };
            // Motes under the bodies (swallowed into them), rings over them (both over the focus sweep at Overlay).
            _moteMat = new Material(moteShader) { name = "Cell Motes", hideFlags = HideFlags.DontSave, renderQueue = (int)RenderQueue.Overlay + 6 };
            _waveMat = new Material(moteShader) { name = "Cell Rings", hideFlags = HideFlags.DontSave, renderQueue = (int)RenderQueue.Overlay + 8 };
        }
        if (_frameBuffer != null && _frameBuffer.IsValid()) return true;
        _frameBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxCells, FrameStride);
        _bodyBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxBodies, BodyStride);
        _waveBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxWaves, WaveStride);
        _moteBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxCells * MotesPerCell, MoteStride);
        _moteBuffer.SetData(new Mote[MaxCells * MotesPerCell]); // all out
        _honeyBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxCells * MotesPerCell, sizeof(uint));
        foreach (Shown s in _shown) s.motes.dirty = true;
        return true;
    }

    void Draw(Bounds bounds)
    {
        foreach (Shown s in _shown)
        {
            if (s.motes.dirty)
            {
                _moteBuffer.SetData(s.motes.gpu, 0, s.slot * MotesPerCell, MotesPerCell);
                HoneyList(s);
                if (s.motes.honeyCount > 0) _honeyBuffer.SetData(s.motes.honey, 0, s.slot * MotesPerCell, s.motes.honeyCount);
                s.motes.dirty = false;
            }
            _frames[s.slot].axisZ.w = HoneyCount(s);
        }
        _frameBuffer.SetData(_frames);
        if (_bodyCount > 0) _bodyBuffer.SetData(_bodies, 0, 0, _bodyCount);
        if (_waveCount > 0) _waveBuffer.SetData(_waves, 0, 0, _waveCount);
        for (int mode = 0; mode < 3; mode++)
        {
            MaterialPropertyBlock p = _props[mode] ??= new MaterialPropertyBlock();
            p.SetBuffer(FramesId, _frameBuffer);
            p.SetBuffer(BodiesId, _bodyBuffer);
            p.SetBuffer(WavesId, _waveBuffer);
            p.SetBuffer(MotesId, _moteBuffer);
            p.SetBuffer(HoneyId, _honeyBuffer);
            p.SetInteger(ModeId, mode);
            p.SetInteger(WaveCountId, _waveCount);
            p.SetFloat(NucleusSizeId, NucleusSize);
        }
        Graphics.RenderPrimitives(Params(_moteMat, _props[0], bounds), MeshTopology.Triangles, 6, MaxCells * MotesPerCell);
        if (_waveCount > 0) // honey streams: with the motes (same field), under the bodies
            Graphics.RenderPrimitives(Params(_moteMat, _props[2], bounds), MeshTopology.Triangles, 6, _waveCount);
        if (_bodyCount > 0) Graphics.RenderMeshPrimitives(Params(_bodyMat, _props[0], bounds), ChunkMesh.Ball(), 0, _bodyCount);
        if (_waveCount > 0) Graphics.RenderPrimitives(Params(_waveMat, _props[1], bounds), MeshTopology.Triangles, RingsPerWave * 6, _waveCount);
    }

    static float HoneyCount(Shown s) => s.motes.honeyCount + (s.cell && s.cell.HasNucleus ? 0.25f : 0f);

    static RenderParams Params(Material m, MaterialPropertyBlock p, Bounds b) =>
        new RenderParams(m) { worldBounds = b, matProps = p, shadowCastingMode = ShadowCastingMode.Off, receiveShadows = false };

    // GPU buffers don't survive a script reload: released here, remade by Ready() on the next draw.
    void OnDisable()
    {
        _frameBuffer?.Release(); _bodyBuffer?.Release(); _waveBuffer?.Release(); _moteBuffer?.Release(); _honeyBuffer?.Release();
        _frameBuffer = _bodyBuffer = _waveBuffer = _moteBuffer = _honeyBuffer = null;
    }

    void OnDestroy()
    {
        if (_bodyMat) Destroy(_bodyMat);
        if (_moteMat) Destroy(_moteMat);
        if (_waveMat) Destroy(_waveMat);
        if (s_instance == this) s_instance = null;
    }
}
