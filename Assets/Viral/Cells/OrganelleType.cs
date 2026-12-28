using System;
using UnityEngine;

/// <summary>An amount of a substance, by name (SubstanceCatalog).</summary>
[Serializable]
public struct SubstanceAmount
{
    public string substance;
    [Min(0f)] public float amount;
}

/// <summary>
/// A kind of organelle: turns inputs into outputs from its cell's stores, one cycle every cycleSeconds per organelle
/// (mitochondrion: glucose + oxygen -> ATP). No inputs = only produces; no outputs = only consumes. New organelle = new
/// asset, allowed in a CellProfile; drawn by CellInteriorView (shape picks the shader's outline and pattern).
/// </summary>
[CreateAssetMenu(menuName = "Viral/Organelle Type")]
public class OrganelleType : ScriptableObject
{
    public enum Shape { Mitochondrion, Vesicle, Ribosome }

    public string displayName = "MITOCHONDRION";
    public string code = "MIT";
    public Color color = new Color(0.4f, 0.92f, 0.62f);
    public Shape shape;
    [Min(0.01f), Tooltip("Body size, as a share of the cell's radius.")] public float size = 0.12f;
    public SubstanceAmount[] inputs = new SubstanceAmount[0];
    public SubstanceAmount[] outputs = new SubstanceAmount[0];
    [Min(0.1f), Tooltip("Seconds per cycle, per organelle.")] public float cycleSeconds = 10f;
}
