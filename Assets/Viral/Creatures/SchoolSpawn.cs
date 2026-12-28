using UnityEngine;

/// <summary>
/// A WorldStreamer pick that is a whole school: spawning its record adds <see cref="count"/> agents of
/// <see cref="kind"/> (a <see cref="SchoolKind"/> prefab in <c>ViralBuildAssets.agentKinds</c>) in a ball of
/// <see cref="radius"/> round the spot, all heading one way (Swarm.AddSchool), and no GameObject. Its members stream
/// on one anchor (Swarm.Anchors.cs), which streams and saves as this record (its AnchorState), never its members.
/// </summary>
public class SchoolSpawn : MonoBehaviour
{
    [Tooltip("The schooling kind's prefab (also in ViralBuildAssets.agentKinds).")] public GameObject kind;
    public Vector2Int count = new Vector2Int(40, 120);
    [Min(0.5f), Tooltip("Ball the school starts in (m).")] public float radius = 8f;

    /// <summary>The school, as agents on one wandering anchor, round 'at' (seeded: the same record makes the same
    /// school). 'state' (JSON AnchorState, from a stashed / saved anchor): its count and swim come back.</summary>
    public void Spawn(Vector3 at, Vector3 velocity, int seed, string state = null)
    {
        int k = kind ? Swarm.KindOf(kind.name) : -1;
        if (k < 0 || !NetIds.Authority) return; // a client: the host's schools come over the network (Swarm.ApplyAnchor)
        var rng = new System.Random(seed);
        int n = rng.Next(Mathf.Min(count.x, count.y), Mathf.Max(count.x, count.y) + 1);
        AnchorState? saved = null;
        if (!string.IsNullOrEmpty(state)) { var st = JsonUtility.FromJson<AnchorState>(state); if (st.count > 0) saved = st; }
        Swarm.AddSchool(k, at, velocity, n, radius, (uint)seed, name.Replace("(Clone)", ""), saved);
    }
}
