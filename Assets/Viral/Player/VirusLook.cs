using UnityEngine;

/// <summary>
/// A player's colours (the user: customise your virus in the menu, seen in multiplayer; then "one for core and one for
/// body", a real colour picker, a change you can see): any colour per part, CORE (`leg 1.mat`, the ball) and BODY
/// (`leg.mat`: the tail, collar and the legs, which share it). A look is a ulong: per part 32 bits, 0 = as authored, else
/// 0x1000000 | RGB (core low, body high). Yours is PlayerPrefs "Viral.Look" (hex); in a session it goes with your name
/// (NetPlayerState.look) and each machine applies it to your virus there. <see cref="Apply"/>: per-virus material copies
/// (players are few: one more LegRenderer draw group each; no property blocks), repainted from the originals: _Color the
/// colour, _DeepColor 0.7 of it, and the rim's subsurface glow tinted with it (it was white, and with the 0.45 deep tone
/// it washed any colour back to black and white). Cost: once per change.
/// </summary>
public static class VirusLook
{
    public enum Part { Core, Body }
    public static readonly string[] PartNames = { "CORE", "BODY" };
    const string Pref = "Viral.Look";

    // The authored material each part repaints (the body's also goes on the legs' walker: the same leg.mat).
    static readonly string[] PartMaterial = { "leg 1", "leg" };

    /// <summary>The authored material a part repaints.</summary>
    public static string MaterialOf(Part p) => PartMaterial[(int)p];

    /// <summary>A part's colour in a look; false = as authored.</summary>
    public static bool Get(ulong look, Part p, out Color color)
    {
        uint v = (uint)(look >> ((int)p * 32));
        color = new Color(((v >> 16) & 0xff) / 255f, ((v >> 8) & 0xff) / 255f, (v & 0xff) / 255f, 1f);
        return (v & 0x1000000u) != 0;
    }

    /// <summary>A look with a part's colour set (null: back to as authored).</summary>
    public static ulong Set(ulong look, Part p, Color? color)
    {
        int shift = (int)p * 32;
        ulong v = 0;
        if (color.HasValue)
        {
            Color32 c = color.Value;
            v = 0x1000000u | ((ulong)c.r << 16) | ((ulong)c.g << 8) | c.b;
        }
        return (look & ~(0xffffffffUL << shift)) | (v << shift);
    }

    /// <summary>This player's look (PlayerPrefs).</summary>
    public static ulong Mine
    {
        get => ulong.TryParse(PlayerPrefs.GetString(Pref, "0"), System.Globalization.NumberStyles.HexNumber, null, out ulong v) ? v : 0;
        set { PlayerPrefs.SetString(Pref, value.ToString("X")); PlayerPrefs.Save(); }
    }

    /// <summary>Colours 'virus' (a player's root, or the menu's preview model) as 'look'. The same look again does nothing.</summary>
    public static void Apply(GameObject virus, ulong look)
    {
        if (!virus) return;
        if (!virus.TryGetComponent(out LookState state)) state = virus.AddComponent<LookState>();
        if (state.applied == look && state.ready) return;
        state.Prepare(virus);
        state.applied = look;
        bool body = Get(look, Part.Body, out Color bodyColor), core = Get(look, Part.Core, out Color coreColor);
        foreach (LookState.Copy copy in state.materials)
        {
            if (!copy.original) continue;
            if (copy.original.name == PartMaterial[(int)Part.Core]) Paint(copy, core ? coreColor : (Color?)null);
            else if (copy.original.name == PartMaterial[(int)Part.Body]) Paint(copy, body ? bodyColor : (Color?)null);
        }
        foreach (LookState.Copy copy in state.legs) Paint(copy, body ? bodyColor : (Color?)null);
    }

    // A copy back to its original, or tinted: _Color the colour, _DeepColor 0.7 of it, the rim glow toward it.
    static void Paint(LookState.Copy copy, Color? color)
    {
        if (!copy.instance || !copy.original) return;
        copy.instance.CopyPropertiesFromMaterial(copy.original);
        if (!color.HasValue) return;
        Color c = color.Value;
        if (copy.instance.HasProperty(ColorId)) copy.instance.SetColor(ColorId, c);
        if (copy.instance.HasProperty(DeepColorId)) copy.instance.SetColor(DeepColorId, c * 0.7f);
        if (copy.instance.HasProperty(SubsurfaceId)) copy.instance.SetColor(SubsurfaceId, Color.Lerp(c, Color.white, 0.3f));
    }

    /// <summary>A material's own colour as authored (_Color): what "as made" shows.</summary>
    public static Color AuthoredColor(Material m) => m && m.HasProperty(ColorId) ? m.GetColor(ColorId) : Color.grey;

    static readonly int ColorId = Shader.PropertyToID("_Color"), DeepColorId = Shader.PropertyToID("_DeepColor"),
                        SubsurfaceId = Shader.PropertyToID("_SubsurfaceColor");
}
