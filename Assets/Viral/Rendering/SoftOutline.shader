// Soft outlines (SoftOutline.cs): one full-screen pass over the camera's depth, multiplied onto the colour. A pixel is
// on an outline when it's the near side of a depth step: per axis, its two neighbours' average lies well behind it
// (relative to its own depth, so near and far read alike). That second difference is 0 on any flat slope, so grazing
// surfaces don't streak; only steps (silhouettes, one thing in front of another) outline, on the nearer thing. The line
// darkens that pixel's own colour (multiply: hue kept, never black), fades out with distance (far stays soft), and
// costs 5 depth loads a pixel. Full-screen triangle from SV_VertexID.
Shader "Hidden/SoftOutline"
{
    HLSLINCLUDE
    #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

    TEXTURE2D_X_FLOAT(_OutlineDepth); // the camera's depth attachment (every opaque so far, the wall included)
    float4 _OutlineParams; // x line offset (px), y fade start (m), z 1 / fade length, w darkness at a full line
    float4 _OutlineLimit;  // xy full-res size - 1; z strength (focus sweep fades it)

    #define STEP_START 0.02 // relative depth step where a line starts ...
    #define STEP_FULL  0.07 // ... and is full

    struct V2F { float4 pos : SV_POSITION; };

    V2F Vert(uint id : SV_VertexID)
    {
        V2F o;
        o.pos = GetFullScreenTriangleVertexPosition(id);
        return o;
    }

    float Eye(int2 p)
    {
        p = clamp(p, int2(0, 0), (int2)_OutlineLimit.xy);
        return LinearEyeDepth(LOAD_TEXTURE2D_X(_OutlineDepth, p).r, _ZBufferParams);
    }

    half4 Frag(V2F i) : SV_Target
    {
        int2 p = (int2)i.pos.xy;
        int w = (int)_OutlineParams.x;
        float d = Eye(p);
        float fade = 1.0 - saturate((d - _OutlineParams.y) * _OutlineParams.z);
        if (fade <= 0.0) discard;
        float sx = (Eye(p + int2(w, 0)) + Eye(p - int2(w, 0))) * 0.5 - d;
        float sy = (Eye(p + int2(0, w)) + Eye(p - int2(0, w))) * 0.5 - d;
        float edge = smoothstep(STEP_START, STEP_FULL, max(sx, sy) / max(d, 1e-3)) * fade * _OutlineLimit.z;
        if (edge <= 0.01) discard;
        return half4(lerp(1.0, _OutlineParams.w, edge).xxx, 1.0);
    }
    ENDHLSL

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        ZTest Always ZWrite Off Cull Off
        Pass
        {
            Name "Outline"
            Blend DstColor Zero // multiply: the line darkens what's there
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            ENDHLSL
        }
    }
}
