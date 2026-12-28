using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;
using Random = UnityEngine.Random;

/// <summary>
/// Every ResourceChunk (placed by the WorldStreamer): steps their floating, draws them and runs extraction.
/// Stepping (before the ticker poses riders): near / stood on / settling / extracted every frame, the rest every 4 frames
/// on screen (8 off), staggered; a far chunk is drawn carried on by its last step's velocity. Drawing: one buffer, one
/// instanced draw per (shape, LOD). Focus mode (VirusMovement calls ShowCores): only the chunk the virus stands on shows
/// its core; a click toggles extraction into a VirusInventory (dust streams in, it shrinks, past PoofAt it bursts).
/// Cost per frame: O(chunks) cull + step + O(organisms); extraction O(chunks extracted). Past ~10k chunks: a spatial
/// grid for the draw loop and a TransformAccessArray job for the stepping.
/// </summary>
[DefaultExecutionOrder(-20)] // chunks moved before VirusMovement (-10) and the SimulationTicker (0) pose riders
public class ResourceField : MonoBehaviour
{
    const float LodDistance = 45f, DrawDistance = 600f;
    // Extraction: units/s per metre of radius (a chunk drains in ~ r²); drained to PoofAt the rest goes in at once and
    // it poofs; core size in chunk radii; dust puffs/s flowing into the virus.
    const float ExtractRate = 4f, PoofAt = 0.9f, CoreSize = 0.32f, StreamRate = 18f;
    const int CoreLumps = 24, Stride = 64; // CoreLumps = ResourceCoreMotes' LUMPS; Stride: both instance structs

    /// <summary>(chunk, inventory) when a chunk is drained and poofs / when extraction starts.</summary>
    public static event Action<ResourceChunk, VirusInventory> Drained, Started;

    public static IReadOnlyList<ResourceChunk> All => s_all;
    public static bool Any => s_all.Count > 0;
    static readonly List<ResourceChunk> s_all = new List<ResourceChunk>();
    static readonly Dictionary<Transform, ResourceChunk> s_byTransform = new Dictionary<Transform, ResourceChunk>();
    static ResourceField s_instance;
    static Material s_chunkMat;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        Drained = Started = null;
        s_all.Clear();
        s_byTransform.Clear();
        s_instance = null;
        s_chunkMat = null;
    }

    /// <summary>The one Custom/ResourceChunk material: draws every chunk, and every chunk's (never drawn) renderer
    /// carries it so its Surface ripples with the material's _Ripple* values.</summary>
    public static Material SharedChunkMaterial() => s_chunkMat ? s_chunkMat : s_chunkMat = Make("Custom/ResourceChunk");

    static Material Make(string shader)
    {
        Shader s = Shader.Find(shader); // every one is in ViralBuildAssets
        return s ? new Material(s) { name = shader, hideFlags = HideFlags.DontSave } : null;
    }

    public static ResourceField Instance => s_instance ? s_instance : s_instance = FindAnyObjectByType<ResourceField>();

    public static void Register(ResourceChunk c)
    {
        if (!s_all.Contains(c)) s_all.Add(c);
        s_byTransform[c.transform] = c;
        if (s_instance) s_instance.Rejoin(c);
    }

    public static void Unregister(ResourceChunk c)
    {
        s_all.Remove(c);
        s_byTransform.Remove(c.transform);
    }

    // After a play-mode script reload (the lists below aren't serialized): a chunk mid-extraction / easing is listed again.
    void Rejoin(ResourceChunk c)
    {
        if (c.Extractor) { if (!_extracting.Contains(c)) _extracting.Add(c); }
        else if (c.Agitation > 0f || c.Hover > 0f) Easing(c);
    }

    /// <summary>The chunk a transform is (a Surface's Space), or null.</summary>
    public static ResourceChunk Of(Transform t) => t && s_byTransform.TryGetValue(t, out ResourceChunk c) ? c : null;

    /// <summary>The chunk whose core is pointed at (set by VirusMovement each frame; null none).</summary>
    public ResourceChunk Hovered { get; set; }

    /// <summary>Chunks being extracted right now.</summary>
    public IReadOnlyList<ResourceChunk> Extracting => _extracting;

    struct Instance64 { public Vector4 positionScale, rotation, tint, look; }
    struct CoreInstance { public Vector4 positionScale, color, state, look; } // look: x SubstanceLook, y fullness

    static readonly int ChunksId = Shader.PropertyToID("_Chunks"), OffsetId = Shader.PropertyToID("_InstanceOffset"),
                        CoresId = Shader.PropertyToID("_Cores");
    static readonly int Groups = Enum.GetValues(typeof(ChunkMesh.Shape)).Length * 2; // (shape, near / far)

    [NonSerialized] Instance64[][] _groups;
    [NonSerialized] int[] _groupCount;
    [NonSerialized] MaterialPropertyBlock[] _groupProps;
    [NonSerialized] MaterialPropertyBlock _coreProps;
    GraphicsBuffer _chunkBuffer, _coreBuffer;
    Material _coreMat, _coreMotesMat;
    readonly CoreInstance[] _coreData = new CoreInstance[1];
    readonly List<ResourceChunk> _extracting = new List<ResourceChunk>();
    readonly List<ResourceChunk> _easing = new List<ResourceChunk>(); // hover / agitation easing back to rest
    ResourceChunk _standingOn, _core; // _core: the one whose core shows this frame (focus mode)
    int _coresFrame = -1;
    Text _label;

    void OnEnable()
    {
        if (!s_instance) s_instance = this;
        if (s_instance == this) foreach (ResourceChunk c in s_all) if (c) Rejoin(c);
    }

    void OnDisable() // GPU buffers don't survive a play-mode script reload: remade on the next draw
    {
        _chunkBuffer?.Release();
        _coreBuffer?.Release();
        _chunkBuffer = _coreBuffer = null;
    }

    void OnDestroy()
    {
        if (s_instance == this) s_instance = null;
        if (_coreMat) Destroy(_coreMat);
        if (_coreMotesMat) Destroy(_coreMotesMat);
    }

    /// <summary>Show the core of the chunk 'viewer' stands on this frame (call every frame while in focus mode).</summary>
    public void ShowCores(Organism viewer)
    {
        _standingOn = viewer ? Of(viewer.Surface) : null;
        _coresFrame = Time.frameCount;
    }

    /// <summary>The shown core if it's under a screen point: within its size on screen, or 'minPixels'.</summary>
    public ResourceChunk CoreAt(Camera cam, Vector2 pointer, float minPixels)
    {
        ResourceChunk c = _core;
        if (!cam || !c) return null;
        Vector3 s = cam.WorldToScreenPoint(c.Centre);
        if (s.z <= 0f) return null;
        float reach = Mathf.Max(minPixels, Vector2.Distance(s, cam.WorldToScreenPoint(c.Centre + cam.transform.right * (c.CurrentRadius * CoreSize * 1.4f))));
        return Vector2.Distance(s, pointer) <= reach ? c : null;
    }

    /// <summary>Starts extracting 'c' into 'into' (only while 'by' stands on it: stepping off stops it), or stops if it already is.</summary>
    public void ToggleExtract(ResourceChunk c, VirusInventory into, Organism by)
    {
        if (!c || !into || !by) return;
        if (c.Extractor == into) { Stop(c); return; }
        if (by.Surface != c.transform) return;
        c.Extractor = into;
        c.ExtractorBody = by;
        c.Blocked = false;
        if (!_extracting.Contains(c)) _extracting.Add(c);
        Started?.Invoke(c, into);
    }

    public bool IsExtractingInto(VirusInventory into)
    {
        foreach (ResourceChunk c in _extracting)
            if (into && c && c.Extractor == into) return true;
        return false;
    }

    public void StopExtracting(VirusInventory into)
    {
        for (int i = _extracting.Count - 1; i >= 0; i--)
            if (into && _extracting[i] && _extracting[i].Extractor == into) Stop(_extracting[i]);
    }

    void Stop(ResourceChunk c)
    {
        c.Extractor = null;
        c.ExtractorBody = null;
        c.streamOwed = 0f;
        _extracting.Remove(c);
        Easing(c); // its wobble dies down
    }

    void Easing(ResourceChunk c)
    {
        if (!_easing.Contains(c)) _easing.Add(c);
    }

    // ---------------- floating ----------------

    void Update()
    {
        int frame = Time.frameCount;
        foreach (Organism o in Organism.All)
        {
            Transform on = o ? o.Surface : null;
            if (on && s_byTransform.TryGetValue(on, out ResourceChunk c)) c.occupiedFrame = frame;
        }
        float now = Time.time;
        Vector3 cam = SimulationTicker.CameraPosition;
        for (int i = 0; i < s_all.Count; i++)
        {
            ResourceChunk c = s_all[i];
            bool occupied = c.occupiedFrame == frame;
            if (!occupied && c.Still <= 0f && !c.Extractor && (c.Pos - cam).sqrMagnitude > LodDistance * LodDistance)
            {
                // Only its collider moves in steps out here; DrawChunks extrapolates.
                // Time-based, so a skipped chunk catches up exactly when it steps; nobody touches it out here.
                int every = SimulationTicker.OnScreen(c.Pos, c.radius * 1.3f) ? 8 : 32;
                if ((i + frame) % every != 0) continue;
            }
            c.Step(now, occupied);
        }
    }

    void LateUpdate()
    {
        if (_groupProps == null)
        {
            _groupProps = new MaterialPropertyBlock[Groups];
            for (int i = 0; i < Groups; i++) _groupProps[i] = new MaterialPropertyBlock();
            _coreProps = new MaterialPropertyBlock();
        }
        float dt = Time.deltaTime;
        Extract(dt);
        Ease(dt);
        _core = _coresFrame >= Time.frameCount - 1 && _standingOn ? _standingOn : null; // focus mode: the one stood on
        if (!_core) Hovered = null;
        DrawChunks();
        DrawCore();
        Label();
    }

    // ---------------- extraction ----------------

    float _nextShare;

    void Extract(float dt)
    {
        bool share = Time.time >= _nextShare;
        for (int i = _extracting.Count - 1; i >= 0; i--)
        {
            ResourceChunk c = _extracting[i];
            if (!c) { _extracting.RemoveAt(i); continue; }
            if (!c.Extractor || !c.ExtractorBody || c.ExtractorBody.Surface != c.transform) { Stop(c); continue; } // stepped off
            VirusInventory into = c.Extractor;

            float want = Mathf.Min(ExtractRate * c.radius * dt, c.Remaining);
            float got = into.Add(c.substance, want);
            c.Remaining -= got;
            if (Time.time >= _nextShare) // what's left, shared (WorldEvents: the extractor's own business first)
                WorldEvents.Share(new NetWorldEvent { kind = (byte)WorldEvents.Kind.ChunkLeft, uid = WorldEvents.UidOf(c), a = c.Remaining });
            c.Shrink();
            c.Blocked = got < want * 0.5f && !into.Accepts(c.substance);
            if (c.Blocked) continue; // stays hooked up: goes on if a slot empties

            // Dust flowing into the virus from the chunk's surface, bowed out to one side, each with a lump of the
            // substance itself (as it looks inside cells and the core).
            c.streamOwed += StreamRate * dt;
            Vector3 centre = c.Centre, to = into.transform.position, way = to - centre;
            float r = c.CurrentRadius;
            Color dust = c.Tint;
            dust.a = 0.85f;
            for (; c.streamOwed >= 1f; c.streamOwed -= 1f)
            {
                Vector3 side = Vector3.Cross(way, Random.onUnitSphere).normalized * (way.magnitude * Random.Range(0.1f, 0.3f));
                Vector3 from = centre + (way.normalized + Random.insideUnitSphere * 0.8f).normalized * r * 0.8f;
                DustClouds.Stream(from, to, side, r * Random.Range(0.18f, 0.3f), dust, Random.Range(0.7f, 1.1f));
                DustClouds.Stream(from, to, side * 0.7f, r * Random.Range(0.09f, 0.13f), c.Tint, Random.Range(0.8f, 1.2f), c.substance.look);
            }
            if (c.Extracted >= PoofAt) Poof(c, into);
        }
        if (share) _nextShare = Time.time + 0.5f;
    }

    /// <summary>A chunk's amount from the network (WorldEvents): what's left, its size following.</summary>
    public static void SetRemaining(ResourceChunk c, float remaining)
    {
        if (!c) return;
        c.Remaining = Mathf.Clamp(remaining, 0f, c.Amount);
        c.Shrink();
    }

    /// <summary>A chunk drained elsewhere (WorldEvents): it bursts and goes, here too.</summary>
    public static void Drain(ResourceChunk c)
    {
        ResourceField f = Instance;
        if (c && f) f.Poof(c, null);
    }

    void Poof(ResourceChunk c, VirusInventory into)
    {
        WorldEvents.Share(new NetWorldEvent { kind = (byte)WorldEvents.Kind.ChunkGone, uid = WorldEvents.UidOf(c) });
        if (into) c.Remaining -= into.Add(c.substance, c.Remaining); // the rest in one go (what fits)
        Stop(c);
        Color dust = c.Tint;
        dust.a = 0.9f;
        DustClouds.Burst(c.Centre, c.CurrentRadius * 1.3f, dust, 36);
        DustClouds.Burst(c.Centre, c.CurrentRadius * 0.9f, c.Tint, 14, 1.6f, c.substance.look);
        Drained?.Invoke(c, into);
        if (Hovered == c) Hovered = null;
        foreach (Organism o in Organism.All) // anyone standing on it is let go, drifting on with it
            if (o && o.Surface == c.T) o.grounded.surface.Detach(c.Velocity);
        Destroy(c.gameObject);
    }

    // Only the few chunks that are (or were just) hovered or extracted are eased.
    void Ease(float dt)
    {
        ResourceChunk hovered = Hovered;
        if (hovered) Easing(hovered);
        foreach (ResourceChunk c in _extracting)
            if (c) c.Agitation = Mathf.MoveTowards(c.Agitation, c.Blocked ? 0.3f : 1f, dt * 2f);
        for (int i = _easing.Count - 1; i >= 0; i--)
        {
            ResourceChunk c = _easing[i];
            if (!c) { _easing.RemoveAt(i); continue; }
            c.Hover = Mathf.MoveTowards(c.Hover, c == hovered ? 1f : 0f, dt * 6f);
            if (!c.Extractor) c.Agitation = Mathf.MoveTowards(c.Agitation, 0f, dt * 0.8f);
            if (c != hovered && c.Hover <= 0f && (c.Extractor || c.Agitation <= 0f)) _easing.RemoveAt(i);
        }
    }

    // ---------------- drawing ----------------

    void DrawCore()
    {
        ResourceChunk c = _core;
        if (!c || !(_coreMat ? _coreMat : _coreMat = Make("Custom/ResourceCore"))) return;
        Vector3 p = c.Centre;
        float r = c.CurrentRadius * CoreSize, full = c.Extracted / PoofAt;
        Color.RGBToHSV(c.Tint, out float h, out float s, out _);
        Color col = Color.HSVToRGB(h, Mathf.Clamp01(s * 1.6f + 0.2f), 1f);
        _coreData[0] = new CoreInstance
        {
            positionScale = new Vector4(p.x, p.y, p.z, r),
            color = new Vector4(col.r, col.g, col.b, c.Hover),
            state = new Vector4(full, c.Agitation, c.Seed, c.Blocked ? 1f : 0f),
            look = new Vector4((float)c.substance.look, Mathf.Clamp01(1f - full), 0f, 0f),
        };
        if (_coreBuffer == null || !_coreBuffer.IsValid()) _coreBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, Stride);
        _coreBuffer.SetData(_coreData);
        _coreProps.SetBuffer(CoresId, _coreBuffer);
        var rp = new RenderParams(_coreMat)
        {
            worldBounds = new Bounds(p, Vector3.one * r * 3f), matProps = _coreProps,
            shadowCastingMode = ShadowCastingMode.Off, receiveShadows = false,
        };
        Graphics.RenderMeshPrimitives(rp, ChunkMesh.Ball(), 0, 1);
        // The lumps of its substance inside (the same shapes as inside cells).
        if (!(_coreMotesMat ? _coreMotesMat : _coreMotesMat = Make("Custom/ResourceCoreMotes"))) return;
        rp.material = _coreMotesMat;
        Graphics.RenderPrimitives(rp, MeshTopology.Triangles, CoreLumps * 6, 1);
    }

    void DrawChunks()
    {
        int n = s_all.Count;
        Material mat = n > 0 ? SharedChunkMaterial() : null;
        if (!mat) return;
        if (_groups == null || _groups[0].Length < n)
        {
            int size = Mathf.NextPowerOfTwo(Mathf.Max(n, 64));
            _groups = new Instance64[Groups][];
            for (int g = 0; g < Groups; g++) _groups[g] = new Instance64[size];
            _groupCount = new int[Groups];
        }
        Array.Clear(_groupCount, 0, Groups);

        Vector3 cam = SimulationTicker.CameraPosition;
        float now = Time.time;
        Vector3 min = Vector3.positiveInfinity, max = Vector3.negativeInfinity;
        foreach (ResourceChunk c in s_all)
        {
            Vector3 home = c.Pos + c.Velocity * (now - c.StepTime); // carried on since its last step
            float r = c.Size, reach = r * 1.3f, d2 = (home - cam).sqrMagnitude;
            if (d2 > DrawDistance * DrawDistance || !SimulationTicker.OnScreen(home, reach)) continue;
            int g = (int)c.shape * 2 + (d2 < LodDistance * LodDistance ? 0 : 1);
            Quaternion q = c.Rot;
            Color tint = c.Tint;
            _groups[g][_groupCount[g]++] = new Instance64
            {
                positionScale = new Vector4(home.x, home.y, home.z, r),
                rotation = new Vector4(q.x, q.y, q.z, q.w),
                tint = new Vector4(tint.r, tint.g, tint.b, c.Hover),
                look = new Vector4(c.Seed, c.Extracted, c.Agitation, 0f),
            };
            min = Vector3.Min(min, home - Vector3.one * reach);
            max = Vector3.Max(max, home + Vector3.one * reach);
        }
        int total = 0;
        for (int g = 0; g < Groups; g++) total += _groupCount[g];
        if (total == 0) return;

        if (_chunkBuffer == null || !_chunkBuffer.IsValid() || _chunkBuffer.count < total)
        {
            _chunkBuffer?.Release();
            _chunkBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.NextPowerOfTwo(Mathf.Max(total, 64)), Stride);
        }
        var bounds = new Bounds((min + max) * 0.5f, max - min);
        for (int g = 0, offset = 0; g < Groups; offset += _groupCount[g], g++)
        {
            int count = _groupCount[g];
            if (count == 0) continue;
            _chunkBuffer.SetData(_groups[g], 0, offset, count);
            MaterialPropertyBlock props = _groupProps[g];
            props.SetBuffer(ChunksId, _chunkBuffer);
            props.SetInt(OffsetId, offset);
            bool near = g % 2 == 0;
            var rp = new RenderParams(mat)
            {
                worldBounds = bounds, matProps = props, receiveShadows = true,
                shadowCastingMode = near ? ShadowCastingMode.On : ShadowCastingMode.Off,
            };
            Graphics.RenderMeshPrimitives(rp, ChunkMesh.Get((ChunkMesh.Shape)(g / 2), near), 0, count);
        }
    }

    // A terminal tag beside the shown core while it's hovered or extracted: what it is, how much, what a click does.
    void Label()
    {
        Camera cam = Camera.main;
        ResourceChunk c = _core;
        bool show = cam && c && (c == Hovered || c.Extractor);
        Vector3 s = show ? cam.WorldToScreenPoint(c.Centre + cam.transform.right * c.CurrentRadius * 1.1f) : default;
        show &= s.z > 0f;
        if (show && !_label)
        {
            Canvas canvas = TerminalUI.Canvas("Resource Labels", transform, 585);
            _label = TerminalUI.Graphic<Text>("Core Label", (RectTransform)canvas.transform, Vector2.zero, new Vector2(320f, 40f));
            TerminalUI.Style(_label, TerminalUI.Font(TerminalUI.DefaultFonts), 13, TerminalUI.Text, TextAnchor.MiddleLeft);
            _label.rectTransform.pivot = new Vector2(0f, 0.5f);
            _label.gameObject.AddComponent<Shadow>().effectColor = new Color(0f, 0f, 0f, 0.8f);
        }
        if (!_label) return;
        if (_label.gameObject.activeSelf != show) _label.gameObject.SetActive(show);
        if (!show || !RectTransformUtility.ScreenPointToLocalPointInRectangle((RectTransform)_label.canvas.transform, s, null, out Vector2 local)) return;
        int pct = Mathf.RoundToInt(Mathf.Clamp01(c.Extracted / PoofAt) * 100f);
        string state = c.Blocked ? "[!] STORES FULL" : c.Extractor ? "[>>] EXTRACTING " + pct + "%" : "[>] CLICK TO EXTRACT";
        _label.text = c.substance.code + "  ·  " + c.substance.name + "  " + Stores.Bars(c.Remaining) + " BAR\n" + state;
        _label.color = c.Blocked ? TerminalUI.Blood : c.Extractor ? TerminalUI.Live : TerminalUI.Text;
        _label.rectTransform.anchoredPosition = local + new Vector2(10f, 0f);
    }
}
