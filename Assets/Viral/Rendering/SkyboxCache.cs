using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

/// <summary>
/// Draws the cell sky (Custom/StylizedCellSkybox, 30 noise layers per pixel: most of the GPU's frame live) from
/// cubemaps baked a strip at a time, one every RefreshSeconds. Two finished bakes (one moment and the next) are
/// crossfaded while the third bakes, so the drift moves as if live. Zoomed in so far that a texel covers more than
/// MaxMagnification pixels, the live sky is drawn instead. Sky material edits show at the next bake. F6 flips cached /
/// live. Play mode only (the skybox material is swapped, put back on disable); created on play if the skybox is the cell sky.
/// </summary>
public class SkyboxCache : MonoBehaviour
{
    const string SkyShader = "Custom/StylizedCellSkybox";
    const float RefreshSeconds = 2f;    // how far apart the two crossfaded moments are; a bake is spread over this
    const float MaxMagnification = 1.15f;
    const int SlicesPerFace = 32;

    [Tooltip("Off: the live sky (F6; Perf's experiments).")]
    public bool useCache = true;

    /// <summary>The sky material the cache stands in for (while it's drawn, RenderSettings.skybox is the cache's).</summary>
    public static Material Source { get; private set; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => Source = null;

    static readonly int FaceId = Shader.PropertyToID("_SkyBakeFace"), SizeId = Shader.PropertyToID("_SkyBakeSize"),
                        TimeId = Shader.PropertyToID("_SkyBakeTime"), CacheAId = Shader.PropertyToID("_SkyCacheA"),
                        CacheBId = Shader.PropertyToID("_SkyCacheB"), BlendId = Shader.PropertyToID("_SkyCacheBlend");

    Material _source, _bake, _display;
    readonly RenderTexture[] _cubes = new RenderTexture[3];
    int _a, _b = 1, _c = 2;   // earlier, later, being baked
    float _timeA, _timeB;     // the moments a and b show (Time.timeSinceLevelLoad, like the shader's _Time.y)
    int _cursor, _faceSize;   // next strip of c: face * SlicesPerFace + slice
    float _dt = 1f / 60f;
    CommandBuffer _cmd;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        Material sky = RenderSettings.skybox;
        if (!FindAnyObjectByType<SkyboxCache>() && sky && sky.shader && sky.shader.name == SkyShader)
            new GameObject("Skybox Cache").AddComponent<SkyboxCache>();
    }

    void OnEnable()
    {
        Shader bake = Shader.Find("Hidden/StylizedCellSkyBake"), cached = Shader.Find("Hidden/StylizedCellSkyCached");
        Material sky = RenderSettings.skybox;
        if (!sky || !sky.shader || sky.shader.name != SkyShader || !bake || !cached || !bake.isSupported || !cached.isSupported)
        {
            enabled = false; // the live sky stays
            return;
        }
        _source = Source = sky;
        // The smallest face SharpEnough accepts for the camera as it renders now (render scale included), rounded up
        // to 64: an oversized face (old fixed 2048) cost about as much as drawing the sky live.
        Camera cam = Camera.main;
        _faceSize = !cam ? 2048 : Mathf.Clamp(Mathf.CeilToInt(RenderHeight(cam) / (TanHalfFov(cam) * MaxMagnification) / 64f) * 64, 256, 2048);
        _bake = new Material(bake) { hideFlags = HideFlags.HideAndDontSave };
        _display = new Material(cached) { hideFlags = HideFlags.HideAndDontSave };
        _cmd = new CommandBuffer { name = "Skybox Cache" };
        RenderTextureFormat format = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RGB111110Float)
            ? RenderTextureFormat.RGB111110Float : RenderTextureFormat.ARGBHalf; // same precision as the HDR target
        for (int i = 0; i < 3; i++)
        {
            _cubes[i] = new RenderTexture(_faceSize, _faceSize, 0, format, RenderTextureReadWrite.Linear)
            {
                dimension = TextureDimension.Cube, useMipMap = false, filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp, name = "Skybox Cache " + i, hideFlags = HideFlags.HideAndDontSave,
            };
            _cubes[i].Create();
        }

        // The first two moments in full now (a one-off at load), so there's something to show.
        float now = Time.timeSinceLevelLoad;
        _a = 0; _b = 1; _c = 2;
        _timeA = now;
        _timeB = now + RefreshSeconds;
        _bake.CopyPropertiesFromMaterial(_source);
        _cmd.Clear();
        for (int s = 0; s < 6 * SlicesPerFace; s++) { RecordSlice(_cubes[_a], s, _timeA); RecordSlice(_cubes[_b], s, _timeB); }
        Graphics.ExecuteCommandBuffer(_cmd);
        _cursor = 0;
        Apply(now);
    }

    void OnDisable()
    {
        if (_source && RenderSettings.skybox == _display) RenderSettings.skybox = _source;
        if (Source == _source) Source = null;
        for (int i = 0; i < 3; i++)
            if (_cubes[i]) { _cubes[i].Release(); Destroy(_cubes[i]); _cubes[i] = null; }
        if (_bake) Destroy(_bake);
        if (_display) Destroy(_display);
        _cmd?.Release();
        _cmd = null;
    }

    void Update()
    {
        Keyboard k = CommandLine.Keys;
        if (k != null && k[Key.F6].wasPressedThisFrame) useCache = !useCache;
        float now = Time.timeSinceLevelLoad;
        _dt = Mathf.Lerp(_dt, Mathf.Max(Time.unscaledDeltaTime, 1e-4f), 0.1f);
        if (Vessel.HidesSky) return; // the vessel's wall covers every view: nothing to bake (catches up after)

        // Bake the next moment's strips, spread so it's done when the crossfade reaches it. Kept going while the live
        // sky shows too, so switching back is seamless.
        const int Total = 6 * SlicesPerFace;
        if (_cursor < Total)
        {
            if (_cursor == 0) _bake.CopyPropertiesFromMaterial(_source); // follow live edits
            int count = Mathf.Clamp(Mathf.CeilToInt((Total - _cursor) / Mathf.Max(1f, (_timeB - now) / _dt)), 1, Total - _cursor);
            _cmd.Clear();
            for (int i = 0; i < count; i++) RecordSlice(_cubes[_c], _cursor++, _timeB + RefreshSeconds);
            Graphics.ExecuteCommandBuffer(_cmd);
        }
        // Crossfade done and the next moment ready: move along.
        if (_cursor >= Total && now >= _timeB)
        {
            (_a, _b, _c) = (_b, _c, _a);
            _timeA = _timeB;
            _timeB += RefreshSeconds;
            if (_timeB < now) { _timeA = now; _timeB = now + RefreshSeconds; } // fell behind (a hitch): catch up
            _cursor = 0;
        }
        Apply(now);
    }

    void RecordSlice(RenderTexture cube, int index, float time)
    {
        int face = index / SlicesPerFace, slice = index % SlicesPerFace, rows = Mathf.CeilToInt(_faceSize / (float)SlicesPerFace);
        _cmd.SetRenderTarget(new RenderTargetIdentifier(cube, 0, (CubemapFace)face, 0));
        _cmd.SetGlobalFloat(FaceId, face);
        _cmd.SetGlobalFloat(SizeId, _faceSize);
        _cmd.SetGlobalFloat(TimeId, time);
        _cmd.EnableScissorRect(new Rect(0, slice * rows, _faceSize, Mathf.Min(rows, _faceSize - slice * rows)));
        _cmd.DrawProcedural(Matrix4x4.identity, _bake, 0, MeshTopology.Triangles, 3);
        _cmd.DisableScissorRect();
    }

    // A face-centre texel spans 2/faceSize in tangent space, a screen-centre pixel 2 tan(fov/2) / height: the cache is
    // drawn while a texel covers at most MaxMagnification pixels.
    void Apply(float now)
    {
        _display.SetTexture(CacheAId, _cubes[_a]);
        _display.SetTexture(CacheBId, _cubes[_b]);
        _display.SetFloat(BlendId, Mathf.Clamp01((now - _timeA) / Mathf.Max(1e-4f, _timeB - _timeA)));
        Camera cam = Camera.main;
        bool sharp = !cam || 2f / _faceSize <= 2f * TanHalfFov(cam) / RenderHeight(cam) * MaxMagnification * 1.001f;
        Material want = useCache && sharp ? _display : _source;
        if (RenderSettings.skybox != want) RenderSettings.skybox = want;
    }

    static float TanHalfFov(Camera cam) => Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);

    // Pixels the camera really renders vertically (URP's render scale included).
    static float RenderHeight(Camera cam)
    {
        var urp = UnityEngine.Rendering.Universal.UniversalRenderPipeline.asset;
        return Mathf.Max(1f, cam.pixelHeight * (urp ? urp.renderScale : 1f));
    }
}
