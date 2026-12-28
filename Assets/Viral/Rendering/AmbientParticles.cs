using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// What hangs in the blood around a camera, in two layers drawn by one shader (one draw each, no per-speck CPU work: the
/// shader wraps every speck into a box following the camera, carried by the flow, `_FlowOffset`):
/// <list type="bullet">
/// <item><b>Specks</b>: many tiny ones smeared along the player's motion for a sense of speed, faded in only while the
/// player moves through the blood fast (driven by the player, so orbiting the camera doesn't set them off).</item>
/// </list>
/// Pushed aside and swirled by the player's wake and blown out by pulses (World/Stir: dashes, landings, slams,
/// bursts): the world reacts to you.
/// </summary>
public class AmbientParticles : MonoBehaviour
{
    [Tooltip("Camera the field surrounds. Empty: a camera on this object, else the main camera.")]
    public Camera target;
    [Tooltip("Whose speed shows and smears the specks. Empty: the player (VirusMovement), else the camera.")]
    public Transform speedSource;

    const int Layer = 1; // TransparentFX, so depth-stamping features can leave them out
    const float NearFade = 0.4f, SoftDistance = 0.4f, StreakTime = 0.05f, MaxStreak = 2f, VelocityResponse = 15f;
    const float FadeIn = 0.15f, FadeOut = 0.5f;

    // One layer's look. visibleFrom < 0: always shown; else faded in between visibleFrom and visibleFull m/s through the blood.
    struct Look
    {
        public int count, seed;
        public float box, sizeMin, sizeMax, sizeBias, plasmaFraction, opacity, drift, wobble, visibleFrom, visibleFull, idle;
        public Color speck, plasma;
    }

    static readonly Look[] Looks = // static-ok: constant settings
    {
        // Specks: speed lines, and a faint hang of them at rest (the user: "barely ever show up" when shown only past 10 m/s).
        new Look { count = 2500, seed = 20260922, box = 24f, sizeMin = 0.006f, sizeMax = 0.06f, sizeBias = 5f, plasmaFraction = 0.25f,
                   opacity = 0.7f, drift = 0.15f, wobble = 0.08f, visibleFrom = 3f, visibleFull = 12f, idle = 0.35f,
                   speck = new Color(0.55f, 0.04f, 0.05f, 0.9f), plasma = new Color(0.95f, 0.62f, 0.5f, 0.45f) },
        // (An always-on "motes" layer of plasma flecks was tried 2026-11-14: the user found it silly-looking and the
        // screen "crazy filled" once they streaked in motion. Don't add a permanent floating-fleck layer.)
    };

    static readonly int BoxId = Shader.PropertyToID("_Box"), NearFadeId = Shader.PropertyToID("_NearFade"),
                        SoftId = Shader.PropertyToID("_SoftDistance"), SizeMinId = Shader.PropertyToID("_SizeMin"),
                        SizeMaxId = Shader.PropertyToID("_SizeMax"), SizePowerId = Shader.PropertyToID("_SizePower"),
                        DriftId = Shader.PropertyToID("_Drift"), WobbleId = Shader.PropertyToID("_Wobble"),
                        StreakId = Shader.PropertyToID("_StreakTime"), MaxStreakId = Shader.PropertyToID("_MaxStreak"),
                        OpacityId = Shader.PropertyToID("_Opacity"), PlasmaFractionId = Shader.PropertyToID("_PlasmaFraction"),
                        SpeckColorId = Shader.PropertyToID("_SpeckColor"), PlasmaColorId = Shader.PropertyToID("_PlasmaColor"),
                        CamVelId = Shader.PropertyToID("_CamVel"), FlowOffsetId = Shader.PropertyToID("_FlowOffset"),
                        FlowVelId = Shader.PropertyToID("_FlowVel");

    [System.NonSerialized] Mesh[] _meshes;
    [System.NonSerialized] MaterialPropertyBlock[] _props;
    [System.NonSerialized] float[] _visible;
    Material _material;
    Vector3 _lastPos, _velocity, _flowOffset;
    Rigidbody _body;
    Transform _bodyOf;
    bool _searched, _seeded;

    void OnDisable()
    {
        _seeded = false;
        if (_visible != null) System.Array.Clear(_visible, 0, _visible.Length);
    }

    void OnDestroy()
    {
        if (_meshes != null) foreach (Mesh m in _meshes) if (m) Destroy(m);
        if (_material) Destroy(_material);
    }

    void LateUpdate()
    {
        Camera cam = target ? target : TryGetComponent(out Camera own) ? own : Camera.main;
        if (!cam || !Ready()) return;
        Stir.Refresh();

        // The player's velocity (the camera's without one), smoothed: this shows and smears the specks.
        float dt = Time.deltaTime;
        Vector3 pos = cam.transform.position;
        if (!speedSource && !_searched)
        {
            _searched = true;
            VirusMovement player = VirusMovement.Local;
            if (player) speedSource = player.transform;
        }
        Transform src = speedSource ? speedSource : cam.transform;
        if (_bodyOf != src)
        {
            _bodyOf = src;
            _body = src.GetComponentInParent<Rigidbody>();
            _seeded = false;
        }
        if (dt > 0f)
        {
            Vector3 raw = _body && !_body.isKinematic ? _body.linearVelocity : _seeded ? (src.position - _lastPos) / dt : Vector3.zero;
            _velocity = Vector3.Lerp(_velocity, raw, 1f - Mathf.Exp(-VelocityResponse * dt));
        }
        _lastPos = src.position;
        _seeded = true;

        // Everything rides the blood (Vessel): carried by its flow round the camera, wrapped in the box (the offset is
        // wrapped by the shader per layer; kept bounded here).
        Vector3 flow = Vessel.FlowAt(pos);
        _flowOffset += flow * dt;
        const float Wrap = 24f * 30f; // a multiple of every layer's box
        _flowOffset = new Vector3(Mathf.Repeat(_flowOffset.x, Wrap), Mathf.Repeat(_flowOffset.y, Wrap), Mathf.Repeat(_flowOffset.z, Wrap));
        float through = (_velocity - flow).magnitude;

        for (int i = 0; i < Looks.Length; i++)
        {
            Look look = Looks[i];
            float goal = look.visibleFrom < 0f ? 1f : Mathf.Max(look.idle, Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(look.visibleFrom, look.visibleFull, through)));
            _visible[i] = Mathf.MoveTowards(_visible[i], goal, dt / (goal > _visible[i] ? FadeIn : FadeOut));
            if (_visible[i] <= 0.001f) continue;
            MaterialPropertyBlock props = _props[i];
            props.SetFloat(OpacityId, look.opacity * _visible[i]);
            props.SetVector(CamVelId, _velocity);
            props.SetVector(FlowOffsetId, _flowOffset);
            props.SetVector(FlowVelId, flow);
            var rp = new RenderParams(_material)
            {
                camera = cam, layer = Layer, matProps = props, shadowCastingMode = ShadowCastingMode.Off, receiveShadows = false,
                worldBounds = new Bounds(pos, Vector3.one * (look.box * 1.5f)),
            };
            Graphics.RenderMesh(rp, _meshes[i], 0, Matrix4x4.identity);
        }
    }

    bool Ready()
    {
        if (!_material)
        {
            Shader s = Shader.Find("Hidden/AmbientParticles");
            if (!s) return false;
            _material = new Material(s) { hideFlags = HideFlags.DontSave };
        }
        if (_props == null || _props.Length != Looks.Length) // a play-mode recompile keeps the material but not these
        {
            _props = new MaterialPropertyBlock[Looks.Length];
            _visible = new float[Looks.Length];
            for (int i = 0; i < Looks.Length; i++)
            {
                Look l = Looks[i];
                var p = _props[i] = new MaterialPropertyBlock();
                p.SetFloat(BoxId, l.box);
                p.SetFloat(NearFadeId, NearFade);
                p.SetFloat(SoftId, SoftDistance);
                p.SetFloat(SizeMinId, l.sizeMin);
                p.SetFloat(SizeMaxId, l.sizeMax);
                p.SetFloat(SizePowerId, l.sizeBias);
                p.SetFloat(DriftId, l.drift);
                p.SetFloat(WobbleId, l.wobble);
                p.SetFloat(StreakId, StreakTime);
                p.SetFloat(MaxStreakId, MaxStreak);
                p.SetFloat(PlasmaFractionId, l.plasmaFraction);
                p.SetColor(SpeckColorId, l.speck);
                p.SetColor(PlasmaColorId, l.plasma);
            }
        }
        if (_meshes == null || _meshes.Length != Looks.Length) _meshes = new Mesh[Looks.Length];
        for (int i = 0; i < Looks.Length; i++) if (!_meshes[i]) _meshes[i] = Build(Looks[i].count, Looks[i].seed);
        return true;
    }

    // One quad per speck: all four corners carry the speck's home (0..1 in the box) and randoms.
    static Mesh Build(int count, int seed)
    {
        int v = count * 4;
        var home = new Vector3[v];
        var corner = new Vector2[v];
        var rnd = new Vector2[v];
        var tris = new int[count * 6];
        var random = new System.Random(seed);
        Vector2[] corners = { new Vector2(-1, -1), new Vector2(1, -1), new Vector2(1, 1), new Vector2(-1, 1) };
        for (int i = 0; i < count; i++)
        {
            var h = new Vector3((float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble());
            var r = new Vector2((float)random.NextDouble(), (float)random.NextDouble());
            for (int k = 0; k < 4; k++) { home[i * 4 + k] = h; corner[i * 4 + k] = corners[k]; rnd[i * 4 + k] = r; }
            int b = i * 4, t = i * 6;
            tris[t] = b; tris[t + 1] = b + 1; tris[t + 2] = b + 2;
            tris[t + 3] = b; tris[t + 4] = b + 2; tris[t + 5] = b + 3;
        }
        var mesh = new Mesh { name = "Ambient Particles", hideFlags = HideFlags.DontSave };
        mesh.SetVertices(home);
        mesh.SetUVs(0, corner);
        mesh.SetUVs(1, rnd);
        mesh.SetTriangles(tris, 0, false);
        mesh.bounds = new Bounds(Vector3.one * 0.5f, Vector3.one); // drawn with explicit world bounds
        return mesh;
    }
}
