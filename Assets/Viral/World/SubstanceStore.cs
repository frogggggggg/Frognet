using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>How a loose lump of a substance looks (cytoplasm, a chunk's core, a stream into the virus), drawn by
/// World/SubstanceLook.hlsl; one shape per kind so they read apart: Chunk (unknown), Honey (ATP: liquid drops), Bubble
/// (O2), Crystal (glucose: hexagonal ring), Coil (protein: folded chain of beads). A new look: add it there once.</summary>
public enum SubstanceLook { Chunk, Honey, Bubble, Crystal, Coil }

/// <summary>A kind of material a virus or a cell can carry. Plain data: stores match substances by
/// <see cref="name"/>; known ones are in <see cref="SubstanceCatalog"/>.</summary>
[Serializable]
public class Substance
{
    [Tooltip("Full name, shown in the stores. Slots match substances by it.")] public string name = "GLUCOSE";
    [Tooltip("Short code for tight labels.")] public string code = "GLU";
    public Color color = new Color(1f, 0.95f, 0.86f);
    public SubstanceLook look;
}

/// <summary>The substances the game knows by name: the truth for colour + look (chunk prefabs take theirs from it).
/// No reds (red blood cells are red). An unknown name gets a plain grey one. A new substance = one line in Known.</summary>
public static class SubstanceCatalog
{
    public const string ATP = "ATP", Oxygen = "OXYGEN", Glucose = "GLUCOSE", Protein = "PROTEIN";

    static readonly Dictionary<string, Substance> s_known = Known();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() // back to just the known ones (fresh copies; made-up grey ones dropped)
    {
        s_known.Clear();
        foreach (KeyValuePair<string, Substance> kv in Known()) s_known.Add(kv.Key, kv.Value);
    }

    static Dictionary<string, Substance> Known() => new Dictionary<string, Substance>
    {
        { ATP, new Substance { name = ATP, code = "ATP", color = new Color(1f, 0.74f, 0.2f), look = SubstanceLook.Honey } },
        { Oxygen, new Substance { name = Oxygen, code = "O2", color = new Color(0.55f, 0.85f, 1f), look = SubstanceLook.Bubble } },
        { Glucose, new Substance { name = Glucose, code = "GLU", color = new Color(1f, 0.97f, 0.74f), look = SubstanceLook.Crystal } },
        { Protein, new Substance { name = Protein, code = "PRO", color = new Color(1f, 0.46f, 0.1f), look = SubstanceLook.Coil } },
    };

    /// <summary>Whether 'name' is one of the catalog's own (not a made-up grey one).</summary>
    public static bool Knows(string name) => name == ATP || name == Oxygen || name == Glucose || name == Protein;

    /// <summary>The substance called 'name' (shared: don't edit it).</summary>
    public static Substance Find(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (s_known.TryGetValue(name, out Substance s)) return s;
        return s_known[name] = new Substance { name = name, code = name.Length > 3 ? name.Substring(0, 3) : name, color = new Color(0.7f, 0.75f, 0.8f) };
    }

    /// <summary>A copy to edit (recipes' costs...).</summary>
    public static Substance Copy(string name)
    {
        Substance s = Find(name);
        return new Substance { name = s.name, code = s.code, color = s.color, look = s.look };
    }
}

/// <summary>One store slot (a virus's tube, a cell's store): one substance at a time up to the store's capacity; an
/// emptied slot is free again.</summary>
[Serializable]
public class StoreSlot
{
    public string substance = "", code = "";
    public Color color = Color.white;
    public float amount;
    public bool Empty => amount <= 1e-4f || string.IsNullOrEmpty(substance);
    public bool Holds(Substance s) => s != null && Holds(s.name);
    public bool Holds(string name) => !Empty && substance == name;

    public void Clear()
    {
        amount = 0f;
        substance = code = "";
    }
}

/// <summary>The rules every store follows (VirusInventory's tubes, CellInterior's stores): a row of slots, each one
/// substance up to 'capacity'. Adding tops up slots already holding it, then takes empty ones; taking empties the last
/// slot first. No allocations.</summary>
public static class Stores
{
    /// <summary>Units in one bar (a full store slot): what the player counts in. Everything shown (costs, stores, the
    /// console) is in bars: 1, 1/2, 1 3/4. The stores keep units underneath.</summary>
    public const float Bar = 100f;

    /// <summary>'units' as bars, the way the player reads them: whole bars and a simple fraction ("2", "1/2", "1 3/4").
    /// Exact halves, thirds and quarters stay exact (costs); anything else goes to the quarter below (what you have) or,
    /// 'up', above (what's still needed); a trace under a quarter reads "~0".</summary>
    public static string Bars(float units, bool up = false)
    {
        float b = Mathf.Max(0f, units / Bar);
        int whole = Mathf.FloorToInt(b + 1e-3f), num = 0, den = 1;
        float f = b - whole;
        if (f > 1e-3f)
        {
            for (int d = 2; d <= 4 && num == 0; d++)
            {
                float k = f * d;
                if (Mathf.Abs(k - Mathf.Round(k)) < 1e-2f) { num = Mathf.RoundToInt(k); den = d; }
            }
            if (num == 0)
            {
                num = up ? Mathf.CeilToInt(f * 4f - 1e-3f) : Mathf.FloorToInt(f * 4f + 1e-3f);
                den = 4;
                if (num == 2) { num = 1; den = 2; }
            }
            if (num >= den) { whole++; num = 0; }
        }
        if (num == 0) return whole == 0 && b > 1e-4f ? "~0" : whole.ToString();
        return whole > 0 ? whole + " " + num + "/" + den : num + "/" + den;
    }

    public static float Add(List<StoreSlot> slots, float capacity, Substance s, float amount)
    {
        if (s == null || amount <= 0f) return 0f;
        float left = amount;
        for (int pass = 0; pass < 2 && left > 0f; pass++)
            for (int i = 0; i < slots.Count && left > 0f; i++)
            {
                StoreSlot slot = slots[i];
                if (pass == 0 ? !slot.Holds(s) : !slot.Empty) continue;
                if (slot.Empty)
                {
                    slot.substance = s.name;
                    slot.code = s.code;
                    slot.color = s.color;
                    slot.amount = 0f;
                }
                float put = Mathf.Min(left, capacity - slot.amount);
                if (put <= 0f) continue;
                slot.amount += put;
                left -= put;
            }
        return amount - left;
    }

    /// <summary>Removes up to 'amount' of the named substance (last slot first); returns how much came out.</summary>
    public static float Take(List<StoreSlot> slots, string substance, float amount)
    {
        float left = amount;
        for (int i = slots.Count - 1; i >= 0 && left > 0f; i--)
        {
            StoreSlot slot = slots[i];
            if (!slot.Holds(substance)) continue;
            float got = Mathf.Min(left, slot.amount);
            slot.amount -= got;
            left -= got;
            if (slot.amount <= 1e-4f) slot.Clear();
        }
        return amount - left;
    }

    public static float Total(List<StoreSlot> slots, string substance)
    {
        float sum = 0f;
        foreach (StoreSlot slot in slots) if (slot.Holds(substance)) sum += slot.amount;
        return sum;
    }

    /// <summary>How much more of the named substance fits (its slots' headroom plus every empty slot).</summary>
    public static float Room(List<StoreSlot> slots, float capacity, string substance)
    {
        float room = 0f;
        foreach (StoreSlot slot in slots)
            if (slot.Empty) room += capacity;
            else if (slot.substance == substance) room += Mathf.Max(0f, capacity - slot.amount);
        return room;
    }

    /// <summary>The slot 's' flows into next: one holding it with room, else an empty one (-1 none).</summary>
    public static int SlotFor(List<StoreSlot> slots, float capacity, Substance s)
    {
        if (s == null) return -1;
        for (int i = 0; i < slots.Count; i++) if (slots[i].Holds(s) && slots[i].amount < capacity - 1e-4f) return i;
        for (int i = 0; i < slots.Count; i++) if (slots[i].Empty) return i;
        return -1;
    }

    /// <summary>Exactly 'count' slots.</summary>
    public static void Fit(List<StoreSlot> slots, int count)
    {
        while (slots.Count < count) slots.Add(new StoreSlot());
        if (slots.Count > count) slots.RemoveRange(count, slots.Count - count);
    }
}
