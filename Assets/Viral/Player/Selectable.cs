using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Something command mode (Q) can box, select and group: an Agent (takes orders: an <see cref="ICommandable"/> on it or
/// a parent) or a Target (what agents are sent at). <see cref="kind"/> names it ("Virus", "Cell"); a group is named after
/// it ("Cells 1"). A new kind of thing joins with one <see cref="Add"/> call (what it is, what it affords).
/// </summary>
public class Selectable : MonoBehaviour
{
    public enum Category { Agent, Target }

    public Category category = Category.Target;
    [Tooltip("What it is, shown in the selection menu (singular).")] public string kind = "Target";
    [Tooltip("Group name (plural). Empty: \"Agents\" for agents, else the kind made plural.")] public string groupName = "";
    [Tooltip("Target: what agents may be told to do to it (the link menu greys out the rest).")]
    public CommandBoard.Jobs affords = CommandBoard.Jobs.MoveTo;

    /// <summary>Every enabled selectable.</summary>
    public static readonly List<Selectable> All = new List<Selectable>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => All.Clear();

    public static Selectable Add(GameObject go, Category category, string kind, CommandBoard.Jobs affords = CommandBoard.Jobs.MoveTo)
    {
        var s = go.AddComponent<Selectable>();
        s.category = category;
        s.kind = kind;
        s.affords = affords;
        return s;
    }

    void OnEnable() => All.Add(this);
    void OnDisable() => All.Remove(this);

    public string GroupName => !string.IsNullOrEmpty(groupName) ? groupName : category == Category.Agent ? "Agents" : Plural(kind);

    /// <summary>What takes this agent's orders (null for targets, or an agent that can't).</summary>
    public ICommandable Commandable => _commandable ??= GetComponentInParent<ICommandable>();
    ICommandable _commandable;

    /// <summary>A target that's been dealt with (an <see cref="ICompletable"/> on it says so): tasks skip it.</summary>
    public bool Complete => TryGetComponent(out ICompletable c) && c.Complete;

    // Per drawn renderer (no particles / trails / lines), the mesh's extreme vertex along each of 42 directions, found
    // once: projecting just those gives the screen box every vertex would, from any angle. Unreadable: bounds corners.
    Renderer[] _renderers;
    Vector3[][] _hull;
    static readonly Vector3[] s_directions = Fibonacci(42);

    static Vector3[] Fibonacci(int n)
    {
        var d = new Vector3[n];
        for (int i = 0; i < n; i++)
        {
            float y = 1f - (i + 0.5f) * 2f / n, r = Mathf.Sqrt(1f - y * y), a = i * 2.39996323f;
            d[i] = new Vector3(Mathf.Cos(a) * r, y, Mathf.Sin(a) * r);
        }
        return d;
    }

    void BuildHulls()
    {
        var renderers = new List<Renderer>();
        var hulls = new List<Vector3[]>();
        foreach (Renderer r in GetComponentsInChildren<Renderer>())
        {
            if (r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer) continue;
            Mesh mesh = r is SkinnedMeshRenderer sk ? sk.sharedMesh : r.TryGetComponent(out MeshFilter f) ? f.sharedMesh : null;
            var points = new List<Vector3>();
            if (mesh && mesh.isReadable)
            {
                Vector3[] v = mesh.vertices;
                foreach (Vector3 d in s_directions)
                {
                    int best = -1;
                    float most = float.MinValue;
                    for (int i = 0; i < v.Length; i++)
                    {
                        float k = Vector3.Dot(v[i], d);
                        if (k > most) { most = k; best = i; }
                    }
                    if (best >= 0 && !points.Contains(v[best])) points.Add(v[best]);
                }
            }
            if (points.Count == 0)
            {
                Bounds b = mesh ? mesh.bounds : new Bounds(Vector3.zero, Vector3.one);
                for (int i = 0; i < 8; i++)
                    points.Add(b.center + Vector3.Scale(b.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1)));
            }
            renderers.Add(r);
            hulls.Add(points.ToArray());
        }
        _renderers = renderers.ToArray();
        _hull = hulls.ToArray();
    }

    /// <summary>Something with no renderers of its own (a swarm squad: AgentSquad) gives its bounds here; the box on
    /// screen is then its 8 corners'.</summary>
    [System.NonSerialized] public System.Func<Bounds> customBounds;

    /// <summary>World bounds of its drawn renderers, or a small box at it.</summary>
    public Bounds WorldBounds
    {
        get
        {
            if (customBounds != null) return customBounds();
            if (_hull == null) BuildHulls();
            bool any = false;
            var b = new Bounds(transform.position, Vector3.one * 0.5f);
            foreach (Renderer r in _renderers)
            {
                if (!r || !r.enabled) continue;
                if (any) b.Encapsulate(r.bounds); else b = r.bounds;
                any = true;
            }
            return b;
        }
    }

    /// <summary>Its box on screen (pixels), fitted to its shape; false if it's (partly) behind the camera.</summary>
    public bool ScreenRect(Camera cam, out Rect rect)
    {
        rect = default;
        if (customBounds != null) return CornersRect(cam, customBounds(), out rect);
        if (_hull == null) BuildHulls();
        Matrix4x4 viewProj = cam.projectionMatrix * cam.worldToCameraMatrix;
        float w = cam.pixelWidth, h = cam.pixelHeight;
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        for (int k = 0; k < _renderers.Length; k++)
        {
            Renderer r = _renderers[k];
            if (!r || !r.enabled || !r.gameObject.activeInHierarchy) continue;
            Matrix4x4 m = viewProj * r.localToWorldMatrix;
            foreach (Vector3 p in _hull[k])
            {
                Vector4 c = m * new Vector4(p.x, p.y, p.z, 1f);
                if (c.w <= 1e-4f) return false;
                float x = (c.x / c.w * 0.5f + 0.5f) * w, y = (c.y / c.w * 0.5f + 0.5f) * h;
                minX = Mathf.Min(minX, x); maxX = Mathf.Max(maxX, x);
                minY = Mathf.Min(minY, y); maxY = Mathf.Max(maxY, y);
            }
        }
        if (minX <= maxX) { rect = Rect.MinMaxRect(minX, minY, maxX, maxY); return true; }
        Vector3 s = cam.WorldToScreenPoint(transform.position); // nothing drawn: a point
        rect = new Rect(s.x, s.y, 0f, 0f);
        return s.z > 0f;
    }

    static bool CornersRect(Camera cam, Bounds b, out Rect rect)
    {
        rect = default;
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        for (int c = 0; c < 8; c++)
        {
            Vector3 p = b.center + Vector3.Scale(b.extents, new Vector3((c & 1) == 0 ? -1 : 1, (c & 2) == 0 ? -1 : 1, (c & 4) == 0 ? -1 : 1));
            Vector3 s = cam.WorldToScreenPoint(p);
            if (s.z <= 0f) return false;
            minX = Mathf.Min(minX, s.x); maxX = Mathf.Max(maxX, s.x);
            minY = Mathf.Min(minY, s.y); maxY = Mathf.Max(maxY, s.y);
        }
        rect = Rect.MinMaxRect(minX, minY, maxX, maxY);
        return true;
    }

    static string Plural(string word)
    {
        if (string.IsNullOrEmpty(word)) return "Targets";
        if (word.Length > 1 && word.EndsWith("y") && "aeiou".IndexOf(word[word.Length - 2]) < 0) return word.Substring(0, word.Length - 1) + "ies";
        return word.EndsWith("s") || word.EndsWith("x") || word.EndsWith("ch") || word.EndsWith("sh") ? word + "es" : word + "s";
    }
}

/// <summary>An agent that takes the command board's orders: this job at this target (null: back to what it does on its
/// own). Implemented by VirusAI.</summary>
public interface ICommandable
{
    void Order(Transform goal, CommandBoard.Job job);
}

/// <summary>On a target: it's been dealt with, which finishes the board's tasks on it. Implemented by CellSignal.</summary>
public interface ICompletable
{
    bool Complete { get; }
}
