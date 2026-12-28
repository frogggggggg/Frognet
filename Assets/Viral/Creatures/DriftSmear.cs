using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// The drift's look (the user: "more of a blur like the legs", shown on ordinary drifts; then "literal parts of the mesh
/// being stretched stylistically", not flat ribbons): the sliding body's own mesh is smeared back along the path it just
/// slid (DriftSmear.hlsl, in BloodCellTriplanar and AstrophageCrystalTop: every pass). <see cref="Thrust"/> sets how hard
/// the player slides (<see cref="Show"/>, 0..1; <see cref="Kick"/> on a drift's release); every frame this records the
/// shown body's pose (<see cref="Samples"/> over the last <see cref="Window"/> s) into globals and flags the body's
/// renderers (`_SmearOn` in each material slot's property block). The player's only. Cost: a few global vectors a frame;
/// the shaders' smear runs only on flagged renderers while sliding. Made on demand (PlayObjects).
/// </summary>
public sealed class DriftSmear : MonoBehaviour
{
    const int Samples = 24;              // poses kept (DriftSmear.hlsl SMEAR_SAMPLES)
    const float Window = 0.09f;          // s of path the longest streak reaches back (0.3 "went way too far"; 0.12 then "a bit less")
    // Speed smears too (the user: "also work when having forward speed"): through the blood (currents included, so riding
    // one counts) from SpeedFrom m/s (past plain flight) to full SpeedFull, at most SpeedShare of a full drift's.
    const float SpeedFrom = 16f, SpeedFull = 70f, SpeedShare = 0.75f;
    const float MaxReach = 5f; // the farthest a streak reaches, x the body's mean radius (none: a dash "way too far"; 2: "doesn't really smear")
    const float Rise = 10f, Fall = 3.5f; // /s the strength eases toward the wanted

    static readonly int PosId = Shader.PropertyToID("_SmearPos"), RotId = Shader.PropertyToID("_SmearRot"),
                        ShapeId = Shader.PropertyToID("_SmearShape"), StateId = Shader.PropertyToID("_SmearState"),
                        OnId = Shader.PropertyToID("_SmearOn"), CentreId = Shader.PropertyToID("_SmearCentre"),
                        HubId = Shader.PropertyToID("_SmearHub");

    static DriftSmear s_instance; // static-ok: the PlayObjects one (destroyed at play start); re-found if gone
    [System.NonSerialized] Organism _who;
    [System.NonSerialized] float _want, _strength, _kick;
    [System.NonSerialized] Vector4[] _pos, _rot;
    [System.NonSerialized] int _head;
    [System.NonSerialized] Vector4 _shape, _centre;
    [System.NonSerialized] SpiderLegWalker _legs; // its legs smear too (matched on the GPU by their hub)
    [System.NonSerialized] Transform _measured;
    [System.NonSerialized] MaterialPropertyBlock _block;
    [System.NonSerialized] readonly List<Renderer> _flagged = new List<Renderer>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => s_instance = null;

    static DriftSmear Instance
    {
        get
        {
            if (s_instance) return s_instance;
            s_instance = PlayObjects.Make("Drift Smear", HideFlags.HideAndDontSave).AddComponent<DriftSmear>();
            return s_instance;
        }
    }

    /// <summary>How hard 'who' is sliding now (0..1), each physics step while it thrusts.</summary>
    public static void Show(Organism who, float strength)
    {
        DriftSmear d = Instance;
        d._who = who;
        d._want = Mathf.Clamp01(strength);
    }

    /// <summary>Coming out of a drift: the smear flares (longer) for a moment.</summary>
    public static void Kick(float amount)
    {
        if (s_instance) s_instance._kick = Mathf.Max(s_instance._kick, Mathf.Clamp01(amount));
    }

    void LateUpdate()
    {
        float dt = Time.deltaTime;
        if (!_who) { Shader.SetGlobalVector(StateId, Vector4.zero); Shader.SetGlobalVector(HubId, Vector4.zero); return; }
        Transform body = _who.Shown;
        _pos ??= new Vector4[Samples];
        _rot ??= new Vector4[Samples];
        if (_measured != body) Measure(body);

        // Record the shown pose every frame (a ring; the shaders look back by time).
        _head = (_head + 1) % Samples;
        Vector3 p = body.position;
        Quaternion q = body.rotation;
        _pos[_head] = new Vector4(p.x, p.y, p.z, Time.time);
        _rot[_head] = new Vector4(q.x, q.y, q.z, q.w);

        float speed = _who.Rb && !_who.Rb.isKinematic ? (_who.Rb.linearVelocity - Vessel.FlowAt(_who.Rb.position)).magnitude : 0f;
        float goal = Mathf.Max(Mathf.Max(_want, _kick), Mathf.SmoothStep(0f, SpeedShare, Mathf.InverseLerp(SpeedFrom, SpeedFull, speed)));
        _strength = Mathf.MoveTowards(_strength, goal, dt * (goal > _strength ? Rise : Fall));
        _kick = Mathf.MoveTowards(_kick, 0f, dt * 2.5f);
        _want = Mathf.MoveTowards(_want, 0f, dt * 2f); // Show keeps it up; stops being called: it fades

        for (int i = 0; i < Samples; i++) // newest first
        {
            int k = (_head - i + Samples) % Samples;
            s_pos[i] = _pos[k];
            s_rot[i] = _rot[k];
        }
        Shader.SetGlobalVectorArray(PosId, s_pos);
        Shader.SetGlobalVectorArray(RotId, s_rot);
        Shader.SetGlobalVector(ShapeId, _shape);
        Shader.SetGlobalVector(StateId, new Vector4(_strength, Window, Time.time, _kick));
        Shader.SetGlobalVector(CentreId, _centre);
        Transform hub = _legs ? (_legs.body ? _legs.body : _legs.transform) : null;
        Shader.SetGlobalVector(HubId, hub ? new Vector4(hub.position.x, hub.position.y, hub.position.z, 1f) : Vector4.zero);
    }

    static readonly Vector4[] s_pos = new Vector4[Samples], s_rot = new Vector4[Samples]; // static-ok: scratch, rewritten every use

    // The body's size in its shown space (the smear's chunk size), and its renderers flagged (each material slot).
    void Measure(Transform body)
    {
        Unflag();
        _measured = body;
        Bounds b = new Bounds(Vector3.zero, Vector3.one * 0.5f);
        bool any = false;
        _block ??= new MaterialPropertyBlock();
        foreach (MeshRenderer r in body.GetComponentsInChildren<MeshRenderer>())
        {
            if (!r.TryGetComponent(out MeshFilter f) || !f.sharedMesh) continue;
            Bounds m = f.sharedMesh.bounds;
            Matrix4x4 to = body.worldToLocalMatrix * r.transform.localToWorldMatrix;
            for (int c = 0; c < 8; c++)
            {
                Vector3 corner = m.center + Vector3.Scale(m.extents, new Vector3((c & 1) == 0 ? -1 : 1, (c & 2) == 0 ? -1 : 1, (c & 4) == 0 ? -1 : 1));
                Vector3 local = to.MultiplyPoint3x4(corner);
                if (!any) { b = new Bounds(local, Vector3.zero); any = true; }
                else b.Encapsulate(local);
            }
            Flag(r, 1f);
            _flagged.Add(r);
        }
        Vector3 e = b.extents;
        _shape = new Vector4(e.x, e.y, e.z, (e.x + e.y + e.z) / 3f);
        _centre = new Vector4(b.center.x, b.center.y, b.center.z, MaxReach * _shape.w);
        _legs = _who ? _who.GetComponentInChildren<SpiderLegWalker>() : null;
    }

    void Flag(Renderer r, float on)
    {
        for (int i = 0; i < r.sharedMaterials.Length; i++) // per slot: VirusHead keeps per-slot blocks (it reads them first)
        {
            r.GetPropertyBlock(_block, i);
            _block.SetFloat(OnId, on);
            r.SetPropertyBlock(_block, i);
        }
    }

    void Unflag()
    {
        foreach (Renderer r in _flagged) if (r) Flag(r, 0f);
        _flagged.Clear();
    }

    void OnDisable()
    {
        _block ??= new MaterialPropertyBlock();
        Unflag();
        _measured = null;
        Shader.SetGlobalVector(StateId, Vector4.zero); // globals outlive play mode
        Shader.SetGlobalVector(HubId, Vector4.zero);
    }
}
