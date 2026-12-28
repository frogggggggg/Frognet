#ifndef STIR_INCLUDED
#define STIR_INCLUDED

// How the world is stirred (World/Stir.cs): the player's wake and pulses (dash, landing, slam, burst), as a
// displacement anything floating can add to its position. Stateless: a function of position and time. Per sample
// 16 wake + 16 pulse tests. Needs Core.hlsl (_Time). Keep in step with Stir.cs (counts, times).

#define STIR_TRAIL 16
#define STIR_PULSES 16
#define STIR_TRAIL_TIME 1.6 // s of wake (TrailCount x TrailEvery)
#define STIR_TRAIL_STEP 0.1 // s between wake samples
#define STIR_PULSE_LIFE 3.0

float4 _StirTrail[STIR_TRAIL];       // xyz where, w when
float4 _StirTrailVel[STIR_TRAIL];    // xyz velocity through the blood, w radius
float4 _StirPulse[STIR_PULSES];      // xyz where, w when
float4 _StirPulseInfo[STIR_PULSES];  // x reach, y push (m), z front speed (m/s), w settle (/s)
float3 _StirFlow;                    // the blood near the camera: the wake drifts with it, as the specks do

// The wake: each sample of the path pushes what's beside it out of the way and rolls it round the path (a pair of
// vortices behind a swimmer), growing in quickly, widening and settling as it ages. Weighted by the samples' spacing,
// so the push doesn't depend on how many samples crowd a stretch of path (slow = many close together).
float3 StirWake(float3 p)
{
    float t = _Time.y;
    float3 o = 0.0;
    [loop] for (int k = 0; k < STIR_TRAIL; k++)
    {
        float age = t - _StirTrail[k].w;
        if (age < 0.0 || age > STIR_TRAIL_TIME) continue;
        float3 u = _StirTrailVel[k].xyz;
        float speed = length(u);
        if (speed < 1.0) continue;
        float3 dir = u / speed;
        float3 d = p - (_StirTrail[k].xyz + _StirFlow * age);
        float along = dot(d, dir);
        float3 lat = d - dir * along;
        float l = length(lat);
        float reach = _StirTrailVel[k].w * (1.6 + age * 2.5); // widens as it ages
        float fall = exp(-(l * l + 0.5 * along * along) / (reach * reach));
        if (fall < 1e-3) continue;
        float spacing = min(speed * STIR_TRAIL_STEP, 3.0 * reach) / (reach * 2.5);
        float life = (1.0 - exp(-age * 8.0)) * exp(-age * 1.4) * saturate((STIR_TRAIL_TIME - age) * 3.0);
        float amount = 2.2 * saturate(speed / 25.0) * fall * spacing * life; // ~1.3 m on the path at full speed
        float3 outward = l > 1e-3 ? lat / l : 0.0;
        o += (outward * 0.8 + cross(dir, outward) * 0.6 + dir * 0.25) * amount;
    }
    return o;
}

// Pulses: the front reaches a point and shoves it out (most near the centre, none at the reach), then it settles.
float3 StirPulses(float3 p)
{
    float t = _Time.y;
    float3 o = 0.0;
    [loop] for (int i = 0; i < STIR_PULSES; i++)
    {
        float age = t - _StirPulse[i].w;
        float4 info = _StirPulseInfo[i];
        if (age < 0.0 || age > STIR_PULSE_LIFE || info.y <= 0.0) continue;
        float3 d = p - (_StirPulse[i].xyz + _StirFlow * age);
        float r = length(d);
        if (r > info.x || r < 1e-3) continue;
        float front = smoothstep(-1.0, 1.0, (info.z * age - r) / max(info.x * 0.12, 0.3));
        float shape = 1.0 - r / info.x;
        float settle = exp(-age * info.w) * saturate((STIR_PULSE_LIFE - age) * 2.0);
        o += d / r * (info.y * shape * shape * front * settle);
    }
    return o;
}

float3 StirOffset(float3 p)
{
    return StirWake(p) + StirPulses(p);
}

#endif
