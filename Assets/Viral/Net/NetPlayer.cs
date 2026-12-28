using System;
using System.Collections.Generic;
using System.Reflection;
using PurrNet;
using UnityEngine;
using Object = UnityEngine.Object;

/// <summary>
/// A session's player (Prefabs/PlayerNet: the Virus prefab + OrganismPrediction, PredictedTransform and this), spawned by
/// PurrDiction's PredictedPlayerSpawner for every player on every machine. Its controls (VirusMovement, the rope, the
/// drill, the focus sweep, the world button) come disabled; once its owner is known:
/// <list type="bullet">
/// <item>Yours: it takes the scene player's place (camera rigs and screens copied over, every scene reference to the
/// scene player moved to it: <see cref="PlayerSwap"/>), the scene player is switched off, its controls switched on.</item>
/// <item>Someone else's: its controls are removed; it stays an Organism the prediction steps, with legs and looks.</item>
/// </list>
/// Leaving the session gives the scene player back where yours was. Notes: Net/CLAUDE.md (PurrDiction).
/// </summary>
[DefaultExecutionOrder(-200)]
public sealed class NetPlayer : MonoBehaviour
{
    /// <summary>Only the owner's (input, camera, its own tools).</summary>
    static readonly Type[] LocalOnly = { typeof(VirusMovement), typeof(FocusSweep), typeof(WorldButton) };
    /// <summary>Off in the prefab; on for the owner and, as puppets following that player's state, for everyone else.</summary>
    static readonly Type[] Shown = { typeof(VirusRope), typeof(InjectionDrill) };

    public static readonly List<NetPlayer> All = new List<NetPlayer>(); // static-ok: cleared in ResetStatics; enabled ones

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => All.Clear();

    OrganismPrediction _p;
    bool _settled;
    GameObject _scenePlayer;

    public PlayerID? Owner => _p ? _p.owner : null;
    /// <summary>What's drawn: PredictedTransform's smoothed view (else the root).</summary>
    public Transform View => TryGetComponent(out PurrNet.Prediction.PredictedTransform pt) && pt.graphics ? pt.graphics : transform;
    Organism _organism;
    /// <summary>This player's body (a real Organism on every machine).</summary>
    public Organism Organism => _organism ? _organism : _organism = GetComponent<Organism>();

    /// <summary>For the status line: owner, PurrDiction id, manager, driven, settled.</summary>
    public string Describe() =>
        $"{name}: owner {(_p && _p.owner.HasValue ? _p.owner.Value.ToString() : "none")}, mine {Mine}, " +
        $"manager {(_p && _p.predictionManager ? "yes" : "no")}, id {(_p ? _p.id.ToString() : "-")}, " +
        $"driven {(TryGetComponent(out Organism o) && o.Driven)}, at {transform.position}, state {(o && o.Current != null ? o.Current.GetType().Name : "-")}, " +
        $"restores {(_p ? _p.Restores : 0)} (empty {(_p ? _p.EmptyRestores : 0)}, size {(_p ? _p.LastSize : 0)}){Legs()}";

    // Its legs in the air: the swim (through the blood) they trail against, and its angle to the body's axis.
    string Legs()
    {
        SpiderLegWalker w = GetComponentInChildren<SpiderLegWalker>();
        if (!w) return "";
        Vector3 swim = w.LastSwim;
        return $", legs swim {swim.magnitude:F1} m/s at {Vector3.Angle(swim, w.Up):F0} deg to the body's up";
    }
    public bool Mine => _p && _p.isOwner;

    /// <summary>The session player owned by 'player' here, or null.</summary>
    public static NetPlayer Of(PlayerID player)
    {
        foreach (NetPlayer p in All) if (p && p.Owner == player) return p;
        return null;
    }

    void Awake() => _p = GetComponent<OrganismPrediction>();
    void OnEnable() => All.Add(this);
    void OnDisable() => All.Remove(this);

    void Update()
    {
        if (_settled || !_p || !_p.owner.HasValue) return; // PurrDiction gives the owner after Awake
        _settled = true;
        Debug.Log($"NetPlayer: {(_p.isOwner ? "mine" : "player " + _p.owner.Value)} at {transform.position}, scene player {(ScenePlayer() ? "found" : "missing")}");
        if (_p.isOwner) TakeOver();
        else Strip();
        BindViewHooks();
    }

    void BindViewHooks()
    {
        PurrNet.Prediction.PredictedTransform pt = GetComponent<PurrNet.Prediction.PredictedTransform>();
        if (Organism) Organism.OnResetViewInterpolation = pt ? () => { if (pt) pt.ResetInterpolation(); } : null;
        Transform view = View;
        if (view != transform)
            foreach (InjectionDrill d in GetComponentsInChildren<InjectionDrill>(true))
                if (!d.virus || d.virus == transform) d.virus = view;
    }

    void TakeOver()
    {
        VirusMovement mine = GetComponent<VirusMovement>();
        VirusMovement scene = ScenePlayer();
        if (scene && mine)
        {
            // Scene-side things a prefab can't reference, and the screens already made.
            mine.cameraTransform = scene.cameraTransform;
            mine.cameraRigs = scene.cameraRigs;
            // Not the focus events: the prefab's own point at its own FocusSweep; the scene player's pointed at its sweep,
            // on the object that goes inactive here (focus mode in a session showed no blue screen).
            mine.ropeMenu = scene.ropeMenu; mine.headView = scene.headView; mine.inventoryView = scene.inventoryView;
            mine.cellReadout = scene.cellReadout; mine.nucleusView = scene.nucleusView;
            // What you carry (stores, ring, genes) comes with you: their data copied before the references move.
            CarryOver(scene, mine);
            _scenePlayer = scene.gameObject;
            _scenePlayer.SetActive(false);
            PlayerSwap.Retarget(_scenePlayer, gameObject);
        }
        SetLocal(true);
        // The cameras follow the smoothed view (PredictedTransform's graphics), not the physics root stepping at 50 Hz.
        Transform view = TryGetComponent(out PurrNet.Prediction.PredictedTransform pt) && pt.graphics ? pt.graphics : null;
        foreach (UniversalCamera cam in FindObjectsByType<UniversalCamera>(FindObjectsSortMode.None))
        {
            if (view && cam.target == transform) cam.target = view;
            cam.Teleport();
        }
        // So does the F prompt: on the root it stepped at the tick rate while the camera and body glided ("spazzing").
        foreach (WorldButton b in GetComponentsInChildren<WorldButton>(true))
            if (view && b.followPoint == transform) b.followPoint = view;
    }

    // A player's own things (Genome, VirusInventory: components on its root) copied from one player to another.
    static void CarryOver(Component from, Component to)
    {
        Genome g = Genome.Of(to);
        VirusInventory inv = VirusInventory.Of(to);
        if (from.GetComponentInChildren<Genome>(true) is Genome fg && fg) JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(fg), g);
        if (from.GetComponentInChildren<VirusInventory>(true) is VirusInventory fi && fi) JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(fi), inv);
    }

    void Strip()
    {
        foreach (Type t in LocalOnly)
            foreach (Component c in GetComponentsInChildren(t, true)) Destroy(c);
        // Its rope: a puppet of its owner's (NetRopes), pulling nothing; its drill follows its focus state.
        foreach (VirusRope rope in GetComponentsInChildren<VirusRope>(true)) rope.puppet = true;
        foreach (Type t in Shown)
            foreach (Component c in GetComponentsInChildren(t, true))
                if (c is Behaviour b) b.enabled = true;
        tag = "Untagged"; // the cameras find the player by tag
    }

    void SetLocal(bool on)
    {
        foreach (Type t in Shown)
            foreach (Component c in GetComponentsInChildren(t, true))
                if (c is Behaviour b) b.enabled = on;
        foreach (Type t in LocalOnly)
            foreach (Component c in GetComponentsInChildren(t, true))
                if (c is Behaviour b) b.enabled = on;
    }

    // The scene's own player (not a session one), active or not.
    static VirusMovement ScenePlayer()
    {
        foreach (VirusMovement v in FindObjectsByType<VirusMovement>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (!v.GetComponent<NetPlayer>()) return v;
        return null;
    }

    /// <summary>Another player's ropes as they are on its machine (NetRopes).</summary>
    public void ShowRopes(string json)
    {
        VirusRope rope = GetComponentInChildren<VirusRope>(true);
        if (!rope || !rope.puppet || string.IsNullOrEmpty(json)) return;
        rope.UpdatePuppet(JsonUtility.FromJson<VirusRope.Save>(json));
    }

    /// <summary>The session ended: the scene player comes back where this one is, with its references.</summary>
    public void GiveBack()
    {
        if (!_scenePlayer) return;
        _scenePlayer.transform.SetPositionAndRotation(transform.position, transform.rotation);
        CarryOver(this, _scenePlayer.transform);
        _scenePlayer.SetActive(true);
        PlayerSwap.Retarget(gameObject, _scenePlayer);
        SetLocal(false);
        _scenePlayer = null;
        foreach (UniversalCamera cam in FindObjectsByType<UniversalCamera>(FindObjectsSortMode.None)) cam.Teleport();
    }

    public static void GiveBackAll()
    {
        foreach (NetPlayer p in All.ToArray()) if (p) p.GiveBack();
    }

    void OnDestroy()
    {
        if (_organism) _organism.OnResetViewInterpolation = null;
        GiveBack();
    }
}

/// <summary>
/// Moves every scene reference to one object (and its children / components) over to the matching parts of another
/// (same relative path, same component type): how a spawned player takes the scene player's place without each system
/// knowing (camera targets, HUDs, the console's player, a system's cached player...). One reflection pass over the
/// scene's MonoBehaviours' instance fields (Object, arrays and lists of them); field lists cached per type. Cost: a few ms, once per swap.
/// </summary>
public static class PlayerSwap
{
    static readonly Dictionary<Type, FieldInfo[]> s_fields = new Dictionary<Type, FieldInfo[]>(); // static-ok: reflection cache

    public static void Retarget(GameObject from, GameObject to)
    {
        if (!from || !to) return;
        var map = new Dictionary<Object, Object>();
        foreach (Transform t in from.GetComponentsInChildren<Transform>(true))
        {
            Transform match = Match(from.transform, t, to.transform);
            if (!match) continue;
            map[t.gameObject] = match.gameObject;
            var seen = new Dictionary<Type, int>();
            foreach (Component c in t.GetComponents<Component>())
            {
                if (!c) continue;
                Type type = c.GetType();
                seen.TryGetValue(type, out int k);
                seen[type] = k + 1;
                Component[] there = match.GetComponents(type);
                if (k < there.Length) map[c] = there[k];
            }
        }
        foreach (MonoBehaviour mb in Object.FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (!mb || mb.transform.IsChildOf(from.transform) || mb.transform.IsChildOf(to.transform)) continue;
            foreach (FieldInfo f in FieldsOf(mb.GetType())) Swap(mb, f, map);
        }
    }

    static Transform Match(Transform fromRoot, Transform t, Transform toRoot)
    {
        if (t == fromRoot) return toRoot;
        var path = new List<string>();
        for (Transform x = t; x && x != fromRoot; x = x.parent) path.Add(x.name);
        path.Reverse();
        return toRoot.Find(string.Join("/", path));
    }

    static void Swap(object owner, FieldInfo f, Dictionary<Object, Object> map)
    {
        object v = f.GetValue(owner);
        switch (v)
        {
            case Object o when o && map.TryGetValue(o, out Object to):
                f.SetValue(owner, to);
                break;
            case Object[] array:
                for (int i = 0; i < array.Length; i++)
                    if (array[i] && map.TryGetValue(array[i], out Object to2) && f.FieldType.GetElementType().IsInstanceOfType(to2)) array[i] = to2;
                break;
            case System.Collections.IList list when !(v is Array):
                for (int i = 0; i < list.Count; i++)
                    if (list[i] is Object e && e && map.TryGetValue(e, out Object to3)) list[i] = to3;
                break;
        }
    }

    // Instance fields Unity would serialize that can hold an Object: Object types, arrays and lists of them.
    static FieldInfo[] FieldsOf(Type type)
    {
        if (s_fields.TryGetValue(type, out FieldInfo[] cached)) return cached;
        var list = new List<FieldInfo>();
        for (Type t = type; t != null && t != typeof(MonoBehaviour); t = t.BaseType)
            foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (f.IsInitOnly || f.IsLiteral) continue;
                Type ft = f.FieldType;
                // Single references: serialized ones and runtime caches (a system's cached player). Arrays / lists only when
                // serialized (scene references): runtime ones are registries (SimulationTicker's walkers): swapping an entry
                // there listed the new player's leg walker twice (ticked and drawn twice a frame: legs everywhere).
                bool serialized = !f.IsNotSerialized && (f.IsPublic || f.GetCustomAttribute<SerializeField>() != null);
                bool holds = typeof(Object).IsAssignableFrom(ft)
                             || (serialized && ft.IsArray && typeof(Object).IsAssignableFrom(ft.GetElementType()))
                             || (serialized && ft.IsGenericType && ft.GetGenericTypeDefinition() == typeof(List<>) && typeof(Object).IsAssignableFrom(ft.GetGenericArguments()[0]));
                if (holds) list.Add(f);
            }
        return s_fields[type] = list.ToArray();
    }
}
