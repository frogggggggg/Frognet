using UnityEngine;

/// <summary>
/// On a swarm kind's prefab (<c>ViralBuildAssets.agentKinds</c>): that kind <b>schools</b> (Swarm's
/// <c>Behaviour.School</c>; the user: "a fish flock type of motion", "split around you if they go through you"):
/// neighbours keep <see cref="spacing"/>, match heading and draw together, the school cruises a slow shared current at
/// <see cref="cruise"/>, parts round the player ahead of time (a course passing within <see cref="partRadius"/> steers
/// out to the side it already leans: the school splits and closes behind; by <see cref="shy"/>) and round cells, and
/// never lands.
/// Spawned a school at a time by <see cref="SchoolSpawn"/> (a WorldStreamer pick). Look: the prefab's own
/// (<see cref="AgentLook.FromPrefab"/>) at <see cref="size"/>, unless a subclass builds one (<c>AntibodySchool</c>).
/// </summary>
public class SchoolKind : MonoBehaviour
{
    [Min(0.01f), Tooltip("Drawn size: the look is scaled by this.")] public float size = 1f;
    [Min(0.1f), Tooltip("Cruising speed through the blood (m/s).")] public float cruise = 5f;
    [Min(0.1f), Tooltip("Distance kept from neighbours (m).")] public float spacing = 1.5f;
    [Range(0f, 1f), Tooltip("How much it parts round the player however slowly it moves (0: only when it rushes).")]
    public float shy = 1f;
    [Min(0f), Tooltip("Clear radius it steers round the player ahead of time (m; 0: no parting, only the startle).")]
    public float partRadius = 4f;
    [Tooltip("An immune school (antibodies): answers loud cells, comes at the player in sight, and members that reach it "
           + "become real antibodies (ImmuneSystem.Recruit). Hunters don't part round or shy from the player.")]
    public bool hunts;

    /// <summary>A look of its own (null: the prefab's renderers). Built once per kind; the swarm destroys it.</summary>
    public virtual AgentLook BuildLook() => null;
}
