// Distance softness (FarBlur.cs): far pixels lean toward a half-res blur of far pixels only, so near things stay sharp
// and never halo onto the background. Pass 0: downsample, colour premultiplied by blur amount (coc), coc in alpha.
// Pass 1: 9-tap Gaussian (5 bilinear taps) along _FarBlurStep. Pass 2: blend the blur over the camera colour, alpha = coc.
// Full-screen triangle from SV_VertexID; uvs from SV_Position (every target is a render texture: no flips).
Shader "Hidden/FarBlur"
{
    HLSLINCLUDE
    #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

    TEXTURE2D_X(_FarBlurInput);
    TEXTURE2D_X_FLOAT(_FarBlurDepth); // the camera's depth attachment: every opaque so far, wall included
    float4 _FarBlurParams; // x start (m), y 1 / (end - start), z strength
    float4 _FarBlurSize;   // xy: SV_Position -> input uv
    float4 _FarBlurStep;   // blur: xy uv step per kernel unit; downsample: zw full-res size - 1

    struct V2F { float4 pos : SV_POSITION; };

    V2F Vert(uint id : SV_VertexID)
    {
        V2F o;
        o.pos = GetFullScreenTriangleVertexPosition(id);
        return o;
    }

    // 0 before start, smooth ramp to 1 at end (linear eye depth).
    float FarCoc(uint2 p)
    {
        float d = LinearEyeDepth(LOAD_TEXTURE2D_X(_FarBlurDepth, p).r, _ZBufferParams);
        float t = saturate((d - _FarBlurParams.x) * _FarBlurParams.y);
        return t * t * (3.0 - 2.0 * t);
    }

    float4 FragDown(V2F i) : SV_Target
    {
        uint2 p = (uint2)i.pos.xy * 2u, lim = (uint2)_FarBlurStep.zw;
        float4 acc = 0;
        [unroll] for (uint k = 0; k < 4; k++)
        {
            uint2 q = min(p + uint2(k & 1u, k >> 1u), lim);
            float c = FarCoc(q);
            acc += float4(LOAD_TEXTURE2D_X(_FarBlurInput, q).rgb * c, c);
        }
        return acc * 0.25;
    }

    float4 Tap(float2 uv) { return SAMPLE_TEXTURE2D_X_LOD(_FarBlurInput, sampler_LinearClamp, uv, 0); }

    float4 FragBlur(V2F i) : SV_Target
    {
        float2 uv = i.pos.xy * _FarBlurSize.xy, s = _FarBlurStep.xy;
        return Tap(uv) * 0.2270270
             + (Tap(uv + s * 1.3846154) + Tap(uv - s * 1.3846154)) * 0.3162162
             + (Tap(uv + s * 3.2307692) + Tap(uv - s * 3.2307692)) * 0.0702703;
    }

    float4 FragComposite(V2F i) : SV_Target
    {
        float c = FarCoc((uint2)i.pos.xy) * _FarBlurParams.z;
        if (c <= 0.001) discard; // near: untouched
        float4 b = Tap(i.pos.xy * _FarBlurSize.xy);
        // b.a: how much far colour the kernel gathered (none = a far speck among near pixels: keep it sharp).
        return float4(b.rgb / max(b.a, 1e-4), c * saturate(b.a * 20.0));
    }
    ENDHLSL

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        ZTest Always ZWrite Off Cull Off

        Pass
        {
            Name "Down"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragDown
            ENDHLSL
        }
        Pass
        {
            Name "Blur"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragBlur
            ENDHLSL
        }
        Pass
        {
            Name "Composite"
            Blend SrcAlpha OneMinusSrcAlpha, Zero One
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragComposite
            ENDHLSL
        }
    }
}
