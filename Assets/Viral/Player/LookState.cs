using System.Collections.Generic;
using UnityEngine;

/// <summary>A virus's own material copies (VirusLook): made once, destroyed with it.</summary>
public sealed class LookState : MonoBehaviour
{
    public sealed class Copy { public Material original, instance; }

    [System.NonSerialized] public ulong applied;
    [System.NonSerialized] public bool ready;
    [System.NonSerialized] public readonly List<Copy> materials = new List<Copy>(), legs = new List<Copy>();

    // Every renderer's materials and every leg walker's material swapped for copies (originals kept to paint from).
    public void Prepare(GameObject virus)
    {
        if (ready) return;
        ready = true;
        var made = new Dictionary<Material, Material>();
        foreach (Renderer r in virus.GetComponentsInChildren<Renderer>(true))
        {
            Material[] shared = r.sharedMaterials;
            bool any = false;
            for (int i = 0; i < shared.Length; i++)
            {
                Material m = shared[i];
                if (!m || !IsPart(m.name)) continue;
                shared[i] = CopyOf(m, made);
                any = true;
            }
            if (any) r.sharedMaterials = shared;
        }
        var madeLegs = new Dictionary<Material, Material>(); // their own copies: leg.mat is the body's material too
        foreach (SpiderLegWalker w in virus.GetComponentsInChildren<SpiderLegWalker>(true))
            if (w.legMaterial) w.legMaterial = CopyOf(w.legMaterial, madeLegs, legs: true);
    }

    static bool IsPart(string name) => name == "virus" || name == "leg 1" || name == "leg";

    Material CopyOf(Material m, Dictionary<Material, Material> made, bool legs = false)
    {
        if (made.TryGetValue(m, out Material copy)) return copy;
        copy = new Material(m) { name = m.name, hideFlags = HideFlags.DontSave };
        made[m] = copy;
        (legs ? this.legs : materials).Add(new Copy { original = m, instance = copy });
        return copy;
    }

    void OnDestroy()
    {
        foreach (Copy c in materials) if (c.instance) Destroy(c.instance);
        foreach (Copy c in legs) if (c.instance) Destroy(c.instance);
    }
}
