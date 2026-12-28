using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

/// <summary>
/// Focus mode's screen sweep: a circle grows from the impact under the virus and turns what it covers into the
/// terminal view (Custom/FocusSweep). Drawn as a clip-space quad parented to the camera; while sweeping, cell
/// materials show their backs (INVERT_BACKFACES) and depth of field fades out. Driven by Trigger(bool) (the camera's
/// focus-mode events in the scene).
/// </summary>
[DisallowMultipleComponent]
[DefaultExecutionOrder(1300)]
public class FocusSweep : MonoBehaviour
{
    [Tooltip("The virus: the sweep expands from the surface under it (pinned to that surface) and outlines within " +
             "HighlightRadius of it use the material's Player Outline colour.")]
    public Transform point;
    [Tooltip("Camera to overlay. Empty: Camera.main.")]
    public Camera targetCamera;
    [Tooltip("Material using Custom/FocusSweep. Drawn as is (edit it live); per-frame values go through a property block.")]
    public Material screenInvertMaterial;
    [Tooltip("Inside the sweep, cell materials show their backs (focus mode). Off: they draw as they are (the menu: the " +
             "preview virus, drawn over the sweep by its own camera, keeps its colours).")]
    public bool showBacks = true;
    [Tooltip("Volume whose depth of field fades. Empty: the first global volume that has depth of field.")]
    public Volume depthOfFieldVolume;

    const float Duration = 0.5f;        // seconds to cover the screen
    const float ImpactProbe = 6f;       // how far under the point to look for the surface
    const float HighlightRadius = 2.5f; // the player's sphere, legs included
    const float DofGoneAt = 0.5f;       // sweep progress at which depth of field is fully gone
    const string BacksKeyword = "INVERT_BACKFACES";
    static readonly int CentreId = Shader.PropertyToID("_Center"), ProgressId = Shader.PropertyToID("_Progress"),
                        HighlightId = Shader.PropertyToID("_HighlightSphere"), InvertSweepId = Shader.PropertyToID("_InvertSweep"),
                        CullId = Shader.PropertyToID("_Cull");

    bool _on, _wasOn, _backsOn, _warming;
    float _progress;
    Camera _camera;
    GameObject _quad;
    Mesh _mesh;
    MeshRenderer _renderer;
    MaterialPropertyBlock _block;
    Transform _impactSurface;
    Vector3 _impactLocal;
    // Materials switched to Cull Off while showing backs, with their own cull to restore (shared assets: it must).
    readonly Dictionary<Material, float> _backMaterials = new Dictionary<Material, float>();
    DepthOfField _dof; // the volume's runtime copy, with its values to restore
    bool _dofSearched, _dofActive;
    float _dofStart, _dofEnd, _dofAperture;

    // FocusSweepDepthFeature draws (and asks URP for the normals prepass) only while one of these shows.
    static readonly List<FocusSweep> s_instances = new List<FocusSweep>();
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => s_instances.Clear();

    /// <summary>Whether any sweep overlay is drawing this frame (set in LateUpdate, before rendering).</summary>
    public static bool AnyShowing => s_instances.Exists(s => s._warming || s._renderer && s._renderer.enabled);

    /// <summary>The furthest any sweep has covered the screen (eased progress, 0..1); FarBlur fades out by it.</summary>
    public static float Coverage
    {
        get
        {
            float c = 0f;
            foreach (FocusSweep s in s_instances) c = Mathf.Max(c, s.Eased);
            return c;
        }
    }

    public void Trigger(bool on) => _on = on;

    // Exponential ease-in.
    float Eased => _progress <= 0f ? 0f : (Mathf.Pow(2f, 10f * (_progress - 1f)) - 0.0009765625f) / 0.9990234375f;

    void OnEnable() => s_instances.Add(this);

    void OnDisable()
    {
        s_instances.Remove(this);
        Cleanup();
        RestoreDepthOfField();
        SetBacks(false);
    }

    // Prewarm: everything the first sweep does for the first time (the INVERT_BACKFACES variants, Cull Off, the
    // transparent depth + normals passes) for a couple of frames, covering nothing (_InvertSweep.w = 0), so the first
    // focus doesn't stall.
    IEnumerator Start()
    {
        yield return null; // after everyone's Start
        _warming = true;
        SetBacks(true);
        Shader.SetGlobalVector(InvertSweepId, Vector4.zero);
        yield return null;
        yield return null;
        _warming = false;
        if (_progress <= 0.0001f) SetBacks(false);
    }

    void Build()
    {
        Cleanup();
        _camera = targetCamera ? targetCamera : Camera.main;
        if (!_camera || !screenInvertMaterial) return;
        UniversalAdditionalCameraData urp = _camera.GetUniversalAdditionalCameraData();
        if (urp != null) urp.requiresDepthTexture = true; // the outlines read _CameraDepthTexture

        // The vertex stage emits clip space; the quad only sits in front of the camera, on a layer it renders (huge
        // bounds too), so it's never culled.
        int layer = 0;
        while (layer < 31 && (_camera.cullingMask & (1 << layer)) == 0) layer++;
        _quad = new GameObject("__FocusSweepOverlay") { hideFlags = HideFlags.DontSave, layer = layer }; // static-ok: destroyed in OnDisable
        _quad.transform.SetParent(_camera.transform, false);
        _quad.transform.localPosition = Vector3.forward * Mathf.Max(0.05f, _camera.nearClipPlane + 0.01f);
        _mesh = new Mesh
        {
            name = "__FocusSweepQuad", hideFlags = HideFlags.DontSave,
            vertices = new[] { new Vector3(-0.5f, -0.5f), new Vector3(0.5f, -0.5f), new Vector3(-0.5f, 0.5f), new Vector3(0.5f, 0.5f) },
            triangles = new[] { 0, 2, 1, 2, 3, 1 },
            bounds = new Bounds(Vector3.zero, Vector3.one * 100000f),
        };
        _quad.AddComponent<MeshFilter>().sharedMesh = _mesh;
        _renderer = _quad.AddComponent<MeshRenderer>();
        _renderer.sharedMaterial = screenInvertMaterial;
        _renderer.shadowCastingMode = ShadowCastingMode.Off;
        _renderer.receiveShadows = false;
        _renderer.lightProbeUsage = LightProbeUsage.Off;
        _renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
        _renderer.allowOcclusionWhenDynamic = false;
        _renderer.enabled = false;
    }

    void LateUpdate()
    {
        if (!_renderer || (targetCamera ? targetCamera : Camera.main) != _camera || _renderer.sharedMaterial != screenInvertMaterial) Build();
        if (!_renderer) return;
        if (_on && !_wasOn) CaptureImpact(); // each sweep starts where this one hits
        _wasOn = _on;
        _progress = Mathf.Clamp01(_progress + Time.unscaledDeltaTime / Duration * (_on ? 1f : -1f));
        bool showing = _progress > 0.0001f;
        float eased = Eased;
        Vector3 c = _impactSurface ? _impactSurface.TransformPoint(_impactLocal) : point ? point.position : transform.position;
        _block ??= new MaterialPropertyBlock(); // per-frame values only: the material asset keeps the look
        Vector3 p = point ? point.position : c;
        _block.SetVector(CentreId, new Vector4(c.x, c.y, c.z, 1f));
        _block.SetFloat(ProgressId, eased);
        _block.SetVector(HighlightId, new Vector4(p.x, p.y, p.z, point ? HighlightRadius : 0f));
        _renderer.SetPropertyBlock(_block);
        DepthOfField(eased);
        if (!_warming) SetBacks(showing); // Start's prewarm holds them on
        if (_backsOn) Shader.SetGlobalVector(InvertSweepId, new Vector4(c.x, c.y, c.z, eased));
        _renderer.enabled = showing;
    }

    // The spot on the surface under the point, kept in the surface's own space so the sweep rides it.
    void CaptureImpact()
    {
        _impactSurface = null;
        ISurfaceContact contact = point ? point.GetComponentInParent<ISurfaceContact>() : null;
        if (contact == null || !contact.OnSurface || !contact.Surface) return;
        Vector3 down = -contact.SurfaceNormal, hit = point.position + down * 0.5f; // fallback: just under the body
        float nearest = float.MaxValue;
        foreach (RaycastHit h in Physics.RaycastAll(point.position - down * 0.05f, down, ImpactProbe, ~0, QueryTriggerInteraction.Ignore))
            if (!h.transform.IsChildOf(point.root) && h.distance < nearest) { nearest = h.distance; hit = h.point; }
        _impactSurface = contact.Surface;
        _impactLocal = _impactSurface.InverseTransformPoint(hit);
    }

    // Inside the sweep, BloodCellTriplanar surfaces show their backs: their materials go Cull Off and the shader drops
    // front faces inside the same circle, in colour and depth, so the outlines trace the insides.
    void SetBacks(bool on)
    {
        on &= showBacks;
        if (on == _backsOn) return;
        _backsOn = on;
        if (on)
        {
            Shader cell = Shader.Find("Custom/BloodCellTriplanar");
            foreach (Renderer rend in FindObjectsByType<Renderer>(FindObjectsSortMode.None))
                foreach (Material m in rend.sharedMaterials)
                {
                    if (!m || m.shader != cell || _backMaterials.ContainsKey(m) || !m.HasProperty(CullId)) continue;
                    _backMaterials[m] = m.GetFloat(CullId);
                    m.SetFloat(CullId, (float)CullMode.Off);
                }
            Shader.EnableKeyword(BacksKeyword);
            return;
        }
        Shader.DisableKeyword(BacksKeyword);
        Shader.SetGlobalVector(InvertSweepId, Vector4.zero); // nothing reads a stale sweep (drill x-ray)
        foreach (var pair in _backMaterials) if (pair.Key) pair.Key.SetFloat(CullId, pair.Value);
        _backMaterials.Clear();
    }

    // The outlines are traced from depth before post, so depth of field would blur far ones into a glow. Pushed away
    // as the sweep covers the screen rather than switched off (no pop): Gaussian start/end recede to infinity, Bokeh
    // stops down to f/32, then it's disabled. On the volume's runtime profile copy, never the asset.
    void DepthOfField(float eased)
    {
        if (_dof == null && !FindDepthOfField()) return;
        float k = Mathf.Clamp01(eased / DofGoneAt), keep = Mathf.Max(1f - k, 0.001f);
        _dof.active = _dofActive && k < 0.999f;
        _dof.gaussianStart.value = _dofStart / keep;
        _dof.gaussianEnd.value = _dofEnd / keep;
        _dof.aperture.value = Mathf.Lerp(_dofAperture, 32f, k);
    }

    bool FindDepthOfField()
    {
        if (_dofSearched) return false;
        _dofSearched = true;
        Volume volume = depthOfFieldVolume;
        if (!volume)
            foreach (Volume v in FindObjectsByType<Volume>(FindObjectsSortMode.None))
                if (v.isGlobal && v.sharedProfile && v.sharedProfile.Has<DepthOfField>()) { volume = v; break; }
        if (!volume || !volume.profile.TryGet(out _dof)) { _dof = null; return false; } // .profile: its own runtime copy
        _dofActive = _dof.active;
        _dofStart = _dof.gaussianStart.value;
        _dofEnd = _dof.gaussianEnd.value;
        _dofAperture = _dof.aperture.value;
        return true;
    }

    void RestoreDepthOfField()
    {
        if (_dof != null)
        {
            _dof.active = _dofActive;
            _dof.gaussianStart.value = _dofStart;
            _dof.gaussianEnd.value = _dofEnd;
            _dof.aperture.value = _dofAperture;
        }
        _dof = null;
        _dofSearched = false;
    }

    // The material is the asset itself: never destroyed here. Immediately under a script reload (a deferred Destroy
    // could leave the overlay behind).
    void Cleanup()
    {
        if (ScriptReload.Pending) { if (_quad) DestroyImmediate(_quad); if (_mesh) DestroyImmediate(_mesh); }
        else { if (_quad) Destroy(_quad); if (_mesh) Destroy(_mesh); }
        _quad = null;
        _mesh = null;
        _renderer = null;
    }
}
