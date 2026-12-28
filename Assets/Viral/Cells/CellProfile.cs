using System;
using UnityEngine;

/// <summary>
/// One cell type (red blood cell...): nucleus rule, organelle limit, allowed / starting organelles, stores, uptake from
/// the blood and upkeep. CellInterior rolls each cell from it once. No nucleus = no organelles. New cell type = new asset.
/// </summary>
[CreateAssetMenu(menuName = "Viral/Cell Profile")]
public class CellProfile : ScriptableObject
{
    public enum NucleusRule { Never, Chance, Always }

    [Serializable]
    public class OrganelleStart
    {
        public OrganelleType type;
        [Tooltip("How many it starts with once it has a nucleus (min, max; capped by the limit).")]
        public Vector2Int count = new Vector2Int(2, 3);
    }

    /// <summary>Taken from the blood at 'rate' / s until it holds 'upTo'.</summary>
    [Serializable]
    public class Uptake
    {
        public string substance = SubstanceCatalog.Oxygen;
        [Min(0f)] public float rate = 1f;
        [Min(0f)] public float upTo = 100f;
    }

    /// <summary>Spent by the cell itself at 'rate' / s, out through the membrane. Every output needs a sink: with none,
    /// ATP filled the free slots and the mitochondria stopped for good.</summary>
    [Serializable]
    public class Upkeep
    {
        public string substance = SubstanceCatalog.ATP;
        [Min(0f)] public float rate = 1f;
    }

    [Serializable]
    public class StartAmount
    {
        public string substance = SubstanceCatalog.Oxygen;
        [Tooltip("Rolled between x and y.")] public Vector2 amount = new Vector2(20f, 60f);
    }

    public string displayName = "CELL";
    public string code = "CEL";

    [Header("Nucleus")]
    public NucleusRule nucleus = NucleusRule.Always;
    [Range(0f, 1f)] public float nucleusChance = 0.03f;
    [Min(0), Tooltip("Organelles a nucleus allows (min, max; rolled).")]
    public Vector2Int organelleLimit = new Vector2Int(5, 5);
    [Tooltip("Organelles it may hold, and how many it starts with.")]
    public OrganelleStart[] organelles = new OrganelleStart[0];

    [Header("Stores")]
    [Min(0)] public int slots = 4;
    [Min(1f), Tooltip("Units one slot holds.")] public float capacity = 100f;
    public StartAmount[] startWith = new StartAmount[0];
    public Uptake[] uptake = new Uptake[0];
    public Upkeep[] upkeep = new Upkeep[0];

    /// <summary>An allowed organelle type by name (null: not allowed / none).</summary>
    public OrganelleType Organelle(string name)
    {
        foreach (OrganelleStart o in organelles)
            if (o != null && o.type && o.type.name == name) return o.type;
        return null;
    }

    // By reference: asking each type's name (Object.name) made two strings per organelle per spawned cell.
    public bool Allows(OrganelleType type)
    {
        if (!type) return false;
        foreach (OrganelleStart o in organelles) if (o != null && o.type == type) return true;
        return false;
    }
}
