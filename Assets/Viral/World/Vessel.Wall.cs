using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

// Walkable blood vessel inner wall + periodic wall ruptures (breaches) that suck things into the outer abyss while open.
// The wall turns rigidly round Centre about Axis by -(_wallS / R), so static patch MeshColliders attached to _wallRoot
// require no per-frame vertex updates and NavSurface / VirusRope / PurrDiction local poses ride automatically.
public partial class Vessel
{
    public const int BreachSlots = 8, MaxBreaches = 6;

    const int WallPatchPool = 16, PatchGrid = 36;
    const float PatchArc = 140f, PatchDTheta = 0.095f;
    const float RuptureTime = 1.6f, ClotStartAge = 0.65f, PostHealRefillTime = 3.0f;
    const float BreachSuctionReach = 420f, BreachMaxPull = 78f;
    const float BreachPullInterval = 0.12f;

    [Serializable]
    public struct BreachSave
    {
        public int id;
        public double s;
        public float v, radius, age, clot01, heal01;
        public byte stage;
    }

    sealed class Breach
    {
        public int id;
        public double s;
        public float v, radius, age, clot01, heal01;
        public byte stage;
        public Vector3 worldPos, worldNormal, worldAlong, worldAround;
        public float rupture01, openRadius, wallLipRadius, suction01, theta, clotEndAge, refill01;
    }

    static readonly int BreachCountId = Shader.PropertyToID("_WallBreachCount"),
                        BreachPosId = Shader.PropertyToID("_WallBreachPos"),
                        BreachNormalId = Shader.PropertyToID("_WallBreachNormal"),
                        BreachStateId = Shader.PropertyToID("_WallBreachState");

    [SerializeField, HideInInspector] Transform _wallRoot;
    [SerializeField, HideInInspector] Rigidbody _wallRb;
    [SerializeField, HideInInspector] Surface _wallSurface;
    [SerializeField, HideInInspector] MeshCollider[] _patchColliders;
    [SerializeField, HideInInspector] Mesh[] _patchMeshes;

    float[] _wallTexData;
    long[] _patchKeys;
    int[] _patchStamps;
    float[] _patchOpenRadii;

    readonly List<Breach> _breaches = new List<Breach>(MaxBreaches);
    readonly Vector4[] _breachPosBuf = new Vector4[BreachSlots];
    readonly Vector4[] _breachNormalBuf = new Vector4[BreachSlots];
    readonly Vector4[] _breachStateBuf = new Vector4[BreachSlots];
    readonly Vector4[] _breachTimingBuf = new Vector4[BreachSlots];
    readonly List<long> _wantedPatches = new List<long>(WallPatchPool);
    readonly HashSet<long> _wantedPatchSet = new HashSet<long>();
    readonly List<float> _wantedPatchDistSq = new List<float>(WallPatchPool);
    readonly List<Vector3> _nearActorPos = new List<Vector3>(16);

    int _nextBreachId = 1;
    float _nextBreachAt = 10f, _nextBreachPullAt, _nextNetBreachSyncAt;
    int _breachStamp = 1;
    bool _wallPoseSeeded;

    public Surface WallSurface => _wallSurface;
    public int ActiveBreachCount => _breaches.Count;

    public Vector4 WallTiles()
    {
        float around = Mathf.Max(1f, Mathf.Round(2f * Mathf.PI * radius / TileSize.y));
        float perAround = _wallStretch > 0f ? _wallStretch / (2f * Mathf.PI * _R) : 1f;
        float along = Mathf.Max(1f, Mathf.Round(around * perAround / (TileSize.x / TileSize.y)));
        return new Vector4(along, around, around * perAround / along, 0f);
    }

    /// <summary>Velocity of the vessel wall at a world point (the wall turns at -centreSpeed/R - _frameRate round the loop).</summary>
    public Vector3 WallVelocityAt(Vector3 worldPos)
    {
        if (!_built || _R <= 1e-3f) return Vector3.zero;
        Tube t = ToTube(worldPos);
        return t.along * (t.rho * (-centreSpeed / _R - _frameRate));
    }

    void EnsureWallRoot()
    {
        if (!_built) return;
        if (_patchKeys == null || _patchKeys.Length != WallPatchPool)
        {
            _patchKeys = new long[WallPatchPool];
            _patchStamps = new int[WallPatchPool];
            _patchOpenRadii = new float[WallPatchPool];
            for (int i = 0; i < WallPatchPool; i++) { _patchKeys[i] = -1L; _patchStamps[i] = -1; }
        }
        if (_wallRoot)
        {
            if (_wallSurface) _wallSurface.RefreshColliders();
            NetIds.RegisterWall(_wallRoot.gameObject);
            SyncWallTransform();
            return;
        }
        GameObject go = PlayObjects.Make("Vessel Wall", HideFlags.DontSave);
        go.SetActive(false);
        _wallPoseSeeded = false;
        _wallRoot = go.transform;
        _wallRb = go.AddComponent<Rigidbody>();
        _wallRb.isKinematic = true;
        _wallRb.useGravity = false;
        _wallRb.interpolation = RigidbodyInterpolation.None;

        _patchColliders = new MeshCollider[WallPatchPool];
        _patchMeshes = new Mesh[WallPatchPool];
        for (int i = 0; i < WallPatchPool; i++)
        {
            var m = new Mesh { name = "Vessel Wall Patch " + i, hideFlags = HideFlags.DontSave };
            m.MarkDynamic();
            var mc = go.AddComponent<MeshCollider>();
            mc.convex = false;
            mc.enabled = false;
            _patchMeshes[i] = m;
            _patchColliders[i] = mc;
            _patchKeys[i] = -1L;
            _patchStamps[i] = -1;
        }
        _wallSurface = go.AddComponent<Surface>();
        _wallSurface.isCell = false;
        _wallSurface.isVesselWall = true;
        go.SetActive(true);
        _wallSurface.RefreshColliders();
        NetIds.RegisterWall(go);
        SyncWallTransform(false);
    }

    /// <summary>Poses the wall transform/rigidbody at the active Vessel.Clock (used around predicted steps & rollbacks).</summary>
    public void SyncWallAtClock() => SyncWallTransform(false);

    void SyncWallTransform(bool fixedStep = false)
    {
        if (!_wallRoot || _R <= 1e-3f) return;
        Quaternion rot = Quaternion.AngleAxis(-(float)(WallSAt(Clock) / _R) * Mathf.Rad2Deg, _axis);
        _wallRoot.SetPositionAndRotation(_centre, rot);
        if (_wallRb)
        {
            if (StepClock.HasValue || !_wallPoseSeeded || Quaternion.Angle(_wallRb.rotation, rot) > 5f)
            {
                _wallRb.position = _centre;
                _wallRb.rotation = rot;
                _wallPoseSeeded = true;
            }
            else if (fixedStep)
            {
                _wallRb.MovePosition(_centre);
                _wallRb.MoveRotation(rot);
            }
        }
    }

    void DisableWall()
    {
        Shader.SetGlobalInt(BreachCountId, 0);
    }

    void CleanupWall()
    {
        if (_patchMeshes != null)
        {
            for (int i = 0; i < _patchMeshes.Length; i++)
                if (_patchMeshes[i]) Destroy(_patchMeshes[i]);
            _patchMeshes = null;
        }
        if (_wallRoot) Destroy(_wallRoot.gameObject);
        _wallRoot = null;
        _wallRb = null;
        _wallSurface = null;
        _patchColliders = null;
        _wallPoseSeeded = false;
    }

    // ---------------- analytical CPU wall evaluator (matches VesselWall.shader) ----------------

    static uint WrapCell1(int c, int n)
    {
        int m = c % n;
        return (uint)(m < 0 ? m + n : m);
    }

    static uint WallPcg(uint v)
    {
        unchecked
        {
            uint s = v * 747796405u + 2891336453u;
            uint w = ((s >> ((int)(s >> 28) + 4)) ^ s) * 277803737u;
            return (w >> 22) ^ w;
        }
    }

    static Vector2 WallHash2(int cx, int cy, int nx, int ny)
    {
        unchecked
        {
            uint ux = WrapCell1(cx, nx), uy = WrapCell1(cy, ny);
            uint h1 = WallPcg(ux * 374761393u + uy * 668265263u + 0x9e3779b9u);
            uint h2 = WallPcg(h1 ^ 0x85ebca6bu);
            return new Vector2((h1 >> 8) * (1f / 16777216f), (h2 >> 8) * (1f / 16777216f));
        }
    }

    static float WallHash1(int cx, int cy, int nx, int ny)
    {
        unchecked
        {
            uint ux = WrapCell1(cx, nx), uy = WrapCell1(cy, ny);
            uint h = WallPcg(ux * 2246822519u + uy * 3266489917u + 0xc2b2ae35u);
            return (h >> 8) * (1f / 16777216f);
        }
    }

    void SampleRadiusTex(float S, out float a, out float slope, out float warp)
    {
        if (_wallTexData == null || _wallTexData.Length < Samples * 4)
        {
            a = RadiusAt(S);
            slope = SlopeAt(S);
            warp = 0f;
            return;
        }
        float f = Mathf.Repeat(S / circumference, 1f) * Samples - 0.5f;
        int i0 = Mathf.FloorToInt(f);
        float t = f - i0;
        int k0 = ((i0 % Samples) + Samples) % Samples * 4;
        int k1 = (((i0 + 1) % Samples) + Samples) % Samples * 4;
        a = Mathf.Lerp(_wallTexData[k0], _wallTexData[k1], t);
        slope = Mathf.Lerp(_wallTexData[k0 + 1], _wallTexData[k1 + 1], t);
        warp = Mathf.Lerp(_wallTexData[k0 + 2], _wallTexData[k1 + 2], t);
    }

    /// <summary>Converts a position in _wallRoot local space to wall-frame coordinates (S in [0, L), v in [0, 1)).</summary>
    public void LocalToWallSV(Vector3 localPos, out float S, out float v, out float r)
    {
        float h = Vector3.Dot(localPos, _axis);
        Vector3 plane = localPos - _axis * h;
        float x = Vector3.Dot(plane, _e1), y = Vector3.Dot(plane, _e2);
        float rho = Mathf.Sqrt(x * x + y * y);
        float phiLocal = rho > 1e-4f ? Mathf.Atan2(y, x) : 0f;
        S = Mathf.Repeat(phiLocal * _R, circumference);
        float d = rho - _R;
        r = Mathf.Sqrt(d * d + h * h);
        float theta = r > 1e-4f ? Mathf.Atan2(h, d) : 0f;
        if (theta < 0f) theta += 2f * Mathf.PI;
        SampleRadiusTex(S, out float a, out _, out _);
        float q = Mathf.Sqrt(Mathf.Max((_R - a) / Mathf.Max(_R + a, 1f), 1e-6f));
        float th = Mathf.Atan2(q * Mathf.Sin(theta * 0.5f), Mathf.Cos(theta * 0.5f));
        if (th < 0f) th += Mathf.PI;
        v = Mathf.Repeat(th / Mathf.PI, 1f);
    }

    /// <summary>Converts a world-space point into wall-frame coordinates (S, v).</summary>
    public void WorldToWallSV(Vector3 worldPos, out float S, out float v)
    {
        if (!_wallRoot) EnsureWallRoot();
        Vector3 local = _wallRoot ? _wallRoot.InverseTransformPoint(worldPos) : worldPos - _centre;
        ProjectToWallLocal(local, out S, out v, out _, out _);
    }

    void PlaceUndisplacedLocal(float S, float v, out Vector3 localPos, out Vector3 localNormal, out Vector3 localAlong, out Vector3 localAround,
                               out float tileX, out float tileY, out float mptX, out float mptY)
    {
        if (_wallStretch <= 0f || _wallTexData == null) UploadRadius();
        SampleRadiusTex(S, out float a, out float slope, out float warp);
        float q = Mathf.Sqrt(Mathf.Max((_R - a) / Mathf.Max(_R + a, 1f), 1e-6f));
        float piV = Mathf.PI * v;
        float sPi = Mathf.Sin(piV), cPi = q * Mathf.Cos(piV);
        float theta = (Mathf.Abs(sPi) + Mathf.Abs(cPi)) > 1e-6f ? 2f * Mathf.Atan2(sPi, cPi) : 0f;

        float phiLocal = S / _R;
        float cPhi = Mathf.Cos(phiLocal), sPhi = Mathf.Sin(phiLocal);
        float cTh = Mathf.Cos(theta), sTh = Mathf.Sin(theta);
        Vector3 radial = _e1 * cPhi + _e2 * sPhi;
        Vector3 outward = radial * cTh + _axis * sTh;
        float rho = _R + a * cTh;
        localPos = radial * _R + outward * a;
        Vector3 tangent = Vector3.Cross(_axis, radial);
        localNormal = (-outward + tangent * (slope * _R / Mathf.Max(rho, 1f))).normalized;
        localAlong = (tangent * (rho / _R) + outward * slope).normalized;
        localAround = (-radial * sTh + _axis * cTh).normalized;

        Vector4 tiles = WallTiles();
        tileX = (S / circumference + warp) * tiles.x;
        tileY = v * tiles.y;
        float perRound = 2f * Mathf.PI * rho * a / (tiles.y * Mathf.Sqrt(Mathf.Max(_R * _R - a * a, 1f)));
        mptX = perRound * tiles.z;
        mptY = perRound;
    }

    void EvaluateTileShape(float txTile, float tyTile, Vector4 tiles, out float height, out float gradX, out float gradY)
    {
        int ix = Mathf.FloorToInt(txTile), iy = Mathf.FloorToInt(tyTile);
        float fx = txTile - ix, fy = tyTile - iy;
        int nx = Mathf.Max(1, Mathf.RoundToInt(tiles.x)), ny = Mathf.Max(1, Mathf.RoundToInt(tiles.y));
        float d1 = 64f, d2 = 64f;
        float c1x = 8f, c1y = 8f, c2x = 8f, c2y = 8f;
        float cellId = 0f;
        for (int y = -1; y <= 1; y++)
        for (int k = -1; k <= 1; k++)
        {
            Vector2 h2 = WallHash2(ix + k, iy + y, nx, ny);
            float cx = k + 0.2f + 0.6f * h2.x - fx;
            float cy = y + 0.2f + 0.6f * h2.y - fy;
            float d = cx * cx + cy * cy;
            if (d < d1)
            {
                d2 = d1; c2x = c1x; c2y = c1y;
                d1 = d; c1x = cx; c1y = cy;
                cellId = WallHash1(ix + k, iy + y, nx, ny);
            }
            else if (d < d2) { d2 = d; c2x = cx; c2y = cy; }
        }
        d1 = Mathf.Sqrt(d1);
        d2 = Mathf.Sqrt(d2);
        float inv1 = 1f / Mathf.Max(d1, 1e-4f), inv2 = 1f / Mathf.Max(d2, 1e-4f);
        float g1x = -c1x * inv1, g1y = -c1y * inv1;
        float g2x = -c2x * inv2, g2y = -c2y * inv2;

        float edge = d2 - d1;
        float p = Mathf.Clamp01(edge / 0.4f);
        float pillow = p * p * (3f - 2f * p);
        float pillowScale = edge < 0.4f ? 6f * p * (1f - p) / 0.4f : 0f;
        float pGx = pillowScale * (g2x - g1x), pGy = pillowScale * (g2y - g1y);

        float dome = 1f - d1 * d1;
        float dGx = -2f * d1 * g1x, dGy = -2f * d1 * g1y;
        float nr = 0.2f + 0.08f * cellId;
        float nucleus = Mathf.Exp(-(d1 * d1) / (nr * nr));
        float nScale = nucleus * (-2f * d1 / (nr * nr));
        float nGx = nScale * g1x, nGy = nScale * g1y;

        float hVal = pillow * 0.55f + dome * 0.2f + nucleus * 0.45f;
        float hGx = pGx * 0.55f + dGx * 0.2f + nGx * 0.45f;
        float hGy = pGy * 0.55f + dGy * 0.2f + nGy * 0.45f;

        float tau = 2f * Mathf.PI;
        float ky = Mathf.Round(tiles.y / 3f) / tiles.y;
        float kx = Mathf.Round(tiles.x / 6f) / tiles.x;
        float wander = 0.35f * Mathf.Sin(tau * kx * txTile);
        float ph = tau * (ky * tyTile + wander);
        float fold = 0.5f + 0.5f * Mathf.Sin(ph);
        float foldCos = 0.5f * Mathf.Cos(ph);
        float foldGx = foldCos * tau * 0.35f * Mathf.Cos(tau * kx * txTile) * tau * kx;
        float foldGy = foldCos * tau * ky;

        height = WallRelief * hVal + WallFolds * fold;
        gradX = WallRelief * hGx + WallFolds * foldGx;
        gradY = WallRelief * hGy + WallFolds * foldGy;
    }

    static float BreachJag(Vector3 dVec, Vector3 along, Vector3 around, float R)
    {
        float d = dVec.magnitude;
        Vector3 dir = d > 1e-3f ? dVec / d : along;
        float x = Vector3.Dot(dir, along), y = Vector3.Dot(dir, around);
        float ang = (Mathf.Abs(x) + Mathf.Abs(y)) > 1e-5f ? Mathf.Atan2(y, x) : 0f;
        return 1f + 0.11f * Mathf.Sin(ang * 5f + R * 1.37f) + 0.06f * Mathf.Cos(ang * 9f - R * 2.19f);
    }

    /// <summary>Evaluates the displaced vessel wall surface in _wallRoot local coordinates at wall-frame (S, v).</summary>
    public void EvalWallLocal(float S, float v, out Vector3 localPos, out Vector3 localNormal)
    {
        PlaceUndisplacedLocal(S, v, out Vector3 p0, out Vector3 n0, out Vector3 along, out Vector3 around,
                              out float txTile, out float tyTile, out float mptX, out float mptY);
        Vector4 tiles = WallTiles();
        Vector3 rimGrad = Vector3.zero;
        float rimBump = 0f, dropDepth = 0f, reliefAtten = 1f;
        // Apply breach cell-healing warp, swollen rim bump, and wound-bed depression matching VesselWall.shader.
        for (int i = 0; i < _breaches.Count; i++)
        {
            Breach b = _breaches[i];
            if (b.rupture01 <= 0.001f || b.heal01 >= 0.999f) continue;
            PlaceUndisplacedLocal((float)b.s, b.v, out Vector3 bLoc, out _, out _, out _, out _, out _, out _, out _);
            Vector3 dVec = p0 - bLoc;
            dVec -= n0 * Vector3.Dot(dVec, n0);
            float dist2 = dVec.sqrMagnitude;
            float outerSpan = b.radius * 2.2f;
            if (dist2 > outerSpan * outerSpan) continue;
            float d = Mathf.Sqrt(dist2);
            float smoothHeal = b.heal01 * b.heal01 * (3f - 2f * b.heal01);
            if (smoothHeal > 0.001f && d > 1e-3f && d < b.radius * 2.1f)
            {
                float pull = b.radius * 0.72f * smoothHeal * Mathf.Pow(1f - Mathf.Clamp01(d / (b.radius * 2.1f)), 1.4f);
                Vector3 dir = dVec / d;
                txTile += Vector3.Dot(dir, along) * (pull / Mathf.Max(mptX, 1f));
                tyTile += Vector3.Dot(dir, around) * (pull / Mathf.Max(mptY, 1f));
            }
            float jag = BreachJag(dVec, along, around, b.radius);
            float lipR = b.wallLipRadius * jag;
            float collar = Mathf.Max(0f, d - lipR);
            float rimWidth = Mathf.Max(16f, b.radius * 0.6f);
            if (collar < rimWidth && lipR > 0.5f)
            {
                float x = collar / rimWidth;
                float swell = Mathf.Exp(-x * x * 3.8f) * (1f - smoothHeal) * b.rupture01;
                rimBump += 7f * swell;
                if (d > 1e-3f) rimGrad += (dVec / d) * (7f * swell * (-7.6f * collar / (rimWidth * rimWidth)));
            }
            float holeSpan = Mathf.Max(lipR * 0.65f, 16f);
            float holeLin = Mathf.Clamp01((lipR + 8f - d) / holeSpan);
            float holeT = lipR > 0.5f ? holeLin * holeLin * (3f - 2f * holeLin) : 0f;
            float openJag = b.openRadius * jag;
            float openSpan = Mathf.Max(b.openRadius * 0.70f, 18f);
            float openLin = Mathf.Clamp01((openJag + 8f - d) / openSpan);
            float openT = b.openRadius > 1.5f ? openLin * openLin * (3f - 2f * openLin) : 0f;
            reliefAtten = Mathf.Min(reliefAtten, 1f - 0.35f * holeT);
            dropDepth = Mathf.Max(dropDepth, Mathf.Max(holeT * 10f, openT * Mathf.Max(38f, b.radius * 0.85f)));
        }
        EvaluateTileShape(txTile, tyTile, tiles, out float h, out float gx, out float gy);
        localPos = p0 + n0 * (h * reliefAtten + rimBump - dropDepth);
        Vector3 gradLocal = (along * (gx / Mathf.Max(mptX, 1f)) + around * (gy / Mathf.Max(mptY, 1f))) * reliefAtten + rimGrad;
        localNormal = (n0 - gradLocal).normalized;
    }

    /// <summary>Finds fixed-point wall-frame coordinates (S, v) and surface point/normal nearest a _wallRoot local point.</summary>
    public void ProjectToWallLocal(Vector3 localPos, out float S, out float v, out Vector3 localSurf, out Vector3 localNorm)
    {
        LocalToWallSV(localPos, out S, out v, out _);
        for (int iter = 0; iter < 3; iter++)
        {
            PlaceUndisplacedLocal(S, v, out Vector3 p0, out Vector3 n0, out _, out _, out _, out _, out _, out _);
            Vector3 basePos = localPos - n0 * Vector3.Dot(localPos - p0, n0);
            LocalToWallSV(basePos, out S, out v, out _);
        }
        EvalWallLocal(S, v, out localSurf, out localNorm);
    }

    /// <summary>Height in metres of a world position inward from the displaced wall surface (negative = past wall).</summary>
    public float HeightAboveWall(Vector3 worldPos)
    {
        if (!_built) return 0f;
        if (!_wallRoot) EnsureWallRoot();
        Vector3 local = _wallRoot ? _wallRoot.InverseTransformPoint(worldPos) : worldPos - _centre;
        ProjectToWallLocal(local, out _, out _, out Vector3 surf, out Vector3 norm);
        return Vector3.Dot(local - surf, norm);
    }

    /// <summary>True when worldPos lies inside or near the unplugged throat of an active breach.</summary>
    public bool InOpenBreach(Vector3 worldPos, float pad = 0f)
    {
        for (int i = 0; i < _breaches.Count; i++)
        {
            Breach b = _breaches[i];
            if (b.openRadius <= 2f) continue;
            float r = b.openRadius + pad;
            if (r <= 0f) continue;
            Vector3 d = worldPos - b.worldPos;
            float h = Vector3.Dot(d, b.worldNormal);
            if (h > r * 1.15f) continue;
            float radSq = (d - b.worldNormal * h).sqrMagnitude;
            if (radSq <= r * r) return true;
        }
        return false;
    }

    bool InOpenBreachLocal(Vector3 localPos, float pad)
    {
        if (!_wallRoot) return false;
        return InOpenBreach(_wallRoot.TransformPoint(localPos), pad);
    }

    // ---------------- pooled static patch MeshColliders around near-wall organisms ----------------

    void PatchGridCounts(out int nS, out int nV)
    {
        nS = Mathf.Max(8, Mathf.RoundToInt(circumference / PatchArc));
        nV = Mathf.Max(12, Mathf.RoundToInt(2f * Mathf.PI / PatchDTheta));
    }

    static long PatchKey(int iS, int iV) => ((long)iS << 20) | (uint)iV;

    int FindPatchSlot(long key, out int freeSlot)
    {
        freeSlot = -1;
        for (int i = 0; i < WallPatchPool; i++)
        {
            if (_patchKeys[i] == key) return i;
            if (freeSlot < 0 && _patchKeys[i] < 0) freeSlot = i;
        }
        return -1;
    }

    bool PatchNeedsBreachRebake(int slot, long key, int nS, int nV) =>
        _patchStamps[slot] != _breachStamp && PatchTouchesBreach(key, nS, nV, out float maxOpen)
        && Mathf.Abs(maxOpen - _patchOpenRadii[slot]) > 2.5f;

    /// <summary>Synchronously bakes the 3x3 wall collider patch neighborhood around worldPos and syncs physics transforms.</summary>
    public void EnsureWallColliderAt(Vector3 worldPos)
    {
        if (!_built) return;
        EnsureWallRoot();
        SyncWallTransform(false);
        if (_patchColliders == null || !_wallRoot) return;

        PatchGridCounts(out int nS, out int nV);
        Vector3 loc = _wallRoot.InverseTransformPoint(worldPos);
        ProjectToWallLocal(loc, out float S, out float v, out _, out _);
        int cS = Mathf.FloorToInt(Mathf.Repeat(S / circumference, 1f) * nS);
        int cV = Mathf.FloorToInt(Mathf.Repeat(v, 1f) * nV);

        _wantedPatchSet.Clear();
        for (int ds = -1; ds <= 1; ds++)
        for (int dv = -1; dv <= 1; dv++)
            _wantedPatchSet.Add(PatchKey(((cS + ds) % nS + nS) % nS, ((cV + dv) % nV + nV) % nV));

        for (int i = 0; i < WallPatchPool; i++)
        {
            if (_patchKeys[i] >= 0 && !_wantedPatchSet.Contains(_patchKeys[i]))
            {
                _patchColliders[i].enabled = false;
                _patchKeys[i] = -1L;
            }
        }

        foreach (long key in _wantedPatchSet)
        {
            int slot = FindPatchSlot(key, out int freeSlot);
            if (slot >= 0)
            {
                if (PatchNeedsBreachRebake(slot, key, nS, nV)) BakePatch(slot, key, nS, nV);
            }
            else if (freeSlot >= 0)
                BakePatch(freeSlot, key, nS, nV);
        }
        Physics.SyncTransforms();
    }

    void UpdatePatchColliders()
    {
        if (!_built) return;
        EnsureWallRoot();
        if (_patchColliders == null) return;

        PatchGridCounts(out int nS, out int nV);

        _wantedPatches.Clear();
        _wantedPatchSet.Clear();
        _wantedPatchDistSq.Clear();
        _nearActorPos.Clear();

        VirusMovement local = VirusMovement.Local;
        if (local) _nearActorPos.Add(local.transform.position);
        foreach (Organism o in Organism.All)
        {
            if (!o || (local && o.transform == local.transform)) continue;
            _nearActorPos.Add(o.transform.position);
        }

        for (int a = 0; a < _nearActorPos.Count && _wantedPatches.Count < WallPatchPool; a++)
        {
            Vector3 wp = _nearActorPos[a];
            Tube t = ToTube(wp);
            if (RadiusAt(t.S) - t.r > 380f) continue;
            Vector3 loc = _wallRoot.InverseTransformPoint(wp);
            ProjectToWallLocal(loc, out float S, out float v, out _, out _);
            int cS = Mathf.FloorToInt(Mathf.Repeat(S / circumference, 1f) * nS);
            int cV = Mathf.FloorToInt(Mathf.Repeat(v, 1f) * nV);
            for (int ds = -1; ds <= 1 && _wantedPatches.Count < WallPatchPool; ds++)
            for (int dv = -1; dv <= 1 && _wantedPatches.Count < WallPatchPool; dv++)
            {
                int iS = ((cS + ds) % nS + nS) % nS;
                int iV = ((cV + dv) % nV + nV) % nV;
                long key = PatchKey(iS, iV);
                if (!_wantedPatchSet.Add(key)) continue;
                _wantedPatches.Add(key);
                float pS = (iS + 0.5f) / nS * circumference;
                float pV = (iV + 0.5f) / nV;
                PlaceUndisplacedLocal(pS, pV, out Vector3 centerLoc, out _, out _, out _, out _, out _, out _, out _);
                _wantedPatchDistSq.Add((_wallRoot.TransformPoint(centerLoc) - wp).sqrMagnitude);
            }
        }

        // Release slots no longer in wanted set.
        for (int i = 0; i < WallPatchPool; i++)
        {
            if (_patchKeys[i] >= 0 && !_wantedPatchSet.Contains(_patchKeys[i]))
            {
                _patchColliders[i].enabled = false;
                _patchKeys[i] = -1L;
            }
        }

        int bakes = 0;
        for (int w = 0; w < _wantedPatches.Count; w++)
        {
            long key = _wantedPatches[w];
            int slot = FindPatchSlot(key, out int freeSlot);
            if (slot >= 0)
            {
                if (!PatchNeedsBreachRebake(slot, key, nS, nV) || bakes >= 2) continue;
                BakePatch(slot, key, nS, nV);
                bakes++;
                continue;
            }
            if (freeSlot < 0) continue;
            bool urgent = _wantedPatchDistSq[w] < 160f * 160f;
            if (bakes >= 2 && !urgent) continue;
            BakePatch(freeSlot, key, nS, nV);
            bakes++;
        }
    }

    bool PatchTouchesBreach(long key, int nS, int nV, out float maxOpen)
    {
        maxOpen = 0f;
        if (_breaches.Count == 0) return false;
        int iS = (int)(key >> 20), iV = (int)(key & 0xfffff);
        float S = (iS + 0.5f) / nS * circumference;
        float v = (iV + 0.5f) / nV;
        PlaceUndisplacedLocal(S, v, out Vector3 loc, out _, out _, out _, out _, out _, out _, out _);
        Vector3 worldCenter = _wallRoot.TransformPoint(loc);
        bool near = false;
        for (int i = 0; i < _breaches.Count; i++)
        {
            Breach b = _breaches[i];
            float reach = PatchArc * 1.15f + b.radius * 2.2f;
            if ((b.worldPos - worldCenter).sqrMagnitude <= reach * reach)
            {
                near = true;
                maxOpen = Mathf.Max(maxOpen, b.openRadius);
            }
        }
        return near;
    }

    static readonly List<Vector3> s_patchVerts = new List<Vector3>((PatchGrid + 1) * (PatchGrid + 1)); // static-ok: scratch, cleared per bake
    static readonly List<int> s_patchTris = new List<int>(PatchGrid * PatchGrid * 6);                 // static-ok: scratch, cleared per bake

    void BakePatch(int slot, long key, int nS, int nV)
    {
        int iS = (int)(key >> 20), iV = (int)(key & 0xfffff);
        float s0 = iS / (float)nS * circumference, s1 = (iS + 1) / (float)nS * circumference;
        float v0 = iV / (float)nV, v1 = (iV + 1) / (float)nV;
        int stride = PatchGrid + 1;
        s_patchVerts.Clear();
        s_patchTris.Clear();

        for (int i = 0; i <= PatchGrid; i++)
        {
            float s = Mathf.Lerp(s0, s1, i / (float)PatchGrid);
            for (int j = 0; j <= PatchGrid; j++)
            {
                float v = Mathf.Lerp(v0, v1, j / (float)PatchGrid);
                EvalWallLocal(s, v, out Vector3 loc, out _);
                s_patchVerts.Add(loc);
            }
        }

        // Inward winding: (a, c, d) and (a, d, b) give Cross(+around, +along) = inward lumen normal.
        for (int i = 0; i < PatchGrid; i++)
        for (int j = 0; j < PatchGrid; j++)
        {
            int a = i * stride + j, c = a + 1, b = a + stride, d = b + 1;
            Vector3 va = s_patchVerts[a], vb = s_patchVerts[b], vc = s_patchVerts[c], vd = s_patchVerts[d];
            Vector3 mid1 = (va + vc + vd) * (1f / 3f);
            if (!InOpenBreachLocal(mid1, -1.5f)) { s_patchTris.Add(a); s_patchTris.Add(c); s_patchTris.Add(d); }
            Vector3 mid2 = (va + vd + vb) * (1f / 3f);
            if (!InOpenBreachLocal(mid2, -1.5f)) { s_patchTris.Add(a); s_patchTris.Add(d); s_patchTris.Add(b); }
        }

        Mesh mesh = _patchMeshes[slot];
        mesh.Clear(false);
        mesh.SetVertices(s_patchVerts);
        mesh.SetTriangles(s_patchTris, 0, true);
        mesh.RecalculateNormals();

        MeshCollider mc = _patchColliders[slot];
        mc.sharedMesh = null;
        mc.sharedMesh = mesh;
        mc.enabled = s_patchTris.Count > 0;
        _patchKeys[slot] = key;
        _patchStamps[slot] = _breachStamp;
        PatchTouchesBreach(key, nS, nV, out _patchOpenRadii[slot]);
    }

    // ---------------- breach lifecycle, shader upload, suction & abyss swallowing ----------------

    void InitBreaches(System.Random rng)
    {
        _breaches.Clear();
        _nextBreachId = 1;
        _breachStamp++;
        if (_patchKeys != null)
        {
            for (int i = 0; i < _patchKeys.Length; i++)
            {
                _patchKeys[i] = -1L;
                if (_patchStamps != null) _patchStamps[i] = -1;
                if (_patchColliders != null && _patchColliders[i]) _patchColliders[i].enabled = false;
            }
        }
        _nextBreachAt = 8f + (float)rng.NextDouble() * 5f;
        _nextBreachPullAt = 0f;
        _nextNetBreachSyncAt = 0f;
        EnsureWallRoot();
    }

    /// <summary>Spawns a breach on the vessel wall nearest worldHint (host / single player).</summary>
    public bool SpawnBreachAt(Vector3 worldHint, float tearRadius = 38f)
    {
        if (!_built) return false;
        WorldToWallSV(worldHint, out float S, out float v);
        tearRadius = Mathf.Clamp(tearRadius, 20f, 96f);
        if (_breaches.Count >= MaxBreaches) _breaches.RemoveAt(0);
        var b = new Breach
        {
            id = _nextBreachId++,
            s = S,
            v = v,
            radius = tearRadius,
            age = 0.05f,
        };
        _breaches.Add(b);
        UpdateBreachWorldPose(b, 0f);
        _breachStamp++;
        if (NetSession.IsHost) NetSession.BroadcastWorld();
        return true;
    }

    public void ClearBreaches()
    {
        _breaches.Clear();
        _nextBreachAt = 60f;
        _breachStamp++;
        UploadBreaches();
    }

    public NetBreach[] CaptureNetBreaches()
    {
        if (_breaches.Count == 0) return Array.Empty<NetBreach>();
        var list = new NetBreach[_breaches.Count];
        for (int i = 0; i < _breaches.Count; i++)
        {
            Breach b = _breaches[i];
            list[i] = new NetBreach
            {
                id = b.id, s = b.s, v = b.v, radius = b.radius,
                age = b.age, clot01 = b.clot01, heal01 = b.heal01, stage = b.stage,
            };
        }
        return list;
    }

    public void ApplyNetBreaches(NetBreach[] list)
    {
        _breaches.Clear();
        if (list != null)
        {
            int count = Mathf.Min(list.Length, MaxBreaches);
            for (int i = 0; i < count; i++)
            {
                NetBreach nb = list[i];
                var b = new Breach
                {
                    id = nb.id, s = nb.s, v = nb.v, radius = nb.radius,
                    age = nb.age, clot01 = nb.clot01, heal01 = nb.heal01, stage = nb.stage,
                };
                UpdateBreachWorldPose(b, 0f);
                _breaches.Add(b);
                if (nb.id >= _nextBreachId) _nextBreachId = nb.id + 1;
            }
        }
        _breachStamp++;
        UploadBreaches();
    }

    BreachSave[] CaptureBreachSaves()
    {
        if (_breaches.Count == 0) return null;
        var list = new BreachSave[_breaches.Count];
        for (int i = 0; i < _breaches.Count; i++)
        {
            Breach b = _breaches[i];
            list[i] = new BreachSave
            {
                id = b.id, s = b.s, v = b.v, radius = b.radius,
                age = b.age, clot01 = b.clot01, heal01 = b.heal01, stage = b.stage,
            };
        }
        return list;
    }

    void RestoreBreachSaves(BreachSave[] list)
    {
        _breaches.Clear();
        if (list != null)
        {
            int count = Mathf.Min(list.Length, MaxBreaches);
            for (int i = 0; i < count; i++)
            {
                BreachSave sb = list[i];
                var b = new Breach
                {
                    id = sb.id, s = sb.s, v = sb.v, radius = sb.radius,
                    age = sb.age, clot01 = sb.clot01, heal01 = sb.heal01, stage = sb.stage,
                };
                UpdateBreachWorldPose(b, 0f);
                _breaches.Add(b);
                if (sb.id >= _nextBreachId) _nextBreachId = sb.id + 1;
            }
        }
        _breachStamp++;
        UploadBreaches();
    }

    void StepWall(float dt)
    {
        if (!_built) return;
        SyncWallTransform(false);
        EnsureWallRoot();

        bool hadOpen = false;
        for (int i = _breaches.Count - 1; i >= 0; i--)
        {
            Breach b = _breaches[i];
            float prevOpen = b.openRadius;
            UpdateBreachWorldPose(b, dt);
            if (b.heal01 >= 1f && b.refill01 >= 1f)
            {
                _breaches.RemoveAt(i);
                _breachStamp++;
                continue;
            }
            if (Mathf.Abs(b.openRadius - prevOpen) > 2f) _breachStamp++;
            if (b.openRadius > 2f) hadOpen = true;
        }

        if (NetIds.Authority)
        {
            _nextBreachAt -= Mathf.Max(0f, dt);
            if (_nextBreachAt <= 0f)
            {
                TrySpawnPeriodicBreach();
                _nextBreachAt = 18f + UnityEngine.Random.value * 10f;
            }
            if (NetSession.IsHost && _breaches.Count > 0 && Time.unscaledTime >= _nextNetBreachSyncAt)
            {
                _nextNetBreachSyncAt = Time.unscaledTime + 4f;
                NetSession.BroadcastWorld();
            }
        }
        _ = hadOpen;
        UploadBreaches();
        UpdatePatchColliders();
    }

    static float ClotDurationForRadius(float r)
    {
        // Matches Platelets stream (Density 6.2 / 1000 m^2 -> ~0.00298 / m^2 on wall sheet, mean wall-rel speed ~29.5 m/s).
        float captureWidth = 2f * (130f + 3.2f * r);
        float arrivalRate = 0.00298f * captureWidth * 29.5f;
        float patchAreaPerPlatelet = 8.4f * (1f + 0.006f * Mathf.Max(0f, r - 38f));
        return Mathf.Clamp(Mathf.PI * r * r / Mathf.Max(arrivalRate * patchAreaPerPlatelet, 1f), 8f, 32f);
    }

    static float HealStartAge(float clotDur) => ClotStartAge + clotDur * 0.65f;
    static float HealDurationForRadius(float r) => 11f + 0.14f * r;

    void UpdateBreachWorldPose(Breach b, float dt)
    {
        if (dt > 0f) b.age += dt;
        float clotDur = ClotDurationForRadius(b.radius);
        float healStart = HealStartAge(clotDur);
        float healDur = HealDurationForRadius(b.radius);
        b.clotEndAge = ClotStartAge + clotDur;
        b.rupture01 = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(b.age / RuptureTime));
        b.clot01 = Mathf.Clamp01((b.age - ClotStartAge) / clotDur);
        b.heal01 = Mathf.Clamp01((b.age - healStart) / healDur);
        b.refill01 = Mathf.Clamp01((b.age - (healStart + healDur)) / PostHealRefillTime);
        float smoothHeal = b.heal01 * b.heal01 * (3f - 2f * b.heal01);
        b.wallLipRadius = b.radius * b.rupture01 * (1f - smoothHeal);
        b.openRadius = Mathf.Min(b.wallLipRadius, b.radius * b.rupture01 * Mathf.Sqrt(Mathf.Max(0f, 1f - b.clot01)));
        b.suction01 = b.openRadius > 2f ? Mathf.Clamp01(b.openRadius / Mathf.Max(b.radius * 0.65f, 1f)) : 0f;
        b.stage = b.heal01 >= 1f ? (byte)4 : b.heal01 > 0.01f ? (byte)3 : b.openRadius <= 2f ? (byte)2 : b.age < RuptureTime ? (byte)0 : (byte)1;

        SampleRadiusTex((float)b.s, out float ba, out _, out _);
        float bq = Mathf.Sqrt(Mathf.Max((_R - ba) / Mathf.Max(_R + ba, 1f), 1e-6f));
        float piV = Mathf.PI * b.v;
        b.theta = 2f * Mathf.Atan2(Mathf.Sin(piV), bq * Mathf.Cos(piV));

        PlaceUndisplacedLocal((float)b.s, b.v, out Vector3 locP, out Vector3 locN, out Vector3 locAlong, out Vector3 locAround,
                              out float tx, out float ty, out _, out _);
        EvaluateTileShape(tx, ty, WallTiles(), out float baseH, out _, out _);
        if (_wallRoot)
        {
            b.worldPos = _wallRoot.TransformPoint(locP + locN * baseH);
            b.worldNormal = _wallRoot.TransformDirection(locN).normalized;
            b.worldAlong = _wallRoot.TransformDirection(locAlong).normalized;
            b.worldAround = _wallRoot.TransformDirection(locAround).normalized;
        }
    }

    void TrySpawnPeriodicBreach()
    {
        if (_breaches.Count >= MaxBreaches) return;
        Vector3 anchor = VirusMovement.Local ? VirusMovement.Local.transform.position
                       : SimulationTicker.HasCamera ? SimulationTicker.CameraPosition : transform.position;
        Tube pt = ToTube(anchor);
        float a = RadiusAt(pt.S);
        float targetS = (float)Repeat(pt.S + 110f + UnityEngine.Random.value * 230f, circumference);
        WorldToWallSV(anchor, out _, out float anchorV);
        float targetV = pt.r < a * 0.35f
            ? UnityEngine.Random.value
            : Mathf.Repeat(anchorV + (UnityEngine.Random.value * 0.44f - 0.22f), 1f);
        PlaceUndisplacedLocal(targetS, targetV, out Vector3 loc, out Vector3 locN, out _, out _, out float tx, out float ty, out _, out _);
        EvaluateTileShape(tx, ty, WallTiles(), out float baseH, out _, out _);
        Vector3 candWorld = _wallRoot ? _wallRoot.TransformPoint(loc + locN * baseH) : _centre + loc + locN * baseH;

        float r = Mathf.Lerp(36f, 86f, UnityEngine.Random.value);
        float minPlayer = r + 24f;
        foreach (Organism o in Organism.All)
            if (o && o.IsPlayer && (o.transform.position - candWorld).sqrMagnitude < minPlayer * minPlayer) return;
        for (int i = 0; i < _breaches.Count; i++)
        {
            float minSep = (r + _breaches[i].radius) * 1.8f + 40f;
            if ((_breaches[i].worldPos - candWorld).sqrMagnitude < minSep * minSep) return;
        }

        var b = new Breach { id = _nextBreachId++, s = targetS, v = targetV, radius = r, age = 0.05f };
        _breaches.Add(b);
        UpdateBreachWorldPose(b, 0f);
        _breachStamp++;
        if (NetSession.IsHost) NetSession.BroadcastWorld();
    }

    void UploadBreaches()
    {
        int count = Mathf.Min(_breaches.Count, BreachSlots);
        for (int i = 0; i < BreachSlots; i++)
        {
            if (i < count)
            {
                Breach b = _breaches[i];
                _breachPosBuf[i] = new Vector4(b.worldPos.x, b.worldPos.y, b.worldPos.z, b.radius);
                _breachNormalBuf[i] = new Vector4(b.worldNormal.x, b.worldNormal.y, b.worldNormal.z, b.openRadius);
                _breachStateBuf[i] = new Vector4(b.rupture01, b.clot01, b.heal01, b.suction01);
                _breachTimingBuf[i] = new Vector4((float)((b.s - _wallS) / _R), b.theta, b.age, b.clotEndAge);
            }
            else
            {
                _breachPosBuf[i] = Vector4.zero;
                _breachNormalBuf[i] = Vector4.zero;
                _breachStateBuf[i] = Vector4.zero;
                _breachTimingBuf[i] = Vector4.zero;
            }
        }
        Shader.SetGlobalInt(BreachCountId, count);
        Shader.SetGlobalVectorArray(BreachPosId, _breachPosBuf);
        Shader.SetGlobalVectorArray(BreachNormalId, _breachNormalBuf);
        Shader.SetGlobalVectorArray(BreachStateId, _breachStateBuf);
    }

    /// <summary>Fills fixed BreachSlots shader arrays for Currents/Platelets (unused slots zeroed).</summary>
    public int FillBreachBuffers(Vector4[] posOut, Vector4[] normalOut, Vector4[] stateOut, Vector4[] timingOut = null)
    {
        int count = Mathf.Min(_breaches.Count, BreachSlots);
        for (int i = 0; i < BreachSlots; i++)
        {
            posOut[i] = _breachPosBuf[i];
            normalOut[i] = _breachNormalBuf[i];
            if (stateOut != null) stateOut[i] = _breachStateBuf[i];
            if (timingOut != null) timingOut[i] = _breachTimingBuf[i];
        }
        return count;
    }

    /// <summary>Suction velocity toward all open vessel-wall breaches at world point p.</summary>
    public Vector3 BreachSuctionAt(Vector3 p)
    {
        Vector3 sum = Vector3.zero;
        for (int i = 0; i < _breaches.Count; i++)
        {
            Breach b = _breaches[i];
            if (b.openRadius <= 2f || b.suction01 <= 0.001f) continue;
            sum += (Vector3)BreachMath.Suction(new float4(b.worldPos, b.openRadius), new float4(b.worldNormal, b.suction01), p);
        }
        return sum;
    }

    /// <summary>Per-step wall landing/clamping and breach suction/detach for one organism (driven players run this inside Organism.FixedTick).</summary>
    public void StepOrganismWall(Organism o, float dt)
    {
        if (!_built || !o || !o.enabled || o.MirroredHere || WhiteBloodCells.Captured(o)) return;
        if (!o.OnSurface && o.Rb && !o.Rb.isKinematic && _wallRoot && _wallSurface)
        {
            Vector3 op = o.Rb.position;
            Tube ot = ToTube(op);
            if (RadiusAt(ot.S) - ot.r <= 160f && !InOpenBreach(op, 2f))
            {
                Vector3 loc = _wallRoot.InverseTransformPoint(op);
                ProjectToWallLocal(loc, out _, out _, out Vector3 surfLoc, out Vector3 normLoc);
                float h = Vector3.Dot(loc - surfLoc, normLoc);
                if (h <= 0.35f && h > -45f)
                {
                    Vector3 surfWorld = _wallRoot.TransformPoint(surfLoc);
                    Vector3 normWorld = _wallRoot.TransformDirection(normLoc).normalized;
                    if (!o.grounded.surface.Land(surfWorld, _wallSurface) && h < 0.25f)
                    {
                        Vector3 clamped = surfWorld + normWorld * 0.5f;
                        o.Rb.position = clamped;
                        o.transform.position = clamped;
                        Vector3 wallV = WallVelocityAt(clamped);
                        Vector3 relV = o.Rb.linearVelocity - wallV;
                        float vn = Vector3.Dot(relV, normWorld);
                        if (vn < 0f) o.Rb.linearVelocity = wallV + (relV - normWorld * vn);
                    }
                }
            }
        }
        if (_breaches.Count > 0 && o.OnSurface && _wallSurface && o.grounded.surface.nav.Surface == _wallSurface)
        {
            Vector3 op = o.transform.position;
            if (InOpenBreach(op, 1.2f))
            {
                Vector3 suck = BreachSuctionAt(op);
                Vector3 kick = suck.sqrMagnitude > 1f ? suck.normalized * 14f : -o.up * 12f;
                o.grounded.surface.Detach(WallVelocityAt(op) + kick);
            }
            else
            {
                for (int i = 0; i < _breaches.Count; i++)
                {
                    Breach b = _breaches[i];
                    if (b.openRadius <= 2f || b.suction01 <= 0.01f) continue;
                    Vector3 d = b.worldPos - op;
                    float reach = b.openRadius * 2.4f;
                    if (d.sqrMagnitude < reach * reach)
                    {
                        Vector3 tang = Vector3.ProjectOnPlane(d, o.up);
                        if (tang.sqrMagnitude > 1e-4f) o.grounded.surface.nav.NudgeOnWall(tang.normalized * (3.5f * b.suction01 * dt));
                    }
                }
            }
        }
    }

    void FixedStepWall(float dt)
    {
        if (!_built) return;
        SyncWallTransform(true);
        UpdatePatchColliders();

        for (int k = 0; k < Organism.All.Count; k++)
        {
            Organism o = Organism.All[k];
            if (!o || o.Driven) continue;
            StepOrganismWall(o, dt);
        }

        if (_breaches.Count == 0) return;

        // 2) Pull kinematic-formula cells & chunks into nearby open breaches on authority.
        bool pullNow = NetIds.Authority && Time.fixedTime >= _nextBreachPullAt;
        if (pullNow) _nextBreachPullAt = Time.fixedTime + BreachPullInterval;
        if (pullNow)
        {
            float reach2 = BreachSuctionReach * BreachSuctionReach;
            IReadOnlyList<Glide> glides = Glide.All;
            for (int g = 0; g < glides.Count; g++)
            {
                Glide gl = glides[g];
                if (!gl) continue;
                Vector3 gp = gl.transform.position;
                Vector3 totalPull = BreachSuctionAt(gp);
                if (totalPull.sqrMagnitude <= 0.25f) continue;
                float d2 = MinBreachSq(gp);
                if (d2 <= reach2) gl.Push(totalPull * (gl.Mass * BreachPullInterval * 0.85f), gp);
            }
            IReadOnlyList<ResourceChunk> chunks = ResourceField.All;
            for (int c = 0; c < chunks.Count; c++)
            {
                ResourceChunk rc = chunks[c];
                if (!rc || !rc.TryGetComponent(out Rigidbody crb)) continue;
                Vector3 cp = crb.position;
                Vector3 totalPull = BreachSuctionAt(cp);
                if (totalPull.sqrMagnitude > 0.25f) Bodies.VelocityChange(crb, totalPull * (BreachPullInterval * 0.85f));
            }
        }

        // 3) Swallow objects & creatures pulled past an open breach's throat into the dark abyss.
        SwallowAtBreaches();
    }

    float MinBreachSq(Vector3 p)
    {
        float best = float.MaxValue;
        for (int i = 0; i < _breaches.Count; i++)
        {
            Breach b = _breaches[i];
            if (b.openRadius <= 2f) continue;
            float d2 = (b.worldPos - p).sqrMagnitude;
            if (d2 < best) best = d2;
        }
        return best;
    }

    bool PastBreachThroat(Vector3 p, float depthBias, out Breach into)
    {
        for (int i = 0; i < _breaches.Count; i++)
        {
            Breach b = _breaches[i];
            if (b.openRadius <= 2.5f) continue;
            Vector3 d = p - b.worldPos;
            float h = Vector3.Dot(d, b.worldNormal);
            if (h >= -depthBias) continue;
            float radSq = (d - b.worldNormal * h).sqrMagnitude;
            float allow = b.openRadius + 10f;
            if (radSq <= allow * allow || (h < -16f && radSq <= (b.radius + 8f) * (b.radius + 8f)))
            {
                into = b;
                return true;
            }
        }
        into = null;
        return false;
    }

    void SwallowAtBreaches()
    {
        // Creatures (players + AI): players can be swallowed on authority (or non-driven local), AI only on authority.
        for (int i = Organism.All.Count - 1; i >= 0; i--)
        {
            Organism o = Organism.All[i];
            if (!o || !o.enabled || o.MirroredHere || WhiteBloodCells.Captured(o)) continue;
            if (!NetIds.Authority && !o.IsPlayer) continue;
            float depth = o.IsPlayer ? 20f : 12f;
            if (!PastBreachThroat(o.transform.position, depth, out Breach b)) continue;
            WhiteBloodCells.SwallowIntoAbyss(o, b.worldPos - b.worldNormal * 65f, b.worldNormal);
        }

        if (!NetIds.Authority) return;

        // Antibodies sucked past a breach vanish.
        IReadOnlyList<Antibody> abs = ImmuneSystem.Antibodies;
        for (int i = abs.Count - 1; i >= 0; i--)
        {
            Antibody ab = abs[i];
            if (ab && PastBreachThroat(ab.transform.position, 8f, out _)) Destroy(ab.gameObject);
        }

        // Streamed cells, chunks and loose bodies sucked past a breach vanish across the session.
        IReadOnlyList<WorldEntity> live = WorldStreamer.Live;
        for (int i = live.Count - 1; i >= 0; i--)
        {
            WorldEntity e = live[i];
            if (!e || e.GetComponent<Organism>()) continue;
            if (e.GetComponent<WhiteBloodCell>()) continue;
            Vector3 pos = e.Body ? e.Body.position : e.T.position;
            if (!PastBreachThroat(pos, 10f, out Breach b)) continue;
            if (e.uid != 0)
            {
                WorldEvents.Share(new NetWorldEvent { kind = (byte)WorldEvents.Kind.Abyss, uid = e.uid, point = b.worldPos });
                if (WorldStreamer.Instance) WorldStreamer.Instance.Forget(e.uid);
            }
            e.gameObject.SetActive(false);
            Destroy(e.gameObject);
        }
    }
}

/// <summary>Suction + throat swallow tests shared by Vessel.Flow and FlowField (Burst jobs).</summary>
public static class BreachMath
{
    public const float Reach = 260f, MaxPull = 78f;

    public static float3 Suction(float4 posRadius, float4 normalStrength, float3 p)
    {
        float openRadius = posRadius.w, strength = normalStrength.w;
        if (openRadius <= 2f || strength <= 0.001f) return 0f;
        float3 bPos = posRadius.xyz, bNorm = normalStrength.xyz;
        float3 throat = bPos - bNorm * (openRadius * 1.15f + 18f);
        float3 toThroat = throat - p;
        float dist = math.length(toThroat);
        float reach = Reach + math.max(0f, openRadius - 38f) * 3.0f;
        if (dist > reach || dist < 1e-3f) return 0f;
        float3 d = p - bPos;
        float h = math.dot(d, bNorm);
        float radialSq = math.lengthsq(d - bNorm * h);
        float outerAllow = openRadius * 1.35f;
        if (h < -8f && radialSq > outerAllow * outerAllow) return 0f;
        float fall = math.pow(1f - math.saturate(dist / reach), 1.65f);
        float nearBoost = 1f + 1.6f * math.exp(-dist / math.max(openRadius * 1.4f, 12f));
        float pull = MaxPull * (1f + 0.35f * math.saturate((openRadius - 38f) / 48f));
        return (toThroat / dist) * (pull * strength * fall * nearBoost);
    }

    public static bool Swallowed(float4 posRadius, float4 normalStrength, float3 p)
    {
        float openRadius = posRadius.w;
        if (openRadius <= 2.5f || normalStrength.w <= 0.001f) return false;
        float3 d = p - posRadius.xyz;
        float h = math.dot(d, normalStrength.xyz);
        if (h >= -6f) return false;
        float radSq = math.lengthsq(d - normalStrength.xyz * h);
        float allow = openRadius + 8f;
        return radSq <= allow * allow;
    }
}
