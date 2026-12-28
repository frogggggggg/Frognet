using UnityEngine;

/// <summary>
/// Build dependencies for everything that's made in code. A build only ships the shaders, compute shaders and
/// prefabs that something in it references, so `Shader.Find` and the bootstraps' prefabs worked in the editor
/// and came back null in a build (no antibodies, legs, chunks, white cells, head view). This asset lives in
/// Resources (always shipped) and references them all; `Shader.Find` then finds them. Add new runtime-only
/// shaders / prefabs here.
/// </summary>
[CreateAssetMenu(menuName = "Viral/Build Assets")]
public class ViralBuildAssets : ScriptableObject
{
    public Shader[] shaders;
    public ComputeShader whiteBloodCellBake;
    [Tooltip("LegSimulation.compute: every SpiderLegWalker's legs (LegRenderer).")]
    public ComputeShader legSimulation;
    [Tooltip("FarField.compute: culls the far field's stand-ins (World/FarField).")]
    public ComputeShader farField;
    [Tooltip("Platelets.compute: places and culls the platelets (World/Platelets).")]
    public ComputeShader platelets;
    [Tooltip("SwarmCull.compute: culls swarm agents and picks their LOD every frame (Creatures/Swarm).")]
    public ComputeShader swarmCull;
    [Tooltip("Swarm agent kinds (Creatures/Swarm): each prefab's look (AgentLook) draws the agents of that kind; at most 4.")]
    public GameObject[] agentKinds;
    public GameObject whiteBloodCells;
    public GameObject resourceField;
    [Tooltip("Spawned into a game scene that has no WorldStreamer. Empty: the scene's own spawners build the world.")]
    public GameObject worldStreamer;
    [Tooltip("The network session's NetworkManager + transport (NetSession instantiates it).")] public GameObject network;
    [Tooltip("Pathogen prefabs a cell bursts out (CellInfection), found by name when no WorldStreamer spawns them.")]
    public GameObject[] pathogens;
    [Tooltip("What a cell without its own CellInterior profile is made of (hand-placed cells).")]
    public CellProfile defaultCellProfile;

    static ViralBuildAssets s_instance;
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        s_instance = null;
    }
    public static ViralBuildAssets Instance => s_instance ? s_instance : s_instance = Resources.Load<ViralBuildAssets>("ViralBuildAssets");

    /// <summary>A copy of a bootstrap prefab (null if it isn't assigned).</summary>
    public static T Spawn<T>(GameObject prefab, string name) where T : Component
    {
        if (!prefab || !prefab.GetComponent<T>()) return null;
        GameObject go = Instantiate(prefab);
        go.name = name;
        return go.GetComponent<T>();
    }
}

/// <summary>
/// GameObjects that code makes for one play session with DontSave / HideAndDontSave flags outlive leaving play mode,
/// and with domain reload off nothing re-runs their OnEnable: a bootstrap would find last session's object and skip
/// (Perf's request then waited forever). Make them here; each is destroyed at the next play start.
/// </summary>
public static class PlayObjects
{
    // Marked by name, not listed in a static: a script reload (edit mode, or mid-play) empties statics, never the objects.
    const string Mark = " [session]";

    public static GameObject Make(string name, HideFlags flags) => new GameObject(name + Mark) { hideFlags = flags };

    /// <summary>Destroys every self-made (DontSave) object carrying a T: found by type, not through a static, since an
    /// edit-mode script reload clears the statics but not the objects (a stale LegRenderer then ran beside the new one
    /// and the legs stopped animating). Call from T's SubsystemRegistration reset. Scene-placed ones are kept.</summary>
    public static void DestroyLeftovers<T>() where T : Component
    {
        foreach (T c in Resources.FindObjectsOfTypeAll<T>())
            if (c && (c.gameObject.hideFlags & HideFlags.DontSave) != 0) Object.DestroyImmediate(c.gameObject);
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        foreach (GameObject go in Resources.FindObjectsOfTypeAll<GameObject>())
            if (go && (go.hideFlags & HideFlags.DontSave) != 0 && go.name.EndsWith(Mark)) Object.DestroyImmediate(go);
    }
}
