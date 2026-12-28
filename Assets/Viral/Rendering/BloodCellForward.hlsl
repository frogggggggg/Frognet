#ifndef BLOOD_CELL_FORWARD_INCLUDED
#define BLOOD_CELL_FORWARD_INCLUDED

// Forward lighting (cel or PBR) shared by the cell and leg shaders. The including
// pass supplies the vertex/domain stage that fills Varyings.

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
#ifdef CELL_TENDRILS
    #include "../Player/CellTendrils.hlsl" // a blight's tendrils (cells only, not legs)
    #include "../Immune/CellSignalGlow.hlsl" // the cell's alarm on its surface (cells only)
#endif

struct Varyings
{
    float4 positionHCS : SV_POSITION;
    float3 positionWS  : TEXCOORD0;
    float3 normalWS    : TEXCOORD1;
    float3 mapPos      : TEXCOORD2;
    float  fogCoord    : TEXCOORD3;
    float3 rippleGrad  : TEXCOORD4; // per vertex: the tessellated surface is dense enough
};

// Additional lights: no fwidth here. In Forward+ the loop count
// varies per pixel, and derivatives inside divergent flow are
// undefined (and a compile error on some platforms).
half3 CelAdditional(Light light, float3 N, half3 albedo)
{
    float l = saturate(dot(N, light.direction))
            * light.distanceAttenuation * light.shadowAttenuation;
    return albedo * light.color * QuantizeBandW(l, _LightBands, _BandSoftness, 0.0);
}

// ---- Painterly cel (CelShade; every shader in the family: cells, legs, white cells, far stand-ins, agents, debris,
// rope blood). Constants, so they all agree. ----
// Hue-shifted bands: shadowed areas turn a little toward purple and lit ones toward orange (a hue *rotation*: saturation
// and brightness kept, so a red cell stays red; shifting toward a plum colour at equal brightness added blue and turned
// crimson pink), instead of only getting darker: depth without real lighting.
#define SHADOW_DEG -5.0 // degrees round the hue wheel (negative: red -> magenta; -14 read pink up close)
#define LIT_DEG      6.0 // (positive: red -> orange)
// Environment tint (fake ambient light): sides facing the open middle of the tube get a lighter, warmer ambient with a
// touch of the fog's colour (it follows regions and alerts); sides facing the vessel wall a darker, cooler one, so
// things sit in the vessel. From the vessel's globals (VesselWall's); none = the plain probe ambient.
#define ENV_OPEN_GAIN 1.18
#define ENV_WALL_GAIN 0.8
#define ENV_WALL_DEG  0.0  // (-10 added to the pink)
#define ENV_FOG       0.15 // share of the fog colour in the open side's ambient
// Wet highlight: a broad soft sheen (two-band) under the crisp glint, and a thin bright wet edge along silhouettes on
// the lit side.
#define SHEEN_POWER  10.0
#define SHEEN        0.22
#define WET_EDGE_WIDTH 0.22 // in 1 - N.V
#define WET_EDGE     0.55

float4 _VesselCentre; // xyz loop centre, w loop radius (0: no vessel)  (set by Vessel; VesselWall reads them too)
float4 _VesselAxis;   // xyz loop axis

// Rotates a colour's hue by 'deg' round the grey axis (Rodrigues): saturation and brightness kept.
half3 HueRotate(half3 c, half deg)
{
    const half3 k = half3(0.57735, 0.57735, 0.57735);
    half s, co;
    sincos(radians(deg), s, co);
    return max(c * co + cross(k, c) * s + k * dot(k, c) * (1.0 - co), 0.0);
}

// The ambient at p for normal N: lighter, warmer and fog-tinted facing the tube's middle; darker and cooler facing the
// wall (x the probe's colour).
half3 EnvironmentTint(float3 p, float3 N, half3 probe)
{
    if (_VesselCentre.w <= 0.0) return probe;
    float3 q = p - _VesselCentre.xyz;
    float3 plane = q - _VesselAxis.xyz * dot(q, _VesselAxis.xyz);
    float3 tubeCentre = _VesselCentre.xyz + normalize(plane + 1e-5) * _VesselCentre.w;
    float3 outward = normalize(p - tubeCentre + 1e-5);
    half t = saturate(dot(N, outward) * 0.5 + 0.5); // 0 facing the middle .. 1 facing the wall
    half l = dot(probe, half3(0.2126, 0.7152, 0.0722)), lf = dot(unity_FogColor.rgb, half3(0.2126, 0.7152, 0.0722));
    half3 open = lerp(probe, unity_FogColor.rgb * (l / max(lf, 1e-4)), ENV_FOG) * ENV_OPEN_GAIN;
    half3 wall = HueRotate(probe, ENV_WALL_DEG) * ENV_WALL_GAIN;
    return lerp(open, wall, t);
}

// Toon lighting: the same lights PBR would use, N.L quantized; bands hue-shifted, ambient from the vessel.
half3 CelShade(InputData inputData, SurfaceData surfaceData)
{
    float3 N = inputData.normalWS;
    float3 V = inputData.viewDirectionWS;
    half3  albedo = surfaceData.albedo;

    Light mainLight = GetMainLight(inputData.shadowCoord);
    // View light (exosomes): the key light fixed to the camera (upper left, a little in front), so a small sphere shows
    // the same lit band and glint from every side. With the sun, one seen from its shadow side was a single dark band
    // and from the lit side a single light one: each bubble flipped as the camera went round (the user: "looks bad").
    if (_ViewLight > 0.5)
        mainLight.direction = normalize(UNITY_MATRIX_V[0].xyz * -0.45 + UNITY_MATRIX_V[1].xyz * 0.65 + UNITY_MATRIX_V[2].xyz * 0.6);
    float lit  = saturate(dot(N, mainLight.direction)) * mainLight.shadowAttenuation;
    float band = QuantizeBand(lit, _LightBands, _BandSoftness);
    half3 ambient = EnvironmentTint(inputData.positionWS, N, inputData.bakedGI * surfaceData.occlusion);
    // Shadow side = ambient only, shifted cool; lit side = ambient + the light, shifted warm; bands step between.
    half3 shadowSide = HueRotate(albedo * ambient, SHADOW_DEG);
    half3 litSide    = HueRotate(albedo * (ambient + mainLight.color), LIT_DEG);
    half3 accum = lerp(shadowSide, litSide, band);

    // Wet highlight: a broad two-band sheen, the crisp glint on top (gated by the lit band), a wet edge on the rim.
    float3 H = normalize(mainLight.direction + V);
    float nh = saturate(dot(N, H));
    float specPower = exp2(surfaceData.smoothness * 11.0) + 2.0;
    float spec = pow(nh, specPower);
    float sw   = clamp(max(_BandSoftness, fwidth(spec)), 1e-4, 0.5);
    float lit01 = step(0.001, band);
    accum += mainLight.color * surfaceData.specular
           * smoothstep(_SpecThreshold - sw, _SpecThreshold + sw, spec) * lit01;
    float sheen = QuantizeBand(pow(nh, SHEEN_POWER), 2.0, _BandSoftness);
    accum += mainLight.color * surfaceData.specular * SHEEN * sheen * surfaceData.smoothness;
    float rim = 1.0 - saturate(dot(N, V));
    float ew = max(fwidth(rim), 1e-4);
    float edge = smoothstep(1.0 - WET_EDGE_WIDTH - ew, 1.0 - WET_EDGE_WIDTH + ew, rim) * saturate(dot(N, mainLight.direction) * 3.0);
    accum += mainLight.color * (surfaceData.specular + 0.25) * WET_EDGE * edge * surfaceData.smoothness;

#ifdef _ADDITIONAL_LIGHTS
    #if USE_FORWARD_PLUS
    // Forward+ keeps extra directional lights outside the cluster loop.
    [loop] for (uint dirIndex = 0; dirIndex < min(URP_FP_DIRECTIONAL_LIGHTS_COUNT, MAX_VISIBLE_LIGHTS); dirIndex++)
        accum += CelAdditional(GetAdditionalLight(dirIndex, inputData.positionWS,
                                                  inputData.shadowMask), N, albedo);
    #endif

    uint lightCount = GetAdditionalLightsCount();
    LIGHT_LOOP_BEGIN(lightCount)
        accum += CelAdditional(GetAdditionalLight(lightIndex, inputData.positionWS,
                                                  inputData.shadowMask), N, albedo);
    LIGHT_LOOP_END
#endif

    // Vertex lights stay flat (the ambient is in the bands above); banding GI would bring back the smooth falloff the
    // bands exist to remove.
    accum += albedo * inputData.vertexLighting;
    return accum + surfaceData.emission;
}

// Liquid marbling (CellShade): slow swirls of darker and lighter haemoglobin drifting under the membrane (domain-warped
// value noise in map space), two soft-edged tones with a thin bright seam where they meet. The surface reads as fluid
// under a skin (the user: red cells should be liquid, not textured like rock) and still gives motion something to read
// against. Albedo only. Fades by pixel footprint to its average (the seam first, before it's sub-pixel), so it never
// brightens or crawls with distance. A coarse layer (~a cell across) keeps far cells from going solid. Cost: 5 value-
// noise lookups per pixel.
#define MARBLE_SCALE 0.55        // swirls per metre
#define MARBLE_WARP 1.6          // how much the flow folds them
#define MARBLE_FLOW 0.035        // drift (noise units per second)
#define MARBLE_DARK 0.8          // albedo x in the darker fluid
#define MARBLE_LIGHT 1.1         // albedo x in the lighter
#define MARBLE_SEAM 1.3          // albedo x along the seam between them
#define MARBLE_SEAM_WIDTH 0.03   // in noise value
#define MARBLE_COARSE 0.13       // a second, coarse layer: swirls about a cell across (~8 m), outlasting the fine one
#define MARBLE_COARSE_DARK 0.84  // its two tones (far cells keep some swirl instead of going one solid red)
#define MARBLE_COARSE_LIGHT 1.1

float LiquidShade(float3 p, float pixel)
{
    float3 q = p * MARBLE_SCALE;
    float t = _Time.y * MARBLE_FLOW;
    float3 warp = float3(ValueNoise3D(q * 0.6 + float3(0.0, t, 0.0)).x,
                         ValueNoise3D(q * 0.6 + float3(5.2, -t, 1.3)).x,
                         ValueNoise3D(q * 0.6 + float3(2.9, 8.1, t)).x) - 0.5;
    float m = ValueNoise3D(q + warp * MARBLE_WARP + float3(t, -t * 0.7, t * 0.4)).x;
    float aa = max(fwidth(m), 1e-4);
    float split = smoothstep(0.48 - aa, 0.52 + aa, m);                                   // two tones, soft cel edge
    float seam = 1.0 - smoothstep(MARBLE_SEAM_WIDTH - aa, MARBLE_SEAM_WIDTH + aa, abs(m - 0.5));
    float px = pixel * MARBLE_SCALE;                                                      // swirls per pixel
    seam *= 1.0 - smoothstep(0.08, 0.2, px);                                              // the seam goes first
    float shade = lerp(lerp(MARBLE_DARK, MARBLE_LIGHT, split), MARBLE_SEAM, seam);
    // Faded only near the pixel limit (2-4 px a swirl): fading while still clearly visible read as the texture
    // revealing itself as you approached.
    float fine = lerp((MARBLE_DARK + MARBLE_LIGHT) * 0.5, shade, 1.0 - smoothstep(0.25, 0.5, px));

    // The coarse layer, about a cell across: at 100-500 m the fine swirls and the lumps are sub-pixel (correctly
    // filtered away) and cells read as one solid red; this keeps a swirl there, fading only when it's ~10 px a swirl.
    float c = ValueNoise3D(p * MARBLE_COARSE + warp * 0.8 + float3(t * 0.5, 0.0, -t * 0.3)).x;
    float caa = max(fwidth(c), 1e-4);
    float coarse = lerp(MARBLE_COARSE_DARK, MARBLE_COARSE_LIGHT, smoothstep(0.47 - caa, 0.53 + caa, c));
    coarse = lerp((MARBLE_COARSE_DARK + MARBLE_COARSE_LIGHT) * 0.5, coarse, 1.0 - smoothstep(0.25, 0.5, pixel * MARBLE_COARSE));
    return fine * coarse;
}

// Charge cracks (CellShade; the virus's core ball, set per renderer by VirusHead): glowing cracks that spread over the
// surface as the dash charges (each Worley tile's edges appear once the charge passes its hash), pulsing when full, a
// flare when it's spent. Globals outside UnityPerMaterial, 0 on everything else (one uniform branch).
float _CrackCharge, _CrackFlare;
#define CRACK_SCALE 7.0                        // cracks per metre
#define CRACK_COLOR float3(1.0, 0.72, 0.45)    // warm, the UI's "live" peach, bright enough to glow

float2 CrackCells(float3 x) // (F2 - F1, the nearest tile's hash)
{
    float3 i = floor(x), f = x - i;
    float f1 = 8.0, f2 = 8.0, id = 0.0;
    [unroll] for (int z = -1; z <= 1; z++)
    [unroll] for (int y = -1; y <= 1; y++)
    [unroll] for (int k = -1; k <= 1; k++)
    {
        float3 g = float3(k, y, z), c = i + g;
        float3 h = frac(sin(float3(dot(c, float3(127.1, 311.7, 74.7)), dot(c, float3(269.5, 183.3, 246.1)), dot(c, float3(113.5, 271.9, 124.6)))) * 43758.5453);
        float3 r = g + h * 0.8 + 0.1 - f;
        float d = dot(r, r);
        if (d < f1) { f2 = f1; f1 = d; id = h.x; } else if (d < f2) f2 = d;
    }
    return float2(sqrt(f2) - sqrt(f1), id);
}

float3 CrackGlow(float3 p)
{
    float2 c = CrackCells(p * CRACK_SCALE);
    float aa = max(fwidth(c.x), 1e-4);
    float full = smoothstep(0.97, 1.0, _CrackCharge);
    float width = lerp(0.03, 0.055, full);                                    // full: the cracks open up
    float crack = 1.0 - smoothstep(width, width + aa * 1.5, c.x); // ('line' is reserved in HLSL)
    float glowBand = 1.0 - smoothstep(0.0, lerp(0.25, 0.45, full), c.x);     // a soft halo round each crack
    float shown = step(c.y, _CrackCharge * 1.05);                            // cracks spread as it charges
    float pulse = lerp(0.5, 2.2 + 0.9 * sin(_Time.y * 8.0), full);           // full: bright and throbbing, barely held in
    float within = full * (0.35 + 0.15 * sin(_Time.y * 8.0));                // and the whole ball glows from inside
    return CRACK_COLOR * ((crack * 2.2 + glowBand * 0.6) * shown * pulse * _CrackCharge + within
                          + (crack * 4.0 + glowBand) * _CrackFlare);
}

// Form shading (CellShade): constants, so every shader in the family (cells, far stand-ins, legs, beads) agrees.
#define FORM_BANDS 3.0   // facing bands
#define FORM_DARK 0.62   // albedo x on surfaces turned away from you
#define FORM_LIGHT 1.12  // albedo x on surfaces facing you
#define FORM_STRENGTH 0.6 // one strength at every distance (rising with distance read as the cell changing as you neared)

// The cell surface's colour and lighting, given its bumped normal and height (no fog). Shared by
// the cells and legs (frag below) and anything else in the family (RopeBlood).
half3 CellShade(float3 positionWS, float4 positionHCS, float3 p, float3 geoNormal, float3 normalWS, float h, float fade)
{
    float3 viewWS   = GetWorldSpaceNormalizeViewDir(positionWS);

    // Ridges read as thicker haemoglobin, valleys as thinner.
    // Uniform branch, so ColorSteps = 1 costs nothing.
    float pixel = PixelMetres(positionWS);
    float hAlbedo = saturate(h + FarTone(pixel));
    if (_ColorSteps > 1.0)
        hAlbedo = QuantizeBand(hAlbedo, _ColorSteps, _BandSoftness); // far tone kept (stepping h alone dropped it)

    half3 albedo = lerp(_DeepColor.rgb, _Color.rgb, hAlbedo);
    albedo *= LiquidShade(p, pixel); // haemoglobin swirling under the membrane

    // Form at any distance: the geometric surface's facing in hard bands. Far away the lumps (and the colour they
    // carry) fade to one even tone and a cell read as a flat disc; this keeps its shape: a red cell's face and dimple
    // pale, its sloping walls darker (the classic donut). Subtle up close, full once the lumps have faded.
    float form = QuantizeBand(saturate(dot(geoNormal, viewWS)), FORM_BANDS, _BandSoftness);
    albedo *= lerp(1.0, lerp(FORM_DARK, FORM_LIGHT, form), FORM_STRENGTH);

    if (_DetailStrength > 0.0)
    {
        half3 detail = TriplanarSample(
            TEXTURE2D_ARGS(_MainTex, sampler_MainTex),
            p, WorldDirToMap(geoNormal), _BlendSharpness).rgb;
        float strength = _DetailStrength
                       * lerp(_DistantTextureDetailMultiplier, 1.0, fade);
        albedo *= lerp(half3(1, 1, 1), detail, strength);
    }

    // Cheap subsurface: rim-weighted glow, strongest where thin.
    // Not real transmission -- it ignores light direction.
    float fres = pow(1.0 - saturate(dot(normalWS, viewWS)), _RimPower);
#ifdef _SHADING_CEL
    fres = QuantizeBand(fres, _RimSteps, _BandSoftness);
#endif
    float thin = lerp(1.0, saturate(1.0 - h), _ThinGlow);

    SurfaceData surfaceData = (SurfaceData)0;
    surfaceData.albedo     = albedo;
    surfaceData.specular   = _SpecTint.rgb;
    surfaceData.smoothness = saturate(_Glossiness + (h - 0.5) * _GlossVariation);
    surfaceData.occlusion  = lerp(1.0, saturate(h + 0.35), _OcclusionStrength);
    surfaceData.emission   = _SubsurfaceColor.rgb * _SubsurfaceStrength * fres * thin;
    if (_CrackCharge + _CrackFlare > 1e-3) surfaceData.emission += CrackGlow(p); // the virus's core: the dash's charge
    surfaceData.alpha      = 1.0;

    InputData inputData = (InputData)0;
    inputData.positionWS      = positionWS;
    inputData.normalWS        = normalWS;
    inputData.viewDirectionWS = viewWS;
    inputData.shadowCoord     = TransformWorldToShadowCoord(positionWS);
    // Probe GI only: right for a moving cell, not for a lightmapped one.
    inputData.bakedGI         = SampleSH(normalWS);
    inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(positionHCS);
    inputData.shadowMask      = half4(1, 1, 1, 1);
#ifdef _ADDITIONAL_LIGHTS_VERTEX
    // Per-vertex lights evaluated per pixel: there's no plain vertex
    // stage to do it in, and leaving it zero dropped them entirely.
    inputData.vertexLighting  = VertexLighting(positionWS, normalWS);
#endif

#ifdef _SHADING_CEL
    return CelShade(inputData, surfaceData);
#else
    return UniversalFragmentPBR(inputData, surfaceData).rgb;
#endif
}

half4 frag(Varyings input, FRONT_FACE_TYPE face : FRONT_FACE_SEMANTIC) : SV_Target
{
#if defined(INVERT_BACKFACES)
    InvertSweepClip(input.positionWS, IS_FRONT_VFACE(face, true, false));
#endif
    STREAM_FADE_OBJECT(input.positionHCS);
    BURST_CLIP(input.positionWS);
    // Flip for back faces so Cull Off / Front light correctly.
    float3 geoNormal = normalize(input.normalWS) * IS_FRONT_VFACE(face, 1.0, -1.0);

    float  fade   = DetailFade(input.positionWS);
    float4 hd     = SurfaceHeight(input.mapPos, fade, PixelMetres(input.positionWS));
    float4 ripple = float4(0.0, input.rippleGrad);

    float3 normalWS = BumpNormal(geoNormal, hd, ripple, fade);
    half3 rgb = CellShade(input.positionWS, input.positionHCS, input.mapPos, geoNormal, normalWS, hd.x, fade);
#ifdef CELL_TENDRILS
    rgb = ApplyTendrils(rgb, input.positionWS, geoNormal);
    rgb = ApplySignalGlow(rgb, input.positionWS);
#endif
    return half4(MixFog(MixAtmosphere(rgb, input.positionWS), input.fogCoord), 1.0);
}

#endif
