using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Platelets: spiky stars zooming along the vessel's outer layers. Scenery, all on the GPU: each platelet is a seed;
/// Platelets.compute places it (tube coordinates from the seed + vessel clock), culls it and lists it for one of two
/// indirect draws (near / far mesh); the vertex stage shapes it from the seed off one template mesh (body + Spikes
/// tendrils, some missing). The field wraps in a window round the camera (phi x theta, whole fractions of a turn);
/// rates are quantized to whole windows per Period, so positions come from (clock mod period) with no float creep.
/// Fades by the far field's rules (FarField's constants, mirrored in Platelets.compute).
/// Cost: a compute thread per platelet per frame (~170k at 1600 m), two indirect draws, vertices only for the few
/// thousand visible. Nothing beyond the draw distance from the band, in focus mode or without a Vessel.
/// </summary>
public class Platelets : MonoBehaviour
{
    /// <summary>Tendrils per platelet in the mesh (the shader's SPIKES); some are dropped per platelet.</summary>
    public const int Spikes = 8;
    const double Period = 4096.0; // seconds after which the field repeats exactly

    [Tooltip("Custom/Platelets.")] public Shader shader;
    [Tooltip("Platelets.compute: places and culls them.")] public ComputeShader place;

    // Field: per 1000 m² of band (inner side; outer up to ~2x sparser), depth in from the nominal wall (the wall's folds
    // + relief stand ~110 m in), more hug the wall above DepthBias 1. Look: body radius (tendrils reach ~4x), colours.
    // Motion: own speed downstream (m/s), lane weave (m), tumble (rad/s), tendril sway.
    const float Density = 6.2f, DepthBias = 1.85f, Rim = 0.45f, Weave = 4f, Sway = 0.25f, LodPixels = 40f;
    static readonly Vector2 Depth = new Vector2(85f, 340f), Size = new Vector2(0.9f, 2.2f), Speed = new Vector2(10f, 35f),
                            Tumble = new Vector2(0.2f, 1.2f);
    static readonly Color BodyColor = new Color(0.97f, 0.74f, 0.6f, 1f), Shade = new Color(0.72f, 0.4f, 0.34f, 1f);
    const float Reach = 4.4f; // tendril reach in body radii (frustum bounds, LOD)
    const float Solid = 1.4f; // the body with its bulges (what pixel size and fading go by: tendrils are mostly air)
    const int MaxCount = 262144;

    static Mesh s_near, s_far;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => s_near = s_far = null; // rebuilt on demand

    Material _material;
    [System.NonSerialized] MaterialPropertyBlock _nearProps, _farProps;
    GraphicsBuffer _posed, _visible, _args;
    [System.NonSerialized] uint[] _argsData; // index counts; re-uploaded each frame to zero the instance counts
    int _capacity, _kernel = -1, _count;
    FarField _far;
    readonly Plane[] _planes = new Plane[6];
    readonly Vector4[] _planeVectors = new Vector4[6];
    readonly Vector4[] _breachPos = new Vector4[Vessel.BreachSlots];
    readonly Vector4[] _breachNormal = new Vector4[Vessel.BreachSlots];
    readonly Vector4[] _breachState = new Vector4[Vessel.BreachSlots];
    readonly Vector4[] _breachTiming = new Vector4[Vessel.BreachSlots];
    Camera _camera;
    bool _broken;

    static readonly int PosedId = Shader.PropertyToID("_Posed"), VisibleId = Shader.PropertyToID("_Visible"),
                        ArgsId = Shader.PropertyToID("_Args"), GroupBaseId = Shader.PropertyToID("_GroupBase"),
                        BreachCountId = Shader.PropertyToID("_BreachCount"), BreachPosId = Shader.PropertyToID("_BreachPos"),
                        BreachNormalId = Shader.PropertyToID("_BreachNormal"), BreachStateId = Shader.PropertyToID("_BreachState"),
                        BreachTimingId = Shader.PropertyToID("_BreachTiming"),
                        CountId = Shader.PropertyToID("_Count"), PlanesId = Shader.PropertyToID("_Planes"),
                        CameraPosId = Shader.PropertyToID("_CameraPos"), VesselCId = Shader.PropertyToID("_VesselC"),
                        VesselE1Id = Shader.PropertyToID("_VesselE1"), VesselE2Id = Shader.PropertyToID("_VesselE2"),
                        VesselAId = Shader.PropertyToID("_VesselA"), WindowId = Shader.PropertyToID("_Window"),
                        PhaseId = Shader.PropertyToID("_Phase"), CamTubeId = Shader.PropertyToID("_CamTube"),
                        FlowId = Shader.PropertyToID("_Flow"), BandId = Shader.PropertyToID("_Band"),
                        ShapeId = Shader.PropertyToID("_Shape"), TumbleId = Shader.PropertyToID("_Tumble"),
                        RangeId = Shader.PropertyToID("_Range"), ThinId = Shader.PropertyToID("_Thin"), RadiusTexId = Shader.PropertyToID("_RadiusTex"),
                        ColorId = Shader.PropertyToID("_Color"), DeepColorId = Shader.PropertyToID("_DeepColor"),
                        RimId = Shader.PropertyToID("_Rim"), SwayId = Shader.PropertyToID("_Sway");

    void OnDisable() => Release();

    void OnDestroy()
    {
        Release();
        if (_material) Destroy(_material);
    }

    void ReleaseStream()
    {
        _posed?.Release();
        _visible?.Release();
        _args?.Release();
        _posed = _visible = _args = null;
        _capacity = 0;
    }

    void Release() => ReleaseStream();

    void LateUpdate()
    {
        Vessel vessel = Vessel.Active;
        if (!vessel || !vessel.RadiusTexture) return;
        if (!_camera || !_camera.isActiveAndEnabled) _camera = Camera.main;
        if (!_camera || _camera.orthographic || vessel.PlayerInFocus) return;
        if (!_far) _far = GetComponent<FarField>();
        float reachOut = _far ? _far.distance : 1600f;

        Vector3 cam = _camera.transform.position;
        Vessel.Tube tube = vessel.ToTube(cam);
        int breachCount = Mathf.Min(vessel.ActiveBreachCount, Vessel.BreachSlots);
        bool wantStream = vessel.RadiusAt(tube.S) - tube.r <= reachOut + Depth.y + Weave;
        if (!wantStream && breachCount == 0) return;

        float R = vessel.LoopRadius, window = reachOut * 2.5f;
        float inner = Mathf.Max(R - vessel.MaxRadius, 100f);
        float winPhi = 2f * Mathf.PI / Mathf.Max(1, Mathf.FloorToInt(2f * Mathf.PI * inner / window));
        float lane = Mathf.Max(vessel.radius - (Depth.x + Depth.y) * 0.5f, 50f);
        float winTheta = 2f * Mathf.PI / Mathf.Max(1, Mathf.FloorToInt(2f * Mathf.PI * lane / window));
        _count = wantStream ? Mathf.Clamp(Mathf.RoundToInt(Density * 0.001f * inner * winPhi * lane * winTheta), 0, MaxCount) : 0;
        if (_count == 0 && breachCount == 0) return;
        if (!ReadyBase()) return;

        float pixelScale = FarField.CullView(_camera, _planes, _planeVectors);
        Vector3 C = vessel.LoopCentre, e1 = vessel.E1, e2 = vessel.E2, ax = vessel.Axis;
        int uploadedBreaches = vessel.FillBreachBuffers(_breachPos, _breachNormal, _breachState, _breachTiming);
        place.SetVectorArray(PlanesId, _planeVectors);
        place.SetVector(CameraPosId, new Vector4(cam.x, cam.y, cam.z, pixelScale));
        place.SetVector(VesselCId, new Vector4(C.x, C.y, C.z, R));
        place.SetVector(VesselE1Id, new Vector4(e1.x, e1.y, e1.z, vessel.circumference));
        place.SetVector(VesselE2Id, new Vector4(e2.x, e2.y, e2.z, vessel.WallOffset));
        place.SetVector(VesselAId, new Vector4(ax.x, ax.y, ax.z, vessel.radius));
        place.SetVector(ShapeId, new Vector4(Size.x, Size.y, Speed.x, Speed.y));
        place.SetVector(TumbleId, new Vector4(Tumble.x, Tumble.y, Reach, Solid));
        place.SetVector(RangeId, new Vector4(reachOut, FarField.MinPixels, LodPixels, FarField.EdgeFade));
        place.SetInt(BreachCountId, uploadedBreaches);
        place.SetVectorArray(BreachPosId, _breachPos);
        place.SetVectorArray(BreachNormalId, _breachNormal);
        place.SetVectorArray(BreachStateId, _breachState);
        place.SetVectorArray(BreachTimingId, _breachTiming);

        var bounds = new Bounds(cam, Vector3.one * (reachOut * 2f + 50f));
        if (_count > 0 && EnsureStreamBuffers(_count))
        {
            double tm = Vessel.Repeat(Vessel.Clock, Period) / Period;
            double c = Vessel.Repeat((-Vessel.FrameAngle - tube.phi) / winPhi, 1.0);
            float th = Mathf.Repeat(tube.theta / winTheta, 1f);
            _args.SetData(_argsData);
            place.SetInt(CountId, _count);
            place.SetVector(WindowId, new Vector4(winPhi, winTheta, (float)Period, 0f));
            place.SetVector(PhaseId, new Vector4((float)tm, (float)c, th, Time.time));
            place.SetVector(CamTubeId, new Vector4(tube.phi, tube.theta, 0f, 0f));
            place.SetVector(FlowId, new Vector4(vessel.centreSpeed / R, vessel.profileExponent, 0f, 0f));
            place.SetVector(BandId, new Vector4(Depth.x, Depth.y, DepthBias, Weave));
            place.SetVector(ThinId, new Vector4(FarField.ThinStart, 1f / Mathf.Max(reachOut - FarField.ThinStart, 1f), FarField.ThinKeep, 0.08f));
            place.SetTexture(_kernel, RadiusTexId, vessel.RadiusTexture);
            place.SetBuffer(_kernel, PosedId, _posed);
            place.SetBuffer(_kernel, VisibleId, _visible);
            place.SetBuffer(_kernel, ArgsId, _args);
            place.Dispatch(_kernel, (_count + 63) / 64, 1, 1);

            Graphics.DrawMeshInstancedIndirect(s_near, 0, _material, bounds, _args, 0, _nearProps, ShadowCastingMode.Off, false, 0, _camera);
            Graphics.DrawMeshInstancedIndirect(s_far, 0, _material, bounds, _args, 5 * sizeof(uint), _farProps, ShadowCastingMode.Off, false, 0, _camera);
        }
    }

    Material MakeMaterial(string matName)
    {
        var m = new Material(shader) { name = matName, hideFlags = HideFlags.DontSave, enableInstancing = true };
        m.SetColor(ColorId, BodyColor);
        m.SetColor(DeepColorId, Shade);
        m.SetFloat(RimId, Rim);
        m.SetFloat(SwayId, Sway);
        return m;
    }

    // Everything made lazily and remade if a play-mode script reload wiped the plain fields.
    bool ReadyBase()
    {
        if (_broken) return false;
        if (!_material || _kernel < 0)
        {
            if (!shader) shader = Shader.Find("Custom/Platelets");
            if (!place && ViralBuildAssets.Instance) place = ViralBuildAssets.Instance.platelets;
            if (!shader || !place || !SystemInfo.supportsComputeShaders)
            {
                Debug.LogWarning("Platelets: no shader / compute shader (or no compute support); platelets are off.", this);
                _broken = true;
                return false;
            }
            _kernel = place.FindKernel("Place");
            if (!_material) _material = MakeMaterial("Platelets");
        }
        if (!place.IsSupported(_kernel)) return false; // failed to compile (the import logs why)
        if (!s_near) s_near = BuildMesh("Platelet", 2, 6, new[] { 0f, 0.3f, 0.6f, 0.85f });
        if (!s_far) s_far = BuildMesh("Platelet (far)", 1, 3, new[] { 0f, 0.5f });
        _nearProps ??= new MaterialPropertyBlock();
        _farProps ??= new MaterialPropertyBlock();
        return true;
    }

    bool EnsureStreamBuffers(int count)
    {
        if (_posed == null || _capacity != count)
        {
            ReleaseStream();
            _capacity = count;
            _posed = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, sizeof(float) * 12);
            _visible = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count * 2, sizeof(uint));
            _args = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 10, sizeof(uint));
            _argsData = new uint[] { s_near.GetIndexCount(0), 0, 0, 0, 0, s_far.GetIndexCount(0), 0, 0, 0, 0 };
            _material.SetBuffer(PosedId, _posed);
            _material.SetBuffer(VisibleId, _visible);
            _nearProps.SetInteger(GroupBaseId, 0);
            _farProps.SetInteger(GroupBaseId, count);
        }
        return true;
    }

    // The template every platelet is shaped from: a unit icosphere body (uv 0) plus Spikes tendrils, each 'sides'
    // round at the given rings, closed by a tip vertex. A tendril vertex holds its ring offset in position.xy (tip:
    // z = 1) and (tendril + 1, t along it) in uv; the shader lays it on the tendril.
    static Mesh BuildMesh(string name, int levels, int sides, float[] rings)
    {
        var v = new List<Vector3>();
        var t = new List<int>();
        CellShards.Icosphere(v, t, levels);
        var n = new List<Vector3>(v);
        var uv = new List<Vector2>(new Vector2[v.Count]);
        for (int k = 0; k < Spikes; k++)
        {
            int start = v.Count;
            for (int j = 0; j < rings.Length; j++)
                for (int s = 0; s < sides; s++)
                {
                    float a = s * 2f * Mathf.PI / sides;
                    var p = new Vector3(Mathf.Cos(a), Mathf.Sin(a), 0f);
                    v.Add(p);
                    n.Add(p);
                    uv.Add(new Vector2(k + 1, rings[j]));
                }
            int tip = v.Count;
            v.Add(Vector3.forward);
            n.Add(Vector3.forward);
            uv.Add(new Vector2(k + 1, 1f));
            // Unity's front faces: ring offsets turn from N1 toward N2 = T x N1 (the shader keeps that handedness).
            for (int j = 0; j + 1 < rings.Length; j++)
                for (int s = 0; s < sides; s++)
                {
                    int s1 = (s + 1) % sides;
                    int a0 = start + j * sides + s, b0 = a0 + sides, a1 = start + j * sides + s1, b1 = a1 + sides;
                    t.Add(a0); t.Add(b0); t.Add(a1);
                    t.Add(b0); t.Add(b1); t.Add(a1);
                }
            int last = start + (rings.Length - 1) * sides;
            for (int s = 0; s < sides; s++) { t.Add(last + s); t.Add(tip); t.Add(last + (s + 1) % sides); }
        }
        var mesh = new Mesh { name = name, hideFlags = HideFlags.DontSave };
        mesh.SetVertices(v);
        mesh.SetNormals(n);
        mesh.SetUVs(0, uv);
        mesh.SetTriangles(t, 0, false);
        mesh.bounds = new Bounds(Vector3.zero, Vector3.one * (Reach * 2f)); // drawn with explicit world bounds
        return mesh;
    }
}
