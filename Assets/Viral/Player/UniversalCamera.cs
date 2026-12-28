using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Scripting.APIUpdating;

/// <summary>
/// Drives the camera through an ordered list of steps, one list per mode (exactly one mode active). Steps read and
/// write a shared <see cref="CameraFrame"/> top to bottom (each sees the frame made above it); the finished frame is
/// written once per LateUpdate. A new kind of camera behaviour = a <see cref="CameraBehaviour"/> subclass.
/// </summary>
[DefaultExecutionOrder(1200)] // LateUpdate after SimulationTickerLate (1100) so the camera follows this frame's finalized player View
public class UniversalCamera : MonoBehaviour
{
    /// <summary>Gameplay owns the pointer (clicking something in the world): drag-to-look ignores its button.</summary>
    public static bool PointerCaptured;

    /// <summary>Unlock / show the cursor whatever the mode says (command mode); look that needs a locked cursor stops.</summary>
    public static bool FreeCursor // static-ok: no state of its own, backed by s_freeCursor (reset in ResetStatics)
    {
        get => s_freeCursor;
        set
        {
            if (s_freeCursor == value) return;
            s_freeCursor = value;
            foreach (UniversalCamera c in FindObjectsByType<UniversalCamera>(FindObjectsSortMode.None))
                if (c.isActiveAndEnabled) c.ApplyCursor(c.ActiveMode);
        }
    }
    static bool s_freeCursor;

    /// <summary>While set, a camera whose target is 'root' (or under it) follows 'standIn' instead (a swallowed
    /// creature's last point at the surface, so the camera doesn't sink into the cell after it). null clears.</summary>
    public static void StandIn(Transform root, Transform standIn)
    {
        if (!root) return;
        if (standIn) s_standIns[root] = standIn;
        else s_standIns.Remove(root);
    }
    static readonly Dictionary<Transform, Transform> s_standIns = new Dictionary<Transform, Transform>();
    const string MotionBlurPrefKey = "Viral.MotionBlur";
    static int s_motionBlurPref = -1;

    /// <summary>User toggle for adaptive URP camera motion blur, persisted in PlayerPrefs (default on).</summary>
    public static bool MotionBlurEnabled // static-ok: backed by s_motionBlurPref (reset in ResetStatics)
    {
        get
        {
            if (s_motionBlurPref < 0) s_motionBlurPref = PlayerPrefs.GetInt(MotionBlurPrefKey, 1);
            return s_motionBlurPref != 0;
        }
        set
        {
            int next = value ? 1 : 0;
            if (s_motionBlurPref == next) return;
            s_motionBlurPref = next;
            PlayerPrefs.SetInt(MotionBlurPrefKey, next);
            PlayerPrefs.Save();
        }
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        PointerCaptured = false;
        s_freeCursor = false;
        s_standIns.Clear();
        s_trauma = s_punch = s_punchVelocity = s_boost = s_bankTarget = s_bank = s_zoom = s_zoomAmount = s_zoomUntil = s_boostUntil = 0f;
        s_stopUntil = 0f;
        s_stopped = false;
        s_distance = s_distanceWant = 1f;
        s_distanceFrame = -1;
        s_motionBlurPref = -1;
    }

    // ---- view distance (the user: zoom out with the wheel, from where it is up to twice as far, flying or walking): a
    // factor on the camera's offset from its target, put on after the steps and taken off next frame like the shake
    // (the steps never see it, so it never compounds). Not in Focus (its own framing). Shared by every rig.
    const float MaxDistance = 2f, WheelStep = 0.18f, DistanceEase = 12f;
    static float s_distance = 1f, s_distanceWant = 1f;
    static int s_distanceFrame = -1;
    Vector3 _distanceApplied;

    // Once a frame: the wheel moves the wanted distance (not while a menu, command mode, the console or the head view
    // has the mouse), the distance eases to it.
    static void UpdateDistance(float dt)
    {
        if (s_distanceFrame == Time.frameCount) return;
        s_distanceFrame = Time.frameCount;
        Mouse mouse = Mouse.current;
        VirusMovement me = VirusMovement.Local;
        bool free = mouse != null && !TerminalMenu.AnyOpen && !CommandMode.Active && CommandLine.Keys != null && !(me && me.ClaimsEscape);
        if (free)
        {
            float raw = mouse.scroll.ReadValue().y;
            float notches = InputSystem.settings.scrollDeltaBehavior == InputSettings.ScrollDeltaBehavior.KeepPlatformSpecificInputRange || Mathf.Abs(raw) >= 20f
                ? raw / 120f
                : raw;
            if (notches != 0f) s_distanceWant = Mathf.Clamp(s_distanceWant - notches * WheelStep, 1f, MaxDistance);
        }
        s_distance = Mathf.Lerp(s_distance, s_distanceWant, 1f - Mathf.Exp(-DistanceEase * dt));
    }

    // ---- hit-stop: game time nearly frozen for a few hundredths of a second of real time (a heavy landing sells its
    // hit). Only from normal speed (never fights the pause menu's 0 or Perf's freeze); given back exactly, and not
    // while paused (the pause would restore our slow scale on resume).
    const float HitStopScale = 0.05f;
    static float s_stopUntil;
    static bool s_stopped;

    public static void HitStop(float seconds)
    {
        if (!s_stopped && Time.timeScale != 1f) return;
        s_stopUntil = Mathf.Max(s_stopUntil, Time.realtimeSinceStartup + seconds);
        if (s_stopped) return;
        s_stopped = true;
        Time.timeScale = HitStopScale;
    }

    static void EndHitStop()
    {
        if (!s_stopped || Time.realtimeSinceStartup < s_stopUntil || Time.timeScale == 0f) return;
        if (Time.timeScale == HitStopScale) Time.timeScale = 1f;
        s_stopped = false;
    }

    static Transform Followed(Transform t)
    {
        if (!t || s_standIns.Count == 0) return t;
        foreach (var kv in s_standIns)
            if (kv.Key && kv.Value && (t == kv.Key || t.IsChildOf(kv.Key))) return kv.Value;
        return t;
    }

    /// <summary>World-space pose (+ lens) passed down the step list.</summary>
    public struct CameraFrame
    {
        public Vector3 position;
        public Quaternion rotation;
        public float fieldOfView;      // seeded with the Camera's authored FOV each tick
        public bool orthographic;
        public float orthographicSize;
        public bool fovDriven, projectionDriven; // only a mode with such a step touches the Camera's FOV / projection
        public Vector3 Up => rotation * Vector3.up;
    }

    [Serializable]
    public class CameraMode
    {
        public string name = "Mode";
        [Tooltip("Lock and hide the cursor (FreeCursor overrides).")]
        public bool lockCursor = true;
        [Header("Transition in (from the current pose / lens; SetMode(snap: true) skips it)")]
        [Min(0f)] public float transitionDuration = 0.35f;
        [Tooltip("X = normalized time, Y = blend.")]
        public AnimationCurve transitionCurve = AnimationCurve.EaseInOut(0f, 0f, 1f, 1f);
        [Tooltip("Position and rotation carry the camera's own motion and spring into the mode instead of easing in " +
                 "from a standstill. FOV and projection still follow the curve.")]
        public bool transitionMomentum = true;
        [Range(0.2f, 1f), Tooltip("1 settles without overshoot; lower springs past and back.")]
        public float transitionDamping = 0.7f;

        [SerializeReference] public List<CameraBehaviour> behaviours = new List<CameraBehaviour>();
    }

    /// <summary>One step of a mode. Serialized by class name (scene: `asm: Viral`): never rename a step class or its
    /// fields. [MovedFrom]: the scene stored them as Assembly-CSharp types before the Viral assembly.</summary>
    [Serializable]
    public abstract class CameraBehaviour
    {
        public bool enabled = true;
        /// <summary>Reset runtime state (on Awake and on entering the mode).</summary>
        public virtual void Initialise() { }
        /// <summary>Skipped while there's no target (a late-spawning player is normal).</summary>
        public virtual bool RequiresTarget => true;
        public abstract void Apply(ref CameraFrame frame, Transform target, float dt, bool snap);
    }

    /// <summary>World; Self = the frame from the steps above; TargetUp = at the target, Y along target.up, the
    /// target's spin round that axis ignored. (Parent / Target kept for the serialized enum values.)</summary>
    public enum ReferenceSpace { World, Self, Parent, Target, TargetUp }

    /// <summary>Frame-rate independent smoothing weight; 1 (snap) when smoothing is off.</summary>
    static float Damp(float smoothTime, float dt, bool snap) =>
        snap || smoothTime <= 0f || dt <= 0f ? 1f : 1f - Mathf.Exp(-dt / smoothTime);

    static Vector3 UpOf(Transform t) => t.up.sqrMagnitude > 1e-6f ? t.up.normalized : Vector3.up;

    const float UpJump = 25f;       // degrees in one frame: more is a snap (the body landing), not crawling round a curve
    const float UpCrawlRate = 900f; // deg/s crawl allowance so fast small-object orbits at lower fps still track 1:1
    const float UpCatchUp = 9f;     // 1/s the rest of a landing snap is eased in at

    static Vector3 StepTargetUp(Vector3 current, Vector3 targetUp, float dt)
    {
        float gap = Vector3.Angle(current, targetUp);
        float maxCrawl = Mathf.Max(UpJump, UpCrawlRate * Mathf.Max(0f, dt));
        float step = gap <= maxCrawl ? gap : maxCrawl + (gap - maxCrawl) * (1f - Mathf.Exp(-UpCatchUp * Mathf.Max(0f, dt)));
        return Vector3.RotateTowards(current, targetUp, step * Mathf.Deg2Rad, 0f).normalized;
    }

    static T Near<T>(Transform t) where T : Component
    {
        T c = t.GetComponentInParent<T>();
        return c ? c : t.GetComponentInChildren<T>();
    }

    static float SmallSupportFactor(Transform target, ref Transform cachedTarget, ref Organism organism,
                                    ref Transform cachedSupport, ref MeshFilter supportMesh, ref Renderer supportRenderer)
    {
        if (cachedTarget != target)
        {
            cachedTarget = target;
            organism = target ? Near<Organism>(target) : null;
            cachedSupport = null;
            supportMesh = null;
            supportRenderer = null;
        }
        if (!organism || !organism.OnSurface || !organism.Surface) return 0f;
        Transform sup = organism.Surface;
        if (cachedSupport != sup)
        {
            cachedSupport = sup;
            supportMesh = sup.TryGetComponent(out MeshFilter mf) ? mf : sup.GetComponentInChildren<MeshFilter>();
            supportRenderer = sup.TryGetComponent(out Renderer ren) ? ren : sup.GetComponentInChildren<Renderer>();
        }
        float radius = float.PositiveInfinity;
        if (supportMesh && supportMesh.sharedMesh)
        {
            Vector3 s = supportMesh.transform.lossyScale;
            float maxScale = Mathf.Max(Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.y)), Mathf.Abs(s.z));
            radius = Mathf.Max(0.25f, supportMesh.sharedMesh.bounds.extents.magnitude * maxScale);
        }
        else if (supportRenderer)
        {
            radius = Mathf.Max(0.25f, supportRenderer.bounds.extents.magnitude);
        }
        return float.IsInfinity(radius) ? 0f : 1f - Mathf.Clamp01((radius - 4f) / 12f);
    }

    static Quaternion TargetUpBasis(Transform target, Vector3 up, Quaternion fallback)
    {
        Vector3 forward = Vector3.ProjectOnPlane(fallback * Vector3.forward, up);
        if (forward.sqrMagnitude < 1e-6f) forward = Vector3.ProjectOnPlane(target.forward, up);
        if (forward.sqrMagnitude < 1e-6f) forward = Vector3.Cross(Mathf.Abs(up.y) < 0.9f ? Vector3.up : Vector3.right, up);
        return Quaternion.LookRotation(forward.normalized, up);
    }

    // ---------------------------------------------------------------- component

    [Tooltip("Default target for every step.")]
    public Transform target;
    [Tooltip("If Target is empty, look for a GameObject with this tag (a player that spawns later).")]
    public string targetTag = "";
    [Tooltip("Camera that FOV / projection steps drive. Empty: the first in this object or its children.")]
    public Camera targetCamera;
    [Tooltip("Seconds to ease toward the FOV the steps ask for. 0 snaps.")]
    public float fieldOfViewSmoothing = 0.25f;
    public List<CameraMode> modes = new List<CameraMode>();
    [Tooltip("Index of the mode in use.")]
    public int activeMode;

    public CameraMode ActiveMode =>
        modes != null && activeMode >= 0 && activeMode < modes.Count ? modes[activeMode] : null;

    bool _snapNextTick = true; // snap the first tick so it never lerps in from the origin
    float _nextTargetSearch;
    float _baseFieldOfView = 60f; // the Camera's authored lens: the resting one
    bool _baseOrthographic;
    float _baseOrthographicSize = 5f;
    bool _fovWasDriven, _projectionWasDriven;

    // Mode transition: start pose / lens captured in SetMode, blended toward the incoming mode's live result.
    bool _transitionActive;
    float _transitionElapsed;
    Vector3 _startPosition;
    Quaternion _startRotation = Quaternion.identity;
    float _startFieldOfView = 60f;
    Matrix4x4 _startProjection = Matrix4x4.identity;
    bool _projectionOverridden;

    // Momentum transition: the gap to the incoming pose decays on a damped spring seeded with the camera's velocity.
    bool _inertiaPending;
    Vector3 _inertiaPosition, _inertiaPositionVelocity;
    Vector3 _inertiaRotation, _inertiaRotationVelocity; // axis * radians

    // The camera's recent motion, measured from its own output.
    bool _motionSeeded;
    Vector3 _lastPosition, _velocity, _angularVelocity;
    Quaternion _lastRotation = Quaternion.identity;

    /// <summary>Switch by name, ignoring case; the incoming mode blends in from the current state (snap skips it).
    /// The already-active mode just reapplies its cursor (after a UI changed it). False if not found.</summary>
    public bool SetMode(string name, bool snap = false)
    {
        if (modes == null || string.IsNullOrEmpty(name)) return false;
        int index = modes.FindIndex(m => m != null && string.Equals(m.name, name, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return false;
        CameraMode mode = modes[index];
        bool changed = index != activeMode;
        if (changed)
        {
            activeMode = index;
            InitialiseSteps(mode);
        }
        ApplyCursor(mode);
        if (snap) Teleport();
        else if (changed) BeginTransition(mode);
        return true;
    }

    /// <summary>Skip smoothing for one tick (respawn, cut). Cancels any transition.</summary>
    public void Teleport()
    {
        _transitionActive = false;
        _motionSeeded = false;
        _velocity = _angularVelocity = Vector3.zero;
        _blurWeight = 0f;
        ClearProjectionOverride();
        _snapNextTick = true;
    }

    static void InitialiseSteps(CameraMode mode)
    {
        foreach (CameraBehaviour step in mode.behaviours) step?.Initialise();
    }

    void BeginTransition(CameraMode mode)
    {
        _transitionElapsed = 0f;
        _transitionActive = mode.transitionDuration > 0f;
        if (!_transitionActive) return;
        _startPosition = transform.position;
        _startRotation = transform.rotation;
        _startFieldOfView = targetCamera ? targetCamera.fieldOfView : _baseFieldOfView;
        if (targetCamera) _startProjection = targetCamera.projectionMatrix; // an interrupted morph continues
        // Momentum: the offset is taken on the first tick (once the incoming pose exists); the velocity now.
        _inertiaPending = mode.transitionMomentum;
        _inertiaPositionVelocity = _velocity;
        _inertiaRotationVelocity = _angularVelocity;
        _snapNextTick = false; // a queued snap mustn't defeat the transition
    }

    Matrix4x4 ProjectionMatrix(bool orthographic, float orthographicSize, float fieldOfView)
    {
        float aspect = Mathf.Max(0.0001f, targetCamera.aspect);
        float near = Mathf.Max(0.0001f, targetCamera.nearClipPlane);
        float far = Mathf.Max(near + 0.0001f, targetCamera.farClipPlane);
        if (!orthographic) return Matrix4x4.Perspective(Mathf.Clamp(fieldOfView, 1f, 179f), aspect, near, far);
        float h = Mathf.Max(0.0001f, orthographicSize);
        return Matrix4x4.Ortho(-h * aspect, h * aspect, -h, h, near, far);
    }

    void ClearProjectionOverride()
    {
        if (!targetCamera || !_projectionOverridden) return;
        targetCamera.ResetProjectionMatrix();
        _projectionOverridden = false;
    }

    void ApplyCursor(CameraMode mode)
    {
        if (mode == null) return;
        bool locked = mode.lockCursor && !s_freeCursor;
        Cursor.lockState = locked ? CursorLockMode.Locked : CursorLockMode.None;
        Cursor.visible = !locked;
    }

    void Awake()
    {
        if (!targetCamera) targetCamera = GetComponentInChildren<Camera>();
        if (targetCamera)
        {
            // One anti-aliasing for every machine (no presets): SMAA at Low quality, ~1.5x FXAA's cost (~0.1 ms at 1440p
            // on an RTX 5070, well under a millisecond on integrated graphics) but edges only: FXAA softens the whole
            // image, and the cells' detail must stay crisp. Cel shading's hard bands shimmered with none.
            if (targetCamera.TryGetComponent(out UniversalAdditionalCameraData data))
            {
                data.renderPostProcessing = true;
                data.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
                data.antialiasingQuality = AntialiasingQuality.Low;
            }
            _baseFieldOfView = targetCamera.fieldOfView;
            _baseOrthographic = targetCamera.orthographic;
            _baseOrthographicSize = targetCamera.orthographicSize;
        }
        if (ActiveMode != null) InitialiseSteps(ActiveMode);
    }

    void OnEnable()
    {
        Teleport();
        ApplyCursor(ActiveMode);
    }

    void OnApplicationFocus(bool hasFocus)
    {
        if (hasFocus && isActiveAndEnabled) ApplyCursor(ActiveMode);
    }

    void LateUpdate()
    {
        EndHitStop();
        TakeKickOff(); // last frame's shake / punch: the steps start from the clean pose
        transform.position -= _distanceApplied; // and last frame's view distance
        _distanceApplied = Vector3.zero;
        UpdateDistance(Time.unscaledDeltaTime);
        CameraMode mode = ActiveMode;
        if (mode == null) return;
        ResolveTargetIfMissing();
        float dt = Time.deltaTime;
        bool snap = _snapNextTick;
        _snapNextTick = false;

        // Every step in the scene's modes owns its channel outright, so the frame starts from the visible pose.
        var frame = new CameraFrame
        {
            position = transform.position,
            rotation = transform.rotation,
            fieldOfView = _baseFieldOfView,
            orthographic = targetCamera ? targetCamera.orthographic : _baseOrthographic,
            orthographicSize = targetCamera ? targetCamera.orthographicSize : _baseOrthographicSize,
        };
        Transform followed = Followed(target);
        foreach (CameraBehaviour step in mode.behaviours)
            if (step != null && step.enabled && (followed || !step.RequiresTarget)) step.Apply(ref frame, followed, dt, snap);

        // One transition weight for every channel, so they arrive together.
        bool transition = _transitionActive, done = false;
        float weight = 1f;
        if (transition)
        {
            _transitionElapsed += Mathf.Max(0f, dt);
            float linear = Mathf.Clamp01(_transitionElapsed / Mathf.Max(mode.transitionDuration, 0.0001f));
            weight = mode.transitionCurve != null ? Mathf.Clamp01(mode.transitionCurve.Evaluate(linear)) : linear;
            done = linear >= 1f;
        }

        Vector3 position = frame.position;
        Quaternion rotation = frame.rotation;
        if (transition && mode.transitionMomentum)
        {
            if (_inertiaPending)
            {
                _inertiaPending = false;
                _inertiaPosition = _startPosition - frame.position;
                _inertiaRotation = RotationVector(_startRotation * Quaternion.Inverse(frame.rotation));
            }
            float zeta = Mathf.Clamp(mode.transitionDamping, 0.2f, 1f);
            float omega = 4f / (zeta * Mathf.Max(mode.transitionDuration, 0.01f));
            Spring(ref _inertiaPosition, ref _inertiaPositionVelocity, omega, zeta, dt);
            Spring(ref _inertiaRotation, ref _inertiaRotationVelocity, omega, zeta, dt);
            position += _inertiaPosition;
            rotation = RotationFromVector(_inertiaRotation) * rotation;
            // Done once the curve (FOV, projection) has finished and the spring has settled.
            bool settled = _inertiaPosition.sqrMagnitude < 1e-6f && _inertiaPositionVelocity.sqrMagnitude < 1e-4f &&
                           _inertiaRotation.sqrMagnitude < 1e-8f && _inertiaRotationVelocity.sqrMagnitude < 1e-6f;
            done &= settled || _transitionElapsed > mode.transitionDuration * 4f;
        }
        else if (transition)
        {
            position = Vector3.Lerp(_startPosition, position, weight);
            rotation = Quaternion.Slerp(_startRotation, rotation, weight);
        }
        if (followed && !frame.orthographic && mode.name != "Focus" && s_distance > 1.001f)
        {
            _distanceApplied = (position - followed.position) * (s_distance - 1f);
            position += _distanceApplied;
        }
        transform.SetPositionAndRotation(position, rotation);
        TrackMotion(position - _distanceApplied, rotation, dt, snap);

        if (targetCamera && (frame.projectionDriven || _projectionWasDriven))
        {
            // The Camera's own values point at the destination; during a morph the matrix below is what renders.
            bool orthographic = frame.projectionDriven ? frame.orthographic : _baseOrthographic;
            float size = frame.projectionDriven ? Mathf.Max(0.0001f, frame.orthographicSize) : _baseOrthographicSize;
            targetCamera.orthographic = orthographic;
            targetCamera.orthographicSize = size;
            if (transition)
            {
                Matrix4x4 to = ProjectionMatrix(orthographic, size, frame.fovDriven ? frame.fieldOfView : _baseFieldOfView);
                var m = new Matrix4x4();
                for (int i = 0; i < 16; i++) m[i] = Mathf.LerpUnclamped(_startProjection[i], to[i], weight);
                targetCamera.projectionMatrix = m;
                _projectionOverridden = true;
            }
            else ClearProjectionOverride();
            _projectionWasDriven = frame.projectionDriven;
        }
        else ClearProjectionOverride();

        if (targetCamera && (frame.fovDriven || _fovWasDriven))
        {
            // A mode transition's FOV blend takes precedence over the ordinary smoothing.
            float wanted = frame.fovDriven ? frame.fieldOfView : _baseFieldOfView;
            float w = transition ? weight : Damp(fieldOfViewSmoothing, dt, snap);
            targetCamera.fieldOfView = Mathf.Lerp(transition ? _startFieldOfView : targetCamera.fieldOfView, wanted, w);
            if (frame.fovDriven) _fovWasDriven = true;
            else if ((transition ? done : w >= 0.9999f) || Mathf.Abs(targetCamera.fieldOfView - _baseFieldOfView) < 0.001f)
            {
                targetCamera.fieldOfView = _baseFieldOfView;
                _fovWasDriven = false;
            }
        }

        PutKickOn(dt);
        Pulse(dt);
        StepMotionBlur(dt, followed, frame, snap);

        if (done)
        {
            _transitionActive = false;
            ClearProjectionOverride(); // back to Unity's own destination matrix
        }
    }

    // ---------------- impact kicks: a shake and a FOV punch on top of the finished frame ----------------
    // Anything can call Kick (Burst, Launch, landings, slams) so the player's moves land with weight. Put on after the
    // steps and taken back off at the start of the next LateUpdate: the steps (which start from the visible pose) and
    // the momentum tracking never see it. Cost: a few floats a frame.
    static float s_trauma, s_punch, s_punchVelocity;
    Quaternion _shakeApplied = Quaternion.identity;
    float _punchApplied;
    const float TraumaDecay = 2.4f;    // trauma lost per second (a full hit settles in ~0.4 s)
    const float ShakeAngle = 2.2f;     // degrees at full trauma (shake = trauma squared: small hits stay subtle)
    const float ShakeFrequency = 24f;  // noise per second
    const float PunchSpring = 15f, PunchDamping = 0.45f; // the FOV punch springs out and back, overshooting a little

    /// <summary>A hit the camera feels: 'trauma' (0..1, stacks) shakes it, 'fovPunch' degrees (+ wider, - tighter)
    /// springs the field of view out and back.</summary>
    public static void Kick(float trauma, float fovPunch)
    {
        s_trauma = Mathf.Min(1f, s_trauma + trauma);
        s_punchVelocity += fovPunch * PunchSpring * 1.6f; // an impulse: peaks near fovPunch
    }

    void TakeKickOff()
    {
        if (_shakeApplied != Quaternion.identity) transform.rotation *= Quaternion.Inverse(_shakeApplied);
        if (targetCamera && _punchApplied != 0f) targetCamera.fieldOfView -= _punchApplied;
        _shakeApplied = Quaternion.identity;
        _punchApplied = 0f;
    }

    void PutKickOn(float dt)
    {
        float h = Mathf.Min(dt, 0.05f);
        s_trauma = Mathf.Max(0f, s_trauma - TraumaDecay * dt);
        s_punchVelocity += (-PunchSpring * PunchSpring * s_punch - 2f * PunchDamping * PunchSpring * s_punchVelocity) * h;
        s_punch += s_punchVelocity * h;
        float shake = s_trauma * s_trauma;
        if (shake > 1e-4f)
        {
            float t = Time.time * ShakeFrequency;
            _shakeApplied = Quaternion.Euler(new Vector3(Noise(t, 0f), Noise(t, 7.3f), Noise(t, 13.1f) * 0.6f) * (ShakeAngle * shake));
            transform.rotation *= _shakeApplied;
        }
        // The drift's bank rides on the shake (taken off together next frame).
        s_bank = Mathf.Lerp(s_bank, s_bankTarget, 1f - Mathf.Exp(-6f * dt));
        if (Mathf.Abs(s_bank) > 0.01f)
        {
            Quaternion roll = Quaternion.AngleAxis(s_bank, Vector3.forward);
            _shakeApplied *= roll;
            transform.rotation *= roll;
        }
        float zoomGoal = Time.time < s_zoomUntil ? s_zoomAmount : 0f;
        s_zoom = Mathf.Lerp(s_zoom, zoomGoal, 1f - Mathf.Exp(-(zoomGoal > s_zoom ? 16f : 3.5f) * dt)); // in fast, out gently
        float fov = s_punch + s_zoom;
        if (targetCamera && !targetCamera.orthographic && Mathf.Abs(fov) > 1e-3f)
        {
            _punchApplied = fov;
            targetCamera.fieldOfView += fov;
        }
    }

    static float Noise(float t, float seed) => Mathf.PerlinNoise(t, seed) * 2f - 1f;

    // ---------------- boost pulse: a warp on the dash ----------------
    // A global post-processing volume made on first use: barrel lens distortion (the edges rush outward) and a
    // chromatic-aberration fringe, weighted by a pulse that fades over the dash. Cost: two post effects, only while
    // the weight is above 0 (the volume is disabled otherwise).
    static float s_boost;
    static float s_bankTarget, s_bank; // camera roll (degrees) toward a drift, eased
    static float s_zoom, s_zoomAmount, s_zoomUntil, s_boostUntil; // a held FOV push and warp (a dash), and until when

    /// <summary>A held FOV push (a dash): eases in fast to 'degrees', holds for 'seconds', eases out gently. (A spring
    /// punch peaked and sprang back while the dash was still at full speed: it came out too early.)</summary>
    public static void Zoom(float degrees, float seconds) { s_zoomAmount = degrees; s_zoomUntil = Time.time + seconds; }

    /// <summary>Roll the view 'degrees' about its forward axis (a drift leaning into the turn); 0 to level. Eased.</summary>
    public static void Bank(float degrees) => s_bankTarget = degrees;
    Volume _boostVolume;
    [NonSerialized] Volume _motionBlurVolume;
    [NonSerialized] MotionBlur _motionBlur;
    [NonSerialized] float _blurWeight;
    [NonSerialized] Transform _blurTarget, _blurSupport;
    [NonSerialized] Organism _blurOrganism;
    [NonSerialized] MeshFilter _blurMesh;
    [NonSerialized] Renderer _blurRenderer;
    const float BoostFade = 2.6f;          // pulse lost per second (gone in ~0.4 s, the dash's length)
    const float BoostDistortion = -0.38f;  // lens distortion at full pulse (negative: barrel)
    const float BoostFringe = 0.85f;       // chromatic aberration at full pulse

    /// <summary>Pre-creates global boost and motion-blur volumes and activates a minimal warmup frame so URP compiles
    /// post passes behind the transition shutter rather than hitching on the first dash or fast small-cell orbit.</summary>
    public static void PrewarmPost()
    {
        UniversalCamera cam = FindAnyObjectByType<UniversalCamera>();
        if (!cam) return;
        if (cam.targetCamera && cam.targetCamera.TryGetComponent(out UniversalAdditionalCameraData data))
            data.renderPostProcessing = true;
        cam.EnsureBoostVolume();
        cam._boostVolume.weight = 0.002f;
        cam._boostVolume.enabled = true;
        cam.EnsureMotionBlurVolume();
        if (cam._motionBlur) cam._motionBlur.intensity.value = 0.005f;
        cam._motionBlurVolume.weight = 0.002f;
        cam._motionBlurVolume.enabled = true;
    }

    /// <summary>The warp of a boost (Burst): 'amount' 0..1, fading by itself.</summary>
    public static void Boost(float amount, float hold = 0f)
    {
        s_boost = Mathf.Max(s_boost, Mathf.Clamp01(amount));
        if (hold > 0f) s_boostUntil = Mathf.Max(s_boostUntil, Time.time + hold);
    }

    void EnsureBoostVolume()
    {
        if (_boostVolume) return;
        GameObject go = PlayObjects.Make("Boost Volume", HideFlags.HideAndDontSave);
        _boostVolume = go.AddComponent<Volume>();
        _boostVolume.isGlobal = true;
        _boostVolume.priority = 50f;
        VolumeProfile profile = ScriptableObject.CreateInstance<VolumeProfile>();
        profile.hideFlags = HideFlags.HideAndDontSave;
        profile.Add<LensDistortion>(true).intensity.Override(BoostDistortion);
        profile.Add<ChromaticAberration>(true).intensity.Override(BoostFringe);
        _boostVolume.sharedProfile = profile;
    }

    void EnsureMotionBlurVolume()
    {
        if (_motionBlurVolume) return;
        GameObject go = PlayObjects.Make("Motion Blur Volume", HideFlags.HideAndDontSave);
        _motionBlurVolume = go.AddComponent<Volume>();
        _motionBlurVolume.isGlobal = true;
        _motionBlurVolume.priority = 45f;
        VolumeProfile profile = ScriptableObject.CreateInstance<VolumeProfile>();
        profile.hideFlags = HideFlags.HideAndDontSave;
        _motionBlur = profile.Add<MotionBlur>(true);
        _motionBlur.mode.Override(MotionBlurMode.CameraOnly);
        _motionBlur.quality.Override(MotionBlurQuality.Medium);
        _motionBlur.intensity.Override(0.32f);
        _motionBlur.clamp.Override(0.04f);
        _motionBlurVolume.sharedProfile = profile;
    }

    void Pulse(float dt)
    {
        if (Time.time >= s_boostUntil) s_boost = Mathf.Max(0f, s_boost - BoostFade * dt); // held through a dash
        if (s_boost <= 0f && !_boostVolume) return;
        EnsureBoostVolume();
        float k = s_boost * s_boost * (3f - 2f * s_boost); // eases off the peak
        _boostVolume.weight = k;
        _boostVolume.enabled = k > 0.001f;
    }

    void StepMotionBlur(float dt, Transform followed, CameraFrame frame, bool snap)
    {
        bool off = !MotionBlurEnabled || snap || frame.orthographic || CommandMode.Active || PauseMenu.IsOpen || MainMenu.IsOpen
            || ActiveMode?.name == "Focus";
        if (off)
        {
            _blurWeight = 0f;
        }
        else
        {
            float small = SmallSupportFactor(followed, ref _blurTarget, ref _blurOrganism, ref _blurSupport, ref _blurMesh, ref _blurRenderer);
            float angDeg = _angularVelocity.magnitude * Mathf.Rad2Deg;
            float linSpeed = _velocity.magnitude;
            float smallOrbit = small > 0.001f ? Mathf.InverseLerp(30f, 210f, angDeg) * (0.45f + 0.55f * small) : 0f;
            float fastMove = Mathf.InverseLerp(95f, 320f, angDeg) * 0.45f + Mathf.InverseLerp(22f, 55f, linSpeed) * 0.35f + s_boost * 0.4f;
            float want = Mathf.Clamp01(Mathf.Max(smallOrbit, fastMove));
            _blurWeight = Mathf.Lerp(_blurWeight, want, 1f - Mathf.Exp(-14f * Mathf.Max(0f, dt)));
        }
        if (_blurWeight <= 0.004f && !_motionBlurVolume) return;
        EnsureMotionBlurVolume();
        if (_motionBlur) _motionBlur.intensity.value = 0.34f * _blurWeight;
        _motionBlurVolume.weight = _blurWeight;
        _motionBlurVolume.enabled = _blurWeight > 0.004f;
    }

    // The camera's own velocity, lightly smoothed, for momentum transitions.
    void TrackMotion(Vector3 position, Quaternion rotation, float dt, bool snap)
    {
        if (_motionSeeded && !snap && dt > 0f)
        {
            float k = 1f - Mathf.Exp(-20f * dt);
            _velocity = Vector3.Lerp(_velocity, (position - _lastPosition) / dt, k);
            _angularVelocity = Vector3.Lerp(_angularVelocity, RotationVector(rotation * Quaternion.Inverse(_lastRotation)) / dt, k);
        }
        else if (snap) _velocity = _angularVelocity = Vector3.zero;
        _lastPosition = position;
        _lastRotation = rotation;
        _motionSeeded = true;
    }

    // Damped spring toward zero, substepped so a long frame can't blow it up.
    static void Spring(ref Vector3 x, ref Vector3 v, float omega, float zeta, float dt)
    {
        if (dt <= 0f) return;
        int steps = Mathf.Clamp(Mathf.CeilToInt(dt * omega / 0.2f), 1, 32);
        float h = dt / steps;
        for (int i = 0; i < steps; i++)
        {
            v += (-omega * omega * x - 2f * zeta * omega * v) * h;
            x += v * h;
        }
    }

    // Rotation as axis * radians (shortest way round), and back.
    static Vector3 RotationVector(Quaternion q)
    {
        if (q.w < 0f) q = new Quaternion(-q.x, -q.y, -q.z, -q.w);
        Vector3 axis = new Vector3(q.x, q.y, q.z);
        float sin = axis.magnitude;
        if (sin < 1e-7f) return axis * 2f; // small angle: ~axis * angle
        return axis / sin * (2f * Mathf.Atan2(sin, q.w));
    }

    static Quaternion RotationFromVector(Vector3 r)
    {
        float angle = r.magnitude;
        return angle < 1e-7f ? Quaternion.identity : Quaternion.AngleAxis(angle * Mathf.Rad2Deg, r / angle);
    }

    void ResolveTargetIfMissing()
    {
        if (target || string.IsNullOrEmpty(targetTag) || Time.unscaledTime < _nextTargetSearch) return;
        _nextTargetSearch = Time.unscaledTime + 0.25f; // not a scene walk every frame while the player loads
        GameObject found = GameObject.FindWithTag(targetTag);
        if (!found) return;
        target = found.transform;
        Teleport();
    }

    // ---------------------------------------------------------------- steps

    /// <summary>Sit at the target + offset in the frame's own rotation (a boom behind the look).</summary>
    [Serializable, MovedFrom(false, sourceAssembly: "Assembly-CSharp")]
    public class TargetPosition : CameraBehaviour
    {
        public Vector3 offset = Vector3.zero;
        public override void Apply(ref CameraFrame frame, Transform target, float dt, bool snap) =>
            frame.position = target.position + frame.rotation * offset;
    }

    /// <summary>Move by 'value' in the frame's own rotation.</summary>
    [Serializable, MovedFrom(false, sourceAssembly: "Assembly-CSharp")]
    public class AddPosition : CameraBehaviour
    {
        public Vector3 value = Vector3.zero;
        public override bool RequiresTarget => false;
        public override void Apply(ref CameraFrame frame, Transform target, float dt, bool snap) =>
            frame.position += frame.rotation * value;
    }

    /// <summary>Look at the target, horizon on target.up.</summary>
    [Serializable, MovedFrom(false, sourceAssembly: "Assembly-CSharp")]
    public class AimAtTarget : CameraBehaviour
    {
        [NonSerialized] bool _seeded;
        [NonSerialized] Vector3 _up, _smoothedUp;
        [NonSerialized] Transform _cachedTarget, _cachedSupport, _lastSupport;
        [NonSerialized] Organism _organism;
        [NonSerialized] MeshFilter _supportMesh;
        [NonSerialized] Renderer _supportRenderer;

        public override void Initialise()
        {
            _seeded = false;
            _up = _smoothedUp = Vector3.zero;
            _cachedTarget = _cachedSupport = _lastSupport = null;
            _organism = null;
            _supportMesh = null;
            _supportRenderer = null;
        }

        public override void Apply(ref CameraFrame frame, Transform target, float dt, bool snap)
        {
            Vector3 direction = target.position - frame.position;
            if (direction.sqrMagnitude < 1e-6f) return;
            direction.Normalize();
            Vector3 targetUp = UpOf(target);
            float small = SmallSupportFactor(target, ref _cachedTarget, ref _organism, ref _cachedSupport, ref _supportMesh, ref _supportRenderer);
            Transform support = _organism && _organism.OnSurface ? _organism.Surface : null;
            if (!_seeded || snap || _up.sqrMagnitude < 1e-6f || _smoothedUp.sqrMagnitude < 1e-6f)
            {
                _up = _smoothedUp = targetUp;
                _seeded = true;
            }
            else
            {
                _up = support && support == _lastSupport ? targetUp : StepTargetUp(_up, targetUp, dt);
                _smoothedUp = Vector3.Slerp(_smoothedUp, _up, Damp(Mathf.Lerp(0.05f, 0.015f, small), dt, snap)).normalized;
            }
            _lastSupport = support;
            Vector3 up = _smoothedUp;
            if (Mathf.Abs(Vector3.Dot(direction, up)) > 0.9999f)
            {
                up = Vector3.ProjectOnPlane(frame.Up, direction); // at the pole: a stable up from the frame
                if (up.sqrMagnitude < 1e-6f) up = frame.rotation * Vector3.right;
            }
            frame.rotation = Quaternion.LookRotation(direction, up);
        }
    }

    /// <summary>Mouse / right stick look. Space Self = free look (a whole quaternion, no pitch limit); TargetUp = yaw
    /// round target.up (heading carried as target.up turns), pitch clamped to Pitch Limit.</summary>
    [Serializable, MovedFrom(false, sourceAssembly: "Assembly-CSharp")]
    public class MouseRotation : CameraBehaviour
    {
        const float StickSpeed = 1000f; // gamepad stick speed before sensitivity

        [Tooltip("X = pitch sensitivity, Y = yaw sensitivity.")]
        public Vector3 value = new Vector3(0.12f, 0.12f, 0f);
        public ReferenceSpace space = ReferenceSpace.TargetUp;
        [Min(0f), Tooltip("Seconds to ease toward the look rotation. 0 = raw.")]
        public float smoothTime = 0f;
        [Tooltip("The mouse turns the camera only while LMB is held (free-cursor modes); otherwise only with a locked " +
                 "cursor. The stick always does.")]
        public bool dragToLook = false;
        [Tooltip("TargetUp only.")]
        public Vector2 pitchLimit = new Vector2(-60f, 70f);

        [NonSerialized] float _pitch, _yaw;
        [NonSerialized] bool _seeded;
        [NonSerialized] Quaternion _free, _basis, _smoothed;
        [NonSerialized] Vector3 _up; // target.up as followed: 1:1 while on the same support, eased only on snap/landing
        [NonSerialized] Transform _cachedTarget, _cachedSupport, _lastSupport;
        [NonSerialized] Organism _organism;
        [NonSerialized] MeshFilter _supportMesh;
        [NonSerialized] Renderer _supportRenderer;
        const float PitchSettle = 4f; // 1/s a view that began past the pitch limit eases back inside it

        public override bool RequiresTarget => space != ReferenceSpace.Self;
        public override void Initialise()
        {
            _seeded = false;
            _cachedTarget = _cachedSupport = _lastSupport = null;
            _organism = null;
            _supportMesh = null;
            _supportRenderer = null;
        }

        public override void Apply(ref CameraFrame frame, Transform target, float dt, bool snap)
        {
            Vector2 delta = Vector2.zero;
            if (dragToLook || Cursor.lockState == CursorLockMode.Locked)
            {
                Mouse mouse = Mouse.current;
                if (mouse != null && (!dragToLook || !PointerCaptured && mouse.leftButton.isPressed)) delta = mouse.delta.ReadValue();
                if (Gamepad.current != null) delta += Gamepad.current.rightStick.ReadValue() * StickSpeed * dt;
            }
            float pitchStep = -delta.y * value.x, yawStep = delta.x * value.y;

            Quaternion desired;
            float small = 0f;
            if (space == ReferenceSpace.Self)
            {
                _lastSupport = null;
                if (!_seeded) _free = frame.rotation;
                desired = _free = Quaternion.Normalize(_free * Quaternion.Euler(pitchStep, yawStep, 0f));
            }
            else
            {
                // Follow target.up 1:1 while continuously crawling the same support; only discontinuous support changes ease via StepTargetUp.
                float supportSmall = SmallSupportFactor(target, ref _cachedTarget, ref _organism, ref _cachedSupport, ref _supportMesh, ref _supportRenderer);
                small = !dragToLook ? supportSmall : 0f;
                Transform support = _organism && _organism.OnSurface ? _organism.Surface : null;
                Vector3 targetUp = UpOf(target);
                _up = !_seeded || snap || _up == Vector3.zero
                    ? targetUp
                    : (support && support == _lastSupport ? targetUp : StepTargetUp(_up, targetUp, dt));
                _lastSupport = support;
                Vector3 up = _up;
                Vector3 prevUp = _basis * Vector3.up;
                _basis = _seeded && Vector3.Dot(prevUp, up) > -0.999f
                    ? Quaternion.Normalize(Quaternion.FromToRotation(prevUp, up) * _basis)
                    : TargetUpBasis(target, up, _seeded ? _basis : frame.rotation);
                if (!_seeded)
                {
                    // Seed yaw / pitch from the incoming view.
                    Quaternion relative = Quaternion.Normalize(Quaternion.Inverse(_basis) * frame.rotation);
                    Vector3 forward = relative * Vector3.forward, right = relative * Vector3.right;
                    float horizontal = Mathf.Sqrt(forward.x * forward.x + forward.z * forward.z);
                    _yaw = (horizontal > 0.00001f ? Mathf.Atan2(forward.x, forward.z) : Mathf.Atan2(-right.z, right.x)) * Mathf.Rad2Deg;
                    _pitch = Mathf.Atan2(-forward.y, Mathf.Max(horizontal, 0.00001f)) * Mathf.Rad2Deg;
                }
                _yaw = Mathf.Repeat(_yaw + yawStep, 360f);
                // Clamped, except a view that began past the limit (a mode starting while looking steeply: landing
                // in a dive): clamping it at once swung the camera, so it eases back in; input can't push it further out.
                float next = _pitch + pitchStep;
                if (snap || (_pitch >= pitchLimit.x && _pitch <= pitchLimit.y)) _pitch = Mathf.Clamp(next, pitchLimit.x, pitchLimit.y);
                else
                {
                    float edge = _pitch < pitchLimit.x ? pitchLimit.x : pitchLimit.y;
                    if (Mathf.Abs(next - edge) < Mathf.Abs(_pitch - edge)) _pitch = next;
                    float settle = Mathf.Lerp(PitchSettle, 10f, small);
                    _pitch = Mathf.Lerp(_pitch, edge, 1f - Mathf.Exp(-settle * dt));
                    if (Mathf.Abs(_pitch - edge) < 0.05f) _pitch = edge;
                }
                desired = _basis * Quaternion.Euler(_pitch, _yaw, 0f);
            }
            float effectiveSmooth = small > 0.001f ? Mathf.Lerp(smoothTime, Mathf.Min(smoothTime, 0.015f), small) : smoothTime;
            if (!_seeded) { _smoothed = frame.rotation; _seeded = true; }
            frame.rotation = _smoothed = Quaternion.Slerp(_smoothed, desired, Damp(effectiveSmooth, dt, snap));
        }
    }

    /// <summary>Adds FOV with the target's speed: VirusMovement's (against its top speed), else its Rigidbody's, else
    /// measured. The top speed jumps the moment a boost (Burst) starts, well before the body gets there, which dipped
    /// the FOV: the reference only rises as fast as the body speeds up, and drops at once with the top speed.</summary>
    [Serializable, MovedFrom(false, sourceAssembly: "Assembly-CSharp")]
    public class SpeedFOV : CameraBehaviour
    {
        const float DeadZone = 2f;

        [Tooltip("FOV added at full speed.")]
        public float value = 22f;
        public float speedForFullEffect = 14f;

        [NonSerialized] Vector3 _lastPosition;
        [NonSerialized] bool _seeded;
        [NonSerialized] Transform _cachedTarget;
        [NonSerialized] VirusMovement _movement;
        [NonSerialized] Rigidbody _rigidbody;
        [NonSerialized] float _reference; // what full speed means right now

        public override void Initialise()
        {
            _reference = 0f;
            _seeded = false;
            _cachedTarget = null;
        }

        public override void Apply(ref CameraFrame frame, Transform target, float dt, bool snap)
        {
            frame.fovDriven = true;
            if (_cachedTarget != target)
            {
                _cachedTarget = target;
                _movement = Near<VirusMovement>(target);
                _rigidbody = Near<Rigidbody>(target);
            }

            float speed, fullSpeed = Mathf.Max(speedForFullEffect, DeadZone + 0.0001f);
            if (_movement)
            {
                speed = _movement.speed;
                float top = _movement.totalSpeed;
                _reference = top <= _reference || _reference <= 0f || speed < DeadZone ? top : Mathf.Clamp(speed, _reference, top);
                fullSpeed = Mathf.Max(_reference, DeadZone + 0.0001f);
            }
            else if (_rigidbody && !_rigidbody.isKinematic) speed = _rigidbody.linearVelocity.magnitude;
            else if (_seeded) speed = (target.position - _lastPosition).magnitude / Mathf.Max(dt, 0.00001f);
            else speed = 0f; // first measured tick: nothing to compare with yet
            _lastPosition = target.position;
            _seeded = true;
            frame.fieldOfView += value * Mathf.InverseLerp(DeadZone, fullSpeed, speed);
        }
    }

    /// <summary>Perspective or orthographic (+ size). FOV is SpeedFOV's / the Camera's.</summary>
    [Serializable, MovedFrom(false, sourceAssembly: "Assembly-CSharp")]
    public class Projection : CameraBehaviour
    {
        public enum Mode { Perspective, Orthographic }
        public Mode value = Mode.Perspective;
        [Min(0.0001f), Tooltip("Orthographic only.")]
        public float orthographicSize = 5f;

        public override bool RequiresTarget => false;
        public override void Apply(ref CameraFrame frame, Transform target, float dt, bool snap)
        {
            frame.projectionDriven = true;
            frame.orthographic = value == Mode.Orthographic;
            if (frame.orthographic) frame.orthographicSize = Mathf.Max(0.0001f, orthographicSize);
        }
    }
}
