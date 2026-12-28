using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Spinning legs' stylized blur (the user, after a mesh smear and a stepped low-fps spin: "a stylized blur"): behind
/// every leg spinning in flight, a translucent fan over the arc it just swept (Hidden/LegBlur), solid by the leg and
/// fading back, striped, in the leg's colour, so a fast spin reads as a blurred disc of legs. Drawn by LegRenderer per
/// leg group while one of its walkers spins: one procedural draw, Along x Arc quads per leg (legs not spinning come out
/// degenerate in the vertex stage). Cost: legs x 288 vertices, only while something spins.
/// </summary>
public static class LegBlur
{
    const int Along = 8, Arc = 6; // LegBlur.shader ALONG, ARC
    static readonly int ColorId = Shader.PropertyToID("_Color"), BlurColorId = Shader.PropertyToID("_BlurColor");
    static Material s_material; // static-ok: a cache (re-made if destroyed; DontSave)

    public static void Draw(int legs, Bounds bounds, MaterialPropertyBlock props, Material source)
    {
        if (legs <= 0 || props == null) return;
        if (!s_material)
        {
            Shader shader = Shader.Find("Hidden/LegBlur"); // in ViralBuildAssets for builds
            if (!shader) return;
            s_material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        }
        props.SetColor(BlurColorId, source && source.HasProperty(ColorId) ? source.GetColor(ColorId) : Color.black);
        var rp = new RenderParams(s_material) { worldBounds = bounds, matProps = props, shadowCastingMode = ShadowCastingMode.Off };
        Graphics.RenderPrimitives(rp, MeshTopology.Triangles, legs * Along * Arc * 6);
    }
}
