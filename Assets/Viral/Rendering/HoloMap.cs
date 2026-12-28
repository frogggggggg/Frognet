using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

/// <summary>
/// Hologram map in the top-right corner: a small 3D model of the space around the player, seen from the main camera's
/// direction (plus a little tilt). Nearby geometry as its real shape (one instanced draw per mesh), the player a bright
/// marker, other viruses dots, inside a range sphere; drawn into a render texture at RedrawRate, shown by a UI image
/// over the game after post (never blurred by depth of field). Cost: a 1 Hz rescan (one overlap query) and a 30 Hz
/// redraw O(mapped transforms + organisms).
/// </summary>
public class HoloMap : MonoBehaviour
{
    // Values from the scene.
    // On-screen pixels (the head disc top-left is 150: one family of round panels, same margin); world units round the player.
    const float Size = 190f, Margin = 24f, Range = 50f;
    const float DiscShare = 0.92f, RimWidth = 2.5f; // the plum disc behind the hologram (x Size) and its cream rim (texels of 128)
    const int Resolution = 512;
    const float MaxObjectSize = 1.5f;  // skip anything bigger than this share of the range (a skybox would fill it)
    const float ExtraTilt = 15f, FieldOfView = 32f;
    const float PlayerDot = 0.055f, AgentDot = 0.03f; // shares of the map's radius
    const float EdgeFade = 0.7f, DepthDim = 0.35f, Glow = 0.7f, Flicker = 0.12f;
    static readonly Vector4 Pulse = new Vector4(0.6f, 3f, 0.08f, 0f); // radar ping: strength, seconds apart, width
    // The UI palette (TerminalUI), not hologram blue: cream globe, peach cells, cream player, rose agents.
    static readonly Color GlobeColor = new Color(1f, 0.87f, 0.82f, 0.22f), CellColor = new Color(1f, 0.74f, 0.52f, 0.75f),
                          PlayerColor = new Color(1f, 0.95f, 0.91f, 1f), AgentColor = new Color(1f, 0.36f, 0.38f, 0.9f);
    const float RescanInterval = 1f, RedrawRate = 30f;
    const int BatchSize = 1023; // Graphics.DrawMeshInstanced's limit

    static readonly int ColorId = Shader.PropertyToID("_Color"), EyeId = Shader.PropertyToID("_HoloEye"),
                        DepthDimId = Shader.PropertyToID("_HoloDepthDim"), PulseId = Shader.PropertyToID("_HoloPulse"),
                        GlowId = Shader.PropertyToID("_HoloGlow"), FillId = Shader.PropertyToID("_Fill"),
                        FadeStartId = Shader.PropertyToID("_HoloFadeStart"), EdgeFadeId = Shader.PropertyToID("_EdgeFade"),
                        FlickerId = Shader.PropertyToID("_HoloFlicker"), MainTexId = Shader.PropertyToID("_MainTex");

    // Runtime only: made in LateUpdate (a mid-play script reload calls OnEnable, so nothing is built there).
    [System.NonSerialized] RenderTexture _texture; // drawn into (antialiased)
    [System.NonSerialized] RenderTexture _display; // resolved copy with mips, which the screen shader blurs into bloom
    [System.NonSerialized] Material _model, _screen;
    [System.NonSerialized] RawImage _image;
    [System.NonSerialized] readonly List<Object> _sprites = new List<Object>(); // the disc + rim sprites and textures
    Mesh _sphere;
    [System.NonSerialized] CommandBuffer _commands;
    // Made in Build: a MaterialPropertyBlock can't be built in field initializers (which also re-run on a script reload).
    [System.NonSerialized] MaterialPropertyBlock _globeProps, _cellProps, _playerProps, _agentProps;
    readonly Matrix4x4[] _batch = new Matrix4x4[BatchSize];
    // Scene geometry grouped by mesh (each group one instanced draw); refilled, not remade, per rescan.
    readonly Dictionary<Mesh, List<(Transform t, float radius)>> _geometry = new Dictionary<Mesh, List<(Transform, float)>>();
    readonly Collider[] _hits = new Collider[4096]; // cells are many collider pieces each
    readonly HashSet<Transform> _roots = new HashSet<Transform>();
    readonly List<MeshRenderer> _renderers = new List<MeshRenderer>();
    readonly List<Mesh> _drop = new List<Mesh>();
    Organism _player;
    float _nextRescan, _nextDraw;

    void OnDisable()
    {
        Discard();
        _commands?.Release();
        _commands = null;
    }

    void Discard()
    {
        // The canvas is a child: found again even when a script reload lost the reference (no second canvas).
        foreach (Canvas c in GetComponentsInChildren<Canvas>(true)) Destroy(c.gameObject);
        if (_texture) _texture.Release();
        if (_display) _display.Release();
        if (_model) Destroy(_model);
        if (_screen) Destroy(_screen);
        foreach (Object o in _sprites) if (o) Destroy(o);
        _sprites.Clear();
        _image = null;
        _texture = _display = null;
        _model = _screen = null;
    }

    bool Build()
    {
        Discard(); // never leave a second canvas or texture behind
        Shader model = Shader.Find("Hidden/HoloMap"), screen = Shader.Find("Hidden/HoloMapScreen");
        if (!model || !screen) return false;
        _globeProps ??= new MaterialPropertyBlock(); _cellProps ??= new MaterialPropertyBlock();
        _playerProps ??= new MaterialPropertyBlock(); _agentProps ??= new MaterialPropertyBlock();
        _model = new Material(model) { hideFlags = HideFlags.HideAndDontSave, enableInstancing = true };
        _screen = new Material(screen) { hideFlags = HideFlags.HideAndDontSave };
        _texture = new RenderTexture(Resolution, Resolution, 0, RenderTextureFormat.ARGBHalf) { name = "Holo Map", hideFlags = HideFlags.HideAndDontSave, antiAliasing = 2 };
        _texture.Create();
        _display = new RenderTexture(Resolution, Resolution, 0, RenderTextureFormat.ARGBHalf)
        {
            name = "Holo Map Display", hideFlags = HideFlags.HideAndDontSave, useMipMap = true, autoGenerateMips = false,
            filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp,
        };
        _display.Create();
        _screen.SetTexture(MainTexId, _display);
        _screen.SetFloat(GlowId, Glow);
        if (!_sphere) _sphere = Sphere();
        GameObject canvasObject = PlayObjects.Make("Holo Map Canvas", HideFlags.HideAndDontSave);
        canvasObject.transform.SetParent(transform, false);
        var canvas = canvasObject.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 500;
        // Behind it, the head disc's look: a plum disc and a cream rim.
        Sprite disc = TerminalUI.DiscSprite(false), rim = TerminalUI.RingSprite(RimWidth);
        _sprites.Add(disc); _sprites.Add(disc.texture); _sprites.Add(rim); _sprites.Add(rim.texture);
        foreach ((Sprite sprite, Color color) in new[] { (disc, TerminalUI.Panel), (rim, TerminalUI.Line) })
        {
            Image back = TerminalUI.Img("Holo Map Disc", canvasObject.transform, Vector2.zero, Vector2.one * (Size * DiscShare), sprite, color);
            RectTransform br = back.rectTransform;
            br.anchorMin = br.anchorMax = Vector2.one;
            br.pivot = new Vector2(0.5f, 0.5f);
            br.anchoredPosition = new Vector2(-Margin - Size * 0.5f, -Margin - Size * 0.5f);
        }
        var imageObject = new GameObject("Holo Map Image");
        imageObject.transform.SetParent(canvasObject.transform, false);
        _image = imageObject.AddComponent<RawImage>();
        _image.texture = _display;
        _image.material = _screen;
        _image.raycastTarget = false;
        RectTransform rect = _image.rectTransform;
        rect.anchorMin = rect.anchorMax = rect.pivot = Vector2.one;
        rect.sizeDelta = new Vector2(Size, Size);
        rect.anchoredPosition = new Vector2(-Margin, -Margin);
        return true;
    }

    // Centred on the player, or on the camera until there is one.
    Vector3 Centre(Camera cam) => _player ? _player.transform.position : cam ? cam.transform.position : Vector3.zero;

    void LateUpdate()
    {
        if (!(_texture && _display && _model && _screen && _image && _globeProps != null) && !Build()) { enabled = false; return; }
        Canvas hud = _image.canvas; // the title screen hides the HUD (the map and its frame)
        if (hud) hud.enabled = !MainMenu.IsOpen;
        if (MainMenu.IsOpen) return;
        if (Time.time >= _nextRescan)
        {
            _nextRescan = Time.time + RescanInterval;
            Rescan();
        }
        // Redrawn at RedrawRate, not every frame (the texture stays up between): reading every mapped transform per
        // frame was 0.17 ms at ~400 fps.
        if (Time.unscaledTime < _nextDraw) return;
        _nextDraw = Time.unscaledTime + 1f / RedrawRate;
        _commands ??= new CommandBuffer { name = "Holo Map" };

        // Seen from the camera's direction, tilted down a little, far enough back for the whole range sphere to fit.
        Camera cam = Camera.main;
        Quaternion rotation = (cam ? cam.transform.rotation : Quaternion.identity) * Quaternion.Euler(ExtraTilt, 0f, 0f);
        float distance = 1.05f / Mathf.Sin(FieldOfView * 0.5f * Mathf.Deg2Rad);
        Vector3 eye = rotation * new Vector3(0f, 0f, -distance);
        _commands.Clear();
        _commands.SetRenderTarget(_texture);
        _commands.ClearRenderTarget(false, true, Color.clear); // no depth buffer: the model is additive and order-free
        _commands.SetViewProjectionMatrices(Matrix4x4.TRS(eye, rotation, new Vector3(1f, 1f, -1f)).inverse,
                                            Matrix4x4.Perspective(FieldOfView, 1f, 0.01f, distance * 3f));
        _commands.SetGlobalVector(EyeId, eye);
        _commands.SetGlobalFloat(DepthDimId, DepthDim);
        _commands.SetGlobalVector(PulseId, Pulse);
        _commands.SetGlobalFloat(FlickerId, Flicker);
        _commands.SetGlobalFloat(FadeStartId, EdgeFade);

        // The range sphere the map lives in (it is the edge: it doesn't fade itself).
        Props(_globeProps, GlobeColor, 0f, 0.12f); // fill 0.12: the shader's default
        _commands.DrawMesh(_sphere, Matrix4x4.Scale(Vector3.one * 2f), _model, 0, 0, _globeProps);

        // Every nearby object as its own shape (world -> map: relative to the centre, shrunk to the range sphere).
        Vector3 centre = Centre(cam);
        Matrix4x4 toMap = Matrix4x4.Scale(Vector3.one / Range) * Matrix4x4.Translate(-centre);
        Props(_cellProps, CellColor, 1f, 0.12f);
        foreach (var group in _geometry)
        {
            if (!group.Key) continue;
            int count = 0;
            foreach ((Transform t, float radius) in group.Value)
                if (t && t.gameObject.activeInHierarchy && Vector3.Distance(t.position, centre) - radius <= Range)
                    Add(ref count, toMap * t.localToWorldMatrix, group.Key, _cellProps);
            Flush(group.Key, _cellProps, ref count);
        }

        // Other viruses as dots, then the player at the middle (a solid dot, not a ring).
        Props(_agentProps, AgentColor, 1f, 0.8f);
        int dots = 0;
        foreach (Organism o in Organism.All)
        {
            if (!o || o == _player) continue;
            Vector3 offset = (o.transform.position - centre) / Range;
            if (offset.sqrMagnitude <= 1f) Add(ref dots, Matrix4x4.TRS(offset, Quaternion.identity, Vector3.one * (AgentDot * 2f)), _sphere, _agentProps);
        }
        Flush(_sphere, _agentProps, ref dots);
        if (_player)
        {
            Props(_playerProps, PlayerColor, 1f, 1f);
            _commands.DrawMesh(_sphere, Matrix4x4.Scale(Vector3.one * (PlayerDot * 2f)), _model, 0, 0, _playerProps);
        }

        // Resolve into the mipped copy; its small mips are the bloom.
        _commands.Blit(_texture, _display);
        _commands.GenerateMips(_display);
        Graphics.ExecuteCommandBuffer(_commands);
    }

    static void Props(MaterialPropertyBlock p, Color color, float edgeFade, float fill)
    {
        p.SetColor(ColorId, color);
        p.SetFloat(EdgeFadeId, edgeFade);
        p.SetFloat(FillId, fill);
    }

    void Add(ref int count, Matrix4x4 m, Mesh mesh, MaterialPropertyBlock props)
    {
        _batch[count++] = m;
        if (count == BatchSize) Flush(mesh, props, ref count);
    }

    void Flush(Mesh mesh, MaterialPropertyBlock props, ref int count)
    {
        if (count > 0) _commands.DrawMeshInstanced(mesh, 0, _model, 0, _batch, count, props);
        count = 0;
    }

    // Only what's near: bodies found by a physics overlap round the centre (range + margin for a second of movement),
    // then their renderers; not the viruses (dots), not anything huge. Don't go back to FindObjectsByType over the
    // streamed world: a 30-65 ms rescan, and thousands of far transforms walked every frame. Bodies without colliders
    // aren't mapped.
    void Rescan()
    {
        if (!_player)
        {
            VirusMovement player = VirusMovement.Local;
            _player = player ? player.Organism : null;
        }
        _drop.Clear(); // groups empty since the last rescan go (a mesh that's gone or out of range)
        foreach (var group in _geometry) if (group.Value.Count == 0 || !group.Key) _drop.Add(group.Key); else group.Value.Clear();
        foreach (Mesh m in _drop) _geometry.Remove(m);
        float biggest = Range * MaxObjectSize;
        _roots.Clear();
        int hits = Physics.OverlapSphereNonAlloc(Centre(Camera.main), Range * 1.5f + biggest, _hits, ~0, QueryTriggerInteraction.Ignore);
        for (int h = 0; h < hits; h++) _roots.Add(_hits[h].attachedRigidbody ? _hits[h].attachedRigidbody.transform : _hits[h].transform);
        foreach (Transform root in _roots)
        {
            // Creatures are dots, not geometry: skipped before walking their renderers (with a crowd of 1000 that walk
            // + a GetComponentInParent per renderer was a 3.3 ms rescan every second).
            if (root.TryGetComponent(out Organism _)) continue;
            root.GetComponentsInChildren(false, _renderers);
            foreach (MeshRenderer r in _renderers)
            {
                if (!r.TryGetComponent(out MeshFilter filter) || !filter.sharedMesh || r.GetComponentInParent<Organism>()) continue;
                float radius = r.bounds.extents.magnitude;
                if (radius > biggest) continue;
                // A chunk's filter holds its 1280-triangle walk hull: drawn with the light mesh chunks use far away.
                Mesh mesh = r.TryGetComponent(out ResourceChunk chunk) ? ChunkMesh.Get(chunk.shape, false) : filter.sharedMesh;
                if (!_geometry.TryGetValue(mesh, out var group)) _geometry[mesh] = group = new List<(Transform, float)>();
                group.Add((r.transform, radius));
            }
        }
    }

    // Plain UV sphere, radius 0.5 like Unity's own, so scale = diameter. Exact normals: RecalculateNormals gives the
    // seam's duplicate vertices different ones, and the fresnel drew that as a line across the globe.
    static Mesh Sphere(int rings = 10, int segments = 16)
    {
        var vertices = new List<Vector3>();
        var triangles = new List<int>();
        for (int y = 0; y <= rings; y++)
        {
            float polar = y / (float)rings * Mathf.PI;
            for (int x = 0; x <= segments; x++)
            {
                float azimuth = x / (float)segments * Mathf.PI * 2f;
                vertices.Add(new Vector3(Mathf.Sin(polar) * Mathf.Cos(azimuth), Mathf.Cos(polar), Mathf.Sin(polar) * Mathf.Sin(azimuth)) * 0.5f);
            }
        }
        for (int y = 0; y < rings; y++)
        for (int x = 0; x < segments; x++)
        {
            int a = y * (segments + 1) + x, b = a + segments + 1;
            triangles.AddRange(new[] { a, b, a + 1, a + 1, b, b + 1 });
        }
        var mesh = new Mesh { name = "Holo Sphere", hideFlags = HideFlags.HideAndDontSave };
        mesh.SetVertices(vertices);
        mesh.SetTriangles(triangles, 0);
        mesh.SetNormals(vertices.ConvertAll(v => v.normalized));
        return mesh;
    }
}
