// Unity ShaderLab - Universal Render Pipeline
// Shares TriplanarCore.cginc with Custom/SeamlessTriplanarUnlit.
// Tessellated: works on low-poly meshes (Unity's sphere is ~768 tris).
Shader "Custom/BloodCellTriplanar"
{
    Properties
    {
        [Header(Color)]
        _Color ("Surface Color (ridges)", Color) = (0.80, 0.14, 0.13, 1)
        _DeepColor ("Deep Color (valleys)", Color) = (0.40, 0.04, 0.06, 1)
        _MainTex ("Detail Texture (optional)", 2D) = "white" {}
        _DetailStrength ("Detail Strength", Range(0,1)) = 0.0

        [Header(Surface Relief)]
        _NoiseScale ("Lump Scale", Float) = 3.0
        _BumpStrength ("Bump Strength", Range(0,2)) = 0.35
        _Detail ("Fine Detail", Range(0,1)) = 0.55
        _Lacunarity ("Lacunarity", Range(1.5,4)) = 2.1
        _Gain ("Gain", Range(0.2,0.8)) = 0.5
        _Displace ("Vertex Displacement (world units)", Range(0,0.5)) = 0.05

        [Header(Tessellation)]
        _TessDensity ("Tessellation Density", Range(1,128)) = 24
        _TessMax ("Max Subdivision", Range(1,64)) = 24
        _PhongStrength ("Phong Smoothing", Range(0,1)) = 0.6

        [Header(Distance_Stability)]
        _DetailFadeStart ("Fine Detail Fade Start", Float) = 12
        _DetailFadeEnd ("Fine Detail Fade End", Float) = 40
        _DistantDetail ("Distant Fine Detail", Range(0,1)) = 0.0
        _DistantBumpMultiplier ("Distant Bump Multiplier", Range(0,1)) = 0.18
        _DistantDisplacementMultiplier ("Distant Displacement Multiplier", Range(0,1)) = 0.30
        _DistantTextureDetailMultiplier ("Distant Texture Detail Multiplier", Range(0,1)) = 0.15
        _FarTone ("Far Tone (colour the lumps fade to; 0 = off)", Range(0,1)) = 0

        [Header(Rendering_Stability)]
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull Mode", Float) = 2

        [Header(Wetness)]
        _Glossiness ("Smoothness", Range(0,1)) = 0.70
        _GlossVariation ("Smoothness Variation", Range(0,0.5)) = 0.12
        _SpecTint ("Specular Tint (also tints reflections)", Color) = (0.17, 0.09, 0.09, 1)
        _OcclusionStrength ("Cavity Shading", Range(0,1)) = 0.45

        [Header(Subsurface)]
        _SubsurfaceColor ("Subsurface Color", Color) = (1.0, 0.22, 0.13, 1)
        _SubsurfaceStrength ("Subsurface Strength", Range(0,3)) = 0.9
        _RimPower ("Rim Falloff", Range(0.5,8)) = 2.6
        _ThinGlow ("Thin-Area Glow", Range(0,1)) = 0.6

        [Header(Cel Shading)]
        [KeywordEnum(Smooth, Cel)] _Shading ("Shading Mode", Float) = 0
        _LightBands ("Light Bands", Range(2,8)) = 3
        [Toggle] _ViewLight ("View Light (lit from the camera's upper left: small round things never flip light / dark)", Float) = 0
        _BandSoftness ("Band Edge Softness", Range(0,0.25)) = 0.03
        _ColorSteps ("Surface Color Steps (1 = off)", Range(1,8)) = 1
        _RimSteps ("Rim Steps", Range(1,4)) = 2
        _SpecThreshold ("Specular Cutoff", Range(0,1)) = 0.55

        [Header(Impact Ripple)]
        _RippleAmplitude ("Ripple Amplitude", Float) = 0.12
        _RippleWavelength ("Ripple Wavelength", Float) = 0.7
        _RippleSpeed ("Ripple Speed", Float) = 2.5
        _RippleInitialRadius ("Initial Impact Radius", Float) = 0.12
        _RippleWidth ("Ripple Width", Float) = 0.9
        _RippleDecay ("Ripple Decay", Float) = 1.5
        [Enum(Off, 0, Per Vertex, 1, Rigid, 2)] _FollowRipples ("Ride Nearby Cell Ripples (Rigid: a compact body, as one piece)", Float) = 0

        [Header(Animation)]
        _PulseAmount ("Fluctuation Amount", Range(0,1)) = 0.0
        _PulseSpeed ("Fluctuation Speed", Range(0,6)) = 1.2
        _PulseVariation ("Fluctuation Variation", Range(0,2)) = 1.0

        [Header(Mapping)]
        _BlendSharpness ("Triplanar Blend Sharpness", Range(1,32)) = 6.0
        [KeywordEnum(Object, World)] _Space ("Mapping Space", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "RenderType"="Opaque"
            "RenderPipeline"="UniversalPipeline"
            "Queue"="Geometry"
        }
        LOD 300

        HLSLINCLUDE
        #define STREAM_FADE_OBJECTS 1 // dissolve at the streaming edge (streamed cells only)
        #define CELL_BURST 1          // swells, blisters and tears open when killed (CellBurst.cs)
        #include "BloodCellCore.hlsl"
        #include "../Creatures/DriftSmear.hlsl" // the drift's smear on the player's body (EvaluateCell)

        // ---------------------------------------------------------------
        // Tessellation (shared by every pass)
        // ---------------------------------------------------------------

        // displaceOS: one direction per position, baked by Surface into UV3, so displacement
        // doesn't tear the mesh open where a position has several normals (a cube's edges).
        // Zero when the mesh has none: then the normal is used. w: the longest mesh edge at that
        // position (object units; 0 unbaked), for the relief's under-tessellation fade (ReliefAt);
        // negative on a hard edge (copies with different normals: no Phong there, PhongCorner).
        struct TessAttributes
        {
            float4 positionOS : POSITION;
            float3 normalOS   : NORMAL;
            float4 displaceOS : TEXCOORD3;
        };

        struct TessControlPoint
        {
            float4 positionOS : INTERNALTESSPOS;
            float3 normalOS   : NORMAL;
            float4 displaceOS : TEXCOORD3;
        };

        struct TessFactors
        {
            float edge[3] : SV_TessFactor;
            float inside  : SV_InsideTessFactor;
        };

        TessControlPoint TessVertex(TessAttributes input)
        {
            TessControlPoint cp;
            cp.positionOS = input.positionOS;
            cp.normalOS   = input.normalOS;
            cp.displaceOS = dot(input.displaceOS.xyz, input.displaceOS.xyz) > 0.01 ? input.displaceOS : float4(input.normalOS, 0.0);
            return cp;
        }

        // Screen-relative density: long edges near the camera subdivide most (_TessDensity pieces per radian).
        // (A screen-size + facing version, 2026-11-14, cut facing triangles to a third: the displaced relief went spiky
        // on big flat triangles and ripples coarse, for ~0 ms measured. Don't thin by facing.)
        // Ripples move vertices, so they're only as fine as the tessellation: an edge a live ripple's ring band passes
        // over gets RIPPLE_SEGMENTS pieces per wavelength (facing ignored, up to RIPPLE_TESS_MAX), while a wavelength is
        // at least RIPPLE_MIN_PIXELS on screen. A low-poly mesh (the cylinder's long faces) rippled in coarse steps.
        #define RIPPLE_SEGMENTS 4.0
        #define RIPPLE_TESS_MAX 64.0
        #define RIPPLE_MIN_PIXELS 12.0

        // Pieces this edge needs for the live ripples crossing it (0: none). Endpoints only: neighbours agree.
        float RippleEdgeFactor(float3 p0WS, float3 p1WS, float dist, float pixelsPerRadian)
        {
            float wl = max(_RippleWavelength, 1e-3);
            if (wl * pixelsPerRadian / dist < RIPPLE_MIN_PIXELS) return 0.0;
            float len = distance(p0WS, p1WS);
            float3 mid = (p0WS + p1WS) * 0.5;
            float band = 3.0 * max(_RippleWidth, 1e-3) + len * 0.5, radius0 = max(0.0, _RippleInitialRadius);
            int count = min((int)_RippleCount, RIPPLE_COUNT);
            [loop] for (int i = 0; i < count; i++)
            {
                float age = _Time.y - _RipplePoints[i].w;
                if (_RippleValues[i].x <= 0.0 || age < 0.0 || _RippleValues[i].x * _RippleAmplitude * exp(-age * _RippleDecay) < 1e-3) continue;
                float ring = radius0 + age * _RippleSpeed;
                float d = distance(mid, TransformObjectToWorld(_RipplePoints[i].xyz));
                if (d < ring + len * 0.5 && d > ring - band) return len / wl * RIPPLE_SEGMENTS;
            }
            return 0.0;
        }

        #define ORTHO_TESS_MAX 4.0
        float BaseEdgeFactor(float3 p0WS, float3 p1WS)
        {
            float len  = distance(p0WS, p1WS);
            float dist = distance((p0WS + p1WS) * 0.5, GetCameraPositionWS());
            float cap  = UNITY_MATRIX_P._m33 > 0.5 ? min(_TessMax, ORTHO_TESS_MAX) : _TessMax;
            return clamp(_TessDensity * len / max(dist, 0.001), 1.0, cap);
        }

        // The original density, raised where a live ripple crosses the edge (RippleEdgeFactor).
        float EdgeFactor(float3 p0WS, float3 p1WS)
        {
            float base = BaseEdgeFactor(p0WS, p1WS);
            if (UNITY_MATRIX_P._m33 > 0.5 || _TessMax <= 1.0) return base;
            float dist = max(distance((p0WS + p1WS) * 0.5, GetCameraPositionWS()), 0.001);
            float pixelsPerRadian = UNITY_MATRIX_P._m11 * _ScreenParams.y * 0.5;
            float ripple = RippleEdgeFactor(p0WS, p1WS, dist, pixelsPerRadian);
            return ripple > base ? min(ripple, RIPPLE_TESS_MAX) : base;
        }

        // The displaced relief at a point, from the point alone (so a vertex two patches share moves the same in both:
        // per patch, neighbours disagreed and the seams spiked):
        //  - band: how much it's band-limited (1 = as before). Near a live ripple's ring band, by how much denser than
        //    the original the ripple makes the mesh there, so its extra vertices sharpen the ripple, not the lumps.
        //  - returns an amplitude (1 = full): eased off where the mesh's own edges ('edgeWS', the longest edge at the
        //    point) want more pieces than the cap allows. Vertices then sit too far apart for the lumps and sampled
        //    them as spikes (a cylinder's long sides at _TessMax); shading keeps the lumps.
        float ReliefAt(float3 pWS, float edgeWS, out float band)
        {
            band = 1.0;
            if (_TessMax <= 1.0 || UNITY_MATRIX_P._m33 > 0.5) return 1.0;
            float wl = max(_RippleWavelength, 1e-3), width = max(_RippleWidth, 1e-3), radius0 = max(0.0, _RippleInitialRadius);
            float dist = max(distance(pWS, GetCameraPositionWS()), 0.001);
            float ratio = max(1.0, (dist / max(_TessDensity, 1e-3)) / (wl / RIPPLE_SEGMENTS)); // original piece / ripple piece
            float near = 0.0;
            int count = min((int)_RippleCount, RIPPLE_COUNT);
            [loop] for (int i = 0; i < count; i++)
            {
                float age = _Time.y - _RipplePoints[i].w;
                if (_RippleValues[i].x <= 0.0 || age < 0.0 || _RippleValues[i].x * _RippleAmplitude * exp(-age * _RippleDecay) < 1e-3) continue;
                float ring = radius0 + age * _RippleSpeed;
                float d = distance(pWS, TransformObjectToWorld(_RipplePoints[i].xyz));
                // inside the band (front back to 3 widths behind), fading over a width either side
                float inBand = smoothstep(ring + width, ring, d) * smoothstep(ring - 4.0 * width, ring - 3.0 * width, d);
                near = max(near, inBand);
            }
            band = lerp(1.0, ratio, near);
            float want = _TessDensity * edgeWS / dist;          // pieces the mesh edge asks for
            float cap  = lerp(_TessMax, RIPPLE_TESS_MAX, near); // pieces it can get
            return want > cap ? cap / want : 1.0;
        }

        // Furthest the live ripples can push a vertex: each wave is at most its decayed peak.
        float RippleReach()
        {
            float reach = 0.0;
            int count = min((int)_RippleCount, RIPPLE_COUNT);
            [loop]
            for (int i = 0; i < count; i++)
                reach += max(_RippleValues[i].x, 0.0)
                       * exp(-max(_Time.y - _RipplePoints[i].w, 0.0) * max(_RippleDecay, 0.0));
            return reach * abs(_RippleAmplitude);
        }

        // Patch culling against whatever view this pass renders (the camera, or the light in
        // the shadow pass: both come through the current view-projection). The patch's bounding
        // sphere is padded by everything that can move a vertex off the flat triangle (Phong
        // rounding, relief, live ripples), so a culled patch could never have reached the view.
        // Only the four side planes: near/far are left alone (shadows pancake onto the near plane).
        // Riders (_FollowRipples) also move with the ripple field, which isn't bounded here.
        bool PatchOutsideView(float3 p0, float3 p1, float3 p2)
        {
            if (_FollowRipples > 0.5) return false;

            float3 c    = (p0 + p1 + p2) * (1.0 / 3.0);
            float  edge = max(max(distance(p0, p1), distance(p1, p2)), distance(p2, p0));
            float  r    = edge * (1.0 + _PhongStrength) + abs(_Displace) + RippleReach() + 0.25;
            if (_Burst.w > 0.0) r += 0.3 * BurstRadiusWS(); // swelling, blebs

            float4x4 m = GetWorldToHClipMatrix();
            float4 planes[4] = { m[3] + m[0], m[3] - m[0], m[3] + m[1], m[3] - m[1] };
            [unroll]
            for (int i = 0; i < 4; i++)
                if (dot(planes[i].xyz, c) + planes[i].w < -r * length(planes[i].xyz))
                    return true;
            return false;
        }

        TessFactors PatchConstant(InputPatch<TessControlPoint, 3> patch)
        {
            float3 p0 = TransformObjectToWorld(patch[0].positionOS.xyz);
            float3 p1 = TransformObjectToWorld(patch[1].positionOS.xyz);
            float3 p2 = TransformObjectToWorld(patch[2].positionOS.xyz);

            TessFactors f;
            if (PatchOutsideView(p0, p1, p2))
            {
                // Factor 0 drops the patch before any vertex is generated.
                f.edge[0] = f.edge[1] = f.edge[2] = f.inside = 0.0;
                return f;
            }

            // Edge factors depend only on the edge's two vertices, so
            // neighbouring triangles agree and no cracks open.
            f.edge[0] = EdgeFactor(p1, p2);
            f.edge[1] = EdgeFactor(p2, p0);
            f.edge[2] = EdgeFactor(p0, p1);
            f.inside  = (f.edge[0] + f.edge[1] + f.edge[2]) * (1.0 / 3.0);
            return f;
        }

        [domain("tri")]
        [outputcontrolpoints(3)]
        [outputtopology("triangle_cw")]
        [partitioning("fractional_odd")]
        [patchconstantfunc("PatchConstant")]
        TessControlPoint hull(InputPatch<TessControlPoint, 3> patch,
                              uint id : SV_OutputControlPointID)
        {
            return patch[id];
        }

        // Phong tessellation: pull generated vertices toward the control
        // points' tangent planes so a low-poly sphere actually rounds out.
        float3 PhongProject(float3 p, float3 cp, float3 n)
        {
            return p - dot(p - cp, n) * n;
        }

        // Phong rounding toward a vertex's tangent plane, only at smooth positions: a copy on a hard edge (a cylinder's
        // rim: cap up, side out) bowed the edge its own way and cracked it open from the other face's copy, so those
        // stay flat, the same in both (Surface marks them: w < 0).
        float3 PhongCorner(float3 flat, float3 p, float3 n, float4 d)
        {
            return d.w < 0.0 ? flat : PhongProject(flat, p, n);
        }

        struct CellSample
        {
            float3 positionWS;   // displaced
            float3 normalWS;     // geometric, undisplaced
            float3 mapPos;       // noise coordinate of the undisplaced base
            float  fade;
            float4 ripple;       // impact ripple: height, map-space gradient (evaluated once here)
        };

        // Everything every pass needs from the domain stage: resolve the patch,
        // then displace along the baked direction in world space (so _Displace is in world
        // units and survives non-uniform scale).
        CellSample EvaluateCell(const OutputPatch<TessControlPoint, 3> patch, float3 bary)
        {
            float3 p0 = patch[0].positionOS.xyz, n0 = patch[0].normalOS;
            float3 p1 = patch[1].positionOS.xyz, n1 = patch[1].normalOS;
            float3 p2 = patch[2].positionOS.xyz, n2 = patch[2].normalOS;

            float3 flat      = BARY3(p0, p1, p2, bary);
            float3 projected = BARY3(PhongCorner(flat, p0, n0, patch[0].displaceOS),
                                     PhongCorner(flat, p1, n1, patch[1].displaceOS),
                                     PhongCorner(flat, p2, n2, patch[2].displaceOS), bary);
            float3 positionOS = lerp(flat, projected, _PhongStrength);
            float3 normalOS   = BARY3(n0, n1, n2, bary);
            float4 displaceOS = BARY3(patch[0].displaceOS, patch[1].displaceOS, patch[2].displaceOS, bary);

            CellSample c;
            float3 baseWS = TransformObjectToWorld(positionOS);
            c.normalWS    = normalize(TransformObjectToWorldNormal(normalOS));
            c.mapPos      = MapPosition(positionOS, baseWS);
            c.fade        = DetailFade(baseWS);

            // Distant relief is simplified so tessellated vertices don't crawl.
            // Ripples stay full strength: they're gameplay feedback.
            // Band-limited near ripples (ReliefScaleAt: 1 elsewhere = as before), so a ripple's extra vertices don't
            // bring finer octaves through as spikes. Shading keeps the full detail.
            float scaleWS = (length(UNITY_MATRIX_M._m00_m10_m20) + length(UNITY_MATRIX_M._m01_m11_m21)
                           + length(UNITY_MATRIX_M._m02_m12_m22)) * (1.0 / 3.0);
            float band;
            // the edge length, interpolated from the corners' (|w|): along a shared edge only its two ends count
            float edgeOS = BARY3(abs(patch[0].displaceOS.w), abs(patch[1].displaceOS.w), abs(patch[2].displaceOS.w), bary);
            float amount = ReliefAt(baseWS, edgeOS * scaleWS, band);
            float h      = SurfaceHeight(c.mapPos, c.fade, PixelMetres(baseWS) * band).x;
            c.ripple     = Ripple(c.mapPos);
            float relief = (h - 0.5) * _Displace * amount
                         * lerp(_DistantDisplacementMultiplier, 1.0, c.fade);

            // Focus sweep: no texture relief inside its circle, but ripples stay, so their
            // outlines show.
        #if defined(INVERT_BACKFACES)
            relief *= 1.0 - InvertSweepCover(baseWS);
        #endif

            float3 displaceWS = normalize(TransformObjectToWorldNormal(displaceOS.xyz));
            c.positionWS = baseWS + displaceWS * (relief + c.ripple.x);

            // Bursting (CellBurst): swells and blisters before it tears (the clip is per pixel, every pass).
            if (_Burst.w > 0.0)
                c.positionWS += displaceWS * BurstSwell(BurstQ(positionOS), _Time.y - _Burst.w, _Burst.xyz, BurstSeed())
                              * BurstRadiusWS();

            // Legs, ropes etc. drawn with this shader ride the ripples of whatever cell they're near: per vertex, or
            // (Rigid, 2) as one piece by the wave at the object's origin, so a compact body doesn't squash (the field
            // fades with height) and moves with the rest of the virus (the crystal shell does the same).
            if (_FollowRipples > 1.5)
                c.positionWS += RippleFieldOffset(TransformObjectToWorld(float3(0.0, 0.0, 0.0)));
            else if (_FollowRipples > 0.5)
                c.positionWS += RippleFieldOffset(baseWS);
            // The drift's smear (the player's body only: _SmearOn, per slot; nothing otherwise).
            c.positionWS = DriftSmearWS(c.positionWS);
            return c;
        }

        [domain("tri")]
        DepthVaryings DepthDomain(TessFactors factors,
                                  const OutputPatch<TessControlPoint, 3> patch,
                                  float3 bary : SV_DomainLocation)
        {
            DepthVaryings o;
            float3 positionWS = EvaluateCell(patch, bary).positionWS;
            o.positionHCS = TransformWorldToHClip(positionWS);
        #if defined(DEPTH_POSITION_WS)
            o.positionWS  = positionWS;
        #endif
            return o;
        }

        // Per-vertex bumped normal: close enough for SSAO etc. on a densely
        // tessellated surface, at a fraction of per-pixel fBm cost.
        [domain("tri")]
        NormalVaryings DepthNormalsDomain(TessFactors factors,
                                          const OutputPatch<TessControlPoint, 3> patch,
                                          float3 bary : SV_DomainLocation)
        {
            CellSample c = EvaluateCell(patch, bary);
            NormalVaryings o;
            o.positionHCS = TransformWorldToHClip(c.positionWS);
        #if defined(DEPTH_POSITION_WS)
            o.positionWS  = c.positionWS;
        #endif
            o.normalWS    = BumpNormal(c.normalWS, SurfaceHeight(c.mapPos, c.fade, PixelMetres(c.positionWS)),
                                       c.ripple, c.fade);
        #if defined(INVERT_BACKFACES)
            // Inside the focus sweep: the smooth vertex normal bent by ripples only (no bump), so
            // only real creases and ripples outline.
            o.normalWS    = lerp(o.normalWS, BumpNormal(c.normalWS, float4(0.0, 0.0, 0.0, 0.0), c.ripple, c.fade),
                                 InvertSweepCover(c.positionWS));
        #endif
            return o;
        }

        ENDHLSL

        // -------------------------------------------------------------------
        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode"="UniversalForward" }

            ZWrite On
            ZTest LEqual
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex TessVertex
            #pragma hull hull
            #pragma domain domain
            #pragma fragment frag
            #pragma multi_compile _ INVERT_BACKFACES // focus sweep sees the backs (FocusSweep)
            #pragma target 4.6
            #pragma require tessellation

            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile _ _FORWARD_PLUS
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #pragma multi_compile_fog
            #pragma shader_feature_local _SPACE_OBJECT _SPACE_WORLD
            #pragma shader_feature_local_fragment _SHADING_SMOOTH _SHADING_CEL

            #define CELL_TENDRILS // Surface.Infect
            #include "BloodCellForward.hlsl"

            [domain("tri")]
            Varyings domain(TessFactors factors,
                            const OutputPatch<TessControlPoint, 3> patch,
                            float3 bary : SV_DomainLocation)
            {
                CellSample c = EvaluateCell(patch, bary);
                Varyings o;
                o.positionWS  = c.positionWS;
                o.normalWS    = c.normalWS;
                o.mapPos      = c.mapPos;
                o.rippleGrad  = c.ripple.yzw;
                o.positionHCS = TransformWorldToHClip(c.positionWS);
                o.fogCoord    = ComputeFogFactor(o.positionHCS.z);
                return o;
            }
            ENDHLSL
        }

        // -------------------------------------------------------------------
        // Tessellated too, so the shadow matches the displaced silhouette.
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode"="ShadowCaster" }

            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex TessVertex
            #pragma hull hull
            #pragma domain domain
            #pragma fragment DepthFrag
            #pragma target 4.6
            #pragma require tessellation
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW
            #pragma shader_feature_local _SPACE_OBJECT _SPACE_WORLD

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            float3 _LightDirection;
            float3 _LightPosition;

            [domain("tri")]
            DepthVaryings domain(TessFactors factors,
                                 const OutputPatch<TessControlPoint, 3> patch,
                                 float3 bary : SV_DomainLocation)
            {
                CellSample c = EvaluateCell(patch, bary);

            #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                float3 lightDirectionWS = normalize(_LightPosition - c.positionWS);
            #else
                float3 lightDirectionWS = _LightDirection;
            #endif

                float4 positionCS = TransformWorldToHClip(
                    ApplyShadowBias(c.positionWS, c.normalWS, lightDirectionWS));

            #if UNITY_REVERSED_Z
                positionCS.z = min(positionCS.z, positionCS.w * UNITY_NEAR_CLIP_VALUE);
            #else
                positionCS.z = max(positionCS.z, positionCS.w * UNITY_NEAR_CLIP_VALUE);
            #endif

                DepthVaryings o;
                o.positionHCS = positionCS;
            #if defined(DEPTH_POSITION_WS)
                o.positionWS  = c.positionWS;
            #endif
                return o;
            }
            ENDHLSL
        }

        // -------------------------------------------------------------------
        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode"="DepthOnly" }

            ZWrite On
            ZTest LEqual
            ColorMask R
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex TessVertex
            #pragma hull hull
            #pragma domain DepthDomain
            #pragma fragment DepthFrag
            #pragma multi_compile _ INVERT_BACKFACES // focus sweep sees the backs (FocusSweep)
            #pragma target 4.6
            #pragma require tessellation
            #pragma shader_feature_local _SPACE_OBJECT _SPACE_WORLD
            ENDHLSL
        }

        // -------------------------------------------------------------------
        // URP may build _CameraDepthTexture from a depth+normals prepass.
        // Same tessellation + displacement as the visible surface.
        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode"="DepthNormals" }

            ZWrite On
            ZTest LEqual
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex TessVertex
            #pragma hull hull
            #pragma domain DepthNormalsDomain
            #pragma fragment DepthNormalsFrag
            #pragma multi_compile _ INVERT_BACKFACES // focus sweep sees the backs (FocusSweep)
            #pragma target 4.6
            #pragma require tessellation
            #pragma shader_feature_local _SPACE_OBJECT _SPACE_WORLD
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            ENDHLSL
        }

        // Alias for URP versions/features that request DepthNormalsOnly.
        Pass
        {
            Name "DepthNormalsOnly"
            Tags { "LightMode"="DepthNormalsOnly" }

            ZWrite On
            ZTest LEqual
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex TessVertex
            #pragma hull hull
            #pragma domain DepthNormalsDomain
            #pragma fragment DepthNormalsFrag
            #pragma multi_compile _ INVERT_BACKFACES // focus sweep sees the backs (FocusSweep)
            #pragma target 4.6
            #pragma require tessellation
            #pragma shader_feature_local _SPACE_OBJECT _SPACE_WORLD
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            ENDHLSL
        }
    }

    FallBack "Universal Render Pipeline/Lit"
}
