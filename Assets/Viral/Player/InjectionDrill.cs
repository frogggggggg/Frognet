using UnityEngine;

/// <summary>
/// 3D injection drill: on Extend it screws out of the underside of the virus to the centre of whatever it stands on (its
/// ISurfaceContact), spins, ripples the cell where it enters, and winds back in on Retract. Follows a VirusMovement's
/// focus events when there is one. Own mesh: a fluted shaft tapering to a point, flute phase counted from the tip so
/// growing reads as screwing in. The x-ray material (InjectionDrillXRay) draws it over the focus sweep inside its circle.
/// </summary>
[DefaultExecutionOrder(1300)]
public class InjectionDrill : MonoBehaviour
{
    [Tooltip("The virus: anything with an ISurfaceContact on it or a parent. Empty: this object.")]
    public Transform virus;
    public Material material;
    [Tooltip("Drawn over everything inside the focus sweep (the drill is inside the planet there). Empty: Custom/InjectionDrillXRay.")]
    public Material xrayMaterial;

    // Shape (metres) and motion (seconds, degrees / s), from Viral.unity.
    const float Radius = 0.18f, TipLength = 1.2f, FluteDepth = 0.3f, Pitch = 0.7f, StartOffset = 0.25f;
    const int Flutes = 3, Sides = 18;
    const float RingSpacing = 0.12f;
    const float ExtendTime = 0.55f, RetractTime = 0.3f, ExtendDelay = 0.2f, DrillSpin = 900f, IdleSpin = 120f;
    const float EntryRipple = 40f; // impact speed where it breaks the surface

    ISurfaceContact _contact;
    VirusMovement _movement;
    [System.NonSerialized] Organism _organism; // without a controller (another player's, shown here): follows its focus state
    Transform _surface;
    Renderer _surfaceRenderer;
    Surface _surfaceRipples;

    GameObject _go;
    Mesh _mesh;
    Material _ownXRay;
    bool _engaged, _entered;
    float _extent, _extendAt, _builtLength = -1f, _spin; // extent: 0 in .. 1 at the centre
    Vector3 _start, _tip, _entry;
    Vector3[] _verts = new Vector3[0];
    Vector2[] _uvs = new Vector2[0];
    int[] _tris = new int[0];

    Transform Virus => virus ? virus : transform;

    /// <summary>Where the drill leaves the virus and where its tip is now (world); false while it's in.</summary>
    public bool Span(out Vector3 start, out Vector3 tip)
    {
        start = _start;
        tip = _tip;
        return _extent > 0f && _go && _go.activeSelf;
    }

    /// <summary>Something arrived down the drill: a ripple where it entered the cell, 'strength' x the entry ripple.</summary>
    public void Deliver(float strength = 0.6f)
    {
        if (_surfaceRipples && _entered) _surfaceRipples.AddImpact(_entry, EntryRipple * strength);
    }

    /// <summary>The point on the cell under the virus and the surface's normal there (world). False with no cell.</summary>
    public bool Site(out Vector3 point, out Vector3 normal)
    {
        point = _entry;
        normal = Vector3.up;
        if (!_surfaceRenderer) return false;
        Vector3 v = Virus.position;
        normal = _contact != null && _contact.OnSurface ? _contact.SurfaceNormal : (v - _surfaceRenderer.bounds.center).normalized;
        if (_surfaceRipples) point = _surfaceRipples.ClosestPoint(v);
        return true;
    }

    /// <summary>The cell it's drilling into (null while it has none).</summary>
    public Transform Cell => _surfaceRenderer ? _surfaceRenderer.transform : null;

    public void Extend()
    {
        if (_engaged) return;
        _engaged = true;
        _entered = false;
        _extendAt = Time.time + ExtendDelay; // lets the slam land
    }

    public void Retract() => _engaged = false;

    void OnEnable()
    {
        _contact = Virus.GetComponentInParent<ISurfaceContact>();
        _movement = Virus.GetComponentInParent<VirusMovement>();
        _organism = Virus.GetComponentInParent<Organism>();
        if (!_movement) return;
        _movement.onFocusModeEnter.AddListener(Extend);
        _movement.onFocusModeExit.AddListener(Retract);
    }

    void OnDisable()
    {
        if (_movement)
        {
            _movement.onFocusModeEnter.RemoveListener(Extend);
            _movement.onFocusModeExit.RemoveListener(Retract);
        }
        if (ScriptReload.Pending) return; // stays out: the re-fired focus enter after the reload finds it engaged
        _engaged = false;
        _extent = 0f;
        if (_go) _go.SetActive(false);
    }

    void OnDestroy()
    {
        if (_go) Destroy(_go);
        if (_mesh) Destroy(_mesh);
        if (_ownXRay) Destroy(_ownXRay);
    }

    void LateUpdate()
    {
        if (!_movement && _organism) // another player's virus: its focus (synced state) is the drill going in
        {
            bool focus = _organism.InState(_organism.grounded.focus);
            if (focus && !_engaged) Extend();
            else if (!focus && _engaged) Retract();
        }
        Transform standingOn = _contact?.Surface;
        if (standingOn && standingOn != _surface)
        {
            _surface = standingOn;
            _surfaceRenderer = standingOn.GetComponent<Renderer>();
            _surfaceRipples = standingOn.GetComponentInParent<Surface>();
        }

        // Out of reach of any surface, it winds back in.
        bool going = _engaged && Time.time >= _extendAt && _surfaceRenderer;
        float before = _extent;
        _extent = Mathf.MoveTowards(_extent, going ? 1f : 0f, Time.deltaTime / (going ? ExtendTime : RetractTime));
        if (_extent <= 0f || !_surfaceRenderer)
        {
            if (_go && _go.activeSelf) _go.SetActive(false);
            return;
        }
        if (!_go) Make();
        if (!_go.activeSelf) _go.SetActive(true);

        // From under the virus to the surface's centre; eases out going in (bites, then slows), in coming out.
        Transform v = Virus, s = _surfaceRenderer.transform;
        Vector3 centre = s.TransformPoint(_surfaceRenderer.localBounds.center), toCentre = centre - v.position;
        float distance = toCentre.magnitude;
        if (distance < 1e-3f) return;
        Vector3 dir = toCentre / distance, start = v.position + dir * StartOffset;
        float length = Mathf.Max(0.01f, distance - StartOffset) * (going ? 1f - Mathf.Pow(1f - _extent, 3f) : _extent * _extent);
        _spin += (before == _extent ? IdleSpin : DrillSpin) * Time.deltaTime;
        Vector3 up = Vector3.ProjectOnPlane(v.forward, dir);
        if (up.sqrMagnitude < 1e-6f) up = Vector3.ProjectOnPlane(Vector3.up, dir);
        if (up.sqrMagnitude < 1e-6f) up = Vector3.right;
        _go.transform.SetPositionAndRotation(start, Quaternion.LookRotation(dir, up) * Quaternion.Euler(0f, 0f, _spin));
        if (Mathf.Abs(length - _builtLength) > 0.01f) Build(length);
        _start = start;
        _tip = start + dir * length;

        if (!going || _entered || !_surfaceRipples) return;
        Vector3 e = Vector3.Scale(_surfaceRenderer.localBounds.extents, s.lossyScale);
        float toSurface = Mathf.Max(Mathf.Abs(e.x), Mathf.Max(Mathf.Abs(e.y), Mathf.Abs(e.z)));
        if (length < distance - StartOffset - toSurface) return;
        _entered = true; // the tip breaks through: the cell ripples
        _entry = centre - dir * toSurface;
        _surfaceRipples.AddImpact(_entry, EntryRipple);
    }

    void Make()
    {
        _go = PlayObjects.Make("Injection Drill", HideFlags.DontSave);
        _mesh = new Mesh { name = "Injection Drill", hideFlags = HideFlags.DontSave };
        _mesh.MarkDynamic();
        _go.AddComponent<MeshFilter>().sharedMesh = _mesh;
        var r = _go.AddComponent<MeshRenderer>();
        if (!xrayMaterial && !_ownXRay && Shader.Find("Custom/InjectionDrillXRay") is Shader x)
            _ownXRay = new Material(x) { name = "Injection Drill X-Ray", hideFlags = HideFlags.DontSave };
        Material xray = xrayMaterial ? xrayMaterial : _ownXRay;
        r.sharedMaterials = xray ? new[] { material, xray } : new[] { material }; // one submesh, two materials: drawn once with each
        r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
    }

    // Along local +Z from 0 (the virus) to length (the tip). Flute phase counts from the tip, so as it grows the flutes stay
    // put at the tip and the shaft seems to screw in behind it.
    void Build(float length)
    {
        _builtLength = length;
        int rings = Mathf.Max(2, Mathf.CeilToInt(length / RingSpacing) + 1), count = rings * (Sides + 1) + 1, cap = count - 1;
        if (_verts.Length != count) { _verts = new Vector3[count]; _uvs = new Vector2[count]; }
        float tip = Mathf.Min(TipLength, length);
        for (int i = 0; i < rings; i++)
        {
            float z = length * i / (rings - 1), fromTip = length - z;
            float r = Radius * Mathf.Sqrt(fromTip < tip ? fromTip / tip : 1f) * (z < 0.08f ? 1.25f : 1f); // collar where it leaves the body
            float phase = fromTip / Pitch * Mathf.PI * 2f;
            for (int j = 0; j <= Sides; j++)
            {
                float a = j * Mathf.PI * 2f / Sides, rr = r * (1f - FluteDepth * 0.5f * (1f + Mathf.Cos(Flutes * a + phase)));
                _verts[i * (Sides + 1) + j] = new Vector3(Mathf.Cos(a) * rr, Mathf.Sin(a) * rr, z);
                _uvs[i * (Sides + 1) + j] = new Vector2((float)j / Sides, z); // v in metres from the virus (x-ray pulses)
            }
        }
        _verts[cap] = Vector3.zero;
        _uvs[cap] = Vector2.zero;

        int triCount = (rings - 1) * Sides * 6 + Sides * 3, n = 0;
        if (_tris.Length != triCount) _tris = new int[triCount];
        for (int i = 0; i < rings - 1; i++)
        for (int j = 0; j < Sides; j++)
        {
            int a = i * (Sides + 1) + j, b = a + Sides + 1;
            _tris[n++] = a; _tris[n++] = a + 1; _tris[n++] = b;
            _tris[n++] = a + 1; _tris[n++] = b + 1; _tris[n++] = b;
        }
        for (int j = 0; j < Sides; j++) { _tris[n++] = cap; _tris[n++] = j + 1; _tris[n++] = j; } // cap at the virus end

        _mesh.Clear();
        _mesh.vertices = _verts;
        _mesh.uv = _uvs;
        _mesh.triangles = _tris;
        _mesh.RecalculateNormals();
        _mesh.RecalculateBounds();
    }
}
