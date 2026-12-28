using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Spider legs for the swarm agents nearest the camera: legs are only seen up close, so instead of a leg simulation per
/// agent a small pool of leg-only proxies follows the nearest agents of kinds whose prefab has a SpiderLegWalker. Each
/// proxy = a transform placed every frame exactly where the GPU draws the agent's body (Swarm: the tick's start / end
/// lerped, +Y = its up, +Z = its motion), this contact (walking a cell or flying) and a SpiderLegWalker with the
/// prefab's settings (copied), so the legs are the real thing (LegRenderer, GPU) on a body that isn't a GameObject.
/// A proxy that changes agent is switched off and on (its walker re-plants). An agent is its row *and* seed: a freed row
/// is reused by a newborn anywhere, and a proxy kept by row alone jumped to it with its feet left planted (legs
/// stretched long until they caught up). Cost: the pool's walkers (~1 µs each).
/// </summary>
public sealed class AgentLegs : MonoBehaviour, ISurfaceContact
{
    public bool OnSurface { get; set; }
    public Vector3 SurfaceNormal { get; set; }
    public Transform Surface { get; set; }
    [System.NonSerialized] public int agent = -1;
    [System.NonSerialized] public uint seed;      // the agent's identity: rows are reused by newborns anywhere

    /// <summary>The pool, per kind (null = that kind has no legs).</summary>
    public sealed class Pool
    {
        readonly List<AgentLegs>[] _byKind;
        readonly GameObject[] _prefabs;
        readonly Transform _root;
        readonly Dictionary<int, AgentLegs> _assigned = new Dictionary<int, AgentLegs>();
        readonly List<AgentLegs> _free = new List<AgentLegs>();

        public Pool(GameObject[] kinds, int perKind)
        {
            _prefabs = kinds;
            _byKind = new List<AgentLegs>[kinds.Length];
            _root = PlayObjects.Make("Agent Legs", HideFlags.HideAndDontSave).transform;
            for (int k = 0; k < kinds.Length; k++)
            {
                SpiderLegWalker source = kinds[k] ? kinds[k].GetComponentInChildren<SpiderLegWalker>(true) : null;
                if (!source) continue;
                _byKind[k] = new List<AgentLegs>(perKind);
                for (int i = 0; i < perKind; i++) _byKind[k].Add(Make(kinds[k].transform, source));
            }
        }

        // A proxy: root (the agent's pose, the contact) -> hub where the prefab's walker body sits -> the walker.
        AgentLegs Make(Transform prefabRoot, SpiderLegWalker source)
        {
            var go = new GameObject("Agent legs") { hideFlags = HideFlags.HideAndDontSave }; // static-ok: a child of the PlayObjects root, destroyed with it
            go.transform.SetParent(_root, false);
            go.SetActive(false);
            AgentLegs legs = go.AddComponent<AgentLegs>();
            Transform hubSource = source.body ? source.body : source.transform;
            var hub = new GameObject("hub").transform;
            hub.SetParent(go.transform, false);
            hub.localPosition = prefabRoot.InverseTransformPoint(hubSource.position);
            hub.localRotation = Quaternion.Inverse(prefabRoot.rotation) * hubSource.rotation;
            SpiderLegWalker walker = hub.gameObject.AddComponent<SpiderLegWalker>();
            JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(source), walker); // every setting (+ the leg material)
            walker.body = hub;
            walker.legMaterial = source.legMaterial;
            return legs;
        }

        /// <summary>Which agents get legs: 'wanted' = (agent, kind) nearest first. Others' proxies are released.</summary>
        public void Assign(List<(int agent, int kind, uint seed)> wanted)
        {
            _keep.Clear();
            foreach ((int agent, int kind, uint seed) in wanted) _keep[agent] = seed;
            _drop.Clear();
            foreach (var pair in _assigned)
                if (!_keep.TryGetValue(pair.Key, out uint seed) || seed != pair.Value.seed) _drop.Add(pair.Key); // gone, or its row reused
            foreach (int agent in _drop)
            {
                AgentLegs legs = _assigned[agent];
                _assigned.Remove(agent);
                legs.agent = -1;
                legs.gameObject.SetActive(false);
            }
            foreach ((int agent, int kind, uint seed) in wanted)
            {
                if (_assigned.ContainsKey(agent) || kind < 0 || kind >= _byKind.Length || _byKind[kind] == null) continue;
                AgentLegs legs = null;
                foreach (AgentLegs l in _byKind[kind]) if (l.agent < 0) { legs = l; break; }
                if (!legs) continue; // pool full for this kind: farther ones go without
                legs.agent = agent;
                legs.seed = seed;
                _assigned[agent] = legs;
            }
        }

        readonly Dictionary<int, uint> _keep = new Dictionary<int, uint>();
        readonly List<int> _drop = new List<int>();

        /// <summary>The proxy following the agent in row 'agent' with this 'seed', or null.</summary>
        public AgentLegs For(int agent, uint seed) => _assigned.TryGetValue(agent, out AgentLegs legs) && legs.seed == seed ? legs : null;

        public IEnumerable<AgentLegs> Assigned => _assigned.Values;

        public void Destroy()
        {
            if (_root) Object.Destroy(_root.gameObject);
            _assigned.Clear();
        }
    }

    /// <summary>Puts the proxy on its agent this frame (switching it on, its walker re-planting, if it just got one).</summary>
    public void Place(Vector3 position, Quaternion rotation, bool walking, Vector3 normal, Transform surface)
    {
        transform.SetPositionAndRotation(position, rotation);
        OnSurface = walking && surface;
        SurfaceNormal = normal;
        Surface = OnSurface ? surface : null;
        if (!gameObject.activeSelf) gameObject.SetActive(true);
    }
}
