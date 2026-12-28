#ifndef CELL_SIGNAL_GLOW_INCLUDED
#define CELL_SIGNAL_GLOW_INCLUDED

// A cell's alarm on its own surface (CellSignal.ShowGlow): a broad, soft inflamed flush round where viruses were active,
// mottled like tissue reacting and breathing with a slow pulse, warmer and wider the louder the cell calls. No rings:
// pulsing rings round the hotspot read goofy and jumped whenever it moved (the user). Replaced the amber alarm motes.
// Per-renderer `_CellSignal` (xyz renderer-local hotspot, eased by CellSignal so it glides; w level 0..1); a calm cell
// has w = 0 and skips it in a uniform branch. Emissive, added before fog / atmosphere. Needs Core.hlsl + ValueNoise3D.

float4 _CellSignal;

#define SIGNAL_COLOR float3(1.0, 0.42, 0.16) // inflamed: warm, redder than amber
#define SIGNAL_REACH 1.8                     // m the flush spreads at half level (x 0.5 + level; 3 turned a crowded cell all orange)
#define SIGNAL_PULSE 1.1                     // breaths / s
#define SIGNAL_MOTTLE 0.7                    // blotches per metre

half3 ApplySignalGlow(half3 rgb, float3 positionWS)
{
    float level = _CellSignal.w;
    if (level <= 0.001) return rgb;
    float d = distance(positionWS, TransformObjectToWorld(_CellSignal.xyz));
    float reach = SIGNAL_REACH * (0.5 + level);
    float flush = exp(-(d * d) / (reach * reach)); // gaussian: soft all the way to its edge
    float breath = 0.75 + 0.25 * sin(_Time.y * SIGNAL_PULSE * 6.2831853);
    float mottle = 0.65 + 0.35 * ValueNoise3D(positionWS * SIGNAL_MOTTLE + _Time.y * 0.05).x;
    return rgb + SIGNAL_COLOR * (level * flush * breath * mottle * 0.4);
}

#endif
