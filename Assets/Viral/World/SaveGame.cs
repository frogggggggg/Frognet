using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

/// <summary>
/// Save slots, JSON in persistentDataPath/Saves/slotN.json: the player (pose, velocity, IWorldStates, stores, ring,
/// genes), the world (WorldStreamer.Capture), hand-placed scene objects, antibodies, ropes, the command board. Cross
/// references go by SaveRef, resolved once their target is back, hence the load order: player out of trouble, world,
/// scene objects, player state, antibodies, ropes, board, cameras. New state: IWorldState on the component, or a
/// manager's Capture / Restore pair called here.
/// </summary>
public static class SaveGame
{
    public const int Slots = 3;

    [Serializable]
    class SaveFile
    {
        public int version = 2;
        public string scene, savedAt;
        public PlayerData player = new PlayerData();
        public WorldStreamer.WorldSave world;
        public List<SceneObject> sceneObjects;
        public ImmuneSystem.Save immune;
        public VirusRope.Save ropes;
        public CommandBoard.SavedPlan board;
    }

    [Serializable]
    class PlayerData
    {
        public Vector3 position, velocity;
        public Quaternion rotation = Quaternion.identity;
        public List<string> stateKeys, states;
        public List<StoreSlot> slots = new List<StoreSlot>();
        public List<VirusInventory.Mount> ring = new List<VirusInventory.Mount>();
        public List<Genome.Gene> genes = new List<Genome.Gene>();
        public int selected = -1;
    }

    // A hand-placed object (SaveRef "s:...") that has a Rigidbody, a Surface or an IWorldState.
    [Serializable]
    class SceneObject
    {
        public string at;
        public Vector3 position, scale, velocity, spin;
        public Quaternion rotation = Quaternion.identity;
        public List<string> stateKeys, states;
    }

    public static string Folder => Path.Combine(Application.persistentDataPath, "Saves");
    public static string PathOf(int slot) => Path.Combine(Folder, $"slot{slot + 1}.json");
    public static bool Exists(int slot) => File.Exists(PathOf(slot));
    /// <summary>"2026-09-25  14:02" for a used slot, "EMPTY" for a free one.</summary>
    public static string Describe(int slot) => Exists(slot) ? File.GetLastWriteTime(PathOf(slot)).ToString("yyyy-MM-dd  HH:mm") : "EMPTY";

    public static bool Save(int slot, out string message)
    {
        VirusMovement player = VirusMovement.Local;
        if (!player) { message = "NO PLAYER"; return false; }
        Organism o = player.Organism;
        if (WhiteBloodCells.Captured(o)) { message = "CAN'T SAVE WHILE BEING DIGESTED"; return false; }

        var file = new SaveFile
        {
            scene = SceneManager.GetActiveScene().name,
            savedAt = DateTime.Now.ToString("o"),
            immune = ImmuneSystem.Capture(), // first: it settles the antibody order SaveRef counts in
            board = CommandBoard.Capture(),
            ropes = player.rope ? player.rope.Capture() : null,
            world = WorldStreamer.Instance ? WorldStreamer.Instance.Capture() : null,
            sceneObjects = CaptureScene(),
        };
        PlayerData p = file.player;
        p.position = o.transform.position;
        p.rotation = o.transform.rotation;
        if (o.Rb && !o.Rb.isKinematic) p.velocity = o.Rb.linearVelocity;
        WorldStates.Capture(o.gameObject, ref p.stateKeys, ref p.states);
        p.slots.AddRange(player.Inventory.Slots);
        p.ring.AddRange(player.Inventory.ring);
        Genome genome = Genome.Of(player);
        p.genes.AddRange(genome.genes);
        p.selected = genome.Selected;

        try
        {
            Directory.CreateDirectory(Folder);
            string path = PathOf(slot), temp = path + ".tmp";
            File.WriteAllText(temp, JsonUtility.ToJson(file));
            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path); // a crash mid-write leaves the old save whole
        }
        catch (Exception e)
        {
            Debug.LogException(e);
            message = "SAVE FAILED: " + e.Message.ToUpperInvariant();
            return false;
        }
        message = $"SAVED TO SLOT {slot + 1}";
        return true;
    }

    public static bool Load(int slot, out string message)
    {
        if (!Exists(slot)) { message = $"SLOT {slot + 1} IS EMPTY"; return false; }
        SaveFile file;
        try { file = JsonUtility.FromJson<SaveFile>(File.ReadAllText(PathOf(slot))); }
        catch (Exception e)
        {
            Debug.LogException(e);
            message = "LOAD FAILED: " + e.Message.ToUpperInvariant();
            return false;
        }
        if (file?.player == null) { message = "SAVE IS DAMAGED"; return false; }
        if (file.scene != SceneManager.GetActiveScene().name) { message = $"SAVE IS FROM {file.scene.ToUpperInvariant()}"; return false; }
        VirusMovement player = VirusMovement.Local;
        if (!player) { message = "NO PLAYER"; return false; }
        Organism o = player.Organism;
        PlayerData p = file.player;

        // Let go of the old world first: anything holding the player, its ropes, the surface it stands on.
        WhiteBloodCells.Free(o, p.position);
        if (o.grounded.surface.Attached) o.grounded.surface.Detach(Vector3.zero);
        if (player.rope) player.rope.ClearAllRopes();
        Place(o.transform, p.position, p.rotation);
        o.Halt();
        if (o.Rb && !o.Rb.isKinematic) o.Rb.linearVelocity = p.velocity;
        Physics.SyncTransforms();

        // The world round the player, then everything that points into it.
        if (WorldStreamer.Instance && file.world != null) WorldStreamer.Instance.Restore(file.world);
        if (file.sceneObjects != null) RestoreScene(file.sceneObjects);
        Physics.SyncTransforms();

        WorldStates.Apply(o.gameObject, p.stateKeys, p.states); // lands it back on what it stood on
        player.Inventory.Restore(p.slots, p.ring);
        Genome genome = Genome.Of(player);
        genome.Select(-1);
        genome.genes = new List<Genome.Gene>(p.genes);
        genome.Select(p.selected);

        ImmuneSystem.Restore(file.immune);
        if (player.rope && file.ropes != null) player.rope.Restore(file.ropes);
        CommandBoard.Restore(file.board);
        foreach (UniversalCamera cam in Object.FindObjectsByType<UniversalCamera>(FindObjectsSortMode.None)) cam.Teleport();
        message = $"LOADED SLOT {slot + 1}";
        return true;
    }

    // Transform and its Rigidbody (if any) together.
    static void Place(Transform t, Vector3 position, Quaternion rotation)
    {
        t.SetPositionAndRotation(position, rotation);
        if (!t.TryGetComponent(out Rigidbody rb)) return;
        rb.position = position;
        rb.rotation = rotation;
    }

    // ---------------- hand-placed scene objects ----------------

    // The scene's own objects a save keeps: anything with a Rigidbody, a Surface or an IWorldState that isn't
    // streamed, the player or an antibody (saved on their own); one per Rigidbody / Surface owner.
    static List<GameObject> SceneOwners()
    {
        var found = new List<GameObject>();
        var seen = new HashSet<GameObject>();
        Scene scene = SceneManager.GetActiveScene();
        void Consider(Component c)
        {
            GameObject go = c.gameObject;
            if (go.scene != scene || !seen.Add(go)) return;
            if (go.GetComponentInParent<Surface>(true) is Surface ws && ws.isVesselWall) return;
            if (!go.GetComponentInParent<WorldEntity>(true) && !go.GetComponentInParent<VirusMovement>(true) && !go.GetComponentInParent<Antibody>(true))
                found.Add(go);
        }
        foreach (Rigidbody rb in Object.FindObjectsByType<Rigidbody>(FindObjectsSortMode.None)) Consider(rb);
        foreach (Surface s in Object.FindObjectsByType<Surface>(FindObjectsSortMode.None))
            if (!s.isVesselWall) Consider(s.GetComponentInParent<Rigidbody>() is Rigidbody rb && rb ? rb : s);
        foreach (MonoBehaviour m in Object.FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
            if (m is IWorldState && !m.GetComponentInParent<Rigidbody>() && !m.GetComponent<Surface>()) Consider(m);
        return found;
    }

    static List<SceneObject> CaptureScene()
    {
        var list = new List<SceneObject>();
        foreach (GameObject go in SceneOwners())
        {
            Transform t = go.transform;
            if (CellBurst.Bursting(t)) continue; // gone in a moment
            var s = new SceneObject { at = SaveRef.Of(t), position = t.position, rotation = t.rotation, scale = t.localScale };
            if (go.TryGetComponent(out Rigidbody rb) && !rb.isKinematic) { s.velocity = rb.linearVelocity; s.spin = rb.angularVelocity; }
            WorldStates.Capture(go, ref s.stateKeys, ref s.states);
            list.Add(s);
        }
        return list;
    }

    // Each saved object back where it was; a cell or creature the save doesn't have was destroyed by then, so it goes.
    static void RestoreScene(List<SceneObject> saved)
    {
        var kept = new HashSet<GameObject>();
        foreach (SceneObject s in saved)
        {
            Transform t = SaveRef.Resolve(s.at);
            if (!t) continue;
            kept.Add(t.gameObject);
            Place(t, s.position, s.rotation);
            if (s.scale != Vector3.zero) t.localScale = s.scale;
            if (t.TryGetComponent(out Rigidbody rb) && !rb.isKinematic) { rb.linearVelocity = s.velocity; rb.angularVelocity = s.spin; }
            WorldStates.Apply(t.gameObject, s.stateKeys, s.states);
        }
        foreach (GameObject go in SceneOwners())
            if (!kept.Contains(go) && (go.GetComponent<Surface>() || go.GetComponent<Organism>())) Object.Destroy(go);
    }
}

/// <summary>
/// A reference to an object that survives a save and load (or a stream out and back in), as a string: "p" the player,
/// "e:uid" a streamed object (WorldEntity.uid), "a:i" the i-th antibody (ImmuneSystem.Antibodies, in save order),
/// "s:path" a hand-placed scene object (names from a scene root, "#k" = k-th sibling of that name); any may carry
/// "|path" down to a child. "" = nothing. Resolve only once the world is back (SaveGame's order).
/// </summary>
public static class SaveRef
{
    static readonly StringBuilder s_sb = new StringBuilder();                 // static-ok: scratch
    static readonly List<GameObject> s_roots = new List<GameObject>();      // static-ok: scratch
    static readonly List<Transform> s_siblings = new List<Transform>();     // static-ok: scratch

    public static string Of(Component c) => c ? Of(c.transform) : "";

    public static string Of(Transform t)
    {
        if (!t) return "";
        Transform root;
        string head;
        WorldEntity e = t.GetComponentInParent<WorldEntity>(true);
        VirusMovement player;
        Antibody antibody;
        Surface wall;
        if (e && e.uid != 0) { root = e.transform; head = "e:" + e.uid; }
        else if ((player = t.GetComponentInParent<VirusMovement>(true))) { root = player.transform; head = "p"; }
        else if ((antibody = t.GetComponentInParent<Antibody>(true)))
        {
            int i = -1;
            IReadOnlyList<Antibody> all = ImmuneSystem.Antibodies;
            for (int k = 0; k < all.Count && i < 0; k++) if (all[k] == antibody) i = k;
            if (i < 0) return "";
            root = antibody.transform;
            head = "a:" + i;
        }
        else if ((wall = t.GetComponentInParent<Surface>(true)) && wall.isVesselWall) { root = wall.transform; head = "v"; }
        else return t.gameObject.scene.IsValid() ? "s:" + Path(null, t) : "";
        return t == root ? head : head + "|" + Path(root, t);
    }

    public static Transform Resolve(string r)
    {
        if (string.IsNullOrEmpty(r)) return null;
        int bar = r.IndexOf('|');
        string head = bar < 0 ? r : r.Substring(0, bar);
        Component root = null;
        if (head == "p") root = VirusMovement.Local;
        else if (head.StartsWith("e:") && long.TryParse(head.Substring(2), out long uid)) root = WorldStreamer.Find(uid);
        else if (head.StartsWith("a:") && int.TryParse(head.Substring(2), out int i))
        {
            IReadOnlyList<Antibody> all = ImmuneSystem.Antibodies;
            if (i >= 0 && i < all.Count) root = all[i];
        }
        else if (head.StartsWith("s:")) return Find(null, head.Substring(2));
        else if (head == "v") root = Vessel.Active ? Vessel.Active.WallSurface : null;
        else if (head.StartsWith("n:") && long.TryParse(head.Substring(2), out long nid)) root = NetIds.Find(nid); // a session player
        if (!root) return null;
        return bar < 0 ? root.transform : Find(root.transform, r.Substring(bar + 1));
    }

    public static T Resolve<T>(string r) where T : Component
    {
        Transform t = Resolve(r);
        return t ? t.GetComponentInParent<T>() : null;
    }

    // "name#k/name#k" from 'root' (a scene root when null) down to t.
    static string Path(Transform root, Transform t)
    {
        s_sb.Clear();
        for (Transform c = t; c && c != root; c = c.parent)
        {
            int k = 0;
            foreach (Transform s in Siblings(c.parent, c.gameObject.scene))
            {
                if (s == c) break;
                if (s.name == c.name) k++;
            }
            s_sb.Insert(0, s_sb.Length > 0 ? c.name + "#" + k + "/" : c.name + "#" + k);
        }
        return s_sb.ToString();
    }

    // The parent's children, or the scene's roots when it's null.
    static List<Transform> Siblings(Transform parent, Scene scene)
    {
        s_siblings.Clear();
        if (parent) foreach (Transform c in parent) s_siblings.Add(c);
        else
        {
            scene.GetRootGameObjects(s_roots);
            foreach (GameObject g in s_roots) s_siblings.Add(g.transform);
            s_roots.Clear();
        }
        return s_siblings;
    }

    static Transform Find(Transform at, string path)
    {
        foreach (string step in path.Split('/'))
        {
            int hash = step.LastIndexOf('#');
            string name = hash < 0 ? step : step.Substring(0, hash);
            int k = hash >= 0 && int.TryParse(step.Substring(hash + 1), out int n) ? n : 0;
            Transform found = null;
            foreach (Transform c in Siblings(at, SceneManager.GetActiveScene()))
                if (c.name == name && k-- == 0) { found = c; break; }
            if (!(at = found)) return null;
        }
        return at;
    }
}
