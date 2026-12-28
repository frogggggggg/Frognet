using UnityEngine;

/// <summary>
/// A group of swarm followers as one agent in command mode: a Selectable (category Agent, kind "Swarm") boxed round the
/// whole group (its bounds from Swarm's per-group pass each tick) and an ICommandable whose order becomes the group's
/// goal (Swarm.Order): the followers fly there and rest on cells near it; no order = back with the player. Made and
/// removed by Swarm as groups gain / lose members; a child of the swarm's object (gone with it).
/// </summary>
public sealed class AgentSquad : MonoBehaviour, ICommandable
{
    [System.NonSerialized] public int group, members;
    [System.NonSerialized] public Bounds bounds;

    public void Order(Transform goal, CommandBoard.Job job) => Swarm.Order(group, goal);

    public static AgentSquad Make(Transform parent, int group)
    {
        var go = new GameObject("Swarm squad " + group);
        go.transform.SetParent(parent, false);
        AgentSquad squad = go.AddComponent<AgentSquad>();
        squad.group = group;
        Selectable s = Selectable.Add(go, Selectable.Category.Agent, "Swarm");
        s.customBounds = () => squad.bounds;
        return squad;
    }
}
