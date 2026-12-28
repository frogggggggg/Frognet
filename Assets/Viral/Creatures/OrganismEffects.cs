using System;
using UnityEngine;

/// <summary>Reusable behaviour a state lists as a field (OrganismStates.cs); override only what it needs. Enter / Exit
/// run with the state; the ticks run while it's active (parents first); OnCollision / OnHalt reach every effect.</summary>
[Serializable]
public abstract class Effect
{
    public OrganismState S { get; private set; }
    protected Organism O => S.O;
    internal virtual void Bind(OrganismState state) => S = state;

    public virtual void Enter() { }
    public virtual void Exit() { }
    public virtual void Tick(float dt) { }
    public virtual void LateTick(float dt) { }
    public virtual void FixedTick(float dt) { }
    public virtual void OnCollision(Collision c) { }
    public virtual void OnHalt() { }
    public virtual float TopSpeed => 0f;
    /// <summary>Its simulation state, both ways (prediction: snapshot and rollback, Net/OrganismPrediction). Override
    /// when it keeps any: one line per field. Presentation (sounds, camera, ripples) goes behind O.Live / O.Feels.</summary>
    public virtual void Sync(NetSync s) { }
}

// ---------------- body ----------------

/// <summary>Kinematic while active, dynamic again after. Interpolation off meanwhile: the surface poses the transform
/// every frame and interpolation would replace that pose with a blend of old physics poses.</summary>
[Serializable]
public class Kinematic : Effect
{
    RigidbodyInterpolation _interpolation = RigidbodyInterpolation.Interpolate;
    public override void Sync(NetSync s) => s.Enum(ref _interpolation);

    public override void Enter()
    {
        if (!O.Rb.isKinematic) // already kinematic: landing again after a script reload
        {
            O.Rb.linearVelocity = O.Rb.angularVelocity = Vector3.zero;
            _interpolation = O.Rb.interpolation;
        }
        O.Rb.isKinematic = true;
        O.Rb.interpolation = RigidbodyInterpolation.None;
    }

    public override void Exit()
    {
        O.Rb.rotation = O.transform.rotation; // start physics from the pose we were showing
        O.Unfreeze(_interpolation);
    }
}

/// <summary>Stop all movement on enter.</summary>
[Serializable] public class Halt : Effect { public override void Enter() => O.Halt(); }

/// <summary>Match TargetRotation exactly (nothing to steer).</summary>
[Serializable] public class SnapRotation : Effect { public override void LateTick(float dt) => O.Rotate(1f); }

// ---------------- air: all relative to the blood (Organism.Fluid) ----------------

/// <summary>Slows to the blood's speed: left alone it drifts with the current.</summary>
[Serializable]
public class Coast : Effect
{
    const float Deceleration = 12f; // m/s² (6 glided on too long after letting go: "drifts a bit too much")
    public override void FixedTick(float dt) => O.Rb.linearVelocity = Vector3.MoveTowards(O.Rb.linearVelocity, O.Fluid, Deceleration * dt);
}

/// <summary>Accelerate toward Move * speed through the blood, facing the thrust.</summary>
[Serializable]
public class Thrust : Effect
{
    public float speed = 12f;
    [Tooltip("m/s².")] public float acceleration = 40f;
    [Range(0f, 1f), Tooltip("Extra authority against momentum (turning). 0 none, 0.5 ~double, 1 override.")]
    public float control = 0.5f;

    public override float TopSpeed => speed;
    const float StartKick = 2.5f;
    // The drift: a sharp turn at speed slides on its old momentum (grip drops), then kicks out along the new heading.
    const float DriftFrom = 0.55f;   // x top speed where drifting starts
    const float DriftAngle = 30f;    // degrees between the motion and the wanted heading where it starts (full at 100)
    const float DriftGrip = 0.3f;    // grip left at a full drift
    const float DriftBoost = 6f;     // m/s kicked along the new heading coming out of a real drift
    const float DriftBank = 9f;      // degrees the camera rolls into a full drift
    // Drift charge (the user: "make drifting even more satisfying"): seconds of drift x how hard. Straightening out with
    // at least ChargeTier1 releases: the kick scales to DriftBoostMax x DriftBoost at ChargeTier2, a tier-2 release
    // punches the camera harder, throws a ring of puffs and adds momentum. A drift keeps the momentum built before it.
    const float ChargeTier1 = 0.25f, ChargeTier2 = 0.9f, DriftBoostMax = 1.8f, DriftMomentum = 0.3f;
    const float DriftLean = 0.55f;   // share of the max body lean rolled into a full drift
    // The smear (DriftSmear, the player's): how hard it slides for the eye, from far gentler slides than the drift's
    // physics (the user: it "only appears if you do like a full 180"): from SlideAngle degrees off its motion (full at
    // SlideFull) above SlideFrom x top speed. The physics (grip, charge, kick) keep their own thresholds.
    const float SlideFrom = 0.4f, SlideAngle = 8f, SlideFull = 45f;
    [NonSerialized] float _drift, _peak, _charge;
    // Momentum (the user: a slight speed gain for keeping a direction, 1.3-1.5x max): holding one heading builds a
    // multiplier up to MaxMomentum over ~MomentumBuild s (eased: quick at first, slower near the top). The heading it's
    // measured against follows the wanted one slowly (HeadingFollow /s), so gentle curves keep it; a turn past
    // MomentumKeep degrees sheds it, the sharper the faster (all of it in ~0.25 s at 90+); no input bleeds it
    // (MomentumBleed /s). Kept through a dash in the same heading; out of flight for over a second, gone.
    const float MaxMomentum = 1.4f, MomentumBuild = 5f, MomentumKeep = 25f, HeadingFollow = 1.5f, MomentumBleed = 0.8f;
    [NonSerialized] float _momentum, _exitAt = -999f;
    [NonSerialized] Vector3 _heading;

    /// <summary>0..1, how hard it's drifting this step (for effects).</summary>
    public float Drifting => _drift;
    /// <summary>0..1, momentum built by keeping a heading (speed x up to MaxMomentum).</summary>
    public float Momentum => _momentum;

    public override void Exit() { _drift = _peak = _charge = 0f; _exitAt = O.Now; if (O.Feels) UniversalCamera.Bank(0f); }
    public override void Sync(NetSync s)
    {
        s.Value(ref _drift); s.Value(ref _peak); s.Value(ref _charge); s.Value(ref _momentum); s.Value(ref _exitAt); s.Value(ref _heading);
    }

    void BuildMomentum(float dt)
    {
        if (_exitAt > 0f && O.Now - _exitAt > 1f) { _momentum = 0f; _heading = Vector3.zero; }
        _exitAt = -999f;
        Vector3 want = O.Move;
        if (want.sqrMagnitude < 0.01f) { _momentum = Mathf.Max(0f, _momentum - MomentumBleed * dt); return; }
        Vector3 h = want.normalized;
        if (_heading.sqrMagnitude < 1e-4f) _heading = h;
        float off = Vector3.Angle(_heading, h);
        // Drifting: the heading swings round with the slide and nothing is shed (a drift is the way to turn at speed).
        bool drifting = _drift > 0.15f;
        _heading = Vector3.Slerp(_heading, h, 1f - Mathf.Exp(-(drifting ? 6f : HeadingFollow) * dt)).normalized;
        if (drifting) off = 0f;
        if (off <= MomentumKeep) _momentum = Mathf.Min(1f, _momentum + dt / MomentumBuild * (1.6f - _momentum)); // eased build
        else _momentum = Mathf.Max(0f, _momentum - dt * 4f * Mathf.InverseLerp(MomentumKeep, 90f, off));
    }

    public override void FixedTick(float dt)
    {
        BuildMomentum(dt);
        Vector3 u = O.Fluid, v = O.Rb.linearVelocity - u, target = O.Move * (speed * Mathf.Lerp(1f, MaxMomentum, _momentum)), change = target - v;
        float sp = v.magnitude;
        float turn = sp > 0.5f && target.sqrMagnitude > 1e-4f ? Vector3.Angle(v, target) : 0f;
        float drift = Mathf.InverseLerp(DriftFrom * speed, speed, sp) * Mathf.InverseLerp(DriftAngle, 100f, turn);
        _drift = Mathf.MoveTowards(_drift, drift, dt * (drift > _drift ? 6f : 3f));
        _peak = Mathf.Max(_peak * Mathf.Exp(-dt * 0.8f), _drift);
        // Boost only against momentum, so straight-line build-up still reads as acceleration.
        float against = change.sqrMagnitude > 1e-6f && v.sqrMagnitude > 1e-6f ? Mathf.Clamp01(-Vector3.Dot(change.normalized, v.normalized)) : 0f;
        float accel = acceleration * (1f + against * control / Mathf.Max(1f - control, 1e-4f));
        // Kick off the line: up to StartKick x harder from a standstill, easing to plain at cruise (snappy, not faster).
        float slow = 1f - Mathf.Clamp01(v.magnitude / Mathf.Max(speed, 1e-3f));
        accel *= 1f + StartKick * slow * slow;
        accel *= Mathf.Lerp(1f, DriftGrip, _drift); // sliding: it keeps its old momentum
        Vector3 next = Vector3.MoveTowards(v, target, accel * dt);
        // Carried speed (a whirlpool's slingshot, a stream's push, kept as the current fell away: Organism.SlingSpeed): above
        // the speed it thrusts at and still heading the way it steers, it keeps up to that much extra (SlingSpeed bleeds on its
        // own) while the direction steers as usual. Any other extra (a dash's) goes as fast as ever: dashes don't stack.
        float want = target.magnitude;
        if (O.SlingSpeed > 0f && sp > want + 1f && Vector3.Dot(v, target) > 0f && next.sqrMagnitude > 1e-6f)
            next = next.normalized * Mathf.Max(next.magnitude, Mathf.Min(sp, want + O.SlingSpeed));
        // Charge while sliding; out of a charged drift (straightened up): a kick along the new heading scaled by the charge.
        _charge += dt * _drift;
        if (_drift < 0.1f)
        {
            if (_charge >= ChargeTier1 && target.sqrMagnitude > 1e-4f) Release(ref next, target.normalized);
            else _charge = Mathf.Max(0f, _charge - dt * 2f); // a flick, not a drift: fades
            _peak = 0f;
        }
        O.Rb.linearVelocity = u + next;
        O.Face(O.Move); // aim at thrust, not the wandering velocity
        if (O.Feels)
        {
            // Lean into it: the camera rolls toward the turn, and the warp holds at the drift's strength.
            float side = Vector3.Dot(Vector3.Cross(v, target), O.up) >= 0f ? -1f : 1f;
            UniversalCamera.Bank(side * DriftBank * _drift);
            if (_drift > 0.05f) UniversalCamera.Boost(0.55f * _drift);
            float slide = Mathf.InverseLerp(SlideFrom * speed, speed, sp) * Mathf.InverseLerp(SlideAngle, SlideFull, turn);
            DriftSmear.Show(O, Mathf.Max(slide, _drift));
        }
        // The body rolls into the turn (toward the side it's turning to).
        if (_drift > 0.05f && v.sqrMagnitude > 1e-4f)
        {
            Vector3 inward = target - v * (Vector3.Dot(target, v) / v.sqrMagnitude);
            if (inward.sqrMagnitude > 1e-4f) O.Lean(O.up, O.up + inward.normalized * 0.8f, DriftLean * _drift);
        }
    }

    // The kick out of a charged drift: tier 1 a solid shove, tier 2 harder, with a camera punch, a smear flare, momentum.
    void Release(ref Vector3 next, Vector3 along)
    {
        float tier = Mathf.InverseLerp(ChargeTier1, ChargeTier2, _charge);
        next += along * (DriftBoost * Mathf.Lerp(1f, DriftBoostMax, tier));
        _momentum = Mathf.Min(1f, _momentum + DriftMomentum * tier);
        if (O.Feels)
        {
            UniversalCamera.Kick(Mathf.Lerp(0.12f, 0.22f, tier), Mathf.Lerp(4f, 7f, tier));
            Stir.Pulse(O.transform.position, Mathf.Lerp(5f, 8f, tier), Mathf.Lerp(0.8f, 1.5f, tier), 22f);
            DriftSmear.Kick(0.5f + 0.5f * tier); // the smear flares as it shoots out
        }
        O.Squash(-0.08f - 0.06f * tier, 0.3f + 0.2f * tier);
        _charge = 0f;
    }
}

/// <summary>Dash along aimForward, direction locked: peak speed easing to 0.4 of it over the dash (ends near cruise).</summary>
[Serializable]
public class Burst : Effect
{
    [Tooltip("Peak speed.")] public float speed = 30f;
    [Min(0.01f)] public float duration = 0.35f;
    [Min(0f), Tooltip("Seconds after it ends before it can start again.")] public float cooldown = 0.6f;

    Vector3 _dir;
    float _carried;
    // Additive (the user: "go in the whirlpool, get the speed and boost on top"): inside a current the dash is relative
    // to it already (Fluid); speed a current left it (Organism.SlingSpeed) is kept, turned along the dash, and the dash adds on
    // top. Only that: a dash's own leftover isn't carried, so dashes don't stack.

    public override float TopSpeed => speed + _carried;
    public override void Sync(NetSync s) { s.Value(ref _dir); s.Value(ref _carried); }
    public override void Enter()
    {
        _dir = O.aimForward.normalized;
        // Only what's already going the dash's way carries (the user: dashing the other way "kind of carries that speed
        // which isn't right"); the rest of the slingshot is spent.
        _carried = Mathf.Clamp(Vector3.Dot(O.Rb.linearVelocity - O.Fluid, _dir), 0f, O.SlingSpeed);
        O.SpendSling(_carried);
        O.Face(_dir);
        O.Squash(-0.12f, 0.45f); // stretched along the dash
        if (O.Feels)
        {
            UniversalCamera.Kick(0.3f, 0f);              // the jolt
            Stir.Pulse(O.transform.position, 8f, 1.5f, 25f); // the blood blown back round it
            UniversalCamera.Zoom(9f, duration * 0.8f);   // the push, held for the dash
            UniversalCamera.Boost(1f, duration * 0.6f);  // the warp, held, then fading as it slows
        }
    }
    public override void FixedTick(float dt) =>
        O.Rb.linearVelocity = O.Fluid + _dir * (_carried + speed * Mathf.Lerp(1f, 0.4f, Mathf.SmoothStep(0f, 1f, S.TimeInState / duration)));
}

/// <summary>An underwater whoosh as the dash starts (CreatureAudio).</summary>
[Serializable] public class BurstSound : Effect { public override void Enter() { if (O.Live) CreatureAudio.Burst(O.transform.position); } }

/// <summary>Launch along the organism's up (the last surface normal) on enter, off a cell drifting with the blood.</summary>
[Serializable]
public class Launch : Effect
{
    public float force = 8f;
    /// <summary>The crouch before the launch: held still where it stood while the body dips toward the surface.</summary>
    public const float CrouchTime = 0.07f;
    const float CrouchDepth = 0.22f; // m the body dips (BodyOffset, along up); it springs back as it flies

    [NonSerialized] Surface _rideSurface;
    [NonSerialized] long _rideUid;
    [NonSerialized] Vector3 _localPos, _localUp = Vector3.up;
    [NonSerialized] Quaternion _localRot = Quaternion.identity;

    public Transform RideSpace => O.Rb && O.Rb.isKinematic && _rideSurface ? _rideSurface.Space : null;

    public override void Sync(NetSync s)
    {
        long uid = _rideSurface ? NetIds.Of(_rideSurface) : _rideUid;
        s.Value(ref uid); s.Value(ref _localPos); s.Value(ref _localUp); s.Value(ref _localRot);
        if (!s.Reading) return;
        _rideUid = uid;
        if (uid == 0) { _rideSurface = null; return; }
        if (_rideSurface && NetIds.Of(_rideSurface) == uid) return;
        Transform t = NetIds.Find(uid);
        _rideSurface = t ? t.GetComponentInChildren<Surface>() : null;
    }

    // Crouching = still kinematic (no extra state, so a script reload can't strand it).
    public override void Enter()
    {
        if (!O.Rb.isKinematic) O.Rb.linearVelocity = O.Rb.angularVelocity = Vector3.zero; // (a kinematic body warns)
        O.Rb.isKinematic = true;
        O.Squash(-0.3f); // gathering itself
        Ground g = O.grounded.surface;
        if (g.LastSurface && Mathf.Abs(g.DetachedAt - O.Now) < 1e-4f)
        {
            _rideSurface = g.LastSurface;
            _rideUid = NetIds.Of(_rideSurface);
            _localPos = g.LastLocalPos;
            _localRot = g.LastLocalRot;
            _localUp = g.LastLocalUp;
            g.LastSurface = null;
        }
        else
        {
            _rideSurface = null;
            _rideUid = 0;
        }
        PoseCrouch();
    }

    internal void PoseCrouch()
    {
        if (!O.Rb || !O.Rb.isKinematic) return;
        if (!_rideSurface && _rideUid != 0)
        {
            Transform t = NetIds.Find(_rideUid);
            _rideSurface = t ? t.GetComponentInChildren<Surface>() : null;
        }
        if (!_rideSurface) return;
        Transform sp = _rideSurface.Space;
        Vector3 pos = sp.TransformPoint(_localPos);
        Quaternion rot = sp.rotation * _localRot;
        O.transform.SetPositionAndRotation(pos, rot);
        O.TargetRotation = rot;
        O.up = sp.TransformDirection(_localUp).normalized;
        O.Rb.position = pos;
        O.Rb.rotation = rot;
    }

    public override void Tick(float dt)
    {
        if (!O.Rb.isKinematic) return; // launched
        PoseCrouch();
        float k = Mathf.Clamp01(S.TimeInState / CrouchTime);
        O.BodyOffset = -CrouchDepth * (1f - (1f - k) * (1f - k)); // fast down, easing into the bottom
        if (k >= 1f) Go();
    }

    public override void LateTick(float dt)
    {
        if (O.Rb && O.Rb.isKinematic) PoseCrouch();
    }

    public override void Exit() { if (O.Rb.isKinematic) Go(); } // cut short: never stranded mid-crouch

    void Go()
    {
        PoseCrouch();
        Surface ride = _rideSurface;
        _rideSurface = null;
        _rideUid = 0;
        O.Rb.isKinematic = false;
        Vector3 baseVel;
        if (ride && ride.GetComponentInParent<Glide>() is Glide glide)
            baseVel = glide.VelocityAt(O.transform.position);
        else if (ride && ride.isVesselWall && Vessel.Active)
            baseVel = Vessel.Active.WallVelocityAt(O.transform.position);
        else if (ride && ride.GetComponentInParent<Rigidbody>() is Rigidbody srb && !srb.isKinematic)
            baseVel = srb.GetPointVelocity(O.transform.position);
        else
            baseVel = Vessel.FlowAt(O.transform.position);
        O.Rb.linearVelocity = baseVel + O.up * force;
        O.Squash(0.55f); // springs out of the crouch, stretched tall
        if (O.Feels)
        {
            UniversalCamera.Kick(0.15f, 4f);
            Stir.Pulse(O.transform.position, 5f, 0.8f);
        }
        // Pushing off ripples the surface left behind (the one last landed on: Ground has let go of it by now).
        Ground g = O.grounded.surface;
        Surface from = g.HitCollider ? g.HitCollider.GetComponentInParent<Surface>() : null;
        if (!from) from = ride;
        if (from && O.Emits) from.Impact(O.transform.position - O.up * g.nav.hoverHeight, force * LiftoffRipple);
    }
    const float LiftoffRipple = 1.5f; // ripple as if hit at this x the launch speed (a medium landing is ~15-25)
}

// ---------------- ground ----------------

/// <summary>Attaches to a Surface on contact and rides it every frame. While attached the body stands on the walk mesh
/// and ignores the surface's colliders (a kinematic body touching it shoved a dynamic cell every frame).</summary>
[Serializable]
public class Ground : Effect
{
    public NavSurface nav = new NavSurface();

    public bool Attached => nav.Attached;
    public Vector3 Normal => nav.Normal;

    // Last touchdown, for Ripple / ImpactSound / LandAlarm.
    public Collider HitCollider { get; private set; }
    public Vector3 HitPoint { get => _hitPoint; private set => _hitPoint = value; }
    public float HitSpeed { get => _hitSpeed; private set => _hitSpeed = value; }
    [NonSerialized] Vector3 _hitPoint;
    [NonSerialized] float _hitSpeed;

    /// <summary>The walk (NavSurface: the cell by uid, the point in its mesh space) and the last touchdown. Restored, it
    /// stands there again and ignores that cell's colliders.</summary>
    public override void Sync(NetSync s)
    {
        nav.Sync(s);
        s.Value(ref _hitPoint); s.Value(ref _hitSpeed);
        if (s.Reading) Ignore(nav.Attached ? nav.Surface : null);
    }

    Surface _ignoring;
    [NonSerialized] Collider[] _own;
    [NonSerialized] internal Surface LastSurface;
    [NonSerialized] internal Vector3 LastLocalPos, LastLocalUp = Vector3.up;
    [NonSerialized] internal Quaternion LastLocalRot = Quaternion.identity;
    [NonSerialized] internal float DetachedAt = -999f;

    public override void Enter() => O.keepUpright = true; // on a curved cell, lagging the up is what tilts
    public override void Tick(float dt) => Pose();
    public override void LateTick(float dt) => Pose(); // re-pin after the cell's final pose
    public override void Exit()
    {
        if (nav.Attached && nav.Surface)
        {
            Transform sp = nav.Surface.Space;
            LastSurface = nav.Surface;
            LastLocalPos = sp.InverseTransformPoint(O.transform.position);
            LastLocalRot = Quaternion.Inverse(sp.rotation) * O.transform.rotation;
            LastLocalUp = sp.InverseTransformDirection(O.up);
            DetachedAt = O.Now;
        }
        nav.Release(); Ignore(null); O.keepUpright = false;
    }

    public override void OnCollision(Collision c)
    {
        if (S == null || !S.enabled || Attached || c.contactCount == 0 || O.Holding(Intent.Seized)) return;
        ContactPoint hit = c.GetContact(0);
        HitCollider = c.collider;
        HitPoint = hit.point;
        HitSpeed = c.relativeVelocity.magnitude; // before landing zeroes it
        Surface on = c.gameObject.GetComponentInParent<Surface>();
        Vector3 point = hit.point;
        FromOutside(on, O.StepStart, ref point);
        Land(point, on);
    }

    // A hard landing sinks the body into the cell before the contact is reported: the point can be deep inside (a cut
    // face between a concave cell's pieces, past the middle of a thin part), nearer the far side than the near one. So
    // find the touchdown again with a ray from where the body was before this step toward the contact.
    // Keeps the contact if the ray misses. Cost: a ray per collider, on landing only.
    static void FromOutside(Surface on, Vector3 from, ref Vector3 point)
    {
        Vector3 d = point - from;
        float length = d.magnitude;
        if (!on || length < 1e-4f) return;
        Ray ray = new Ray(from, d / length);
        float best = length * 1.5f + 0.5f; // a little past the contact: it may sit just under the surface
        foreach (Collider c in on.Colliders)
            if (c && c.enabled && c.Raycast(ray, out RaycastHit h, best)) { best = h.distance; point = h.point; }
    }

    /// <summary>Attach at the walk surface nearest 'point' and switch in now (kinematic before the next physics step).
    /// False if outranked, too far, or the surface's field is still building (a collision retries next step).</summary>
    public bool Land(Vector3 point, Surface on)
    {
        if (!nav.TryAttach(point, on, O.RotTarget.forward)) return false;
        O.Refresh();
        if (!O.InState(S)) { nav.Release(); return false; }
        Ignore(on);
        Pose();
        return true;
    }

    void Ignore(Surface surface)
    {
        if (_ignoring == surface) return;
        SetIgnored(_ignoring, false);
        SetIgnored(surface, true);
        _ignoring = surface;
    }

    void SetIgnored(Surface surface, bool ignore)
    {
        if (!surface || surface.isVesselWall) return;
        if (ignore) surface.UseDetailedCollider(true); // the pieces it stands among, never the far hull
        _own ??= O.GetComponentsInChildren<Collider>(true);
        foreach (Collider c in surface.Colliders)
            if (c && c.enabled) // IgnoreCollision needs both enabled (the hull is off while detailed)
                foreach (Collider own in _own)
                    if (own) Physics.IgnoreCollision(own, c, ignore);
    }

    /// <summary>Ripple the cell under the body as if hit at 'speed' (scaled by the cell's Reference Speed).</summary>
    public void RippleCell(float speed)
    {
        if (Attached && speed > 0f && nav.Surface && O.Emits) nav.Surface.Impact(O.transform.position - Normal * nav.hoverHeight, speed);
    }

    public void Detach(Vector3 velocity)
    {
        nav.Release();
        Ignore(null);
        O.Refresh();
        O.Rb.isKinematic = false;
        O.Rb.linearVelocity = velocity;
    }

    public void Pose()
    {
        if (!Attached) return;
        nav.Pose(out Vector3 position, out Quaternion rotation);
        O.transform.position = position;
        O.TargetRotation = rotation;
        O.up = nav.Normal;
        if (O.Rb && O.Rb.isKinematic) { O.Rb.position = position; O.Rb.rotation = O.transform.rotation; }
    }
}

/// <summary>Ripple the cell just landed on, on enter.</summary>
[Serializable]
public class Ripple : Effect
{
    public override void Enter()
    {
        Ground g = S.Find<Ground>();
        Surface surface = g != null && g.HitCollider ? g.HitCollider.GetComponentInParent<Surface>() : null;
        // The touchdown lands (the user: landing should read as a planned reach and an IMPACT): squashed by how hard it
        // came in, a bigger ripple, the camera thumps. (Tried and dropped: a hit-stop on hard landings, a stutter;
        // puffs of plasma off the surface, the user didn't like them. UniversalCamera.HitStop is there, unused.)
        float hard = Mathf.Clamp01(g != null ? g.HitSpeed / 40f : 0f);
        if (surface && O.Emits) surface.Impact(g.HitPoint, g.HitSpeed * (1f + 0.2f * hard)); // x1.6 made the legs (riding the ripple) stretch
        if (!O.Live) return; // a replayed landing: shown already
        O.Squash(-0.14f - 0.55f * hard);
        if (!O.Feels) return;
        UniversalCamera.Kick(0.15f + 0.6f * hard, -4f * hard);
        Stir.Pulse(g != null ? g.HitPoint : O.transform.position, 4f + 6f * hard, 0.6f + 1.6f * hard); // the touchdown's gust
    }

}

/// <summary>A wet splat where the body touched down, louder the harder it hit (CreatureAudio).</summary>
[Serializable]
public class ImpactSound : Effect
{
    public override void Enter()
    {
        Ground g = S.Find<Ground>();
        if (g != null && O.Live) CreatureAudio.Impact(g.HitCollider ? g.HitPoint : O.transform.position, g.HitSpeed);
    }
}

/// <summary>Touching down sets the cell's alarm off a little, more the harder it hit (ImmuneSystem.Landed).</summary>
[Serializable]
public class LandAlarm : Effect
{
    public override void Enter()
    {
        Ground g = S.Find<Ground>();
        if (g != null && g.HitCollider && O.Live && NetIds.Authority) ImmuneSystem.Landed(g.HitCollider.transform, g.HitPoint, O.up, g.HitSpeed);
    }
}

/// <summary>Walk the surface along Move; with speed curves it rolls up / down to speed (smoothstep over the times).</summary>
[Serializable]
public class Crawl : Effect
{
    public float speed = 4f;
    [Tooltip("Ease speed in / out over the times below. Off = instant.")] public bool useSpeedCurves;
    [Min(0.01f)] public float accelerationTime = 0.28f, decelerationTime = 0.20f;

    float _now, _t, _from;
    bool _hadInput;
    Ground _surface;

    public bool Coasting => _now > 0f;
    /// <summary>How fast it's crawling right now (m/s), easing included.</summary>
    public float CurrentSpeed => _now;
    public override float TopSpeed => speed;
    public override void Exit() => OnHalt();
    public override void OnHalt() { _now = _t = _from = 0f; _hadInput = false; }
    public override void Sync(NetSync s) { s.Value(ref _now); s.Value(ref _t); s.Value(ref _from); s.Value(ref _hadInput); }

    public override void Tick(float dt)
    {
        Ground g = _surface ??= S.Find<Ground>();
        if (g == null || !g.Attached) return;

        Vector3 wish = Vector3.ProjectOnPlane(O.Move, g.Normal);
        bool input = wish.sqrMagnitude > 1e-6f;
        if (input) g.nav.SetHeading(wish); // coasting keeps the last heading

        float step = Ramp(input ? O.Move.magnitude : 0f, dt) * dt;
        if (step <= 0f) return;
        if (!g.nav.Crawl(step, out float moved)) { g.Detach(g.nav.Heading * _now); return; } // walked off the mesh
        O.speed = moved / dt;
        g.Pose();
    }

    float Ramp(float input, float dt)
    {
        float target = speed * input;
        if (!useSpeedCurves) return _now = target;
        bool pressed = input > 1e-3f;
        if (pressed != _hadInput) { _hadInput = pressed; _t = 0f; _from = _now; } // restart only on press / release
        _t = Mathf.Min(1f, _t + dt / (pressed ? accelerationTime : decelerationTime));
        return _now = _t >= 1f ? target : Mathf.Max(0f, Mathf.LerpUnclamped(_from, target, Mathf.SmoothStep(0f, 1f, _t)));
    }
}

/// <summary>
/// Lift-and-slam beat: the body rises, slams down (cubic, hard in), ripples the cell. One effect, three beats picked by
/// the state it sits in (add a Beat for a new one):
///   Tap  (Tethering): rises while Tether is held; let go within tapTime and it slams and fires Impact.
///   Hold (Drilling):  Drill's value lifts it; at 1 (or a Focus press) it halts and slams, then holds Focus.
///   Pump (Focus):     an Inject press draws it up, then plunges it (GenomeView times the strand by ImpactDelay).
/// </summary>
[Serializable]
public class Slam : Effect
{
    struct Beat
    {
        public string intent, result; // result: held after the slam
        public float lift, liftTime, tapTime, power, depth, duration, resultDelay, ripple, sound;
    }

    // From the scene / prefabs. ripple = impact speed against the cell's Reference Speed; sound = thump speed (m/s).
    static readonly Beat Tap = new Beat { intent = Intent.Tether, lift = 0.2f, liftTime = 0.12f, tapTime = 0.25f, depth = 0.16f, duration = 0.1f, ripple = 5f };
    static readonly Beat Hold = new Beat { intent = Intent.Drill, result = Intent.Focus, lift = 0.3f, power = 1.35f, depth = 0.16f, duration = 0.1f, resultDelay = 0.18f, ripple = 75f };
    static readonly Beat Pump = new Beat { intent = Intent.Inject, lift = 0.22f, liftTime = 0.38f, depth = 0.18f, duration = 0.08f, ripple = 90f, sound = 10f };

    [NonSerialized] Beat _b;
    [NonSerialized] bool _tap, _hold;
    float _pressAt = -1f, _liftAt = -1f, _slamAt = -1f, _from;
    bool _wasHeld, _queued, _hit;

    internal override void Bind(OrganismState state)
    {
        base.Bind(state);
        _tap = state is Tethering;
        _hold = state is Drilling;
        _b = _tap ? Tap : _hold ? Hold : Pump;
    }

    /// <summary>Fires when a tap's slam hits bottom.</summary>
    public event Action Impact;

    public bool Slamming => _slamAt >= 0f;
    /// <summary>Seconds from an Inject press to the bottom of the pump.</summary>
    public float ImpactDelay => Pump.liftTime + Pump.duration;
    // Released this frame before Tick has seen it: keep the state alive so the slam can start.
    bool TapReleased => _wasHeld && !O.Holding(_b.intent) && O.Now - _pressAt < _b.tapTime;
    /// <summary>Keeps the state alive through a slam (and a quick release about to slam).</summary>
    public bool Busy => Slamming || _queued || TapReleased;
    /// <summary>This tap press is held past tapTime: no slam coming, safe to treat as a long hold.</summary>
    public bool Committed => O.InState(S) && O.Holding(_b.intent) && !Slamming && _pressAt >= 0f && O.Now - _pressAt >= _b.tapTime;

    public void Cancel() { _slamAt = -1f; O.Hold(_b.intent, 0f); }
    public override void Enter() => Reset();
    public override void Exit() => Reset();
    public override void Sync(NetSync s)
    {
        s.Value(ref _pressAt); s.Value(ref _liftAt); s.Value(ref _slamAt); s.Value(ref _from);
        s.Value(ref _wasHeld); s.Value(ref _queued); s.Value(ref _hit);
    }
    void Reset() { _pressAt = _liftAt = _slamAt = -1f; _wasHeld = _queued = false; }

    void Start(float at, float from) { _slamAt = at; _from = from; _hit = false; }

    public override void Tick(float dt)
    {
        float now = O.Now;
        if (_tap)
        {
            bool held = O.Holding(_b.intent);
            if (held && !_wasHeld) { _pressAt = now; _liftAt = -1f; }
            else if (!held && _wasHeld && now - _pressAt < _b.tapTime) _queued = true; // a tap: slam once free
            _wasHeld = held;
            if (Slamming && Slammed(now)) return;
            if (_queued) { _queued = false; Start(now, O.BodyOffset); return; }
            if (!held) return; // eases home on its own
            if (_liftAt < 0f) { _liftAt = now; _from = O.BodyOffset; } // rise from wherever it is (the bottom of a slam)
            O.BodyOffset = Mathf.Lerp(_from, _b.lift, Mathf.SmoothStep(0f, 1f, (now - _liftAt) / _b.liftTime));
            return;
        }
        if (_hold)
        {
            float progress = O.Value(_b.intent);
            if (!Slamming && (progress >= 1f || O.Pressed(_b.result))) { Start(now, O.BodyOffset); O.Halt(); }
            if (!Slamming) { O.BodyOffset = _b.lift * Mathf.Pow(progress, _b.power); return; }
        }
        else // pump
        {
            if (O.Pressed(_b.intent)) { _liftAt = now; _from = O.BodyOffset; }
            if (_liftAt >= 0f)
            {
                float x = (now - _liftAt) / _b.liftTime;
                if (x < 1f) { O.BodyOffset = Mathf.Lerp(_from, _b.lift, 1f - (1f - x) * (1f - x)); return; } // draws up, slowing
                Start(_liftAt + _b.liftTime, _b.lift);
                _liftAt = -1f;
            }
        }
        if (Slamming) Slammed(now);
    }

    // The slam from _from down to -depth; at the bottom the hit (ripple, thump, Impact), then the result. True mid-slam.
    bool Slammed(float now)
    {
        float t = now - _slamAt;
        if (t < _b.duration) { O.BodyOffset = Mathf.LerpUnclamped(_from, -_b.depth, Mathf.Pow(t / _b.duration, 3f)); return true; }
        if (!_hit)
        {
            _hit = true;
            S.Find<Ground>()?.RippleCell(_b.ripple);
            if (_b.sound > 0f && O.Live) CreatureAudio.Impact(O.transform.position, _b.sound);
            O.Squash(-0.25f);
            if (O.Feels)
            {
                UniversalCamera.Kick(0.12f + Mathf.Min(_b.ripple, 100f) * 0.002f, -1.5f);
                Stir.Pulse(O.transform.position, 4f + Mathf.Min(_b.ripple, 100f) * 0.05f, 0.6f + Mathf.Min(_b.ripple, 100f) * 0.008f);
            }
            if (_tap && O.Live) Impact?.Invoke();
        }
        if (t < _b.resultDelay) return false;
        _slamAt = -1f; // eases home on its own
        if (_b.result != null) { Cancel(); O.Hold(_b.result); }
        return false;
    }
}
