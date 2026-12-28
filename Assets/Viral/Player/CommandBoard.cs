using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// The command mode's plan: saved groups and who works on what. Squads (agents, "Agents 1") are linked to tasks
/// (targets, "Cells 1"), many to many. Each <see cref="Link"/> has a <see cref="Job"/> (only what the targets allow)
/// and a mode (<see cref="Link.oneAtATime"/>). Tasks chain (A then B): a squad done with A moves on to B. Pure data
/// plus <see cref="Dispatch"/>, which hands each agent its order. New kinds of work subclass <see cref="Task"/>.
/// </summary>
public static class CommandBoard
{
    public enum Job { Attack, Extract, MoveTo }

    /// <summary>What targets allow (a <see cref="Selectable.affords"/>): bit 1 &lt;&lt; Job.</summary>
    [Flags] public enum Jobs { None = 0, Attack = 1, Extract = 2, MoveTo = 4 }

    public static readonly Job[] AllJobs = { Job.Attack, Job.Extract, Job.MoveTo };

    public static string Name(Job j) => j == Job.MoveTo ? "MOVE TO" : j.ToString().ToUpperInvariant();

    /// <summary>The name of a link's <see cref="Link.oneAtATime"/>.</summary>
    public static string ModeName(bool oneAtATime) => oneAtATime ? "FOCUS" : "SPREAD";

    // Everything here is [Serializable] / [SerializeReference] so the whole plan survives a mid-play script reload
    // (CommandMode serializes Keep(), shared references kept).

    /// <summary>A saved group of selectables (members that are gone are dropped as it's read).</summary>
    [Serializable]
    public abstract class Group
    {
        public string name;
        /// <summary>Its members' boxes, its tag in the world, its node on the board.</summary>
        public Color color = Color.white;
        public List<Selectable> members = new List<Selectable>();

        public int Count { get { members.RemoveAll(m => !m); return members.Count; } }

        public Vector3 Centre() // of its members' bounds
        {
            Vector3 at = Vector3.zero;
            int n = 0;
            foreach (Selectable m in members)
                if (m) { at += m.WorldBounds.center; n++; }
            return n > 0 ? at / n : Vector3.zero;
        }
    }

    [Serializable] public class Squad : Group { }

    [Serializable]
    public class Link
    {
        [SerializeReference] public Squad squad;
        [SerializeReference] public Task task;
        public Job job;
        /// <summary>Off: agents split evenly over the targets. On: all on the one nearest the squad until it's dealt
        /// with, then the next; for moving, the nearest.</summary>
        public bool oneAtATime;
        /// <summary>One at a time: the target being worked.</summary>
        public Selectable active;
        /// <summary>Every agent is at its goal (Dispatch).</summary>
        public bool arrived;
    }

    /// <summary>Task 'to' follows task 'from'.</summary>
    [Serializable]
    public class Then
    {
        [SerializeReference] public Task from, to;
    }

    /// <summary>A kind of work. Dispatch calls <see cref="Prepare"/> once per link, then <see cref="GoalFor"/> per agent.</summary>
    [Serializable]
    public abstract class Task : Group
    {
        public virtual void Prepare(Link link) { }
        /// <summary>The goal for the index-th of 'count' agents the link has on this task, or null.</summary>
        public abstract Transform GoalFor(Link link, int index, int count);
        /// <summary>The link's work here is finished: its squad moves on to the tasks chained after.</summary>
        public abstract bool Done(Link link);
        /// <summary>Finished for everyone: passed through by chains.</summary>
        public virtual bool Complete => false;
        public abstract bool Affords(Job job);
    }

    /// <summary>Go at these targets (spread over the ones not yet complete, or all at the nearest). Attack / extract
    /// are done when every target is gone or complete, moving when every agent is there.</summary>
    [Serializable]
    public class TargetTask : Task
    {
        [NonSerialized] List<Selectable> _open; // this Dispatch's targets (made on use: a reload may skip initializers)

        public override void Prepare(Link link)
        {
            _open ??= new List<Selectable>();
            _open.Clear();
            foreach (Selectable m in members)
                if (m && (link.job == Job.MoveTo || !m.Complete)) _open.Add(m); // moving: any of them will do
            if (!link.oneAtATime || _open.Count == 0 || link.active && _open.Contains(link.active)) return;
            Vector3 at = link.squad.Centre(); // the nearest to the squad, kept
            float best = float.MaxValue;
            link.active = _open[0];
            if (link.squad.Count > 0)
                foreach (Selectable s in _open)
                {
                    float d = (s.WorldBounds.center - at).sqrMagnitude;
                    if (d < best) { best = d; link.active = s; }
                }
        }

        public override Transform GoalFor(Link link, int index, int count)
        {
            if (_open == null || _open.Count == 0) return Count == 0 ? null : members[index % Count].transform; // all done: stay by them
            return link.oneAtATime ? link.active.transform : _open[index % _open.Count].transform;
        }

        public override bool Done(Link link) => link.job == Job.MoveTo ? link.arrived : Complete;

        public override bool Complete
        {
            get
            {
                foreach (Selectable m in members)
                    if (m && !m.Complete) return false;
                return true;
            }
        }

        public override bool Affords(Job job)
        {
            foreach (Selectable m in members)
                if (m && (m.affords & (Jobs)(1 << (int)job)) != 0) return true;
            return false;
        }
    }

    /// <summary>The whole plan as one object, so a script reload keeps it by reference (<see cref="Keep"/>).</summary>
    [Serializable]
    public class Kept
    {
        [SerializeReference] public List<Squad> squads = new List<Squad>();
        [SerializeReference] public List<Task> tasks = new List<Task>();
        [SerializeReference] public List<Link> links = new List<Link>();
        [SerializeReference] public List<Then> chains = new List<Then>();
        public List<string> numberNames = new List<string>(); // groups numbered per name ("Cells 3")
        public List<int> numbers = new List<int>();
        public int colors;
    }

    static Kept s_plan = new Kept();
    public static List<Squad> Squads => s_plan.squads;
    public static List<Task> Tasks => s_plan.tasks;
    public static IReadOnlyList<Link> Links => s_plan.links;
    public static IReadOnlyList<Then> Chains => s_plan.chains;

    // Handed out in turn: bright, far apart, none of them the command mode's hover blue or selection yellow.
    static readonly Color[] Palette =
    {
        new Color(1f, 0.33f, 0.38f), new Color(0.3f, 1f, 0.55f), new Color(1f, 0.42f, 0.9f), new Color(0.3f, 0.95f, 1f),
        new Color(0.72f, 0.45f, 1f), new Color(1f, 0.58f, 0.22f), new Color(0.65f, 1f, 0.28f), new Color(1f, 0.62f, 0.7f),
    };

    /// <summary>How near (metres, from its bounds) an agent must be to its goal to count as there.</summary>
    const float ArriveDistance = 6f;

    /// <summary>Groups, links (or their settings) or chains changed.</summary>
    public static event Action Changed;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        s_plan = new Kept();
        Changed = null;
    }

    static void Touch()
    {
        Changed?.Invoke();
        Dispatch();
    }

    /// <summary>Squads then tasks, without allocating.</summary>
    public static int GroupCount => Squads.Count + Tasks.Count;
    public static Group GroupAt(int i) => i < Squads.Count ? Squads[i] : Tasks[i - Squads.Count];

    /// <summary>The name the next group saved from these would get.</summary>
    public static string NextName(string baseName)
    {
        int i = s_plan.numberNames.IndexOf(baseName);
        return baseName + " " + ((i >= 0 ? s_plan.numbers[i] : 0) + 1);
    }

    /// <summary>Save these as a group, named after them and numbered ("Agents 2"): a squad for agents, a target task
    /// for targets.</summary>
    public static Group Save(List<Selectable> members)
    {
        if (members == null || members.Count == 0) return null;
        Group g = members[0].category == Selectable.Category.Agent ? new Squad() : new TargetTask();
        g.members.AddRange(members);
        string baseName = members[0].GroupName;
        g.name = NextName(baseName);
        int i = s_plan.numberNames.IndexOf(baseName);
        if (i < 0) { s_plan.numberNames.Add(baseName); s_plan.numbers.Add(1); }
        else s_plan.numbers[i]++;
        g.color = Palette[s_plan.colors++ % Palette.Length];
        if (g is Squad s) Squads.Add(s);
        else Tasks.Add((Task)g);
        Touch();
        return g;
    }

    /// <summary>The group already saved with exactly these members, else a new one saved from them.</summary>
    public static Group FindOrSave(List<Selectable> members)
    {
        members.RemoveAll(m => !m);
        if (members.Count == 0) return null;
        bool agents = members[0].category == Selectable.Category.Agent;
        for (int i = 0; i < GroupCount; i++)
        {
            Group g = GroupAt(i);
            if ((g is Squad) == agents && g.Count == members.Count && members.TrueForAll(g.members.Contains)) return g;
        }
        return Save(members);
    }

    public static void Remove(Group g)
    {
        var idle = new List<Squad>();
        foreach (Link l in s_plan.links)
            if (l.squad == g || l.task == g) idle.Add(l.squad);
        s_plan.links.RemoveAll(l => l.squad == g || l.task == g);
        s_plan.chains.RemoveAll(c => c.from == g || c.to == g);
        if (g is Squad s && Squads.Remove(s)) idle.Add(s);
        if (g is Task t) Tasks.Remove(t);
        foreach (Squad q in idle) Idle(q);
        Touch();
    }

    // ---------------- links: squad -> task ----------------

    public static bool Has(Link l) => s_plan.links.Contains(l);

    static Link Find(Squad s, Task t) => s_plan.links.Find(l => l.squad == s && l.task == t);

    /// <summary>The squad's link to the task, made (doing the first job the targets allow) if there isn't one.</summary>
    public static Link Connect(Squad s, Task t)
    {
        if (s == null || t == null) return null;
        Link l = Find(s, t);
        if (l != null) return l;
        s_plan.links.Add(l = new Link { squad = s, task = t, job = DefaultJob(t) });
        Touch();
        return l;
    }

    public static void Disconnect(Link l)
    {
        if (l == null || !s_plan.links.Remove(l)) return;
        Idle(l.squad);
        Touch();
    }

    /// <summary>Change a link's job (if its task allows it) and mode.</summary>
    public static void Set(Link l, Job job, bool oneAtATime)
    {
        if (l == null) return;
        if (l.task.Affords(job)) l.job = job;
        l.oneAtATime = oneAtATime;
        l.active = null;
        l.arrived = false;
        Touch();
    }

    // Extract where it can, else attack, else move.
    static Job DefaultJob(Task t) => t.Affords(Job.Extract) ? Job.Extract : t.Affords(Job.Attack) ? Job.Attack : Job.MoveTo;

    static readonly List<Link> s_squadLinks = new List<Link>(); // static-ok: scratch, cleared on use

    /// <summary>The squad's links (a shared list, refilled by the next call).</summary>
    public static List<Link> LinksOf(Squad s)
    {
        s_squadLinks.Clear();
        foreach (Link l in s_plan.links)
            if (l.squad == s) s_squadLinks.Add(l);
        return s_squadLinks;
    }

    // A squad with no work left: its agents go back to their own devices.
    static void Idle(Squad s)
    {
        if (LinksOf(s).Count > 0) return;
        foreach (Selectable m in s.members)
            if (m) m.Commandable?.Order(null, Job.MoveTo);
    }

    // ---------------- chains: task -> task ----------------

    /// <summary>Chain 'to' after 'from', or undo it. A chain the other way round is replaced.</summary>
    public static void Chain(Task from, Task to)
    {
        if (from == null || to == null || from == to) return;
        if (s_plan.chains.RemoveAll(c => c.from == from && c.to == to) == 0)
        {
            s_plan.chains.RemoveAll(c => c.from == to && c.to == from);
            s_plan.chains.Add(new Then { from = from, to = to });
        }
        Touch();
    }

    static readonly List<Task> s_next = new List<Task>(), s_queue = new List<Task>(); // static-ok: scratch

    // The first tasks down the chains from this one not yet complete (complete ones are passed through).
    static void NextOpen(Task from)
    {
        s_next.Clear();
        s_queue.Clear();
        s_queue.Add(from);
        for (int q = 0; q < s_queue.Count; q++)
            foreach (Then c in s_plan.chains)
            {
                if (c.from != s_queue[q] || s_queue.Contains(c.to) || s_next.Contains(c.to)) continue;
                if (c.to.Complete) s_queue.Add(c.to);
                else s_next.Add(c.to);
            }
    }

    // Links whose work is done hand their squad on to every next open task (job kept where allowed, and the mode).
    // With nowhere to go they stay.
    static void Advance()
    {
        bool moved = false;
        List<Link> links = s_plan.links;
        for (int i = links.Count - 1; i >= 0; i--)
        {
            Link l = links[i];
            if (!l.task.Done(l)) continue;
            NextOpen(l.task);
            if (s_next.Count == 0) continue;
            links.RemoveAt(i);
            foreach (Task n in s_next)
                if (Find(l.squad, n) == null)
                    links.Add(new Link { squad = l.squad, task = n, job = n.Affords(l.job) ? l.job : DefaultJob(n), oneAtATime = l.oneAtATime });
            moved = true;
        }
        if (moved) Changed?.Invoke();
    }

    // ---------------- orders ----------------

    /// <summary>Move squads on from finished work, then order every agent of every linked squad: a squad's agents are
    /// dealt over its links in turn, and each link's task gives each a goal. On every change and every second
    /// (CommandMode). Cost O(agents + links x targets): a task prepares its targets once per link, not per agent.</summary>
    public static void Dispatch()
    {
        Advance();
        foreach (Squad s in Squads)
        {
            List<Link> links = LinksOf(s);
            int n = links.Count, agents = s.Count;
            for (int j = 0; j < n; j++)
            {
                Link link = links[j];
                link.arrived = true;
                link.task.Prepare(link);
                int onLink = (agents - 1 - j) / n + 1; // this squad's agents on it
                for (int i = j; i < agents; i += n)
                {
                    Selectable agent = s.members[i];
                    ICommandable c = agent.Commandable;
                    if (c == null) continue;
                    Transform goal = link.task.GoalFor(link, i / n, onLink);
                    c.Order(goal, link.job);
                    if (!goal || !Near(agent, goal)) link.arrived = false;
                }
            }
        }
    }

    static bool Near(Selectable agent, Transform goal)
    {
        Bounds b = goal.TryGetComponent(out Selectable s) ? s.WorldBounds : new Bounds(goal.position, Vector3.zero);
        return b.SqrDistance(agent.transform.position) <= ArriveDistance * ArriveDistance;
    }

    // ---------------- saving (JsonUtility: keep these field names) ----------------

    [Serializable]
    public class SavedMember
    {
        public string at; // SaveRef
        public Selectable.Category category;
        public string kind, groupName;
        public Jobs affords;
    }

    [Serializable]
    public class SavedGroup
    {
        public bool squad;
        public string name;
        public Color color;
        public List<SavedMember> members = new List<SavedMember>();
    }

    [Serializable]
    public class SavedLink
    {
        public int squad, task; // into Squads / Tasks
        public Job job;
        public bool oneAtATime;
        public string active;
    }

    [Serializable]
    public class SavedPlan
    {
        public List<SavedGroup> squads = new List<SavedGroup>(), tasks = new List<SavedGroup>();
        public List<SavedLink> links = new List<SavedLink>();
        public List<Vector2Int> chains = new List<Vector2Int>(); // task -> task
        public List<string> numberNames = new List<string>();
        public List<int> numbers = new List<int>();
        public int colors;
    }

    /// <summary>The whole plan, members by SaveRef (call before the world changes).</summary>
    public static SavedPlan Capture()
    {
        var save = new SavedPlan { colors = s_plan.colors };
        foreach (Squad q in Squads) save.squads.Add(SaveGroup(q, true));
        foreach (Task t in Tasks) save.tasks.Add(SaveGroup(t, false));
        foreach (Link l in s_plan.links)
            save.links.Add(new SavedLink
            {
                squad = Squads.IndexOf(l.squad), task = Tasks.IndexOf(l.task), job = l.job, oneAtATime = l.oneAtATime,
                active = l.active ? SaveRef.Of(l.active) : "",
            });
        foreach (Then c in s_plan.chains) save.chains.Add(new Vector2Int(Tasks.IndexOf(c.from), Tasks.IndexOf(c.to)));
        save.numberNames.AddRange(s_plan.numberNames);
        save.numbers.AddRange(s_plan.numbers);
        return save;
    }

    static SavedGroup SaveGroup(Group g, bool squad)
    {
        var saved = new SavedGroup { squad = squad, name = g.name, color = g.color };
        foreach (Selectable m in g.members)
        {
            string at = m ? SaveRef.Of(m) : "";
            if (at.Length > 0)
                saved.members.Add(new SavedMember { at = at, category = m.category, kind = m.kind, groupName = m.groupName, affords = m.affords });
        }
        return saved;
    }

    /// <summary>Puts a saved plan in place of this one (call once the world, player and antibodies are back): members
    /// that didn't come back are left out, ones without a Selectable get one; orders are given again.</summary>
    public static void Restore(SavedPlan save)
    {
        var plan = new Kept();
        if (save != null)
        {
            plan.colors = save.colors;
            for (int i = 0; i < save.numberNames.Count && i < save.numbers.Count; i++)
            {
                plan.numberNames.Add(save.numberNames[i]);
                plan.numbers.Add(save.numbers[i]);
            }
            foreach (SavedGroup g in save.squads) plan.squads.Add(LoadGroup(g, new Squad()));
            foreach (SavedGroup g in save.tasks) plan.tasks.Add(LoadGroup(g, new TargetTask()));
            int tasks = plan.tasks.Count;
            foreach (SavedLink l in save.links)
            {
                if (l.squad < 0 || l.squad >= plan.squads.Count || l.task < 0 || l.task >= tasks) continue;
                Transform active = SaveRef.Resolve(l.active);
                plan.links.Add(new Link
                {
                    squad = plan.squads[l.squad], task = plan.tasks[l.task], job = l.job, oneAtATime = l.oneAtATime,
                    active = active ? active.GetComponent<Selectable>() : null,
                });
            }
            foreach (Vector2Int c in save.chains)
                if (c.x >= 0 && c.x < tasks && c.y >= 0 && c.y < tasks) plan.chains.Add(new Then { from = plan.tasks[c.x], to = plan.tasks[c.y] });
        }
        Unkeep(plan);
    }

    static T LoadGroup<T>(SavedGroup saved, T g) where T : Group
    {
        g.name = saved.name;
        g.color = saved.color;
        foreach (SavedMember m in saved.members)
        {
            Transform t = SaveRef.Resolve(m.at);
            if (!t) continue;
            if (!t.TryGetComponent(out Selectable s))
            {
                s = Selectable.Add(t.gameObject, m.category, m.kind, m.affords);
                s.groupName = m.groupName;
            }
            g.members.Add(s);
        }
        return g;
    }

    /// <summary>The plan by reference, for a script reload (statics are wiped; CommandMode serializes it).</summary>
    public static Kept Keep() => s_plan;

    public static void Unkeep(Kept k)
    {
        s_plan = k ?? new Kept();
        Touch();
    }

    /// <summary>Forget everything (a new scene).</summary>
    public static void Clear()
    {
        s_plan = new Kept();
        Changed?.Invoke();
    }
}
