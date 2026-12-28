#ifndef VIRAL_DRIFT_SMEAR_INCLUDED
#define VIRAL_DRIFT_SMEAR_INCLUDED

// The drift's smear on the body's own mesh (DriftSmear.cs; the user: "literal parts of the mesh being stretched
// stylistically", not flat ribbons that pop in). A vertex on the trailing side is dragged back to where it was a moment
// ago along its own path (the recorded poses: it follows the slide's curve), by a length chosen per chunk of the body
// (a few long streaks, many short; re-rolled BOIL times a second, on twos). Trailing is judged by the vertex's position
// from the body's centre, never its normal: a flat-shaded mesh (the head's crystal) has copies of each corner with
// different normals, and they tore apart. Callers: DriftSmearWS (renderers with _SmearOn, per material slot: the body;
// AstrophageCrystalTop gentler, in bigger pieces, so the head keeps its shape) and DriftSmearLeg (legs whose hub is
// the sliding body's walker's, _SmearHub). Only while _SmearState.x > 0. Every pass calls it (depth, outlines follow).
// Needs Core.hlsl.

#define SMEAR_SAMPLES 24     // DriftSmear.Samples
#define SMEAR_BOIL 12.0
#define SMEAR_CHUNKS 5.0     // chunks across the body's mean radius (one streak = one chunk's vertices)
#define SMEAR_BREAK 6.0      // m between poses that means a jump: the path ends there

float _SmearOn;                                              // per renderer / slot
float4 _SmearPos[SMEAR_SAMPLES], _SmearRot[SMEAR_SAMPLES];   // globals: [0] newest; pos.w = Time.time
float4 _SmearState;                                          // x strength, y window (s), z now, w kick
float4 _SmearShape;                                          // xyz the body's half extents (its space), w their mean
float4 _SmearCentre;                                         // xyz the body's centre (its space), w the farthest a streak reaches (m)
float4 _SmearHub;                                            // xyz its legs' hub this frame, w 1 = it has legs

float3 SmearRotate(float4 q, float3 v) { return v + 2.0 * cross(q.xyz, cross(q.xyz, v) + q.w * v); }
float SmearHash(float3 p) { return frac(sin(dot(p, float3(12.9898, 78.233, 37.719))) * 43758.5453); }

// The body's pose 'back' seconds ago (held at the oldest recorded, or where a jump breaks the path).
void SmearPoseAt(float back, out float3 pos, out float4 rot)
{
    float t = _SmearState.z - back;
    pos = _SmearPos[0].xyz;
    rot = _SmearRot[0];
    [loop] for (int k = 0; k < SMEAR_SAMPLES - 1; k++)
    {
        float4 a = _SmearPos[k], b = _SmearPos[k + 1];
        if (b.w <= 0.0 || distance(a.xyz, b.xyz) > SMEAR_BREAK) return;
        float4 qa = _SmearRot[k], qb = _SmearRot[k + 1] * (dot(_SmearRot[k], _SmearRot[k + 1]) < 0.0 ? -1.0 : 1.0);
        if (t >= b.w)
        {
            float f = saturate((a.w - t) / max(a.w - b.w, 1e-5));
            pos = lerp(a.xyz, b.xyz, f);
            rot = normalize(lerp(qa, qb, f));
            return;
        }
        pos = b.xyz;
        rot = qb;
    }
}

// How far back in time this point is dragged (0: not at all). 'amount' scales the smear, 'chunks' the pieces across the
// body's mean radius; 'sparse' > 0 leaves that share of the pieces unstretched (thin parts: legs). 'local' = the point in
// the body's space now.
float DriftSmearBack(float3 pWS, float amount, float chunks, float sparse, out float3 local)
{
    float3 c0 = _SmearPos[0].xyz;
    float4 q0 = _SmearRot[0];
    local = SmearRotate(float4(-q0.xyz, q0.w), pWS - c0); // in the body's space: rides it
    float strength = _SmearState.x * amount;
    if (strength < 0.01) return 0.0;
    // This point's own motion over the last moment; the side of the body facing away from it trails.
    float3 c1;
    float4 q1;
    SmearPoseAt(0.05, c1, q1);
    float3 m = pWS - (c1 + SmearRotate(q1, local));
    float ml = length(m);
    float3 fromCentre = local - _SmearCentre.xyz;
    if (ml < 1e-4 || dot(fromCentre, fromCentre) < 1e-8) return 0.0;
    float trail = saturate(-dot(SmearRotate(q0, normalize(fromCentre)), m / ml) * 1.4 + 0.15);
    if (trail <= 0.0) return 0.0;
    // A chunk of the body = one streak: its length rolled (few long, many short), re-rolled on twos.
    float3 chunk = floor(local / max(_SmearShape.w, 1e-3) * chunks);
    float roll = SmearHash(chunk + floor(_Time.y * SMEAR_BOIL) * 7.13);
    if (roll < sparse) return 0.0;
    roll = (roll - sparse) / max(1.0 - sparse, 1e-3);
    float len = 0.12 + 0.88 * roll * roll * roll;
    // Never farther than _SmearCentre.w metres at this point's speed (a dash at 30+ m/s, a current at 100: a fixed time
    // "went way too far").
    float span = min(_SmearState.y, _SmearCentre.w / max(ml / 0.05, 1e-3));
    return trail * len * strength * span * (1.0 + 0.3 * _SmearState.w);
}

// Where a point fixed in the body ('local') was 'back' seconds ago.
float3 SmearWas(float back, float3 local)
{
    float3 cb;
    float4 qb;
    SmearPoseAt(back, cb, qb);
    return cb + SmearRotate(qb, local);
}

float3 DriftSmearCore(float3 pWS, float amount, float chunks)
{
    float3 local;
    float back = DriftSmearBack(pWS, amount, chunks, 0.0, local);
    return back > 0.0 ? SmearWas(back, local) : pWS;
}

// The body's renderers (flagged per slot).
float3 DriftSmearWS(float3 pWS, float amount, float chunks)
{
    return _SmearOn < 0.5 ? pWS : DriftSmearCore(pWS, amount, chunks);
}
float3 DriftSmearWS(float3 pWS) { return DriftSmearWS(pWS, 1.0, SMEAR_CHUNKS); }

// A leg vertex: smeared with the body when its hub is the sliding body's walker's. Thin parts swept whole read as slabs:
// only some pieces streak (sparse), and a streak draws in toward the leg's spine as it goes back ('spine' = the leg's
// centre there), so it ends in a point.
float3 DriftSmearLeg(float3 pWS, float3 hub, float3 spine)
{
    if (_SmearHub.w < 0.5 || _SmearState.x < 0.01 || distance(hub, _SmearHub.xyz) > 0.3) return pWS;
    float3 local;
    float back = DriftSmearBack(pWS, 1.0, SMEAR_CHUNKS * 1.5, 0.6, local);
    if (back <= 0.0) return pWS;
    float3 c0 = _SmearPos[0].xyz;
    float4 q0 = _SmearRot[0];
    float3 spineLocal = SmearRotate(float4(-q0.xyz, q0.w), spine - c0);
    float taper = 0.85 * saturate(back / max(_SmearState.y * 0.25, 1e-4));
    return lerp(SmearWas(back, local), SmearWas(back, spineLocal), taper);
}

#endif
