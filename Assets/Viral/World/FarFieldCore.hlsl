#ifndef VIRAL_FAR_FIELD_CORE_INCLUDED
#define VIRAL_FAR_FIELD_CORE_INCLUDED

// Shared by the far field's stand-in shaders (Custom/FarField, Custom/FarFieldCell; FarField.cs): the instance's
// pose comes from _FarPosed[_FarVisible[_FarGroupBase + instance]], written by FarField.compute. Every pass clips
// alike: the object's own fade (far edge, fading in when generated) and the complement of the real object's
// stream fade. Include after URP's Core.hlsl.
// FAR_POSE_SWARM (keyword, set on AgentLook's materials): the same shaders draw swarm agents instead. The pose comes
// from the swarm's tick rows (Swarm.cs: start / end lerped by _SwarmAlpha, facing the motion, +Z forward, +Y kept
// toward world up), the list from SwarmCull.compute; each part of a look is placed by _FarPart (its matrix in the
// agent's space; _FarPartNormal = its inverse transpose). Fully shown (no stream fade: agents aren't streamed).

#include "StreamFade.hlsl"

struct Posed { float4 position, rotation, scale; };

struct FarAttributes
{
    float4 positionOS : POSITION;
    float3 normalOS   : NORMAL;
    uint instanceID   : SV_InstanceID;
};

float3 FarRotate(float4 q, float3 v) { return v + 2.0 * cross(q.xyz, cross(q.xyz, v) + q.w * v); }

#if defined(FAR_POSE_SWARM)
struct SwarmInstance { float3 prev; uint seedKind; float3 cur; uint up; };
StructuredBuffer<SwarmInstance> _Swarm;
StructuredBuffer<uint> _SwarmVisible;
uint _SwarmBase;
float _SwarmAlpha, _SwarmSize;
float4 _SwarmFade; // x the kind's radius in pixels at 1 m (pixels per metre for ortho), y the cull's least pixels, z ortho,
                   // w: > 0, the least radius in pixels it's kept at (schools: grown, never shrunk away)
float4x4 _FarPart, _FarPartNormal;

// Shrinks an agent to nothing as it nears the cull's pixel floor (SwarmCull drops it there), so small fast ones fade
// out and in smoothly instead of popping (the user: exosomes "disappear and appear").
float SwarmShrink(float3 position)
{
    if (_SwarmFade.x <= 0.0) return 1.0; // not set (old code during a hot reload): full size
    float pixels = _SwarmFade.x / (_SwarmFade.z > 0.5 ? 1.0 : max(distance(position, _WorldSpaceCameraPos), 1.0));
    if (_SwarmFade.w > 0.0) return max(1.0, _SwarmFade.w / max(pixels, 1e-4));
    float k = saturate((pixels - _SwarmFade.y) / max(_SwarmFade.y * 1.5, 1e-3));
    return k * k * (3.0 - 2.0 * k);
}

// Swarm.PackUp's octahedral 16:16 unit vector.
float3 SwarmUp(uint packed)
{
    float2 e = float2(packed & 0xFFFFu, packed >> 16) / 65535.0 * 2.0 - 1.0;
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    float t = saturate(-n.z);
    n.xy += n.xy >= 0.0 ? -t : t;
    return normalize(n);
}

// The rotation taking +Y to 'up' and +Z toward f (f's part across up), as a quaternion (FarRotate's form).
float4 FarLookRotation(float3 f, float3 up)
{
    float3 fl = f - up * dot(f, up);
    if (dot(fl, fl) < 1e-6) fl = abs(up.y) < 0.99 ? cross(float3(0, 1, 0), up) : cross(float3(1, 0, 0), up);
    f = normalize(fl);
    float3 u = up, r = normalize(cross(u, f));
    float t = r.x + u.y + f.z;
    float4 q;
    if (t > 0.0)              { float s = sqrt(t + 1.0) * 2.0;             q = float4(u.z - f.y, f.x - r.z, r.y - u.x, 0.25 * s) / float4(s, s, s, 1); }
    else if (r.x > u.y && r.x > f.z) { float s = sqrt(1.0 + r.x - u.y - f.z) * 2.0; q = float4(0.25 * s, u.x + r.y, f.x + r.z, u.z - f.y) / float4(1, s, s, s); }
    else if (u.y > f.z)       { float s = sqrt(1.0 + u.y - r.x - f.z) * 2.0; q = float4(u.x + r.y, 0.25 * s, f.y + u.z, f.x - r.z) / float4(s, 1, s, s); }
    else                      { float s = sqrt(1.0 + f.z - r.x - u.y) * 2.0; q = float4(f.x + r.z, f.y + u.z, 0.25 * s, r.y - u.x) / float4(s, s, 1, s); }
    return normalize(q);
}

Posed FarPose(FarAttributes v)
{
    SwarmInstance a = _Swarm[_SwarmVisible[_SwarmBase + v.instanceID]];
    float3 motion = a.cur - a.prev;
    Posed p;
    p.position = float4(lerp(a.prev, a.cur, _SwarmAlpha), 1.0); // w: its own fade (shown)
    p.rotation = FarLookRotation(dot(motion, motion) > 1e-8 ? normalize(motion) : float3(0, 0, 1), SwarmUp(a.up));
    p.scale = float4((_SwarmSize * SwarmShrink(p.position.xyz)).xxx, 0.0); // w: the real object's share (none)
    return p;
}
float3 FarPartPoint(float3 p) { return mul(_FarPart, float4(p, 1.0)).xyz; }
float3 FarPartNormal(float3 n) { return mul((float3x3)_FarPartNormal, n); }
#else
StructuredBuffer<Posed> _FarPosed;
StructuredBuffer<uint> _FarVisible;
uint _FarGroupBase;
Posed FarPose(FarAttributes v) { return _FarPosed[_FarVisible[_FarGroupBase + v.instanceID]]; }
float3 FarPartPoint(float3 p) { return p; }
float3 FarPartNormal(float3 n) { return n; }
#endif

// World position and normal; fades.x = its own, .y = the real object's; seed = per instance.
float3 FarWorld(FarAttributes v, Posed p, out float3 normalWS, out float2 fades, out float seed)
{
    fades = float2(p.position.w, p.scale.w);
    seed = frac(dot(p.position.xyz, float3(0.1031, 0.1130, 0.0973)));
    normalWS = normalize(FarRotate(p.rotation, FarPartNormal(v.normalOS) / p.scale.xyz));
    return p.position.xyz + FarRotate(p.rotation, FarPartPoint(v.positionOS.xyz) * p.scale.xyz);
}

float3 FarWorld(FarAttributes v, out float3 normalWS, out float2 fades, out float seed)
{
    return FarWorld(v, FarPose(v), normalWS, fades, seed);
}

void FarClip(float2 fades, float2 pixel)
{
    StreamFadeClip(fades.x, pixel);
    StreamFadeClipComplement(fades.y, pixel);
}

#endif
