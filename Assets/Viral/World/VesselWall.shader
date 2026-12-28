// The vessel's wall: a grid mesh (uv = along the loop, round the tube) placed entirely in the vertex stage on the
// loop Vessel.cs describes (globals _Vessel*). It covers the whole loop, its rings packed toward the camera
// (phi offset ~ u^2) and drawn nearest first (Vessel orders the triangles), so every view down the tube ends on
// wall and the hidden far loop costs only depth tests.
//
// Real relief, in the vertex stage (every pass, so depth matches): endothelial cells as pillows with a raised
// nucleus, sunk junctions between, on long wavy folds running with the flow. The same height function gives the
// pixel normal analytically (Voronoi distances and their gradients), so it's exact and steady at any distance.
// Stylized, cel shaded like the cells, but a cooler dusty rose / plum than the crimson red cells so they read apart:
// banded light (main light + facing), each cell two-tone (darker plum seams rising to lighter tops), a thin line of
// light through each junction (light through thin tissue), nuclei a flat plum oval, a bright rim at grazing angles, a
// hard wet glint. A slow lub-dub heartbeat runs down the loop (rings ~1 km apart) lifting the tops and junction light.
// No shadows. Detail fades where a cell gets a few pixels small; far away it sinks into a *darker* shade of the fog
// colour (its own exp2 haze, not the scene fog, which hides everything past ~1 km): the tunnel recedes into darkness
// and fogged cells / far stand-ins stay lighter than the wall behind them. The pattern lives in the wall's frame (S),
// so it slides by with the flow.
//
// The pattern is laid out conformally (no stretching anywhere, cells only change size): round the tube by the torus's
// isothermal angle (cells shrink toward the loop's inner side just as much along it as round it), along it by the
// warp in _VesselRadiusTex.b (follows narrows' slopes, cells shrink with the tube). The grid's vertices are spaced by
// the same angle, so every wall cell gets about as many.
Shader "Custom/VesselWall"
{
    Properties
    {
        [Header(Colour)]
        _WallColor ("Cell tops", Color) = (0.52, 0.26, 0.36, 1)
        _WallDeep ("Seams / valleys", Color) = (0.28, 0.1, 0.19, 1)
        _NucleusColor ("Nucleus", Color) = (0.56, 0.25, 0.38, 1)
        _WallGlow ("Rim / light through", Color) = (1, 0.62, 0.55, 1)
        _Saturation ("Saturation", Range(0, 1.5)) = 0.9
        _BandContrast ("Cel band contrast", Range(0, 1)) = 0.85
        [Header(Junctions and nucleus ring)]
        _InkColor ("Nucleus ring", Color) = (0.16, 0.05, 0.12, 1)
        _InkStrength ("Lines near", Range(0, 1)) = 0.45
        _InkFar ("Lines far", Range(0, 1)) = 0.12
        _InkFadeStart ("Line fade start (m)", Float) = 300
        _InkFadeEnd ("Line fade end (m)", Float) = 2000
        _JunctionGlow ("Light through junctions", Range(0, 1)) = 0.4
        [Header(Highlights)]
        _GlintStrength ("Wet glint", Range(0, 1)) = 0.4
        _RimStrength ("Rim", Range(0, 1)) = 0.3
        [Header(Heartbeat)]
        _PulseStrength ("Pulse", Range(0, 1)) = 0.35
        _PulsePeriod ("Period (s)", Float) = 1.1
        _PulseLength ("Ring spacing (m)", Float) = 1100
        [Header(Haze toward a dark shade of the fog colour)]
        _WallHaze ("Haze density (exp2, per metre)", Float) = 0.00055
        _WallHazeMax ("Max haze", Range(0, 1)) = 0.92
        _DeepShade ("Deep: fog colour x", Range(0, 1.5)) = 0.6
    }

    HLSLINCLUDE
    #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

    float4 _VesselCentre; // xyz loop centre, w loop radius
    float4 _VesselE1;     // xyz, w circumference
    float4 _VesselE2;     // xyz, w wall offset S0 (S = s + S0)
    float4 _VesselAxis;   // xyz, w nominal tube radius
    TEXTURE2D(_VesselRadiusTex); SAMPLER(sampler_VesselRadiusTex);

    float _WallPhi, _WallHalf, _WallV, _WallFocus, _WallRelief, _WallFolds; // set by Vessel
    // Look: from the material (Vessel's wallMaterial, an editable asset).
    float _WallHaze, _WallHazeMax, _Saturation, _BandContrast, _InkStrength, _InkFar, _InkFadeStart, _InkFadeEnd;
    float _GlintStrength, _RimStrength, _JunctionGlow, _PulseStrength, _PulsePeriod, _PulseLength, _DeepShade;
    float4 _InkColor;
    float4 _WallTiles;    // x tiles along the loop, y round the tube, z (metres per tile along) / (round)
    float4 _WallColor, _WallDeep, _NucleusColor, _WallGlow;

    #define MAX_BREACHES 8
    int _WallBreachCount;
    float4 _WallBreachPos[MAX_BREACHES];    // xyz undisplaced wall pos, w full radius
    float4 _WallBreachNormal[MAX_BREACHES]; // xyz inward normal, w openRadius
    float4 _WallBreachState[MAX_BREACHES];  // x rupture01, y clot01, z heal01, w suction01

    #define TAU 6.28318530718

    struct Attributes { float4 positionOS : POSITION; float2 uv : TEXCOORD0; };

    uint WrapCell1(int c, int n)
    {
        int m = c % n;
        return uint(m < 0 ? m + n : m);
    }

    uint WallPcg(uint v)
    {
        uint s = v * 747796405u + 2891336453u;
        uint w = ((s >> ((s >> 28u) + 4u)) ^ s) * 277803737u;
        return (w >> 22u) ^ w;
    }

    float2 WallHash2(int2 c, int2 n)
    {
        uint ux = WrapCell1(c.x, n.x), uy = WrapCell1(c.y, n.y);
        uint h1 = WallPcg(ux * 374761393u + uy * 668265263u + 0x9e3779b9u);
        uint h2 = WallPcg(h1 ^ 0x85ebca6bu);
        return float2(h1 >> 8u, h2 >> 8u) * (1.0 / 16777216.0);
    }

    float WallHash1(int2 c, int2 n)
    {
        uint ux = WrapCell1(c.x, n.x), uy = WrapCell1(c.y, n.y);
        uint h = WallPcg(ux * 2246822519u + uy * 3266489917u + 0xc2b2ae35u);
        return float(h >> 8u) * (1.0 / 16777216.0);
    }

    struct WallSample
    {
        float height;  // metres, inward
        float2 grad;   // d height / d tile (metres per tile unit)
        float pillow;  // 0 in the junctions .. 1 on a cell
        float nucleus; // 0..1
        float edge;    // distance to the junction (tile units)
        float dome;    // 1 at the cell's middle .. 0 a tile unit off
        float id;      // per wall cell, 0..1
    };

    // The wall's shape at a tile coordinate. detail scales the cell relief (fades far away), folds stay.
    WallSample Wall(float2 t, float detail)
    {
        WallSample w;
        int2 ic = int2(floor(t));
        float2 f = t - float2(ic);
        int2 nt = max(int2(round(_WallTiles.xy)), int2(1, 1));
        float d1 = 64.0, d2 = 64.0;
        float2 c1 = 8.0, c2 = 8.0;
        w.id = 0.0;
        [unroll] for (int y = -1; y <= 1; y++)
        [unroll] for (int k = -1; k <= 1; k++)
        {
            int2 g = int2(k, y);
            float2 c = float2(g) + 0.2 + 0.6 * WallHash2(ic + g, nt) - f;
            float d = dot(c, c);
            if (d < d1) { d2 = d1; c2 = c1; d1 = d; c1 = c; w.id = WallHash1(ic + g, nt); }
            else if (d < d2) { d2 = d; c2 = c; }
        }
        d1 = sqrt(d1); d2 = sqrt(d2);
        // Gradients (tile units): c = centre - x, so d|c|/dx = -c/|c|.
        float2 g1 = -c1 / max(d1, 1e-4), g2 = -c2 / max(d2, 1e-4);

        // Pillow: rises from the junctions (d2 ~ d1) and levels off; a little dome toward the middle.
        w.edge = d2 - d1;
        float p = saturate(w.edge / 0.4);
        w.pillow = p * p * (3.0 - 2.0 * p);
        float2 pillowG = (w.edge < 0.4 ? 6.0 * p * (1.0 - p) / 0.4 : 0.0) * (g2 - g1);
        float dome = 1.0 - d1 * d1;
        float2 domeG = -2.0 * d1 * g1;
        // Nucleus: a raised oval off the cell's middle.
        float nr = 0.2 + 0.08 * w.id;
        w.nucleus = exp(-d1 * d1 / (nr * nr));
        float2 nucleusG = w.nucleus * (-2.0 * d1 / (nr * nr)) * g1;

        float h = w.pillow * 0.55 + dome * 0.2 + w.nucleus * 0.45;
        float2 gh = pillowG * 0.55 + domeG * 0.2 + nucleusG * 0.45;

        // Folds: long ridges running with the flow, wandering side to side (whole periods round the loop).
        float ky = round(_WallTiles.y / 3.0) / _WallTiles.y, kx = round(_WallTiles.x / 6.0) / _WallTiles.x;
        float wander = 0.35 * sin(TAU * kx * t.x);
        float ph = TAU * (ky * t.y + wander);
        float fold = 0.5 + 0.5 * sin(ph);
        float2 foldG = 0.5 * cos(ph) * float2(TAU * 0.35 * cos(TAU * kx * t.x) * TAU * kx, TAU * ky);

        w.height = _WallRelief * h * detail + _WallFolds * fold;
        w.grad = _WallRelief * gh * detail + _WallFolds * foldG;
        w.pillow *= detail;
        w.nucleus *= detail;
        w.dome = saturate(dome);
        return w;
    }

    // uv -> the undisplaced wall point, inward normal, unit tangents (along the loop, round the tube), the
    // wall-frame tile coordinates, the metres per tile (along, round) there and S (metres along the loop).
    void PlaceWall(float2 uv, out float3 positionWS, out float3 normalWS, out float3 alongWS, out float3 aroundWS,
                   out float2 tile, out float2 metresPerTile, out float S)
    {
        float u = uv.x * 2.0 - 1.0;
        float au = abs(u);
        float phi = _WallPhi + sign(u) * lerp(au * au, 0.014 * au + 0.986 * au * au * au, _WallFocus) * _WallHalf;
        float R = _VesselCentre.w, L = _VesselE1.w;
        S = phi * R + _VesselE2.w;
        float4 tex = SAMPLE_TEXTURE2D_LOD(_VesselRadiusTex, sampler_VesselRadiusTex, float2(S / L, 0.5), 0);
        float a = tex.r, slope = tex.g;
        // uv.y is packed round the camera's isothermal v when near the wall so triangle chords follow Voronoi relief cleanly;
        // tile.y uses unwrapped v so fwidth derivatives stay smooth across the wrap seam.
        float sv = uv.y * 2.0 - 1.0;
        float asv = abs(sv);
        float vUnwrapped = _WallV + 0.5 * lerp(sv, sign(sv) * (0.055 * asv + 0.945 * asv * asv * asv), _WallFocus);
        float v = vUnwrapped - floor(vUnwrapped);
        float q = sqrt((R - a) / (R + a));
        float theta = 2.0 * atan2(sin(PI * v), q * cos(PI * v));
        float3 radial = _VesselE1.xyz * cos(phi) + _VesselE2.xyz * sin(phi);
        float3 outward = radial * cos(theta) + _VesselAxis.xyz * sin(theta);
        float rho = R + a * cos(theta); // distance from the loop's axis
        positionWS = _VesselCentre.xyz + radial * R + outward * a;
        float3 tangent = cross(_VesselAxis.xyz, radial);
        // The wall leans with the tube's width: in narrows it slopes in and out along the loop.
        normalWS = normalize(-outward + tangent * (slope * R / rho));
        alongWS = normalize(tangent * (rho / R) + outward * slope);
        aroundWS = -radial * sin(theta) + _VesselAxis.xyz * cos(theta);
        tile = float2((S / L + tex.b) * _WallTiles.x, vUnwrapped * _WallTiles.y);
        float perRound = TAU * rho * a / (_WallTiles.y * sqrt(max(R * R - a * a, 1.0)));
        metresPerTile = float2(perRound * _WallTiles.z, perRound);
    }

    // Cell relief fades out with distance (vertices get sparse far down the loop); folds stay.
    float VertexDetail(float3 p) { return 1.0 - smoothstep(2500.0, 5000.0, distance(p, _WorldSpaceCameraPos)); }

    float BreachJag(float3 dVec, float3 alongWS, float3 aroundWS, float R)
    {
        float d = length(dVec);
        float3 dir = d > 1e-3 ? dVec / d : alongWS;
        float x = dot(dir, alongWS), y = dot(dir, aroundWS);
        float ang = (abs(x) + abs(y)) > 1e-5 ? atan2(y, x) : 0.0;
        return 1.0 + 0.11 * sin(ang * 5.0 + R * 1.37) + 0.06 * cos(ang * 9.0 - R * 2.19);
    }

    // The displaced wall point (every pass uses this, so depth matches colour).
    float3 WallPosition(float2 uv, out float3 normalWS, out float3 alongWS, out float3 aroundWS, out float2 tile,
                        out float2 metresPerTile, out float S, out float3 undispWS)
    {
        float3 p;
        PlaceWall(uv, p, normalWS, alongWS, aroundWS, tile, metresPerTile, S);
        undispWS = p;

        float rimBump = 0.0, dropDepth = 0.0, reliefAtten = 1.0;
        int nBreach = min(_WallBreachCount, MAX_BREACHES);
        for (int k = 0; k < nBreach; k++)
        {
            float4 bp = _WallBreachPos[k], bn = _WallBreachNormal[k], bs = _WallBreachState[k];
            float R = bp.w, openR = bn.w, rup = bs.x, heal = bs.z;
            if (rup <= 0.001 || heal >= 0.999) continue;
            float3 dVec = p - bp.xyz;
            dVec -= normalWS * dot(dVec, normalWS);
            float d = length(dVec);
            if (d > R * 2.2) continue;

            float smoothHeal = heal * heal * (3.0 - 2.0 * heal);
            if (smoothHeal > 0.001 && d > 1e-3 && d < R * 2.1)
            {
                float3 dir = dVec / d;
                float pull = R * 0.72 * smoothHeal * pow(1.0 - saturate(d / (R * 2.1)), 1.4);
                tile += float2(dot(dir, alongWS) / max(metresPerTile.x, 1.0), dot(dir, aroundWS) / max(metresPerTile.y, 1.0)) * pull;
            }

            float jag = BreachJag(dVec, alongWS, aroundWS, R);
            float lipR = R * rup * (1.0 - smoothHeal) * jag;
            float collar = max(0.0, d - lipR);
            float rimWidth = max(16.0, R * 0.6);
            if (collar < rimWidth && lipR > 0.5)
            {
                float x = collar / rimWidth;
                rimBump += 7.0 * exp(-x * x * 3.8) * (1.0 - smoothHeal) * rup;
            }
            float holeSpan = max(lipR * 0.65, 16.0);
            float holeLin = saturate((lipR + 8.0 - d) / holeSpan);
            float holeT = lipR > 0.5 ? holeLin * holeLin * (3.0 - 2.0 * holeLin) : 0.0;
            float openJag = openR * jag;
            float openSpan = max(openR * 0.70, 18.0);
            float openLin = saturate((openJag + 8.0 - d) / openSpan);
            float openT = openR > 1.5 ? openLin * openLin * (3.0 - 2.0 * openLin) : 0.0;
            reliefAtten = min(reliefAtten, 1.0 - 0.35 * holeT);
            dropDepth = max(dropDepth, max(holeT * 10.0, openT * max(38.0, R * 0.85)));
        }

        WallSample w = Wall(tile, VertexDetail(p));
        return p + normalWS * (w.height * reliefAtten + rimBump - dropDepth);
    }
    ENDHLSL

    SubShader
    {
        Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" "Queue" = "Geometry+100" }

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }
            Cull Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS   : TEXCOORD1; // undisplaced wall normal (inward)
                float3 alongWS    : TEXCOORD2;
                float3 aroundWS   : TEXCOORD3;
                float4 tile       : TEXCOORD4; // xy tiles, z haze (1 = clear), w heartbeat rings along the loop
                float2 metres     : TEXCOORD5; // metres per tile: along, round
                float3 undispWS   : TEXCOORD6; // undisplaced torus point for crisp per-pixel breach shading
            };

            Varyings vert(Attributes v)
            {
                Varyings o;
                float S;
                o.positionWS = WallPosition(v.uv, o.normalWS, o.alongWS, o.aroundWS, o.tile.xy, o.metres, S, o.undispWS);
                o.positionCS = TransformWorldToHClip(o.positionWS);
                // Its own haze (exp2, not the scene fog, which hides everything past ~1 km): the near wall keeps its
                // colour, far down the tube it sinks into the dark. Capped so the far wall still shows faintly.
                float d = distance(o.positionWS, _WorldSpaceCameraPos) * _WallHaze;
                o.tile.z = max(exp(-d * d), 1.0 - _WallHazeMax);
                // Heartbeat rings: a whole number round the loop (no seam), linear in S so it interpolates exactly.
                o.tile.w = S / _VesselE1.w * max(round(_VesselE1.w / max(_PulseLength, 1.0)), 1.0);
                return o;
            }

            // A soft step whose edge stays WALL_SOFTNESS px wide on screen: a background, so painted rather than inked (at
            // ~1 px the wall read as sharp as the cells in front of it).
            #define WALL_SOFTNESS 3.5
            float Step(float edge, float x)
            {
                float w = max(fwidth(x) * WALL_SOFTNESS, 1e-4);
                return smoothstep(edge - w, edge + w, x);
            }

            // Lub-dub (as RopeBlood's Heartbeat, without the dips): x = rings along the loop, travelling downstream
            // (the blood turns toward decreasing S), so at a fixed spot the phase rises: lub at 0.28, then dub.
            float Heartbeat(float x)
            {
                float phase = frac(x + _Time.y / max(_PulsePeriod, 0.05));
                float d1 = (phase - 0.28) / 0.07, d2 = (phase - 0.5) / 0.06;
                return exp(-d1 * d1) + 0.55 * exp(-d2 * d2);
            }

            half4 frag(Varyings i) : SV_Target
            {
                float2 t = i.tile.xy;
                // How big a cell is on screen: detail fades out before it can alias.
                float px = max(length(fwidth(t)), 1e-5);
                float detail = saturate(1.5 - px * 6.0);  // gone when a cell is < ~5 px
                float dist = distance(i.positionWS, _WorldSpaceCameraPos);
                WallSample w = Wall(t, detail * VertexDetail(i.positionWS));

                float3 gradWS = normalize(i.alongWS) * (w.grad.x / i.metres.x)
                              + normalize(i.aroundWS) * (w.grad.y / i.metres.y);
                float3 N0 = normalize(i.normalWS);
                float3 N = normalize(N0 - gradWS);

                float3 V = normalize(GetWorldSpaceViewDir(i.positionWS));
                Light light = GetMainLight();
                // Cel bands from the main light and how much a surface faces you (so the inside of a tube reads
                // everywhere, not just on the lit side).
                float lit = 0.5 * saturate(dot(N, light.direction) * 0.5 + 0.5) + 0.5 * saturate(dot(N, V));
                float band = lerp(0.5, 0.78, Step(0.42, lit));
                band = lerp(band, 1.0, Step(0.66, lit));
                band = lerp(0.78, band, _BandContrast);

                float beat = Heartbeat(i.tile.w) * _PulseStrength;

                // Two-tone cells: plum in the seams rising to a lighter, rounded top (soft, so they read as wet
                // pillows, not paving), each cell its own shade.
                float top = w.pillow * (0.55 + 0.45 * w.dome);
                float rise = smoothstep(0.05, 0.85, top) * detail + (1.0 - detail) * 0.75;
                half3 albedo = lerp(_WallDeep.rgb, _WallColor.rgb * lerp(0.82, 1.15, w.id), rise);
                albedo *= 1.0 + beat * 0.35 * rise;                                   // tops swell with each beat
                float nucleusIn = Step(0.45, w.nucleus);
                albedo = lerp(albedo, _NucleusColor.rgb * lerp(0.9, 1.1, w.id), nucleusIn);
                half3 col = albedo * band * (0.75 + 0.35 * light.color);

                // Lines of constant on-screen width, only where cells are big enough, softer with distance so the
                // far wall doesn't read as a busy pattern right behind everything: light through each junction
                // (brighter as a beat passes), a dark ring round each nucleus.
                float lines = lerp(_InkStrength, _InkFar, smoothstep(_InkFadeStart, _InkFadeEnd, dist)) * detail;
                float lineW = max(fwidth(w.edge), 0.01);
                float junction = 1.0 - smoothstep(lineW * 0.4, lineW * (0.4 + WALL_SOFTNESS), w.edge);
                col = lerp(col, _WallGlow.rgb, junction * lines * saturate(_JunctionGlow + beat));
                float nw = max(fwidth(w.nucleus), 1e-4);
                float ring = 1.0 - smoothstep(nw * 0.6, nw * 1.6, abs(w.nucleus - 0.45));
                col = lerp(col, _InkColor.rgb, ring * lines * 0.35);

                // Wet: a hard glint on each pillow toward the light.
                float spec = Step(0.965, dot(N, normalize(light.direction + V))) * w.pillow * (1.0 - nucleusIn);
                col = lerp(col, _WallGlow.rgb * 1.3, spec * _GlintStrength);

                // Rim at grazing angles: light through the thin tissue. Fades with the lines (far off it picked out
                // fold backs as bright branching streaks).
                float rim = Step(0.8, 1.0 - saturate(dot(N, V)));
                col = lerp(col, _WallGlow.rgb, rim * _RimStrength * saturate(lines / max(_InkStrength, 1e-3)));
                col = lerp(dot(col, half3(0.299, 0.587, 0.114)), col, _Saturation);

                // Breach shading: swollen torn tissue lip, recessed dark wound bed behind the platelet plug, and
                // pure dark abyss inside the unplugged opening (never washed out to bright fogColor).
                float hazeKeep = saturate(i.tile.z);
                int nBreach = min(_WallBreachCount, MAX_BREACHES);
                float3 alW = normalize(i.alongWS), arW = normalize(i.aroundWS);
                for (int k = 0; k < nBreach; k++)
                {
                    float4 bp = _WallBreachPos[k], bn = _WallBreachNormal[k], bs = _WallBreachState[k];
                    float R = bp.w, openR = bn.w, rup = bs.x, heal = bs.z;
                    if (rup <= 0.001 || heal >= 0.999) continue;
                    float3 dVec = i.undispWS - bp.xyz;
                    dVec -= N0 * dot(dVec, N0);
                    float d = length(dVec);
                    if (d > R * 1.9) continue;

                    float smoothHeal = heal * heal * (3.0 - 2.0 * heal);
                    float jag = BreachJag(dVec, alW, arW, R);
                    float lipR = R * rup * (1.0 - smoothHeal) * jag;
                    if (lipR <= 0.3) continue;

                    float collar = 1.0 - smoothstep(lipR, lipR + max(12.0, R * 0.42), d);
                    float aa = max(fwidth(d) * 2.0, 2.5);
                    float insideLip = 1.0 - smoothstep(lipR - aa * 0.5, lipR + aa * 1.5, d);
                    float rimHighlight = exp(-pow((d - lipR) / max(3.5, R * 0.09), 2.0)) * (1.0 - smoothHeal);

                    // Inflamed torn wall margin -> raw tissue lip -> dark wound bed -> pure abyss inside openR.
                    col = lerp(col, half3(0.42, 0.06, 0.11), collar * 0.72 * (1.0 - smoothHeal));
                    col = lerp(col, half3(0.88, 0.32, 0.28), rimHighlight * 0.55);

                    float openJag = openR * jag;
                    float inAbyss = openR > 1.5 ? (1.0 - smoothstep(openJag - aa, openJag + aa, d)) : 0.0;
                    half3 bedCol = lerp(half3(0.055, 0.012, 0.024), half3(0.005, 0.001, 0.008), inAbyss);
                    col = lerp(col, bedCol, insideLip);
                    float nearVoidFade = 1.0 - smoothstep(900.0, 2200.0, dist);
                    hazeKeep = lerp(hazeKeep, 1.0, insideLip * nearVoidFade);
                }

                // Far: into a darker shade of the fog colour (the tunnel's depth), never lighter than the fog.
                return half4(lerp(unity_FogColor.rgb * _DeepShade, col, hazeKeep), 1.0);
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            ZWrite On
            ColorMask R
            Cull Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            float4 vert(Attributes v) : SV_POSITION
            {
                float3 n, al, ar, u; float2 t, m; float S;
                return TransformWorldToHClip(WallPosition(v.uv, n, al, ar, t, m, S, u));
            }

            half frag() : SV_Target { return 0; }
            ENDHLSL
        }
    }
}
