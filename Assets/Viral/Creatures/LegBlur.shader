// Spinning legs' stylized blur (LegBlur.cs): behind every free leg spinning in flight (LegData.ground = its angular
// velocity, w = 1), a fan over the arc it swept in the last BLUR_TIME s (capped MAX_ARC): the leg's curve from FIRST
// to its tip, turned back round the hub about the spin axis. Solid by the leg, two flat alpha steps fading back (cel),
// striped along the leg (speed lines), in the leg's colour; faded in with the spin (FROM .. FULL rad/s). A real surface
// in the legs' cone, not camera-facing. Other legs come out degenerate.
Shader "Hidden/LegBlur"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Transparent" "Queue" = "Transparent" }

        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Cull Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "LegData.hlsl"

            #define ALONG 8          // quads along the leg (LegBlur.Along)
            #define ARC 6            // quads back along the arc (LegBlur.Arc)
            #define FIRST 0.18       // where down the leg (0 root .. 1 tip) the fan starts
            #define BLUR_TIME 0.07   // s of spin the fan covers
            #define MAX_ARC 1.3      // rad at most (a full spin's fans overlap into a disc)
            #define FROM 5.0         // rad/s of spin where it starts to show
            #define FULL 14.0        // ... fully there
            #define OPACITY 0.55
            #define STRIPES 4.0      // speed lines along the leg

            StructuredBuffer<LegData> _Legs;
            int _LegBase;
            float4 _BlurColor;

            static const uint2 Quad[6] = { uint2(0, 0), uint2(1, 0), uint2(0, 1), uint2(0, 1), uint2(1, 0), uint2(1, 1) };

            struct V2F
            {
                float4 positionCS : SV_POSITION;
                float along : TEXCOORD0;  // FIRST .. 1 down the leg
                float back : TEXCOORD1;   // 0 the leg now .. 1 the end of the fan
                nointerpolation float2 strengthSeed : TEXCOORD2;
            };

            float3 Turn(float3 v, float3 axis, float a)
            {
                float s, c;
                sincos(a, s, c);
                return v * c + cross(axis, v) * s + axis * dot(axis, v) * (1.0 - c);
            }

            V2F vert(uint id : SV_VertexID)
            {
                V2F o;
                o.positionCS = float4(0.0, 0.0, -2.0, 1.0); // outside the clip range: nothing drawn
                o.along = 0.0; o.back = 1.0; o.strengthSeed = 0.0;

                const uint perLeg = ALONG * ARC * 6;
                LegData L = _Legs[_LegBase + id / perLeg];
                float speed = length(L.ground.xyz);
                if (L.ground.w < 0.5 || L.clampN.w > 0.5 || speed < FROM) return o;

                uint local = id % perLeg, quad = local / 6;
                uint2 q = Quad[local % 6];
                float t = lerp(FIRST, 1.0, ((quad / ARC) + q.x) / (float)ALONG);
                float back = ((quad % ARC) + q.y) / (float)ARC;

                float u = 1.0 - t;
                float3 c = u * u * u * L.p0.xyz + 3.0 * u * u * t * L.p1.xyz + 3.0 * u * t * t * L.p2.xyz + t * t * t * L.p3.xyz;
                float3 axis = L.ground.xyz / speed, hub = L.hub.xyz;
                float arc = min(speed * BLUR_TIME, MAX_ARC);
                float3 at = hub + Turn(c - hub, axis, -back * arc);

                o.positionCS = TransformWorldToHClip(at);
                o.along = t;
                o.back = back;
                o.strengthSeed = float2(saturate((speed - FROM) / (FULL - FROM)), L.p3.w);
                return o;
            }

            half4 frag(V2F i) : SV_Target
            {
                float strength = i.strengthSeed.x;
                // Speed lines along the leg: bands, the gaps fainter; each leg's own offset.
                float band = frac(i.along * STRIPES + i.strengthSeed.y * 0.37);
                float stripe = band < 0.6 ? 1.0 : 0.35;
                // Two flat steps back from the leg (cel), and the far edge ragged per band.
                float reach = lerp(0.7, 1.0, frac(floor(i.along * STRIPES + i.strengthSeed.y) * 0.618));
                clip(reach - i.back);
                float alpha = (i.back < 0.4 ? 1.0 : 0.5) * stripe * OPACITY * strength;
                float3 colour = _BlurColor.rgb * (i.back < 0.4 ? 1.1 : 0.9);
                return half4(colour, alpha);
            }
            ENDHLSL
        }
    }
}
