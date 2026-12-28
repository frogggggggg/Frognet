// The dash's energy escaping the virus's core (VirusHead), drawn procedurally, additive, no buffers (a hash per item):
// - Rays: beams of light shooting out of the ball's surface (bright at the root, tapering), riding the ball (_Centre).
// - Sparks: a few dots flying out and slowing.
// - Shards: the charged shell of energy round the core SHATTERING (the user: "a satisfying energy shatter", "more
//   shatter like"): a closed crystal shell tiled in 80 pieces cracks (its rims blaze), then comes apart, each piece out
//   at its own speed, tumbling, shrinking, fading. Cel: a hard bright rim + a faint fill.
// - Ring: a thin shockwave opening behind the dash, square to it (_Dir).
// _BlastT 0..1 through a release (beams, sparks), _ShatterT 0..1 (shards, ring; >= 1: none); _Leak 0..1 = full charge:
// a few faint beams flicker out of it.
Shader "Hidden/DashBlast"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Transparent" "Queue" = "Transparent" }
        Pass
        {
            Blend One One
            ZWrite Off
            Cull Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            #define RAYS 40     // = VirusHead.BlastRays
            #define SPARKS 24   // = VirusHead.BlastSparks
            #define SHARDS 80   // = VirusHead.Shards (3 vertices each): an icosahedron subdivided once
            #define RING 48     // = VirusHead.RingSegments (6 vertices each)

            float4 _Centre;     // xyz the ball's centre now, w its radius
            float4 _Origin;     // xyz the ball's centre at the release, w its radius then
            float4 _Dir;        // xyz the dash's direction, w seconds since the release
            float4 _Drift;      // xyz the blood's velocity at the release (the shards drift with it)
            float _BlastT, _ShatterT, _Leak, _Seed;
            float4 _Rot; // the head's rotation: beam directions are in its space
            float4 _BlastColor;

            static const float2 Quad[6] = { float2(0, -1), float2(1, -1), float2(0, 1), float2(0, 1), float2(1, -1), float2(1, 1) };

            // kind: 0 ray, 1 spark, 2 shard, 3 ring. bary: a shard's barycentric corner (its rim), else uv in xy.
            struct V { float4 positionCS : SV_POSITION; float3 bary : TEXCOORD0; float glow : TEXCOORD1; float kind : TEXCOORD2; };

            float Hash(float n) { return frac(sin(n * 12.9898 + _Seed * 78.233) * 43758.5453); }
            float3 Sphere(float n)
            {
                float z = Hash(n) * 2.0 - 1.0, a = Hash(n + 7.13) * 6.2831853, r = sqrt(saturate(1.0 - z * z));
                return float3(r * cos(a), r * sin(a), z);
            }
            float3 Dir(float n) // into the head's space
            {
                float3 v = Sphere(n);
                return v + 2.0 * cross(_Rot.xyz, cross(_Rot.xyz, v) + _Rot.w * v);
            }
            float3 Rotate(float3 v, float3 axis, float angle) // Rodrigues
            {
                float s = sin(angle), c = cos(angle);
                return v * c + cross(axis, v) * s + axis * dot(axis, v) * (1.0 - c);
            }
            void Basis(float3 n, out float3 t1, out float3 t2)
            {
                float3 up = abs(n.y) < 0.9 ? float3(0, 1, 0) : float3(1, 0, 0);
                t1 = normalize(cross(up, n));
                t2 = cross(n, t1);
            }

            // The unit icosahedron (12 corners, 20 faces), each face split in 4: 80 facets tiling the sphere.
            static const float GR = 1.6180340;
            static const float3 Ico[12] = {
                float3(-1, GR, 0), float3(1, GR, 0), float3(-1, -GR, 0), float3(1, -GR, 0),
                float3(0, -1, GR), float3(0, 1, GR), float3(0, -1, -GR), float3(0, 1, -GR),
                float3(GR, 0, -1), float3(GR, 0, 1), float3(-GR, 0, -1), float3(-GR, 0, 1) };
            static const uint3 IcoFace[20] = {
                uint3(0, 11, 5), uint3(0, 5, 1), uint3(0, 1, 7), uint3(0, 7, 10), uint3(0, 10, 11),
                uint3(1, 5, 9), uint3(5, 11, 4), uint3(11, 10, 2), uint3(10, 7, 6), uint3(7, 1, 8),
                uint3(3, 9, 4), uint3(3, 4, 2), uint3(3, 2, 6), uint3(3, 6, 8), uint3(3, 8, 9),
                uint3(4, 9, 5), uint3(2, 4, 11), uint3(6, 2, 10), uint3(8, 6, 7), uint3(9, 8, 1) };

            // A shell corner: on the unit sphere, nudged by a hash of where it is (the same for every facet sharing it,
            // so the pieces still fit), turned with the head and the release's seed.
            float3 Corner(float3 v)
            {
                v = normalize(v);
                float3 k = round(v * 512.0);
                float h1 = frac(sin(dot(k, float3(12.9898, 78.233, 37.719)) + _Seed) * 43758.5453);
                float h2 = frac(sin(dot(k, float3(39.346, 11.135, 83.155)) + _Seed) * 24634.6345);
                float h3 = frac(sin(dot(k, float3(73.156, 52.235, 9.151)) + _Seed) * 56445.2345);
                v = normalize(v + (float3(h1, h2, h3) - 0.5) * 0.22);
                return v + 2.0 * cross(_Rot.xyz, cross(_Rot.xyz, v) + _Rot.w * v);
            }

            void Facet(uint f, out float3 a, out float3 b, out float3 c)
            {
                uint3 face = IcoFace[f / 4];
                float3 A = Ico[face.x], B = Ico[face.y], C = Ico[face.z];
                float3 ab = normalize(A) + normalize(B), bc = normalize(B) + normalize(C), ca = normalize(C) + normalize(A);
                uint sub = f % 4;
                if (sub == 0) { a = A; b = ab; c = ca; }
                else if (sub == 1) { a = ab; b = B; c = bc; }
                else if (sub == 2) { a = ca; b = bc; c = C; }
                else { a = ab; b = bc; c = ca; }
                a = Corner(a); b = Corner(b); c = Corner(c);
            }

            V vert(uint id : SV_VertexID)
            {
                V o;
                o.positionCS = float4(0, 0, -2, 1); o.bary = 0; o.glow = 0; o.kind = 0;
                float3 view;
                uint item;

                // ---- rays (on the ball) ----
                if (id < RAYS * 6)
                {
                    item = id / 6;
                    float2 q = Quad[id % 6];
                    float R = _Centre.w;
                    float3 c = _Centre.xyz;
                    float blast = _BlastT < 1.0 ? 1.0 : 0.0;
                    float t = saturate(_BlastT), ease = 1.0 - (1.0 - t) * (1.0 - t);
                    view = normalize(GetCameraPositionWS() - c);
                    float n = item;
                    float3 d = Dir(n);
                    // A release: every beam shoots out and fades. Full charge: a few faint beams flicker on and off.
                    float ph = frac(_Time.y * (1.3 + Hash(n + 3.1)) + Hash(n + 5.7));
                    float flick = smoothstep(0.55, 0.72, ph) * (1.0 - smoothstep(0.86, 1.0, ph)); // fades in and out (a hard blink read as jitter)
                    float leak = item < 14 ? _Leak * flick : 0.0;
                    float len = blast * R * (0.5 + 2.2 * ease) * (0.5 + Hash(n + 1.7)) + leak * R * (0.35 + 0.5 * Hash(n + 9.1));
                    float wid = blast * R * 0.08 * (1.0 - t * 0.7) + leak * R * 0.035;
                    if (len <= 1e-4) return o;
                    float3 side = normalize(cross(d, view) + 1e-5);
                    float3 p = c + d * (R * 0.92 + len * q.x) + side * (wid * q.y * (1.0 - q.x * 0.85));
                    o.positionCS = TransformWorldToHClip(p);
                    o.bary = float3(q, 0);
                    o.glow = blast * (1.0 - t) * (1.0 - t) * 1.6 + leak * 0.5;
                    return o;
                }
                id -= RAYS * 6;

                // ---- sparks (from the ball) ----
                if (id < SPARKS * 6)
                {
                    if (_BlastT >= 1.0) return o;
                    item = id / 6;
                    float2 q = Quad[id % 6];
                    float R = _Centre.w;
                    float3 c = _Centre.xyz;
                    float t = saturate(_BlastT), ease = 1.0 - (1.0 - t) * (1.0 - t);
                    view = normalize(GetCameraPositionWS() - c);
                    float m = item + 100.0;
                    float3 d = Dir(m);
                    float speed = 2.5 + 3.5 * Hash(m + 2.2);
                    float3 p = c + d * (R + R * speed * ease);
                    float size = R * (0.05 + 0.05 * Hash(m + 4.4)) * (1.0 - t);
                    float3 right = normalize(cross(view, float3(0, 1, 0)) + 1e-5), up = cross(right, view);
                    p += (right * (q.x * 2.0 - 1.0) + up * q.y) * size;
                    o.positionCS = TransformWorldToHClip(p);
                    o.bary = float3(q.x * 2.0 - 1.0, q.y, 0);
                    o.glow = (1.0 - t) * 1.4;
                    o.kind = 1;
                    return o;
                }
                id -= SPARKS * 6;

                if (_ShatterT >= 1.0) return o;
                float T = saturate(_ShatterT);
                float R0 = _Origin.w;
                float3 origin = _Origin.xyz + _Drift.xyz * _Dir.w;

                // ---- shards: the shell itself breaking. It's a closed crystal ball tiled by a subdivided icosahedron (80
                // pieces that fit; their shared corners jittered alike so neighbours still meet): for a beat it holds,
                // its cracks (the pieces' rims) blazing, then the pieces break apart: out along their own normal at
                // their own speed, tumbling round their own middle, shrinking, fading. Loose triangles read as
                // confetti / panes; a shell coming apart reads as a shatter. ----
                if (id < SHARDS * 3)
                {
                    item = id / 3;
                    uint corner = id % 3;
                    float3 A, B, C;
                    Facet(item, A, B, C);
                    float3 g = normalize(A + B + C);                  // its middle on the shell, its normal
                    float3 local = (corner == 0 ? A : corner == 1 ? B : C) - g;
                    float s = item + 300.0;
                    // Cracks first (in place, a hair apart), then out fast and slowing (cubic out).
                    float hold = 0.09, u = saturate((T - hold) / (1.0 - hold));
                    float fly = 1.0 - pow(1.0 - u, 3.0);
                    float crack = saturate(T / hold);
                    float speed = 0.5 + 2.4 * Hash(s + 4.9) * Hash(s + 5.3); // most go a little, a few a long way
                    float3 axis = normalize(Sphere(s + 8.8) + 1e-4);
                    float spin = (Hash(s + 6.1) - 0.5) * 12.0 * fly;
                    float shrink = 1.0 - u * u * 0.7;
                    float3 p = origin + (g * (1.0 + 0.04 * crack) + g * speed * fly + Rotate(local, axis, spin) * shrink) * R0;
                    o.positionCS = TransformWorldToHClip(p);
                    o.bary = corner == 0 ? float3(1, 0, 0) : corner == 1 ? float3(0, 1, 0) : float3(0, 0, 1);
                    float flash = 1.0 - smoothstep(hold * 0.6, hold * 2.0, T);
                    o.glow = (0.75 + 1.5 * flash) * pow(1.0 - u, 2.0);
                    o.kind = 2;
                    return o;
                }
                id -= SHARDS * 3;

                // ---- ring: a shockwave opening behind the dash, square to it ----
                if (id < RING * 6)
                {
                    item = id / 6;
                    float2 q = Quad[id % 6];
                    float3 d = normalize(_Dir.xyz + 1e-5);
                    float3 u1, u2;
                    Basis(d, u1, u2);
                    float k = (item + q.x) / RING * 6.2831853;
                    float t = saturate(_ShatterT / 0.6), ease = 1.0 - pow(1.0 - t, 3.0);
                    if (t >= 1.0) return o;
                    float radius = R0 * (1.2 + 3.5 * ease), width = R0 * 0.12 * (1.0 - t);
                    float r = radius + width * q.y * 0.5;
                    float3 p = origin - d * R0 * (0.4 + 1.2 * ease) + (u1 * cos(k) + u2 * sin(k)) * r;
                    o.positionCS = TransformWorldToHClip(p);
                    o.bary = float3(q, 0);
                    o.glow = (1.0 - t) * (1.0 - t) * 0.9;
                    o.kind = 3;
                }
                return o;
            }

            half4 frag(V i) : SV_Target
            {
                float a;
                if (i.kind < 0.5) // ray
                    a = pow(saturate(1.0 - i.bary.x), 1.5) * saturate(1.0 - i.bary.y * i.bary.y) * (0.4 + 0.6 * saturate(1.0 - i.bary.x * 2.0));
                else if (i.kind < 1.5) // spark: a soft dot
                    a = saturate(1.0 - dot(i.bary.xy, i.bary.xy));
                else if (i.kind < 2.5) // shard: hard bands, a bright rim round a softer fill (cel, anti-aliased by the pixel)
                {
                    float edge = min(i.bary.x, min(i.bary.y, i.bary.z));
                    float w = fwidth(edge) * 1.2 + 1e-5;
                    float rim = 1.0 - smoothstep(0.07 - w, 0.07 + w, edge);
                    float core = smoothstep(0.28 - w, 0.28 + w, edge);
                    a = 0.1 + 0.12 * core + 1.0 * rim; // mostly its edges: a glint of crystal, not a pane
                }
                else // ring: a bright line in the middle of a faint band
                {
                    float x = abs(i.bary.y);
                    float w = fwidth(x) * 1.2 + 1e-5;
                    a = 0.3 * (1.0 - smoothstep(1.0 - w, 1.0, x)) + 0.9 * (1.0 - smoothstep(0.28 - w, 0.28 + w, x));
                }
                float3 col = _BlastColor.rgb;
                if (i.kind > 1.5) col = lerp(col, float3(1.0, 0.95, 0.85), saturate(a - 0.6)); // rims burn toward white
                return half4(col * a * i.glow, 1.0);
            }
            ENDHLSL
        }
    }
}
