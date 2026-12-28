// The currents made visible (Vessel.Currents.cs):
// - Pass A (_CurPass > 0.5, ZWrite On, Cull Back): 3D warping bubbly metaball figures (320-tri subdivided icosahedra
//   morphing via SmoothMax over 4 orbiting 3D spherical lobes) + beaded undulating 3D wormhole portal rings.
// - Pass B (_CurPass <= 0.5, ZWrite Off, Cull Off): sculptural 3D chambered tunnel membrane with ray-parallax
//   domain-warped cel fluid (outside: sheer coral-plum plasma skin; inside: deep parallax cosmic dimension) +
//   vessel-wall breach suction streaks. Zero 2D pasted bubbles or flat billboard sprites.
Shader "Hidden/Currents"
{
    Properties
    {
        _CurPass ("Pass Mode", Float) = 0
        _CurZWrite ("ZWrite", Float) = 0
        _CurCull ("Cull", Float) = 0
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Transparent" "Queue" = "Transparent" }

        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite [_CurZWrite]
            ZTest LEqual
            Cull [_CurCull]

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5
            #pragma multi_compile_fog
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "StreamFade.hlsl" // MixAtmosphere: far geometry takes the world's haze like everything else

            #ifndef TWO_PI
            #define TWO_PI 6.28318530718
            #endif
            #define STREAMS 3            // Vessel.StreamCount
            #define VORTICES 10          // Vessel.VortexCount
            #define BREACHES 8           // Vessel.BreachSlots
            #define S_RINGS 224          // Vessel.StreamTubeRings
            #define S_SIDES 48           // Vessel.StreamTubeSides
            #define S_TUBE_QUADS (S_RINGS * S_SIDES)
            #define V_RINGS 88           // Vessel.VortexTubeRings
            #define V_SIDES 40           // Vessel.VortexTubeSides
            #define V_TUBE_QUADS (V_RINGS * V_SIDES)
            #define BLOB_TRIS 320        // 20 icosahedron faces x 16 sub-triangles
            #define BLOB_VERTS (BLOB_TRIS * 3)
            #define STREAM_BLOBS 68      // Vessel.StreamBlobs
            #define VORTEX_BLOBS 44      // Vessel.VortexBlobs
            #define STREAM_RINGS 18      // Vessel.StreamRings
            #define S_RING_MAJ 64
            #define S_RING_MIN 10
            #define S_RING_QUADS (S_RING_MAJ * S_RING_MIN) // Vessel.StreamRingQuads
            #define VORTEX_RINGS 8       // Vessel.VortexRings
            #define V_RING_MAJ 56
            #define V_RING_MIN 8
            #define V_RING_QUADS (V_RING_MAJ * V_RING_MIN) // Vessel.VortexRingQuads
            #define B_STREAKS 96         // Vessel.BreachStreaks
            #define B_SEG 4              // Vessel.BreachSeg
            #define LIFE 5.6             // s from outer rim to whirlpool eye
            #define WINDOW 1600.0        // m of each stream drawn round the camera
            #define CORE 32.0            // CurrentsMath.StreamCore
            #define FAR 1600.0           // gone by here (matches far fog)

            float4 _CurStreams[STREAMS];             // theta0, depth, turn (rad / m of S), speed
            float4 _CurVortexAt[VORTICES], _CurVortexDir[VORTICES]; // centre + core (0: skip), axis + reach
            float4 _CurBreachPos[BREACHES], _CurBreachDir[BREACHES]; // xyz pos + openRadius (0: skip), xyz inward normal + suction01
            float4 _CurCamera;                       // x camera S, y tube radius at camera, z wall S0, w show (1 - focus)
            float4 _VesselCentre, _VesselE1, _VesselE2, _VesselAxis; // Vessel's globals (centre + R, e1, e2, axis; _VesselE1.w = circumference)
            TEXTURE2D(_VesselRadiusTex); SAMPLER(sampler_VesselRadiusTex);
            float _CurPass;

            static const uint2 Quad[6] = { uint2(0, 0), uint2(1, 0), uint2(0, 1), uint2(0, 1), uint2(1, 0), uint2(1, 1) };

            // Unit icosahedron (12 vertices, 20 outward-facing CW triangles).
            static const float GR = 1.6180340;
            static const float3 Ico[12] = {
                float3(-1, GR, 0), float3(1, GR, 0), float3(-1, -GR, 0), float3(1, -GR, 0),
                float3(0, -1, GR), float3(0, 1, GR), float3(0, -1, -GR), float3(0, 1, -GR),
                float3(GR, 0, -1), float3(GR, 0, 1), float3(-GR, 0, -1), float3(-GR, 0, 1)
            };
            static const uint3 IcoFace[20] = {
                uint3(0, 11, 5), uint3(0, 5, 1), uint3(0, 1, 7), uint3(0, 7, 10), uint3(0, 10, 11),
                uint3(1, 5, 9), uint3(5, 11, 4), uint3(11, 10, 2), uint3(10, 7, 6), uint3(7, 1, 8),
                uint3(3, 9, 4), uint3(3, 4, 2), uint3(3, 2, 6), uint3(3, 6, 8), uint3(3, 8, 9),
                uint3(4, 9, 5), uint3(2, 4, 11), uint3(6, 2, 10), uint3(8, 6, 7), uint3(9, 8, 1)
            };

            struct V2F
            {
                float4 positionCS : SV_POSITION;
                float4 uvPeriod   : TEXCOORD0; // wall: (u, v, nAlong, 0); streak: (segU, across, 0, 0); blob/ring: localPos.xyz, 0
                float4 info       : TEXCOORD1; // x seed/pulse, y insidePocket, z alpha/fade, w kind (1 wall, -2 blob, -3 ring, 0 streak)
                float3 positionWS : TEXCOORD2;
                float3 alongWS    : TEXCOORD3; // tube tangent, streak width axis, or Pass A vertex baseCol
                float3 aroundWS   : TEXCOORD4;
                float4 geomFog    : TEXCOORD5; // xyz outward radial (wall) or view dir, w fog factor
                float3 normalWS   : TEXCOORD6; // true 3D surface normal (blob, ring, sculptural wall)
            };

            float Hash(float x) { return frac(sin(x * 91.3458) * 47453.5453); }

            float Hash3(float3 p)
            {
                p = frac(p * 0.1031);
                p += dot(p, p.zyx + 31.32);
                return frac((p.x + p.y) * p.z);
            }

            float Noise3(float3 x)
            {
                float3 i = floor(x), f = x - i;
                f = f * f * (3.0 - 2.0 * f);
                float a = lerp(lerp(Hash3(i + float3(0, 0, 0)), Hash3(i + float3(1, 0, 0)), f.x),
                               lerp(Hash3(i + float3(0, 1, 0)), Hash3(i + float3(1, 1, 0)), f.x), f.y);
                float b = lerp(lerp(Hash3(i + float3(0, 0, 1)), Hash3(i + float3(1, 0, 1)), f.x),
                               lerp(Hash3(i + float3(0, 1, 1)), Hash3(i + float3(1, 1, 1)), f.x), f.y);
                return lerp(a, b, f.z);
            }

            float SMax(float a, float b, float k)
            {
                float h = max(k - abs(a - b), 0.0) / k;
                return max(a, b) + h * h * k * 0.25;
            }

            half3 HueRotate(half3 c, half deg)
            {
                const half3 k = half3(0.57735, 0.57735, 0.57735);
                half s, co;
                sincos(radians(deg), s, co);
                return max(c * co + cross(k, c) * s + k * dot(k, c) * (1.0 - co), 0.0);
            }

            // Stream spine at wall position S, sampling local vessel radius so narrows match physics.
            void Helix(float4 s, float S, out float3 pos, out float3 outward, out float3 ringTangent)
            {
                float L = max(_VesselE1.w, 1000.0);
                float texA = SAMPLE_TEXTURE2D_LOD(_VesselRadiusTex, sampler_VesselRadiusTex, float2(S / L, 0.5), 0).r;
                float tubeA = texA > 1.0 ? texA : _CurCamera.y;
                float R = _VesselCentre.w, phi = (S - _CurCamera.z) / R, theta = s.x + s.z * S, r = s.y * tubeA;
                float3 radial = _VesselE1.xyz * cos(phi) + _VesselE2.xyz * sin(phi);
                float3 axis = _VesselAxis.xyz, along = cross(axis, radial);
                outward = radial * cos(theta) + axis * sin(theta);
                ringTangent = cross(outward, along);
                pos = _VesselCentre.xyz + radial * R + outward * r;
            }

            // Orthonormal right-handed frame (t1, t2, n) with cross(t1, t2) = n.
            void Orthonormal(float3 n, out float3 t1, out float3 t2)
            {
                float3 refU = abs(n.y) < 0.9 ? float3(0, 1, 0) : float3(1, 0, 0);
                t1 = normalize(cross(refU, n));
                t2 = cross(n, t1);
            }

            // Unit direction on subdivided icosphere (20 faces x 16 sub-triangles = 320 outward tris).
            float3 SubdivIcoDir(uint tri, uint corner)
            {
                uint3 face = IcoFace[tri / 16u];
                uint sub = tri % 16u;
                uint2 uv;
                if (sub < 10u)
                {
                    uint row = sub < 1u ? 0u : sub < 3u ? 1u : sub < 6u ? 2u : 3u;
                    uint base = (row * (row + 1u)) >> 1u;
                    uint u0 = sub - base;
                    uint v0 = row - u0;
                    uv = corner == 0u ? uint2(u0, v0) : corner == 1u ? uint2(u0 + 1u, v0) : uint2(u0, v0 + 1u);
                }
                else
                {
                    uint ds = sub - 10u;
                    uint row = ds < 1u ? 0u : ds < 3u ? 1u : 2u;
                    uint base = (row * (row + 1u)) >> 1u;
                    uint u0 = ds - base;
                    uint v0 = row - u0;
                    uv = corner == 0u ? uint2(u0 + 1u, v0 + 1u) : corner == 1u ? uint2(u0, v0 + 1u) : uint2(u0 + 1u, v0);
                }
                float bu = (float)uv.x * 0.25, bv = (float)uv.y * 0.25, bw = 1.0 - bu - bv;
                return normalize(Ico[face.x] * bw + Ico[face.y] * bu + Ico[face.z] * bv);
            }

            // Star-domain smooth-max of 4 orbiting spherical metaball lobes + fluid ripple (true 3D warping bubbly figure).
            float SphereLobe(float3 d, float3 c, float r)
            {
                float b = dot(d, c);
                return b + sqrt(max(b * b + r * r - dot(c, c), 0.002));
            }

            float3 BlobOffset(float3 d, float t, float seed, float stretch)
            {
                float3 c0 = float3(sin(t * 2.1 + seed * 6.2), cos(t * 1.7 + seed * 11.3), sin(t * 1.4 + seed * 19.7)) * 0.44;
                float3 c1 = float3(cos(t * 2.4 + seed * 15.1), sin(t * 1.9 + seed * 3.7), cos(t * 2.2 + seed * 8.9)) * 0.46;
                float3 c2 = float3(sin(t * 1.6 + seed * 23.4), sin(t * 2.5 + seed * 7.1), cos(t * 1.8 + seed * 13.5)) * 0.40;
                float3 c3 = float3(cos(t * 1.8 + seed * 4.3), cos(t * 2.2 + seed * 17.9), sin(t * 2.6 + seed * 2.9)) * 0.36;

                float r0 = 0.64 + 0.09 * sin(t * 3.3 + seed * 5.0);
                float r1 = 0.60 + 0.10 * cos(t * 2.8 + seed * 9.0);
                float r2 = 0.56 + 0.08 * sin(t * 3.9 + seed * 13.0);
                float r3 = 0.52 + 0.09 * cos(t * 3.1 + seed * 17.0);

                float R = SMax(SMax(SphereLobe(d, c0, r0), SphereLobe(d, c1, r1), 0.28),
                               SMax(SphereLobe(d, c2, r2), SphereLobe(d, c3, r3), 0.28), 0.28);
                R *= 1.0 + 0.06 * sin(d.x * 5.0 + t * 3.2 + seed * 8.0) * cos(d.y * 5.0 - t * 2.7 + seed * 4.0);
                return d * R * float3(1.0, 1.0, stretch);
            }

            // Evaluate discrete palette color at vertex stage so perspective-correct barycentric ULP rounding cannot stipple pixels.
            float3 SolidBaseCol(float seed, float inside, bool isRing)
            {
                float pal = Hash(seed * 13.37);
                float3 outBase = isRing
                    ? lerp(float3(1.0, 0.72, 0.56), float3(0.42, 0.94, 1.0), pal)
                    : (pal < 0.28 ? float3(1.0, 0.62, 0.52) : pal < 0.58 ? float3(0.36, 0.92, 1.0) : pal < 0.82 ? float3(0.96, 0.56, 0.88) : float3(0.46, 0.98, 0.80));
                float3 inBase = isRing
                    ? lerp(float3(0.18, 0.95, 1.0), float3(0.96, 0.42, 0.88), pal)
                    : (pal < 0.28 ? float3(0.14, 0.92, 1.0) : pal < 0.58 ? float3(0.66, 0.30, 1.0) : pal < 0.82 ? float3(0.98, 0.34, 0.74) : float3(0.24, 0.98, 0.82));
                return lerp(outBase, inBase, inside);
            }

            V2F BuildBlobVertex(float3 centreWS, float3 axisZ, float baseRadius, float stretch, float seed, float inside,
                                float scaleFade, uint tri, uint corner, float t)
            {
                V2F o = (V2F)0;
                o.positionCS = float4(0.0, 0.0, -2.0, 1.0);
                o.alongWS = float3(1, 0, 0); o.aroundWS = float3(0, 1, 0);
                o.geomFog = float4(0, 1, 0, 0); o.normalWS = float3(0, 1, 0);
                if (scaleFade <= 0.005) return o;

                float3 bz = normalize(axisZ);
                float3 bx, by;
                Orthonormal(bz, bx, by); // cross(bx, by) = bz

                // Slow organic 3D tumble of the local metaball frame around flow axis bz.
                float spinA = t * lerp(0.55, 1.25, frac(seed * 7.3)) * (frac(seed * 3.1) > 0.5 ? 1.0 : -1.0) + seed * TWO_PI;
                float cs = cos(spinA), sn = sin(spinA);
                float3 rx = bx * cs + by * sn;
                float3 ry = -bx * sn + by * cs;

                float3 d = SubdivIcoDir(tri, corner);
                float3 t1, t2;
                Orthonormal(d, t1, t2); // cross(t1, t2) = d

                float3 p0 = BlobOffset(d, t, seed, stretch);
                float3 p1 = BlobOffset(normalize(d + t1 * 0.035), t, seed, stretch);
                float3 p2 = BlobOffset(normalize(d + t2 * 0.035), t, seed, stretch);
                float3 nLoc = normalize(cross(p1 - p0, p2 - p0));

                float rad = baseRadius * scaleFade;
                float3 posWS = centreWS + (rx * p0.x + ry * p0.y + bz * p0.z) * rad;
                float3 normWS = normalize(rx * nLoc.x + ry * nLoc.y + bz * nLoc.z);
                float3 view = normalize(_WorldSpaceCameraPos - posWS);

                o.positionWS = posWS;
                o.positionCS = TransformWorldToHClip(posWS);
                o.uvPeriod = float4(p0, 0.0);
                o.info = float4(Hash(seed * 5.17) * 6.0, inside, scaleFade, -2.0);
                o.alongWS = SolidBaseCol(seed, inside, false);
                o.aroundWS = rx;
                o.geomFog = float4(view, ComputeFogFactor(o.positionCS.z));
                o.normalWS = normWS;
                return o;
            }

            // 3D warping, beaded wormhole portal hoop vertex (Pass A solid mesh, Cull Back outward winding).
            float3 WarpRingPos(float3 centre, float3 rx, float3 ry, float3 rt, float rMaj, float tubeR,
                               float ang, float psi, float seed, float t)
            {
                float warpR = rMaj * (1.0 + 0.12 * sin(ang * 3.0 - t * 3.2 + seed * 6.28) + 0.06 * cos(ang * 5.0 + t * 3.8));
                float bendZ = rMaj * 0.10 * sin(ang * 2.0 + t * 2.7 + seed * 4.0);
                float3 rDir = rx * cos(ang) + ry * sin(ang);
                float3 spine = centre + rDir * warpR + rt * bendZ;
                float bead = 0.78 + 0.34 * sin(ang * 5.0 - t * 4.2 + seed * 11.0);
                float rMin = tubeR * bead;
                return spine + (rDir * cos(psi) + rt * sin(psi)) * rMin;
            }

            V2F BuildRingVertex(float3 centreWS, float3 axisT, float rMaj, float tubeR, float ang, float psi,
                                float seed, float inside, float scaleFade, float t)
            {
                V2F o = (V2F)0;
                o.positionCS = float4(0.0, 0.0, -2.0, 1.0);
                o.alongWS = float3(1, 0, 0); o.aroundWS = float3(0, 1, 0);
                o.geomFog = float4(0, 1, 0, 0); o.normalWS = float3(0, 1, 0);
                if (scaleFade <= 0.005) return o;

                float3 rt = normalize(axisT);
                float3 rx, ry;
                Orthonormal(rt, rx, ry); // cross(rx, ry) = rt

                float rT = tubeR * scaleFade;
                float3 pos = WarpRingPos(centreWS, rx, ry, rt, rMaj, rT, ang, psi, seed, t);
                float3 posA = WarpRingPos(centreWS, rx, ry, rt, rMaj, rT, ang + 0.04, psi, seed, t);
                float3 posP = WarpRingPos(centreWS, rx, ry, rt, rMaj, rT, ang, psi + 0.08, seed, t);
                float3 normWS = normalize(cross(posA - pos, posP - pos));
                float3 view = normalize(_WorldSpaceCameraPos - pos);

                o.positionWS = pos;
                o.positionCS = TransformWorldToHClip(pos);
                o.uvPeriod = float4((pos - centreWS) / max(rMaj, 1.0), 0.0);
                o.info = float4(Hash(seed * 5.17) * 6.0, inside, scaleFade, -3.0);
                o.alongWS = SolidBaseCol(seed, inside, true);
                o.aroundWS = normalize(pos - centreWS);
                o.geomFog = float4(view, ComputeFogFactor(o.positionCS.z));
                o.normalWS = normWS;
                return o;
            }

            // Non-linear ring S along the camera window: dense (~2 m) round the camera, spanning +-WINDOW/2.
            float StreamRingS(uint ring)
            {
                float u = (float)ring / (float)S_RINGS * 2.0 - 1.0;
                float ds = sign(u) * (0.28 * abs(u) + 0.72 * u * u) * (WINDOW * 0.5);
                return _CurCamera.x + ds;
            }

            // Sculptural 3D undulating stream tunnel (chamber swells, throat pinches, meandering sway, helical 3-lobe flutes).
            float3 StreamWallEval(float4 s, float k, float S, float ang, float t,
                                  out float3 spinePos, out float3 geomOut, out float3 tangent, out float3 aroundDir)
            {
                float3 p0, p1, outward, ringTangent, dummyOut, dummyRd;
                Helix(s, S, spinePos, outward, ringTangent);
                Helix(s, S + 0.6, p1, dummyOut, dummyRd);
                Helix(s, S - 0.6, p0, dummyOut, dummyRd);
                tangent = normalize(p1 - p0);
                float3 n1 = normalize(outward - tangent * dot(outward, tangent));
                float3 n2 = normalize(cross(tangent, n1));

                float circ = max(_VesselE1.w, 1000.0);
                float k1 = round(0.055 * circ / TWO_PI) * (TWO_PI / circ);
                float k2 = round(0.118 * circ / TWO_PI) * (TWO_PI / circ);
                float flowS = S - t * s.w * 0.58;

                float sway = 4.2;
                spinePos += n1 * (sway * sin(flowS * k1 * 0.7 + k * 2.3)) + n2 * (sway * cos(flowS * k1 * 0.7 - t * 0.6 + k * 1.1));

                float chambers = 0.16 * sin(flowS * k1 - t * 2.4 + k * 2.1) + 0.08 * sin(flowS * k2 + t * 3.1 + k * 3.7);
                float lobes = 0.08 * cos(ang * 3.0 + flowS * k1 * 0.85 - t * 2.8) + 0.05 * sin(ang * 2.0 - flowS * k2 * 0.5 + t * 2.2);
                float radius = CORE * 1.20 * clamp(1.0 + chambers + lobes, 0.76, 1.32);

                float ca = cos(ang), sa = sin(ang);
                geomOut = normalize(n1 * ca + n2 * sa);
                aroundDir = normalize(-n1 * sa + n2 * ca);
                return spinePos + geomOut * radius;
            }

            float3 StreamSurface(float4 s, float k, float S, float ang, float t,
                                 out float3 spinePos, out float3 geomOut, out float3 surfN,
                                 out float3 alongDir, out float3 aroundDir, out float4 uvPeriod, out float pulsePhase)
            {
                float3 pos = StreamWallEval(s, k, S, ang, t, spinePos, geomOut, alongDir, aroundDir);
                float3 d0, d1, d2, d3;
                float3 posS = StreamWallEval(s, k, S + 0.85, ang, t, d0, d1, d2, d3);
                float3 posA = StreamWallEval(s, k, S, ang + 0.08, t, d0, d1, d2, d3);
                surfN = normalize(cross(posS - pos, posA - pos));
                if (dot(surfN, geomOut) < 0.0) surfN = -surfN;

                float circ = max(_VesselE1.w, 1000.0);
                float flowS = S - t * s.w * 0.58;
                float kWrap = max(round(circ / 115.0), 1.0) * (TWO_PI / circ);
                uvPeriod = float4(flowS * kWrap, ang, 0.0, 0.0);
                pulsePhase = flowS * (max(round(circ / 95.0), 1.0) / circ);
                return pos;
            }

            // Sculptural 3D twisting whirlpool wormhole torus aligned to CurrentsMath.Vortex.
            float3 VortexWallEval(float3 centre, float3 n, float3 u, float3 w, float core, float scale, float v,
                                  float theta, float phi, float t,
                                  out float3 spinePos, out float3 geomOut, out float3 alongDir, out float3 aroundDir)
            {
                float3 dir = u * cos(theta) + w * sin(theta);
                float rMaj = core * 1.95 * (1.0 + 0.05 * sin(theta * 2.0 - t * 3.0 + v * 1.7) + 0.04 * cos(theta * 3.0 + t * 3.8 + v));
                float zMaj = scale * 4.5 * sin(theta * 2.0 - t * 2.4 + v * 1.3);
                spinePos = centre + dir * rMaj + n * zMaj;

                float sTheta = theta - t * 1.85;
                float eyePinch = 1.0 - 0.10 * max(0.0, -cos(phi));
                float lobes = 0.09 * sin(phi * 3.0 + sTheta * 2.0 - t * 3.2) + 0.06 * cos(phi * 2.0 - sTheta * 3.0 + t * 2.7);
                float rMin = core * 0.96 * eyePinch * clamp(1.0 + lobes, 0.78, 1.26);

                float cp = cos(phi), sp = sin(phi);
                geomOut = normalize(dir * cp + n * sp);
                alongDir = normalize(-u * sin(theta) + w * cos(theta));
                aroundDir = normalize(-dir * sp + n * cp);
                return spinePos + geomOut * rMin;
            }

            float3 VortexSurface(float3 centre, float3 n, float3 u, float3 w, float core, float scale, float v,
                                 float theta, float phi, float t,
                                 out float3 spinePos, out float3 geomOut, out float3 surfN,
                                 out float3 alongDir, out float3 aroundDir, out float4 uvPeriod, out float pulsePhase)
            {
                float3 pos = VortexWallEval(centre, n, u, w, core, scale, v, theta, phi, t, spinePos, geomOut, alongDir, aroundDir);
                float3 d0, d1, d2, d3;
                float3 posT = VortexWallEval(centre, n, u, w, core, scale, v, theta + 0.06, phi, t, d0, d1, d2, d3);
                float3 posP = VortexWallEval(centre, n, u, w, core, scale, v, theta, phi + 0.08, t, d0, d1, d2, d3);
                surfN = normalize(cross(posT - pos, posP - pos));
                if (dot(surfN, geomOut) < 0.0) surfN = -surfN;

                float sTheta = theta - t * 1.85;
                uvPeriod = float4(sTheta * 3.0, phi, 0.0, 0.0);
                pulsePhase = (sTheta / TWO_PI) * 3.0;
                return pos;
            }

            V2F vert(uint id : SV_VertexID)
            {
                V2F o = (V2F)0;
                o.positionCS = float4(0.0, 0.0, -2.0, 1.0);
                o.alongWS = float3(1, 0, 0); o.aroundWS = float3(0, 1, 0);
                o.geomFog = float4(0, 1, 0, 0); o.normalWS = float3(0, 1, 0);
                if (_CurCamera.w <= 0.01) return o;

                float t = _Time.y;

                // ============== PASS A: Z-buffered 3D warping metaball figures + 3D portal rings ==============
                if (_CurPass > 0.5)
                {
                    // A1) Stream 3D warping metaball figures
                    const uint streamBlobVerts = STREAMS * STREAM_BLOBS * BLOB_VERTS;
                    if (id < streamBlobVerts)
                    {
                        uint blobIdx = id / BLOB_VERTS;
                        uint vInBlob = id % BLOB_VERTS;
                        uint k = blobIdx / STREAM_BLOBS;
                        uint bLocal = blobIdx % STREAM_BLOBS;
                        float4 s = _CurStreams[k];

                        float seed = bLocal * 1.618 + k * 53.7 + 0.37;
                        float h1 = Hash(seed), h2 = Hash(seed + 1.3), h3 = Hash(seed + 2.9), h4 = Hash(seed + 4.1), h5 = Hash(seed + 5.7);
                        float start = _CurCamera.x - WINDOW * 0.5;
                        float S = start + frac((h1 * WINDOW + t * s.w * lerp(0.75, 1.18, h4) - start) / WINDOW) * WINDOW;

                        float ro = CORE * lerp(0.24, 0.94, sqrt(h2)) + 3.5 * sin(t * 2.1 + seed * 9.0);
                        float ao = h5 * TWO_PI + t * lerp(-0.75, 0.75, h1);
                        float3 sp, outS, rdS, spA, d0, d1;
                        Helix(s, S, sp, outS, rdS);
                        Helix(s, S + 2.0, spA, d0, d1);
                        float3 tang = normalize(spA - sp);
                        float3 centreWS = sp + (outS * cos(ao) + rdS * sin(ao)) * ro;

                        float3 camSpine, dc0, dc1;
                        Helix(s, _CurCamera.x, camSpine, dc0, dc1);
                        float inside = 1.0 - smoothstep(CORE * 0.96, CORE * 1.44, distance(_WorldSpaceCameraPos, camSpine));

                        float camDist = distance(_WorldSpaceCameraPos, centreWS);
                        float scaleFade = (1.0 - smoothstep(WINDOW * 0.34, WINDOW * 0.48, abs(S - _CurCamera.x)))
                                        * smoothstep(4.5, 11.5, camDist)
                                        * (1.0 - smoothstep(FAR * 0.48, FAR * 0.85, camDist))
                                        * _CurCamera.w;
                        float baseRadius = lerp(1.5, 5.2, pow(max(h3, 0.0), 1.4));
                        float stretch = lerp(1.05, 1.55, h4);
                        return BuildBlobVertex(centreWS, tang, baseRadius, stretch, seed, inside, scaleFade,
                                               vInBlob / 3, vInBlob % 3, t);
                    }
                    id -= streamBlobVerts;

                    // A2) Whirlpool 3D warping metaball figures
                    const uint vortexBlobVerts = VORTICES * VORTEX_BLOBS * BLOB_VERTS;
                    if (id < vortexBlobVerts)
                    {
                        uint blobIdx = id / BLOB_VERTS;
                        uint vInBlob = id % BLOB_VERTS;
                        uint vIdx = blobIdx / VORTEX_BLOBS;
                        float4 vat = _CurVortexAt[vIdx], vdir = _CurVortexDir[vIdx];
                        if (vat.w <= 0.0) return o;
                        uint bLocal = blobIdx % VORTEX_BLOBS;
                        float seed = vIdx * 127.3 + bLocal * 1.618 + 0.5;
                        float h1 = Hash(seed), h2 = Hash(seed + 1.7), h3 = Hash(seed + 2.9), h4 = Hash(seed + 4.3), h5 = Hash(seed + 6.1);

                        float3 vn = normalize(vdir.xyz);
                        float3 vu, vw;
                        Orthonormal(vn, vu, vw);
                        float vcore = vat.w, vreach = vdir.w, vscale = vreach / 160.0;

                        float3 centreWS, tang;
                        float lifeFade = 1.0;
                        if (h1 < 0.65)
                        {
                            float ang = h5 * TWO_PI + t * lerp(1.4, 2.5, h4);
                            float pol = h3 * TWO_PI + t * lerp(0.9, 1.8, h2);
                            float polR = vcore * (0.18 + 0.62 * sqrt(h2)) + 2.0 * sin(t * 2.8 + seed * 7.0);
                            float ringR = vcore * 1.95 + polR * cos(pol);
                            float ringH = polR * sin(pol) + vscale * 4.5 * sin(ang * 2.0 - t * 2.4 + vIdx * 1.3);
                            centreWS = vat.xyz + (vu * cos(ang) + vw * sin(ang)) * ringR + vn * ringH;
                            tang = normalize(-vu * sin(ang) + vw * cos(ang));
                        }
                        else
                        {
                            float life = LIFE * lerp(0.65, 1.35, h2);
                            float phase = frac(t / life + h4);
                            float r = lerp(vreach * lerp(0.56, 0.92, h3), vcore * 1.55, pow(max(phase, 0.0), 0.85));
                            float ang = h5 * TWO_PI + t * 0.80 + 1.85 * log(vreach / max(r, 1.0));
                            float hOff = (h3 - 0.5) * 16.0 * (1.0 - phase * 0.65) * vscale + 3.2 * sin(t * 2.7 + seed * 11.0);
                            centreWS = vat.xyz + (vu * cos(ang) + vw * sin(ang)) * r + vn * hOff;
                            tang = normalize(-vu * sin(ang) + vw * cos(ang));
                            lifeFade = smoothstep(0.0, 0.12, phase) * (1.0 - smoothstep(0.84, 1.0, phase));
                        }

                        float3 dCamV = _WorldSpaceCameraPos - vat.xyz;
                        float hCamV = dot(dCamV, vn);
                        float rCamV = length(dCamV - vn * hCamV);
                        float torusDistV = sqrt((rCamV - vcore * 1.95) * (rCamV - vcore * 1.95) + hCamV * hCamV);
                        float insideV = 1.0 - smoothstep(vcore * 0.92, vcore * 1.42, torusDistV);

                        float camDist = distance(_WorldSpaceCameraPos, centreWS);
                        float scaleFade = lifeFade
                                        * smoothstep(4.5, 11.5, camDist)
                                        * (1.0 - smoothstep(FAR * 0.48, FAR * 0.85, camDist))
                                        * _CurCamera.w;
                        float baseRadius = lerp(1.6, 5.6, pow(max(h3, 0.0), 1.4)) * vscale;
                        return BuildBlobVertex(centreWS, tang, baseRadius, lerp(1.05, 1.50, h4), seed, insideV, scaleFade,
                                               vInBlob / 3, vInBlob % 3, t);
                    }
                    id -= vortexBlobVerts;

                    // A3) Stream 3D warping wormhole portal rings
                    uint quad = id / 6;
                    uint2 q = Quad[id % 6];
                    const uint streamRingQuads = STREAMS * STREAM_RINGS * S_RING_QUADS;
                    if (quad < streamRingQuads)
                    {
                        uint k = quad / (STREAM_RINGS * S_RING_QUADS);
                        uint rem = quad % (STREAM_RINGS * S_RING_QUADS);
                        uint rIdx = rem / S_RING_QUADS;
                        uint localQ = rem % S_RING_QUADS;
                        uint maj = localQ / S_RING_MIN;
                        uint mn = localQ % S_RING_MIN;

                        float4 s = _CurStreams[k];
                        float seed = rIdx * 2.31 + k * 41.7;
                        float start = _CurCamera.x - WINDOW * 0.5;
                        float spacing = WINDOW / (float)STREAM_RINGS;
                        float S = start + frac((rIdx * spacing + t * s.w * 0.50 - start) / WINDOW) * WINDOW;

                        float3 sp, spA, d0, d1, d2, d3;
                        Helix(s, S, sp, d0, d1);
                        Helix(s, S + 2.0, spA, d2, d3);
                        float3 tang = normalize(spA - sp);

                        float3 camSpine, dc0, dc1;
                        Helix(s, _CurCamera.x, camSpine, dc0, dc1);
                        float inside = 1.0 - smoothstep(CORE * 0.96, CORE * 1.44, distance(_WorldSpaceCameraPos, camSpine));

                        float camDist = distance(_WorldSpaceCameraPos, sp);
                        float scaleFade = (1.0 - smoothstep(WINDOW * 0.34, WINDOW * 0.48, abs(S - _CurCamera.x)))
                                        * smoothstep(5.0, 14.0, camDist)
                                        * (1.0 - smoothstep(FAR * 0.48, FAR * 0.85, camDist))
                                        * _CurCamera.w;

                        float ang = (float)(maj + q.x) / (float)S_RING_MAJ * TWO_PI;
                        float psi = (float)(mn + q.y) / (float)S_RING_MIN * TWO_PI;
                        float rMaj = CORE * lerp(0.84, 1.04, Hash(seed + 1.1));
                        return BuildRingVertex(sp, tang, rMaj, 1.45, ang, psi, seed, inside, scaleFade, t);
                    }
                    quad -= streamRingQuads;

                    // A4) Whirlpool 3D warping wormhole portal rings
                    const uint vortexRingQuads = VORTICES * VORTEX_RINGS * V_RING_QUADS;
                    if (quad < vortexRingQuads)
                    {
                        uint vIdx = quad / (VORTEX_RINGS * V_RING_QUADS);
                        float4 vat = _CurVortexAt[vIdx], vdir = _CurVortexDir[vIdx];
                        if (vat.w <= 0.0) return o;
                        uint rem = quad % (VORTEX_RINGS * V_RING_QUADS);
                        uint rIdx = rem / V_RING_QUADS;
                        uint localQ = rem % V_RING_QUADS;
                        uint maj = localQ / V_RING_MIN;
                        uint mn = localQ % V_RING_MIN;

                        float3 vn = normalize(vdir.xyz);
                        float3 vu, vw;
                        Orthonormal(vn, vu, vw);
                        float vcore = vat.w, vreach = vdir.w, vscale = vreach / 160.0;

                        float theta = ((float)rIdx / (float)VORTEX_RINGS) * TWO_PI + t * 1.15;
                        float rMajTorus = vcore * 1.95 * (1.0 + 0.05 * sin(theta * 2.0 - t * 3.0 + vIdx * 1.7));
                        float zTorus = vscale * 4.5 * sin(theta * 2.0 - t * 2.4 + vIdx * 1.3);
                        float3 gatePos = vat.xyz + (vu * cos(theta) + vw * sin(theta)) * rMajTorus + vn * zTorus;
                        float3 tang = normalize(-vu * sin(theta) + vw * cos(theta));

                        float3 dCamV = _WorldSpaceCameraPos - vat.xyz;
                        float hCamV = dot(dCamV, vn);
                        float rCamV = length(dCamV - vn * hCamV);
                        float torusDistV = sqrt((rCamV - vcore * 1.95) * (rCamV - vcore * 1.95) + hCamV * hCamV);
                        float insideV = 1.0 - smoothstep(vcore * 0.92, vcore * 1.42, torusDistV);

                        float camDist = distance(_WorldSpaceCameraPos, gatePos);
                        float scaleFade = smoothstep(5.0, 14.0, camDist)
                                        * (1.0 - smoothstep(FAR * 0.48, FAR * 0.85, camDist))
                                        * _CurCamera.w;

                        float ang = (float)(maj + q.x) / (float)V_RING_MAJ * TWO_PI;
                        float psi = (float)(mn + q.y) / (float)V_RING_MIN * TWO_PI;
                        float seed = vIdx * 79.1 + rIdx * 3.17;
                        return BuildRingVertex(gatePos, tang, vcore * 0.78, 1.32 * vscale, ang, psi, seed, insideV, scaleFade, t);
                    }
                    return o;
                }

                // ============== PASS B: Sculptural tunnel walls + wall breach suction streaks ==============
                uint quad = id / 6;
                uint2 q = Quad[id % 6];

                // B1) Stream sculptural wormhole tubes
                const uint totalStreamTube = STREAMS * S_TUBE_QUADS;
                if (quad < totalStreamTube)
                {
                    uint k = quad / S_TUBE_QUADS;
                    uint localQ = quad % S_TUBE_QUADS;
                    uint ring = localQ / S_SIDES;
                    uint side = localQ % S_SIDES;
                    float4 s = _CurStreams[k];

                    float S = StreamRingS(ring + q.x);
                    float ang = (float)(side + q.y) / (float)S_SIDES * TWO_PI;

                    float3 spinePos, geomOut, surfN, alongDir, aroundDir;
                    float4 uvPeriod;
                    float pulsePhase;
                    float3 pos = StreamSurface(s, (float)k, S, ang, t, spinePos, geomOut, surfN, alongDir, aroundDir, uvPeriod, pulsePhase);

                    float3 camSpine, d0, d1;
                    Helix(s, _CurCamera.x, camSpine, d0, d1);
                    float inside = 1.0 - smoothstep(CORE * 0.96, CORE * 1.44, distance(_WorldSpaceCameraPos, camSpine));

                    float dist = distance(_WorldSpaceCameraPos, pos);
                    float edgeFade = (1.0 - smoothstep(WINDOW * 0.34, WINDOW * 0.5, abs(S - _CurCamera.x)))
                                   * (1.0 - smoothstep(FAR * 0.55, FAR, dist))
                                   * smoothstep(1.2, 6.0, dist);

                    o.positionWS = pos;
                    o.positionCS = TransformWorldToHClip(pos);
                    o.alongWS = alongDir;
                    o.aroundWS = aroundDir;
                    o.geomFog = float4(geomOut, ComputeFogFactor(o.positionCS.z));
                    o.normalWS = surfN;
                    o.uvPeriod = uvPeriod;
                    o.info = float4(pulsePhase, inside, edgeFade * _CurCamera.w, 1.0);
                    return o;
                }
                quad -= totalStreamTube;

                // B2) Whirlpool sculptural wormhole torus
                const uint totalVortexTube = VORTICES * V_TUBE_QUADS;
                if (quad < totalVortexTube)
                {
                    uint v = quad / V_TUBE_QUADS;
                    float4 at = _CurVortexAt[v], dir = _CurVortexDir[v];
                    if (at.w <= 0.0) return o;
                    uint localQ = quad % V_TUBE_QUADS;
                    uint ring = localQ / V_SIDES;
                    uint side = localQ % V_SIDES;

                    float3 n = normalize(dir.xyz);
                    float3 u, w;
                    Orthonormal(n, u, w);
                    float core = at.w, reach = dir.w, scale = reach / 160.0;

                    float theta = (float)(ring + q.x) / (float)V_RINGS * TWO_PI;
                    float phi = (float)(side + q.y) / (float)V_SIDES * TWO_PI;

                    float3 spinePos, geomOut, surfN, alongDir, aroundDir;
                    float4 uvPeriod;
                    float pulsePhase;
                    float3 pos = VortexSurface(at.xyz, n, u, w, core, scale, (float)v, theta, phi, t,
                                               spinePos, geomOut, surfN, alongDir, aroundDir, uvPeriod, pulsePhase);

                    float3 dCam = _WorldSpaceCameraPos - at.xyz;
                    float hCam = dot(dCam, n);
                    float rCam = length(dCam - n * hCam);
                    float torusDist = sqrt((rCam - core * 1.95) * (rCam - core * 1.95) + hCam * hCam);
                    float inside = 1.0 - smoothstep(core * 0.92, core * 1.42, torusDist);

                    float dist = distance(_WorldSpaceCameraPos, pos);
                    float edgeFade = (1.0 - smoothstep(FAR * 0.55, FAR, dist)) * smoothstep(1.2, 6.0, dist);

                    o.positionWS = pos;
                    o.positionCS = TransformWorldToHClip(pos);
                    o.alongWS = alongDir;
                    o.aroundWS = aroundDir;
                    o.geomFog = float4(geomOut, ComputeFogFactor(o.positionCS.z));
                    o.normalWS = surfN;
                    o.uvPeriod = uvPeriod;
                    o.info = float4(pulsePhase, inside, edgeFade * _CurCamera.w, 1.0);
                    return o;
                }
                quad -= totalVortexTube;

                // B3) Vessel-wall breach inward suction funnel streaks pulling lumen plasma into the dark abyss
                const uint perBreach = B_STREAKS * B_SEG;
                uint bIdx = quad / perBreach;
                if (bIdx >= BREACHES) return o;
                float4 bPos = _CurBreachPos[bIdx], bDir = _CurBreachDir[bIdx];
                float openR = bPos.w, suction = bDir.w;
                if (openR <= 2.0 || suction <= 0.01) return o;
                uint stIdx = (quad % perBreach) / B_SEG, seg = quad % B_SEG;
                float bseed = bIdx * 317.3 + stIdx * 2.718;
                float bh1 = Hash(bseed), bh2 = Hash(bseed + 1.3), bh3 = Hash(bseed + 2.9), bh4 = Hash(bseed + 4.1), bh5 = Hash(bseed + 5.7);
                float3 bn = normalize(bDir.xyz);
                float3 bu, bw;
                Orthonormal(bn, bu, bw);

                float bLife = lerp(0.85, 1.55, bh1);
                float bPhase = frac(t / bLife + bh2);
                float segU = (seg + q.x) / (float)B_SEG;
                float pHead = bPhase, pTail = max(0.0, bPhase - lerp(0.18, 0.36, bh3));
                float p1 = lerp(pTail, pHead, segU);
                float p2 = min(1.0, p1 + 0.035);

                float ang0 = bh5 * TWO_PI, spinDir = bh1 > 0.5 ? 1.0 : -1.0;
                float ang1 = ang0 + spinDir * (1.35 * (1.0 - p1) + t * 0.35);
                float ang2 = ang0 + spinDir * (1.35 * (1.0 - p2) + t * 0.35);
                float rStart = openR * lerp(1.5, 3.2, bh3), rMouth = openR * lerp(0.12, 0.85, bh4);
                float r1 = lerp(rStart, rMouth, pow(max(p1, 0.0), 0.68)) * (1.0 - 0.55 * smoothstep(0.65, 1.0, p1));
                float r2 = lerp(rStart, rMouth, pow(max(p2, 0.0), 0.68)) * (1.0 - 0.55 * smoothstep(0.65, 1.0, p2));
                float hStart = openR * lerp(1.8, 3.8, bh4), hDeep = -max(26.0, openR * 0.65);
                float h1 = lerp(hStart, hDeep, p1 * p1);
                float h2 = lerp(hStart, hDeep, p2 * p2);
                float3 bp1 = bPos.xyz + (bu * cos(ang1) + bw * sin(ang1)) * r1 + bn * h1;
                float3 bp2 = bPos.xyz + (bu * cos(ang2) + bw * sin(ang2)) * r2 + bn * h2;

                float3 viewB = normalize(_WorldSpaceCameraPos - bp1);
                float3 sideB = normalize(cross(bp2 - bp1 + 1e-5, viewB) + 1e-6);
                float fadeB = smoothstep(0.0, 0.14, bPhase) * (1.0 - smoothstep(0.76, 1.0, bPhase)) * (1.0 - smoothstep(0.58, 0.96, p1));
                float distB = distance(_WorldSpaceCameraPos, bp1);
                float widthB = max(lerp(0.20, 0.52, bh3) * (0.75 + openR * 0.008) * suction * lerp(1.0, 0.5, p1), distB * 0.00075);
                float acrossB = q.y * 2.0 - 1.0;

                o.positionWS = bp1 + sideB * (acrossB * widthB);
                o.positionCS = TransformWorldToHClip(o.positionWS);
                o.uvPeriod = float4(segU, acrossB, 0.0, 0.0);
                o.info = float4(bh2, 0.0, fadeB * suction * 0.85 * _CurCamera.w * (1.0 - smoothstep(FAR * 0.55, FAR, distB)), 0.0);
                o.alongWS = sideB;
                o.aroundWS = viewB;
                o.geomFog = float4(viewB, ComputeFogFactor(o.positionCS.z));
                o.normalWS = viewB;
                return o;
            }

            // Painterly cel-shaded 3D metaball figure / 3D portal ring fragment (opaque Z-buffered mesh).
            half4 Solid3DFrag(V2F i, float px3)
            {
                float seed = i.info.x;
                float inside = i.info.y;
                float fade = i.info.z;
                bool isRing = i.info.w < -2.5;
                if (fade <= 0.005) discard;

                float3 N = normalize(i.normalWS);
                float3 V = normalize(_WorldSpaceCameraPos - i.positionWS);
                float3 camRight = UNITY_MATRIX_V[0].xyz, camUp = UNITY_MATRIX_V[1].xyz;
                float3 L = normalize(-camRight * 0.50 + camUp * 0.66 + V * 0.56);
                float3 H = normalize(L + V);

                // Domain-warped 3D liquid cel marbling in object-local coordinates (same idiom as LiquidShade).
                float3 pLoc = i.uvPeriod.xyz * (isRing ? 2.4 : 1.6);
                float tM = _Time.y * 0.45;
                float3 warp = float3(
                    Noise3(pLoc + float3(0.0, tM, seed * 3.1)),
                    Noise3(pLoc + float3(4.2, -tM * 0.8, seed * 7.3)),
                    Noise3(pLoc + float3(1.9, 6.3, tM * 0.6))) - 0.5;
                float m = Noise3(pLoc + warp * 1.45 + float3(tM * 0.35, -tM * 0.25, 0.0));
                float detailFade = 1.0 - smoothstep(0.10, 0.32, px3 * 1.6);
                float aa = clamp(px3 * 1.4, 0.04, 0.25);
                float marbleHi = lerp(0.5, smoothstep(0.5 - aa, 0.5 + aa, m), detailFade);
                float seam = (1.0 - smoothstep(0.0, max(0.05, px3 * 1.2), abs(m - 0.5))) * detailFade;

                float3 baseCol = i.alongWS;
                float3 albedo = baseCol * lerp(0.76, 1.14, marbleHi);
                float3 seamCol = lerp(baseCol, float3(1.0, 0.97, 0.95), 0.72);
                albedo = lerp(albedo, seamCol, seam * 0.72);

                float nl = dot(N, L);
                float b1 = smoothstep(-0.14, -0.06, nl);
                float b2 = smoothstep(0.40, 0.48, nl);
                half3 shadowCol = HueRotate((half3)albedo * lerp(half3(0.40, 0.24, 0.34), half3(0.32, 0.22, 0.54), inside), -9.0);
                half3 litCol = HueRotate((half3)albedo * 1.18, 7.0);
                float3 colour = lerp((float3)shadowCol, albedo, b1);
                colour = lerp(colour, (float3)litCol, b2);

                // Cel fresnel inner glow + wet crescent specular + crisp cel contour outline.
                float fresnel = 1.0 - saturate(dot(N, V));
                float glowRim = smoothstep(0.46, 0.66, fresnel);
                float outline = smoothstep(0.72, 0.82, fresnel);
                colour = lerp(colour, lerp(float3(1.0, 0.86, 0.78), float3(0.54, 0.98, 1.0), inside), glowRim * 0.52);

                float nh = dot(N, H);
                float spec = smoothstep(0.945, 0.962, nh);
                colour = lerp(colour, float3(1.0, 0.99, 0.96), spec * 0.88);
                colour = lerp(colour, lerp(float3(0.34, 0.06, 0.18), float3(0.12, 0.05, 0.30), inside), outline * 0.88);

                float dist = distance(_WorldSpaceCameraPos, i.positionWS);
                float3 normalLit = MixFog(MixAtmosphere(colour, i.positionWS), i.geomFog.w);
                float3 wormLit = lerp(colour, float3(0.08, 0.03, 0.20), smoothstep(160.0, 950.0, dist) * 0.86);
                float3 outRGB = lerp(normalLit, wormLit, inside * (1.0 - smoothstep(700.0, 1450.0, dist) * 0.5));
                return half4(outRGB, 1.0);
            }

            // Wall breach suction streak silhouette (t: 0 tail .. 1 head).
            float Profile(float t)
            {
                float body = pow(saturate(t / 0.82), 0.65);
                float head = t > 0.82 ? sqrt(saturate(1.0 - pow((t - 0.82) / 0.18, 2.0))) : 1.0;
                return body * head;
            }

            half4 Particle(V2F i, float px, float head, float tail)
            {
                float seed = i.info.x;
                float w = Profile(i.uvPeriod.x) * (1.0 + 0.12 * sin(i.uvPeriod.x * 11.0 + seed * 40.0));
                float aDist = abs(i.uvPeriod.y);
                float aa = max(px * 0.85, 1e-3);
                float mask = 1.0 - smoothstep(w - aa, w + aa, aDist);
                float x = aDist / max(w, 1e-4);
                float3 cream = float3(1.0, 0.94, 0.86);
                float3 peach = float3(1.0, 0.70, 0.58);
                float3 rose = float3(0.62, 0.20, 0.28);
                float3 colour = x < 0.4 && i.uvPeriod.x > 0.4 ? cream : x < 0.78 ? peach : rose;
                float glint = step(abs(i.uvPeriod.x - 0.86), 0.05) * step(x, 0.3) * step(0.45, seed);
                colour = lerp(colour, float3(1.0, 1.0, 0.98), glint);
                float alpha = i.info.z * mask * (i.uvPeriod.x > 0.35 ? head : tail) * (x > 0.78 ? 1.25 : 1.0);
                clip(alpha - 0.01);
                return half4(MixFog(MixAtmosphere(colour, i.positionWS), i.geomFog.w), saturate(alpha));
            }

            // Sculptural 3D wormhole membrane + real view-parallax cosmic cel dimension inside.
            half4 TubeFrag(V2F i, float px)
            {
                float pulseCoord = i.info.x;
                float inside = i.info.y;
                float edgeFade = i.info.z;
                if (edgeFade <= 0.005) discard;

                float3 V = normalize(_WorldSpaceCameraPos - i.positionWS);
                float3 geomOut = normalize(i.geomFog.xyz);
                bool outerFace = dot(geomOut, V) >= 0.0;
                float3 surfN = normalize(i.normalWS);
                float3 N = outerFace ? surfN : -surfN;

                float3 alW = normalize(i.alongWS);
                float3 arW = normalize(i.aroundWS);
                float ndvSurf = saturate(dot(N, V));
                float fresnel = 1.0 - ndvSurf;
                float shellFresnel = 1.0 - saturate(abs(dot(geomOut, V)));

                float u = i.uvPeriod.x, v = i.uvPeriod.y;
                float fluidDetail = 1.0 - smoothstep(0.18, 0.55, px);
                float tF = _Time.y * 0.35;

                // Seamless 3D periodic domain-warped membrane fluid.
                float3 pSurf = float3(cos(u) * 1.5, sin(u) * 1.5, sin(v) * 1.35)
                             + float3(cos(v) * 1.35, cos(u + v) * 0.65, sin(u - v) * 0.65);
                float3 warp1 = float3(
                    Noise3(pSurf * 1.2 + float3(0.0, tF, 1.3)),
                    Noise3(pSurf * 1.2 + float3(4.1, -tF * 0.8, 2.7)),
                    Noise3(pSurf * 1.2 + float3(2.3, 5.7, tF * 0.6))) - 0.5;
                float f1 = Noise3(pSurf * 2.1 + warp1 * 1.8 + float3(tF * 0.4, -tF * 0.3, 0.0));
                float fluidBand = lerp(0.5, smoothstep(0.48, 0.55, f1), fluidDetail);
                float fluidSeam = (1.0 - smoothstep(0.0, 0.038, abs(f1 - 0.52))) * fluidDetail;

                // Deep ray-parallax layer shifted behind the tunnel membrane by view angle.
                float ndvGeom = max(abs(dot(geomOut, V)), 0.25);
                float2 pShift = float2(dot(V, alW), dot(V, arW)) * min(1.0 / ndvGeom, 2.2) * float2(0.55, 0.48);
                float uD = u * 0.5 + pShift.x, vD = v + pShift.y;
                float3 pDeep = float3(cos(uD) * 1.4, sin(uD) * 1.4, sin(vD) * 1.2)
                             + float3(cos(vD) * 1.2, cos(uD - vD) * 0.6, sin(uD + vD) * 0.6);
                float3 warpD = float3(
                    Noise3(pDeep * 1.1 + float3(tF * 0.5, 2.1, -tF * 0.4)),
                    Noise3(pDeep * 1.1 + float3(6.2, -tF * 0.6, 3.4)),
                    Noise3(pDeep * 1.1 + float3(1.5, 4.9, tF * 0.5))) - 0.5;
                float fDeep = Noise3(pDeep * 1.65 + warpD * 2.1);
                float deepBand = lerp(0.5, smoothstep(0.45, 0.55, fDeep), fluidDetail);
                float deepRift = (1.0 - smoothstep(0.0, 0.045, abs(fDeep - 0.50))) * fluidDetail;

                // Travelling elastic chamber shockwave pulse.
                float pWave = exp(-pow((frac(pulseCoord - _Time.y * 0.75) - 0.5) / 0.12, 2.0));

                float3 camRight = UNITY_MATRIX_V[0].xyz, camUp = UNITY_MATRIX_V[1].xyz;
                float3 L = normalize(-camRight * 0.46 + camUp * 0.64 + V * 0.61);
                float celLit = smoothstep(0.28, 0.38, dot(N, L)) * 0.5 + smoothstep(0.62, 0.72, dot(N, L)) * 0.5;
                float spec = smoothstep(0.945, 0.968, dot(N, normalize(L + V)));

                // Outside current membrane: sheer cel coral-plum skin framing the 3D warping figures inside.
                float3 darkRim = float3(0.36, 0.07, 0.19);
                float outlineBand = smoothstep(0.68, 0.77, shellFresnel) * (1.0 - smoothstep(0.15, 0.65, inside));
                float3 extCol = lerp(float3(0.52, 0.16, 0.30), float3(1.0, 0.68, 0.58), fluidBand * 0.65 + celLit * 0.35);
                extCol = lerp(extCol, float3(0.48, 0.94, 1.0), fluidSeam * 0.65 + pWave * 0.25);
                extCol = lerp(extCol, float3(1.0, 0.92, 0.86), fresnel * 0.35 + spec * 0.55);
                extCol = lerp(extCol, darkRim, outlineBand * 0.88);
                float extAlpha = outerFace
                    ? lerp(0.07, 0.56, saturate(fresnel * 0.38 + fluidSeam * 0.32 + outlineBand * 0.92 + pWave * 0.15 + spec * 0.25))
                    : lerp(0.04, 0.18, saturate(fresnel * 0.28 + fluidSeam * 0.20 + pWave * 0.10));

                // Inside wormhole pocket: deep cosmic parallax nebula + undulating cel plasma membrane.
                float3 deepCol = lerp(float3(0.04, 0.02, 0.15), float3(0.26, 0.07, 0.54), deepBand);
                deepCol = lerp(deepCol, float3(0.18, 0.88, 1.0), deepRift * 0.85);
                float3 surfCol = lerp(float3(0.52, 0.20, 0.88), float3(0.96, 0.34, 0.72), fluidBand);
                surfCol = lerp(surfCol, float3(0.28, 0.96, 1.0), saturate(fluidSeam * 0.85 + pWave * 0.45));
                float3 pocketCol = lerp(deepCol, surfCol, saturate(0.22 + celLit * 0.35 + fluidSeam * 0.55 + fresnel * 0.38 + pWave * 0.30));
                pocketCol = lerp(pocketCol, float3(0.84, 0.99, 1.0), spec * 0.55 + pWave * fluidSeam * 0.35);
                float intAlpha = saturate(lerp(0.66, 0.88, saturate(fresnel * 0.45 + fluidSeam * 0.42 + deepRift * 0.25 + pWave * 0.22)));

                float innerFade = outerFace ? (1.0 - inside * 0.92) : 1.0;
                float pocketMix = outerFace ? 0.0 : inside;
                float3 colour = lerp(extCol, pocketCol, pocketMix);
                float alpha = lerp(extAlpha, intAlpha, pocketMix) * innerFade * edgeFade;
                clip(alpha - 0.01);

                float dist = distance(_WorldSpaceCameraPos, i.positionWS);
                float3 wormFog = float3(0.08, 0.03, 0.19);
                float3 normalLit = MixFog(MixAtmosphere(colour, i.positionWS), i.geomFog.w);
                float3 wormLit = lerp(colour, wormFog, smoothstep(150.0, 950.0, dist) * 0.88);
                float3 finalCol = lerp(normalLit, wormLit, pocketMix * (1.0 - smoothstep(700.0, 1450.0, dist) * 0.5));
                return half4(finalCol, saturate(alpha));
            }

            half4 frag(V2F i) : SV_Target
            {
                float2 dUv = abs(ddx(i.uvPeriod.xy)) + abs(ddy(i.uvPeriod.xy));
                float px = max(length(dUv), 1e-4);
                float3 dUv3 = abs(ddx(i.uvPeriod.xyz)) + abs(ddy(i.uvPeriod.xyz));
                float px3 = max(length(dUv3), 1e-4);
                if (i.info.w < -1.5) return Solid3DFrag(i, max(px, px3));
                if (i.info.w > 0.5) return TubeFrag(i, px);
                return Particle(i, px, 1.0, 0.52);
            }
            ENDHLSL
        }
    }
}
