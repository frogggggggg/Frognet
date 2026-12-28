using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

// Currents (the user: "speed vortex current things that are kind of like highways", "whirlpool slingshots for traveling
// super fast"): on top of the blood's flow, for small things only (Organism.Fluid, swarm agents, antibodies; cells,
// chunks and white cells take the plain flow, else they'd fly about).
// - Streams: StreamCount spiral jet streams round the whole loop (real arteries carry helical flow), fixed to the wall:
//   at wall position S a stream's core is StreamDepth x the tube's radius out, at angle theta0 + turn x S round the
//   centreline. Within ~StreamCore of the core: StreamSpeed along its spiral + a pull back into the core.
// - Whirlpools: VortexCount spinning discs drifting with the blood (S = S0 + the blood's advance at their depth x Clock:
//   closed form, so saves need nothing), each a Rankine vortex (solid core VortexCore, 1/r outside, gone by VortexReach,
//   a disc VortexHeight thick) with a weak pull in. Ride the core, steer out: the current fades and you keep its speed
//   (Organism's catch / Thrust's carry): the slingshot.
// Drawn in two procedural passes (Hidden/Currents, no vertex buffers):
// - Solid 3D Z-buffered warping metaball figures + beaded 3D wormhole portal rings flowing through each current.
// - Translucent sculptural undulating tunnel walls with ray-parallax domain-warped cel fluid + breach suction streaks.
public partial class Vessel
{
    public const int StreamCount = 3, VortexCount = 10;
    const float StreamSpeed = 85f, VortexCore = 24f, VortexReach = 160f; // the rest: CurrentsMath
    const float CurrentsDrawDistance = 1600f;
    // Matches Currents.shader's procedural counts.
    const int StreamTubeRings = 224, StreamTubeSides = 48, StreamTubeQuads = StreamTubeRings * StreamTubeSides;
    const int VortexTubeRings = 88, VortexTubeSides = 40, VortexTubeQuads = VortexTubeRings * VortexTubeSides;
    const int BlobQuads = 160; // 320-tri subdivided icosphere (N=4) = 960 verts = 160 * 6
    const int StreamBlobs = 68, VortexBlobs = 44;
    const int StreamRings = 18, StreamRingQuads = 64 * 10;
    const int VortexRings = 8, VortexRingQuads = 56 * 8;
    const int BreachStreaks = 96, BreachSeg = 4, StreakPerBreach = BreachStreaks * BreachSeg;

    // Streams: x theta0, y depth (x the tube's radius), z turn (rad per m of S), w speed.
    readonly Vector4[] _streams = new Vector4[StreamCount];
    // Whirlpools in the wall frame: x S0, y depth (x radius), z theta; axis in the local (along, outward, round) frame.
    readonly Vector4[] _vortexHome = new Vector4[VortexCount], _vortexAxis = new Vector4[VortexCount];
    // ... and in the world now (UpdateCurrents): centre + core, axis + reach.
    readonly Vector4[] _vortexAt = new Vector4[VortexCount], _vortexDir = new Vector4[VortexCount];
    readonly Vector4[] _curBreachPos = new Vector4[BreachSlots], _curBreachDir = new Vector4[BreachSlots];
    double _currentsClock = double.NaN, _currentsWallS = double.NaN;

    static readonly int StreamsId = Shader.PropertyToID("_CurStreams"), VortexAtId = Shader.PropertyToID("_CurVortexAt"),
                        VortexDirId = Shader.PropertyToID("_CurVortexDir"), CurCameraId = Shader.PropertyToID("_CurCamera"),
                        BreachCurPosId = Shader.PropertyToID("_CurBreachPos"), BreachCurDirId = Shader.PropertyToID("_CurBreachDir"),
                        CurPassId = Shader.PropertyToID("_CurPass"), CurZWriteId = Shader.PropertyToID("_CurZWrite"),
                        CurCullId = Shader.PropertyToID("_CurCull");
    [System.NonSerialized] Material _currentsSolidMaterial, _currentsWallMaterial;
    [System.NonSerialized] MaterialPropertyBlock _currentsProps;

    /// <summary>The currents' velocity at p (streams + whirlpools; zero without a vessel). Only for small things:
    /// added to the flow by Organism, the swarm, antibodies.</summary>
    public static Vector3 CurrentAt(Vector3 p) => s_active ? s_active.Current(p) : Vector3.zero;

    // From the vessel's rng after everything else it draws (its order is the world).
    void BuildCurrents(System.Random rng)
    {
        for (int k = 0; k < StreamCount; k++)
        {
            int turns = 3 + rng.Next(4); // whole turns round the loop: no seam
            float dir = rng.NextDouble() < 0.5 ? -1f : 1f;
            _streams[k] = new Vector4((k + (float)rng.NextDouble() * 0.5f) / StreamCount * 2f * Mathf.PI, 0.3f + 0.4f * (float)rng.NextDouble(),
                                      dir * turns * 2f * Mathf.PI / circumference, StreamSpeed);
        }
        for (int k = 0; k < VortexCount; k++)
        {
            float S0 = (k + 0.2f + 0.6f * (float)rng.NextDouble()) / VortexCount * circumference;
            _vortexHome[k] = new Vector4(S0, 0.15f + 0.6f * (float)rng.NextDouble(), (float)rng.NextDouble() * 2f * Mathf.PI, 0f);
            // Mostly across the flow (a wheel the stream runs past), tilted at random.
            Vector3 axis = new Vector3((float)rng.NextDouble() * 0.6f - 0.3f, (float)rng.NextDouble() * 2f - 1f, (float)rng.NextDouble() * 2f - 1f).normalized;
            _vortexAxis[k] = axis;
        }
        // Findable: the first stream winds close round the centreline (a highway down the middle), and the first whirlpool
        // sits on the centreline just ahead of the start (S 0 at clock 0), drifting with the centre blood as you do.
        _streams[0].y = 0.1f;
        _vortexHome[0] = new Vector4(350f, 0.01f, 0f, 0f);
        _currentsClock = double.NaN;
    }

    // Whirlpools' world centres and axes now (they drift with the blood at their depth); recomputed whenever Clock / wallS changes.
    void UpdateCurrents()
    {
        double clock = Clock, wallS = WallSAt(clock);
        if (clock == _currentsClock && wallS == _currentsWallS) return;
        _currentsClock = clock;
        _currentsWallS = wallS;
        for (int k = 0; k < VortexCount; k++)
        {
            Vector4 home = _vortexHome[k];
            float depth = home.y;
            double S = home.x + centreSpeed * (1f - Lag(depth)) * clock; // the blood advances S at v0 (1 - lag) in the wall frame
            S = Repeat(S, circumference);
            float a = RadiusAt((float)S), r = depth * a;
            float phi = (float)(Repeat(S - wallS, circumference) / _R);
            Vector3 c = FromTube(phi, r, home.z);
            // The local frame there: along (downstream), outward (from the centreline), round (theta).
            Vector3 radial = _e1 * Mathf.Cos(phi) + _e2 * Mathf.Sin(phi);
            Vector3 along = Vector3.Cross(_axis, radial);
            Vector3 outward = radial * Mathf.Cos(home.z) + _axis * Mathf.Sin(home.z);
            Vector3 round = Vector3.Cross(outward, along);
            Vector4 ax = _vortexAxis[k];
            Vector3 n = (along * ax.x + outward * ax.y + round * ax.z).normalized;
            _vortexAt[k] = new Vector4(c.x, c.y, c.z, VortexCore);
            _vortexDir[k] = new Vector4(n.x, n.y, n.z, VortexReach);
        }
    }

    Vector3 Current(Vector3 p)
    {
        if (!_built) return Vector3.zero;
        UpdateCurrents();
        Tube t = ToTube(p);
        float a = RadiusAt(t.S);
        float3 v = CurrentsMath.Streams(_streams, StreamCount, t.S, t.r, t.theta, t.along, t.outward, a);
        v += CurrentsMath.Vortices(_vortexAt, _vortexDir, VortexCount, p);
        return v;
    }

    /// <summary>The currents as data for a Burst job (the swarm owns the copy): StreamCount streams, then VortexCount x
    /// (centre + core, axis + reach), then BreachSlots x (pos + openRadius, normal + suction01).</summary>
    public void CurrentsData(ref NativeArray<float4> table)
    {
        int n = StreamCount + VortexCount * 2 + BreachSlots * 2;
        if (!table.IsCreated || table.Length != n)
        {
            if (table.IsCreated) table.Dispose();
            table = new NativeArray<float4>(n, Allocator.Persistent);
        }
        UpdateCurrents();
        for (int k = 0; k < StreamCount; k++) table[k] = _streams[k];
        for (int k = 0; k < VortexCount; k++)
        {
            table[StreamCount + k * 2] = _vortexAt[k];
            table[StreamCount + k * 2 + 1] = _vortexDir[k];
        }
        int bBase = StreamCount + VortexCount * 2;
        for (int k = 0; k < BreachSlots; k++)
        {
            Vector4 bp = _breachPosBuf[k], bn = _breachNormalBuf[k], bs = _breachStateBuf[k];
            table[bBase + k * 2] = new float4(bp.x, bp.y, bp.z, bn.w);
            table[bBase + k * 2 + 1] = new float4(bn.x, bn.y, bn.z, bs.w);
        }
    }

    // Two-pass wormhole draw: Z-buffered 3D warping metaball figures + 3D portal rings, then translucent tunnel walls + breach streaks.
    void DrawCurrents(Tube cam)
    {
        if (!_built || !SimulationTicker.HasCamera) return;
        float show = 1f - _focus;
        if (show <= 0.01f) return; // off in focus mode
        if (!_currentsSolidMaterial || !_currentsWallMaterial)
        {
            Shader s = Shader.Find("Hidden/Currents");
            if (!s) return;
            if (!_currentsSolidMaterial)
            {
                _currentsSolidMaterial = new Material(s) { hideFlags = HideFlags.DontSave, renderQueue = (int)RenderQueue.Transparent };
                _currentsSolidMaterial.SetFloat(CurPassId, 1f);
                _currentsSolidMaterial.SetFloat(CurZWriteId, 1f);
                _currentsSolidMaterial.SetFloat(CurCullId, (float)CullMode.Back);
            }
            if (!_currentsWallMaterial)
            {
                _currentsWallMaterial = new Material(s) { hideFlags = HideFlags.DontSave, renderQueue = (int)RenderQueue.Transparent + 1 };
                _currentsWallMaterial.SetFloat(CurPassId, 0f);
                _currentsWallMaterial.SetFloat(CurZWriteId, 0f);
                _currentsWallMaterial.SetFloat(CurCullId, (float)CullMode.Off);
            }
        }
        _currentsProps ??= new MaterialPropertyBlock();
        UpdateCurrents();
        Vector3 cp = SimulationTicker.CameraPosition;
        for (int k = 0; k < VortexCount; k++) // far whirlpools draw nothing (w = 0)
        {
            Vector4 at = _vortexAt[k];
            if (((Vector3)at - cp).sqrMagnitude > CurrentsDrawDistance * CurrentsDrawDistance) at.w = 0f;
            s_vortexAt[k] = at;
        }
        for (int k = 0; k < BreachSlots; k++)
        {
            Vector4 bp = _breachPosBuf[k], bn = _breachNormalBuf[k], bs = _breachStateBuf[k];
            float openR = bn.w;
            if (openR <= 2f || bs.w <= 0.01f || ((Vector3)bp - cp).sqrMagnitude > CurrentsDrawDistance * CurrentsDrawDistance) openR = 0f;
            _curBreachPos[k] = new Vector4(bp.x, bp.y, bp.z, openR);
            _curBreachDir[k] = new Vector4(bn.x, bn.y, bn.z, bs.w);
        }
        _currentsProps.SetVectorArray(StreamsId, _streams);
        _currentsProps.SetVectorArray(VortexAtId, s_vortexAt);
        _currentsProps.SetVectorArray(VortexDirId, _vortexDir);
        _currentsProps.SetVectorArray(BreachCurPosId, _curBreachPos);
        _currentsProps.SetVectorArray(BreachCurDirId, _curBreachDir);
        _currentsProps.SetVector(CurCameraId, new Vector4(cam.S, RadiusAt(cam.S), (float)_wallS, show));

        var bounds = new Bounds(cp, Vector3.one * (CurrentsDrawDistance * 2f));
        int solidQuads = StreamCount * (StreamBlobs * BlobQuads + StreamRings * StreamRingQuads)
                       + VortexCount * (VortexBlobs * BlobQuads + VortexRings * VortexRingQuads);
        var rpSolid = new RenderParams(_currentsSolidMaterial)
        {
            matProps = _currentsProps, shadowCastingMode = ShadowCastingMode.Off, receiveShadows = false,
            worldBounds = bounds,
        };
        Graphics.RenderPrimitives(rpSolid, MeshTopology.Triangles, solidQuads * 6);

        int wallQuads = StreamCount * StreamTubeQuads + VortexCount * VortexTubeQuads + BreachSlots * StreakPerBreach;
        var rpWall = new RenderParams(_currentsWallMaterial)
        {
            matProps = _currentsProps, shadowCastingMode = ShadowCastingMode.Off, receiveShadows = false,
            worldBounds = bounds,
        };
        Graphics.RenderPrimitives(rpWall, MeshTopology.Triangles, wallQuads * 6);
    }

    void CleanupCurrents()
    {
        if (_currentsSolidMaterial) { Destroy(_currentsSolidMaterial); _currentsSolidMaterial = null; }
        if (_currentsWallMaterial) { Destroy(_currentsWallMaterial); _currentsWallMaterial = null; }
    }

    static readonly Vector4[] s_vortexAt = new Vector4[VortexCount]; // static-ok: scratch, rewritten every draw

    /// <summary>Stream k spine, downstream tangent and outward normal at wall arc S for camera-window radius camRadius (editor/debug).</summary>
    public bool DebugStream(int k, float S, float camRadius, out Vector3 spine, out Vector3 tangent, out Vector3 outward)
    {
        if (!_built || k < 0 || k >= StreamCount) { spine = tangent = outward = default; return false; }
        Vector4 s = _streams[k];
        spine = StreamSpineAt(s, S, camRadius, out outward);
        Vector3 ahead = StreamSpineAt(s, S + 2f, camRadius, out _);
        tangent = (ahead - spine).normalized;
        return true;
    }

    Vector3 StreamSpineAt(Vector4 s, float S, float camRadius, out Vector3 outward)
    {
        float phi = (S - (float)WallSAt(Clock)) / _R;
        float theta = s.x + s.z * S;
        float a = RadiusAt(S);
        float r = s.y * (a > 1f ? a : camRadius);
        Vector3 radial = _e1 * Mathf.Cos(phi) + _e2 * Mathf.Sin(phi);
        outward = radial * Mathf.Cos(theta) + _axis * Mathf.Sin(theta);
        return _centre + radial * _R + outward * r;
    }

    /// <summary>Whirlpool k live world centre, spin axis, core radius and outer reach (editor/debug).</summary>
    public bool DebugVortex(int k, out Vector3 centre, out Vector3 axis, out float core, out float reach)
    {
        if (!_built || k < 0 || k >= VortexCount) { centre = axis = default; core = reach = 0f; return false; }
        UpdateCurrents();
        Vector4 at = _vortexAt[k], dir = _vortexDir[k];
        centre = at;
        core = at.w;
        axis = ((Vector3)dir).normalized;
        reach = dir.w;
        return core > 0f;
    }
}

/// <summary>The currents' maths, shared by the vessel (main thread) and FlowField (Burst): keep them one.</summary>
public static class CurrentsMath
{
    public const float StreamCore = 32f, StreamPull = 14f, VortexHeight = 45f, VortexSpeed = 110f, VortexPull = 6f;

    // Spiral streams: the core at (depth x a, theta0 + turn x S) in the cross-section; StreamSpeed along the spiral and a
    // pull back to the core, falling off as a gaussian of the distance to it.
    public static float3 Stream(float4 s, float S, float r, float theta, float3 along, float3 outward, float a)
    {
        float rs = s.y * a;
        if (math.abs(r - rs) > StreamCore * 3f) return 0f; // can't be within reach of the core: skip the trig (most agents)
        float dth = s.x + s.z * S - theta;
        float c = math.cos(dth), sn = math.sin(dth);
        float3 round = math.cross(outward, along);
        float3 toCore = outward * (rs * c - r) + round * (rs * sn);
        float d2 = math.dot(toCore, toCore), f = math.exp(-d2 / (StreamCore * StreamCore));
        if (f < 1e-3f) return 0f;
        float3 roundAtCore = round * c - outward * sn;
        float3 tangent = math.normalize(along + roundAtCore * (rs * s.z));
        return tangent * (s.w * f) + toCore * (StreamPull * f / StreamCore);
    }

    public static float3 Streams(Vector4[] streams, int n, float S, float r, float theta, float3 along, float3 outward, float a)
    {
        float3 v = 0f;
        for (int k = 0; k < n; k++) v += Stream(streams[k], S, r, theta, along, outward, a);
        return v;
    }

    // A whirlpool: Rankine (solid inside the core, 1/r outside), faded out by the reach, a disc VortexHeight thick; a weak
    // pull in and onto the disc.
    public static float3 Vortex(float4 at, float4 dir, float3 p)
    {
        if (at.w <= 0f) return 0f;
        float3 n = dir.xyz, d = p - at.xyz;
        float h = math.dot(d, n);
        float3 q = d - n * h;
        float rq = math.length(q), reach = dir.w, core = at.w;
        if (rq > reach || rq < 1e-3f || math.abs(h) > VortexHeight * 2.5f) return 0f;
        float3 inward = -q / rq;
        float tang = rq < core ? rq / core : core / rq;
        float fall = (1f - math.smoothstep(reach * 0.5f, reach, rq)) * math.exp(-(h * h) / (VortexHeight * VortexHeight));
        return math.cross(n, -inward) * (VortexSpeed * tang * fall) + inward * (VortexPull * fall * math.saturate(rq / core))
               - n * (math.clamp(h / VortexHeight, -1f, 1f) * VortexPull * fall);
    }

    public static float3 Vortices(Vector4[] at, Vector4[] dir, int n, float3 p)
    {
        float3 v = 0f;
        for (int k = 0; k < n; k++) v += Vortex(at[k], dir[k], p);
        return v;
    }
}
