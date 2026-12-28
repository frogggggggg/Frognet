using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>What a virus carries in its head: DNA strands (genes) and the one loaded for injection. Pure data; GenomeView
/// draws and injects them. Made on demand (<see cref="Of"/>), with no genes (they're crafted).</summary>
public class Genome : MonoBehaviour
{
    [Serializable]
    public class Gene
    {
        public string code = "GEN-0", name = "UNKNOWN";
        [Tooltip("As it is (the world uses it, e.g. a blight's tendrils); the head view shows it saturated.")]
        public Color color = TerminalUI.Line;
        [Tooltip("What it works on. Injected into anything else it only sets off the alarm.")]
        public GeneTarget targets = GeneTarget.RedBloodCell;
        public GeneEffect effect;
        [Min(0f), Tooltip("Seconds after the injection before it takes effect (a wrong gene's alarm is at once).")]
        public float delay;
    }

    public List<Gene> genes = new List<Gene>();

    /// <summary>The virus's head (split off its body so it can grow). Made on first use.</summary>
    public VirusHead Head => _head ? _head : _head = VirusHead.Of(this);
    VirusHead _head;

    /// <summary>Pointed at (VirusMovement): the head grows.</summary>
    public bool Hovered { set => Head.Hovered = value; }

    /// <summary>The ball inside the head, as a sphere in the world.</summary>
    public Vector3 HeadSphere(out float radius) => Head.Sphere(out radius);

    /// <summary>Index of the gene loaded for injection, -1 none.</summary>
    public int Selected { get; private set; } = -1;
    public Gene SelectedGene => Selected >= 0 && Selected < genes.Count ? genes[Selected] : null;

    /// <summary>Load a gene (-1 or out of range unloads).</summary>
    public void Select(int index) => Selected = index >= 0 && index < genes.Count ? index : -1;

    /// <summary>Uses a gene up; later genes shift down, the selection follows its gene. Fix the ring first
    /// (VirusInventory.GeneRemoved).</summary>
    public void Consume(int index)
    {
        if (index < 0 || index >= genes.Count) return;
        genes.RemoveAt(index);
        if (Selected == index) Selected = -1;
        else if (Selected > index) Selected--;
    }

    public static Genome Of(Component owner)
    {
        Genome g = owner.GetComponentInChildren<Genome>(true);
        return g ? g : owner.gameObject.AddComponent<Genome>(); // not ??: Unity's fake null
    }
}

[Flags]
public enum GeneTarget { None = 0, RedBloodCell = 1 << 0, WhiteBloodCell = 1 << 1, Resource = 1 << 2 }

/// <summary>What a gene does to a body it works on: one case in <see cref="GeneEffects"/>.Now per value.</summary>
public enum GeneEffect
{
    None,
    /// <summary>Black tendrils creep over the cell from the injection; it stops calling the immune system for good.</summary>
    Blight,
    /// <summary>The cell bursts (CellBurst). Loud.</summary>
    Kill,
}

/// <summary>What genes do once delivered (ImmuneSystem.Deliver). Data on the gene (a Crafting recipe), behaviour here:
/// a new gene is a recipe, a new effect one case in Now.</summary>
public static class GeneEffects
{
    /// <summary>Seconds a blight's front takes to cross one cell radius.</summary>
    public const float BlightRadiusTime = 2.5f;

    static GeneTarget KindOf(Transform t)
    {
        Surface s = t ? t.GetComponentInParent<Surface>() : null;
        if (!s) return GeneTarget.None;
        if (s.isCell) return GeneTarget.RedBloodCell;
        if (s.GetComponentInParent<WhiteBloodCell>()) return GeneTarget.WhiteBloodCell;
        return s.GetComponentInParent<ResourceChunk>() ? GeneTarget.Resource : GeneTarget.None;
    }

    public static bool WorksOn(Genome.Gene gene, Transform body) => gene != null && (gene.targets & KindOf(body)) != 0;

    /// <summary>The gene takes effect in 'body' (one it works on), injected at 'at' ('normal' out of it), after its delay.</summary>
    public static void Apply(Genome.Gene gene, Transform body, Vector3 at, Vector3 normal)
    {
        if (!body || gene == null) return;
        if (gene.delay > 0f) Later(gene, body, body.InverseTransformPoint(at), body.InverseTransformDirection(normal));
        else Now(gene, body, at, normal);
    }

    // The entry kept in the body's space (rides the cell while it waits); game time; a body gone meanwhile is skipped.
    static async void Later(Genome.Gene gene, Transform body, Vector3 localAt, Vector3 localNormal)
    {
        await Awaitable.WaitForSecondsAsync(gene.delay);
        if (body) Now(gene, body, body.TransformPoint(localAt), body.TransformDirection(localNormal));
    }

    static void Now(Genome.Gene gene, Transform body, Vector3 at, Vector3 normal)
    {
        switch (gene.effect)
        {
            case GeneEffect.Blight:
                CellSignal.For(body)?.Silence();
                Surface surface = body.GetComponentInParent<Surface>();
                if (surface) surface.Infect(at, normal, gene.color, BlightRadiusTime);
                break;
            case GeneEffect.Kill:
                ImmuneSystem.Lysed(body, at, normal); // before it goes: the alarm comes from the cell
                CellBurst.Kill(body, at);
                break;
        }
    }
}
