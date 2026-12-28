using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

/// <summary>
/// The command line's language (CommandLine.cs types it; the game plugs in through <see cref="World"/> and the
/// registries). Minecraft-simple, MATLAB-like: everything is a value, and a list shrinks by dots.
/// <code>
///   all.redbloodcell             a kind: only those          all.(dist &lt; 20)   a condition per element
///   all.mix.(index &lt; 5)         five at random              all.cell.pos       each one's pos (a list)
///   me.pos += me.forward*10      change a property           me.inventory += 2*glucose    a collection
///   all.cell.kill                a verb, done to each        x = all.cell.nearest; x.print   variables
/// </code>
/// Completion (<see cref="Complete"/>) and the live preview (<see cref="Preview"/>) evaluate with <see cref="Env.dry"/>:
/// verbs, assignments and spawns say what they would do and do nothing. Notes: Console/CLAUDE.md.
/// </summary>
public static class Cmd
{
    // ================= values and what the world registers =================

    /// <summary>A list (all, all.cell, all.cell.pos...).</summary>
    public sealed class Many : List<object>
    {
        public Many() { }
        public Many(int capacity) : base(capacity) { }
        public Many(IEnumerable<object> items) : base(items) { }
    }

    /// <summary>Named values reached with a dot (dna.kill).</summary>
    public sealed class Space
    {
        public string name;
        public readonly Dictionary<string, object> members = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        public override string ToString() => name;
    }

    /// <summary>A mistake in a command, shown to the player as is.</summary>
    public sealed class Error : Exception { public Error(string message) : base(message) { } }

    public enum Tone { Info, Result, Error, Echo }

    /// <summary>A property of some values (things' pos, a vector's x); several can share a name on different values.
    /// A collection has add / remove (+= puts in, -= takes out; each returns a report).</summary>
    public sealed class Prop
    {
        public string name, help;
        public Func<object, bool> on;
        public Func<object, object> get;
        public Action<object, object> set; // null: read only
        public Func<object, object, string> add, remove;
    }

    /// <summary>Something done to each thing of a list (all.cell.kill). run: true if it happened.</summary>
    public sealed class Verb
    {
        public string name, help, done; // done: "killed"
        public Func<object, bool> on, run;
    }

    /// <summary>An operation on a whole list (all.mix, all.random(5)); a single value is a list of one. perElement: its
    /// arguments are evaluated once per element, like .( ); needsArgs: completion adds "(".</summary>
    public sealed class ListOp
    {
        public string name, help, args;
        public bool needsArgs, perElement;
        public Func<Env, Many, Node[], object> run;
    }

    public sealed class Fn { public string name, help, args; public Func<Env, object[], object> run; }
    public sealed class Word { public string name, help; public Func<Env, object> get; }

    /// <summary>What a game plugs in: kinds ("tags": whether a value is one, every kind it is, every kind there is so
    /// all.whitebloodcell with none about is an empty list), its values' names, one-line descriptions, positions, and
    /// extra operators (2*glucose; null when not handled). Override what the game has.</summary>
    public class World
    {
        public virtual bool Is(object v, string kind) => false;
        public virtual IEnumerable<string> KindsOf(object v) => Array.Empty<string>();
        public virtual ICollection<string> Kinds => Array.Empty<string>();
        public virtual string KindName(object v) => null;
        public virtual string Describe(object v) => null;
        public virtual Vector3? Position(object v) => null;
        public virtual object Operate(string op, object a, object b) => null;
    }

    public static World W = new World();
    public static readonly Dictionary<string, Word> Words = new Dictionary<string, Word>(StringComparer.OrdinalIgnoreCase);
    public static readonly Dictionary<string, Fn> Fns = new Dictionary<string, Fn>(StringComparer.OrdinalIgnoreCase);
    public static readonly Dictionary<string, ListOp> ListOps = new Dictionary<string, ListOp>(StringComparer.OrdinalIgnoreCase);
    public static readonly Dictionary<string, Verb> Verbs = new Dictionary<string, Verb>(StringComparer.OrdinalIgnoreCase);
    public static readonly List<Prop> Props = new List<Prop>();
    /// <summary>The player's variables (x = all.cell), kept for the session.</summary>
    public static readonly Dictionary<string, object> Vars = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
    static bool s_core;
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        Words.Clear(); Fns.Clear(); ListOps.Clear(); Verbs.Clear(); Props.Clear(); Vars.Clear();
        W = new World();
        s_core = false;
    }

    static bool IsKind(string k) => W.Kinds.Contains(k);

    /// <summary>One run of a command: dry (preview / completion: nothing happens), where output goes.</summary>
    public sealed class Env
    {
        public bool dry;
        public Action<string, Tone> output;
        public Action clear;
        /// <summary>A verb, print or report spoke for the statement (no "= value" after it).</summary>
        public bool reported;
        /// <summary>Dry: what the last statement would have said.</summary>
        public string note;
        internal Scope scope;
        internal object lastOld, lastNew;
        internal Dictionary<string, object> dryVars; // a dry run's assignments (x = ...; x.count previews)

        internal bool TryVar(string name, out object value)
        {
            value = null;
            return dryVars != null && dryVars.TryGetValue(name, out value) || Vars.TryGetValue(name, out value);
        }

        public void Say(string text, Tone tone = Tone.Info)
        {
            reported = true;
            if (dry) note = text;
            else output?.Invoke(text, tone);
        }
    }

    internal sealed class Scope { public object it; public int index; public Scope up; }

    // ================= running =================

    /// <summary>Runs every statement of a line (split by ';'), reporting as it goes. Throws <see cref="Error"/>.</summary>
    public static object Run(string line, Env e)
    {
        EnsureCore();
        object last = null;
        foreach (Node statement in new Parser(line).Program())
        {
            e.reported = false;
            e.note = null;
            last = Statement(statement, line, e);
        }
        return last;
    }

    /// <summary>What the line would do or be, without doing it (the live preview). Null: nothing to say.</summary>
    public static string Preview(string line, out bool bad)
    {
        bad = false;
        if (string.IsNullOrWhiteSpace(line)) return null;
        var e = new Env { dry = true };
        try { Run(line, e); return e.reported ? e.note : null; } // every statement Says what it is / would do
        catch (Exception err) { bad = true; return err.Message; }
    }

    static object Statement(Node statement, string src, Env e)
    {
        if (!(statement is SetN s))
        {
            object v = Eval(statement, e);
            if (!e.reported) e.Say(Summary(v), Tone.Result);
            return v;
        }
        object rhs = Eval(s.value, e);
        string target = src.Substring(s.target.at, s.target.end - s.target.at).Trim();
        e.lastOld = e.lastNew = null;
        e.reported = false;
        int n = Write(s.target, s.op, rhs, e);
        if (e.reported) return rhs; // a collection's add / remove reported itself
        if (n == 0) e.Say(target + ": nothing to change", Tone.Result);
        else if (n == 1 && e.lastNew != null) e.Say($"{target}: {Summary(e.lastOld)} -> {Summary(e.lastNew)}", Tone.Result);
        else e.Say($"{target} {s.op} {Summary(rhs)}  ({n} changed)", Tone.Result);
        return rhs;
    }

    // ================= lexer =================

    enum Tk { Num, Str, Id, Op, End }
    struct Token { public Tk kind; public string text; public float num; public int at, end; }

    static readonly string[] Ops2 = { "+=", "-=", "*=", "/=", "==", "!=", "<=", ">=", "&&", "||" };
    const string Ops1 = "+-*/%<>=!()[],.|;";

    static bool IsWordStart(char c) => char.IsLetter(c) || c == '_';
    static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';
    static int ReadWord(string s, int i) { while (i < s.Length && IsWordChar(s[i])) i++; return i; }

    // "dna-kill" is one word when a word by that name exists (otherwise '-' is a minus: pos-me.pos).
    static bool IsHyphenWord(string w) => w.IndexOf('-') > 0 && Words.ContainsKey(w);
    static bool IsHyphenPrefix(string w)
    {
        foreach (string k in Words.Keys)
            if (k.IndexOf('-') > 0 && k.StartsWith(w, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static List<Token> Lex(string s)
    {
        var list = new List<Token>();
        void Add(Tk kind, string text, int at, int end, float num = 0f) => list.Add(new Token { kind = kind, text = text, at = at, end = end, num = num });
        for (int i = 0; ; )
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) { Add(Tk.End, "", i, i); return list; }
            char c = s[i];
            int start = i;
            if (char.IsDigit(c) || c == '.' && i + 1 < s.Length && char.IsDigit(s[i + 1]))
            {
                bool dot = false;
                while (i < s.Length && (char.IsDigit(s[i]) || !dot && s[i] == '.' && i + 1 < s.Length && char.IsDigit(s[i + 1])))
                    dot |= s[i++] == '.';
                string raw = s.Substring(start, i - start);
                if (!float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float v)) throw new Error($"'{raw}' isn't a number");
                Add(Tk.Num, raw, start, i, v);
            }
            else if (IsWordStart(c))
            {
                i = ReadWord(s, i);
                while (i + 1 < s.Length && s[i] == '-' && IsWordStart(s[i + 1]))
                {
                    int j = ReadWord(s, i + 1);
                    if (!IsHyphenWord(s.Substring(start, j - start))) break;
                    i = j;
                }
                Add(Tk.Id, s.Substring(start, i - start), start, i);
            }
            else if (c == '"' || c == '\'')
            {
                int close = s.IndexOf(c, i + 1), stop = close < 0 ? s.Length : close;
                i = Math.Min(s.Length, stop + 1);
                Add(Tk.Str, s.Substring(start + 1, stop - start - 1), start, i);
            }
            else if (i + 1 < s.Length && Array.IndexOf(Ops2, s.Substring(i, 2)) >= 0) { Add(Tk.Op, s.Substring(i, 2), start, i + 2); i += 2; }
            else if (Ops1.IndexOf(c) >= 0) { Add(Tk.Op, c.ToString(), start, i + 1); i++; }
            else throw new Error($"unexpected '{c}'");
        }
    }

    // ================= parser =================

    public abstract class Node { public int at, end; }
    sealed class Lit : Node { public object value; }
    sealed class NameN : Node { public string name; }
    sealed class VecN : Node { public Node x, y, z; }
    sealed class AbsN : Node { public Node inner; }
    sealed class UnN : Node { public char op; public Node a; }
    sealed class BinN : Node { public string op; public Node a, b; }
    sealed class DotN : Node { public Node target; public string name; public Node[] args; } // args null: no brackets
    sealed class WhereN : Node { public Node target, cond; }
    sealed class IdxN : Node { public Node target, index; }
    sealed class CallN : Node { public string name; public Node[] args; }
    sealed class SetN : Node { public Node target, value; public string op; }

    static readonly Node[] None = new Node[0];

    sealed class Parser
    {
        readonly List<Token> _t;
        int _i;
        public Parser(string src) { _t = Lex(src ?? ""); }

        Token Peek => _t[_i];
        int End => _t[Math.Max(0, _i - 1)].end;
        bool IsOp(string op) => Peek.kind == Tk.Op && Peek.text == op;
        bool Eat(string op) { if (!IsOp(op)) return false; _i++; return true; }
        bool EatWord(string w) { if (Peek.kind != Tk.Id || !Eq(Peek.text, w)) return false; _i++; return true; }
        void Expect(string op) { if (!Eat(op)) throw new Error(Peek.kind == Tk.End ? $"missing '{op}'" : $"expected '{op}' before '{Peek.text}'"); }
        Error Unexpected() => new Error(Peek.kind == Tk.End ? "the line ends early" : $"unexpected '{Peek.text}'");

        public List<Node> Program()
        {
            var list = new List<Node>();
            while (Peek.kind != Tk.End)
            {
                if (Eat(";")) continue;
                list.Add(Statement());
                if (Peek.kind != Tk.End && !Eat(";")) throw Unexpected();
            }
            return list;
        }

        public Node Expression()
        {
            Node n = Level(0);
            if (Peek.kind != Tk.End) throw Unexpected();
            return n;
        }

        static readonly string[] SetOps = { "=", "+=", "-=", "*=", "/=" };
        // Binary operators, loosest first; a level's second entry may also be a word (or, and).
        static readonly string[][] Levels =
        {
            new[] { "||", "or" }, new[] { "&&", "and" }, new[] { "<", ">", "<=", ">=", "==", "!=" }, new[] { "+", "-" }, new[] { "*", "/", "%" },
        };
        const int Sums = 3; // the + - level (inside | |, which isn't an operator there)

        Node Statement()
        {
            Node target = Level(0);
            if (Peek.kind != Tk.Op || Array.IndexOf(SetOps, Peek.text) < 0) return target;
            string op = Peek.text;
            _i++;
            Node value = Level(0);
            return new SetN { target = target, op = op, value = value, at = target.at, end = value.end };
        }

        string OpAt(int l)
        {
            Token t = Peek;
            if (t.kind == Tk.Op && Array.IndexOf(Levels[l], t.text) >= 0) return t.text;
            return l < 2 && t.kind == Tk.Id && Eq(t.text, Levels[l][1]) ? Levels[l][0] : null;
        }

        Node Level(int l)
        {
            if (l == Levels.Length) return Unary();
            Node a = Level(l + 1);
            for (string op; (op = OpAt(l)) != null; )
            {
                _i++;
                Node b = Level(l + 1);
                a = new BinN { op = op, a = a, b = b, at = a.at, end = b.end };
            }
            return a;
        }

        Node Unary()
        {
            int at = Peek.at;
            char op = Eat("-") ? '-' : Eat("!") || EatWord("not") ? '!' : '\0';
            if (op == '\0') return Post();
            Node a = Unary();
            return new UnN { op = op, a = a, at = at, end = a.end };
        }

        Node Post()
        {
            Node n = Prim();
            while (true)
            {
                if (Eat("."))
                {
                    if (Eat("("))
                    {
                        Node cond = Level(0);
                        if (IsOp("=")) throw new Error("inside .( ) compare with ==, not =");
                        Expect(")");
                        n = new WhereN { target = n, cond = cond, at = n.at, end = End };
                        continue;
                    }
                    if (Peek.kind != Tk.Id) throw new Error(Peek.kind == Tk.End ? "a name goes after '.'" : $"'{Peek.text}' after '.' (a name or ( ) goes there)");
                    string name = Peek.text;
                    _i++;
                    Node[] args = IsOp("(") ? Args() : null;
                    n = new DotN { target = n, name = name, args = args, at = n.at, end = End };
                }
                else if (Eat("["))
                {
                    Node index = Level(0);
                    Expect("]");
                    n = new IdxN { target = n, index = index, at = n.at, end = End };
                }
                else return n;
            }
        }

        // Arguments are statements, so do(pos += up*5) works.
        Node[] Args()
        {
            Expect("(");
            if (Eat(")")) return None;
            var list = new List<Node>();
            do list.Add(Statement()); while (Eat(",") || Eat(";"));
            Expect(")");
            return list.ToArray();
        }

        Node Prim()
        {
            Token t = Peek;
            switch (t.kind)
            {
                case Tk.Num: _i++; return new Lit { value = t.num, at = t.at, end = t.end };
                case Tk.Str: _i++; return new Lit { value = t.text, at = t.at, end = t.end };
                case Tk.Id:
                    _i++;
                    if (IsOp("(")) { Node[] args = Args(); return new CallN { name = t.text, args = args, at = t.at, end = End }; }
                    return new NameN { name = t.text, at = t.at, end = t.end };
                case Tk.End: throw new Error("the line ends early");
            }
            if (Eat("("))
            {
                Node a = Level(0);
                if (Eat(","))
                {
                    Node b = Level(0), c = Eat(",") ? Level(0) : null;
                    Expect(")");
                    return new VecN { x = a, y = b, z = c, at = t.at, end = End };
                }
                Expect(")");
                a.at = t.at;
                a.end = End;
                return a;
            }
            if (Eat("|"))
            {
                Node a = Level(Sums);
                Expect("|");
                return new AbsN { inner = a, at = t.at, end = End };
            }
            throw Unexpected();
        }
    }

    // ================= evaluation =================

    static object Eval(Node n, Env e)
    {
        switch (n)
        {
            case Lit l: return l.value;
            case NameN nm: return Resolve(nm.name, e);
            case VecN v: return new Vector3(Num(Eval(v.x, e), "x"), Num(Eval(v.y, e), "y"), v.z != null ? Num(Eval(v.z, e), "z") : 0f);
            case AbsN a: return Map(Eval(a.inner, e), Abs);
            case UnN u: return u.op == '-' ? Map(Eval(u.a, e), Negate) : Map(Eval(u.a, e), y => !Truthy(y));
            case BinN b when b.op == "&&": return Truthy(Eval(b.a, e)) && Truthy(Eval(b.b, e));
            case BinN b when b.op == "||": return Truthy(Eval(b.a, e)) || Truthy(Eval(b.b, e));
            case BinN b: return Binary(b.op, Eval(b.a, e), Eval(b.b, e));
            case DotN d: return Member(Eval(d.target, e), d.name, d.args, e);
            case WhereN w: return Where(AsMany(Eval(w.target, e)), w.cond, e);
            case IdxN i: return Index(Eval(i.target, e), Eval(i.index, e));
            case CallN c: return Call(c, e);
            case SetN _: throw new Error("an assignment can't be used as a value");
        }
        throw new Error("can't evaluate that");
    }

    static object Resolve(string name, Env e)
    {
        for (Scope s = e.scope; s != null; s = s.up)
        {
            if (Eq(name, "it")) return s.it;
            if (Eq(name, "index")) return (float)s.index;
            if (TryOwnMember(s.it, name, out object v)) return v;
        }
        if (e.TryVar(name, out object var)) return var;
        if (Words.TryGetValue(name, out Word w)) return w.get(e);
        if (Eq(name, "index") || Eq(name, "it")) throw new Error($"'{name}' only means something inside .( ): all.({name} < 5)");
        if (Fns.TryGetValue(name, out Fn f)) throw new Error($"{name} is a function: {name}{f.args}");
        if (IsKind(name)) throw new Error($"'{name}' is a kind: all.{name}");
        throw new Error(Unknown(name, Candidates()));
    }

    // A single value's own member, as a bare name inside .( ): a property, or whether it is a kind.
    static bool TryOwnMember(object it, string name, out object value)
    {
        value = null;
        if (it == null || it is Many) return false;
        Prop p = PropOf(it, name);
        if (p != null) { value = p.get(it); return true; }
        if (IsKind(name)) { value = W.Is(it, name); return true; }
        return false;
    }

    // On a list: list op > verb > kind (filter) > each element's property. On one value: property > verb > list op
    // (as a list of one) > kind.
    static object Member(object v, string name, Node[] args, Env e)
    {
        if (v is Many m)
        {
            if (ListOps.TryGetValue(name, out ListOp op)) return op.run(e, m, args ?? None);
            NoArgs(name, args);
            if (Verbs.TryGetValue(name, out Verb verb)) return Do(verb, m, e);
            var each = new Many(m.Count);
            if (IsKind(name))
            {
                foreach (object x in m) if (W.Is(x, name)) each.Add(x);
                return each;
            }
            bool any = false;
            foreach (object x in m)
            {
                Prop p = PropOf(x, name);
                if (p == null) continue;
                any = true;
                each.Add(p.get(x));
            }
            if (any || m.Count == 0 && IsPropName(name)) return each;
            throw new Error(NoMember(m, name));
        }
        if (v is Space space)
        {
            if (space.members.TryGetValue(name, out object member)) return member;
            throw new Error(Unknown($"{space.name}.{name}", space.members.Keys));
        }
        if (v == null) throw new Error($"nothing has no '{name}'");
        Prop prop = PropOf(v, name);
        if (prop != null) { NoArgs(name, args); return prop.get(v); }
        if (Verbs.TryGetValue(name, out Verb vb))
        {
            if (!vb.on(v)) throw new Error($"can't {name} {W.Describe(v) ?? TypeName(v)}");
            NoArgs(name, args);
            Do(vb, new Many { v }, e);
            return v;
        }
        if (ListOps.TryGetValue(name, out ListOp lop)) return lop.run(e, new Many { v }, args ?? None);
        if (IsKind(name)) return W.Is(v, name) ? new Many { v } : new Many();
        throw new Error(NoMember(v, name));
    }

    static void NoArgs(string name, Node[] args) { if (args != null) throw new Error($"{name} takes no ( )"); }

    static object Do(Verb verb, Many m, Env e)
    {
        var did = new Many();
        foreach (object x in m)
            if (x != null && verb.on(x) && (e.dry || verb.run(x))) did.Add(x);
        e.Say(did.Count == 0 ? $"nothing to {verb.name}" : $"{(e.dry ? verb.name : verb.done)} {Counted(did)}", Tone.Result);
        return m;
    }

    static Many Where(Many m, Node cond, Env e)
    {
        var kept = new Many();
        for (int i = 0; i < m.Count; i++)
            if (Truthy(Each(e, cond, m[i], i))) kept.Add(m[i]);
        return kept;
    }

    /// <summary>Evaluates 'n' with 'it' as the element (its properties are bare names, index is 'i'). 'statement':
    /// 'n' may be an assignment (do's arguments).</summary>
    public static object Each(Env e, Node n, object it, int i, bool statement = false)
    {
        var s = new Scope { it = it, index = i, up = e.scope };
        e.scope = s;
        try { return statement && n is SetN set ? (object)Write(set.target, set.op, Eval(set.value, e), e) : Eval(n, e); }
        finally { e.scope = s.up; }
    }

    static object Index(object v, object i)
    {
        int k = Int(i, "an index");
        if (v is Many m)
        {
            if (k < 0) k += m.Count;
            if (k < 0 || k >= m.Count) throw new Error($"[{Int(i, "")}] is outside a list of {m.Count}");
            return m[k];
        }
        if (v is Vector3 vec)
        {
            if (k < 0 || k > 2) throw new Error("a vector has [0], [1], [2]");
            return vec[k];
        }
        throw new Error($"can't take [{k}] of {TypeName(v)}");
    }

    static object Call(CallN c, Env e)
    {
        if (!Fns.TryGetValue(c.name, out Fn f))
        {
            if (ListOps.ContainsKey(c.name) || Verbs.ContainsKey(c.name)) throw new Error($"{c.name} goes after a dot: all.{c.name}{(c.args.Length > 0 ? "(...)" : "")}");
            throw new Error(Unknown(c.name + "( )", Fns.Keys));
        }
        var args = new object[c.args.Length];
        for (int i = 0; i < args.Length; i++) args[i] = Eval(c.args[i], e);
        return f.run(e, args);
    }

    // ================= assignment =================

    static object Apply(string op, object old, object rhs) => op == "=" ? rhs : Binary(op.Substring(0, 1), old, rhs);

    // Writes 'op rhs' into a target; returns how many values it changed.
    static int Write(Node target, string op, object rhs, Env e)
    {
        switch (target)
        {
            case NameN nm:
                for (Scope s = e.scope; s != null; s = s.up)
                    if (s.it != null && !(s.it is Many) && PropOf(s.it, nm.name) != null) return SetOn(s.it, nm.name, op, rhs, e, null);
                if (Words.ContainsKey(nm.name) || Fns.ContainsKey(nm.name)) throw new Error($"'{nm.name}' can't be changed (a property of it can: {nm.name}.pos = ...)");
                bool had = e.TryVar(nm.name, out object old);
                if (op != "=" && !had) throw new Error($"'{nm.name}' has no value yet ({nm.name} = ... first)");
                e.lastOld = old;
                e.lastNew = Apply(op, old, rhs);
                if (e.dry) (e.dryVars ??= new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase))[nm.name] = e.lastNew;
                else Vars[nm.name] = e.lastNew;
                return 1;
            case DotN d when d.args == null:
                return SetOn(Eval(d.target, e), d.name, op, rhs, e, d.target);
            case IdxN _:
                throw new Error("[i] can only be read; filter instead: list.(index == 2).pos = ...");
        }
        throw new Error("only a name or a property can be changed: me.speed = 5, x = all.cell");
    }

    static int SetOn(object b, string name, string op, object rhs, Env e, Node from)
    {
        if (b is Many m)
        {
            if (m.Count == 0) return 0;
            if (IsValue(m[0])) return WriteBack(from, Change(m, name, op, rhs), e, name);
            bool collection = IsCollection(m[0], name);
            var r = rhs as Many;
            if (r != null && r.Count != m.Count && !collection) throw new Error($"{m.Count} values on the left, {r.Count} on the right");
            bool paired = r != null && !collection;
            int n = 0;
            for (int i = 0; i < m.Count; i++) n += SetOn(m[i], name, op, paired ? r[i] : rhs, e, null);
            return n;
        }
        if (IsValue(b)) return WriteBack(from, Change(b, name, op, rhs), e, name);
        Prop p = PropOf(b, name) ?? throw new Error(NoMember(b, name));
        Func<object, object, string> put = op == "+=" ? p.add : op == "-=" ? p.remove : null;
        if (put != null)
        {
            if (e.dry) { e.Say($"{name} {op} {Summary(rhs)}"); return 1; }
            // Each report once, with a count: "+dna KIL-1 x5".
            var reports = new List<string>();
            var counts = new Dictionary<string, int>();
            foreach (object item in rhs as Many ?? new Many { rhs })
            {
                string r = put(b, item);
                if (string.IsNullOrEmpty(r)) continue;
                if (counts.TryGetValue(r, out int c)) counts[r] = c + 1;
                else { counts[r] = 1; reports.Add(r); }
            }
            var said = new StringBuilder();
            foreach (string r in reports) said.Append(said.Length > 0 ? ", " : "").Append(r).Append(counts[r] > 1 ? " x" + counts[r] : "");
            e.Say(said.Length > 0 ? said.ToString() : "nothing changed", Tone.Result);
            return 1;
        }
        if (p.set == null) throw new Error($"{name} can only be read" + (p.add != null ? $" (put in with {name} +=, take out with -=)" : ""));
        e.lastOld = p.get(b);
        e.lastNew = Apply(op, e.lastOld, rhs);
        if (!e.dry) p.set(b, e.lastNew);
        return 1;
    }

    // A vector's x (or a list of vectors'): the changed value goes back into what it came from (me.pos.y += 5).
    static int WriteBack(Node from, object changed, Env e, string name) =>
        from != null ? Write(from, "=", changed, e) : throw new Error($"can't change {name} here");

    static object Change(object v, string name, string op, object rhs)
    {
        if (v is Many m)
        {
            var r = rhs as Many;
            if (r != null && r.Count != m.Count) throw new Error($"{m.Count} values on the left, {r.Count} on the right");
            var result = new Many(m.Count);
            for (int i = 0; i < m.Count; i++) result.Add(Change(m[i], name, op, r != null ? r[i] : rhs));
            return result;
        }
        if (v is Vector3 vec)
        {
            int k = Eq(name, "x") ? 0 : Eq(name, "y") ? 1 : Eq(name, "z") ? 2 : -1;
            if (k >= 0) { vec[k] = Num(Apply(op, vec[k], rhs), name); return vec; }
            if (Eq(name, "len"))
            {
                float len = Num(Apply(op, vec.magnitude, rhs), name);
                return vec.sqrMagnitude > 1e-12f ? vec.normalized * len : vec;
            }
        }
        throw new Error($"can't change {name} of {TypeName(v)}");
    }

    static bool IsCollection(object v, string name) => PropOf(v, name) is Prop p && (p.add != null || p.remove != null);

    // ================= operators =================

    static object Binary(string op, object a, object b)
    {
        if (W.Operate(op, a, b) is object w) return w; // the world's first: 2*glucose scales, not repeats
        // Items (not numbers): + joins, - removes, * n repeats (dna.kill*5, all.cell - all.redbloodcell).
        if (op == "+" && IsItems(a) && IsItems(b)) { var j = new Many(AsMany(a)); j.AddRange(AsMany(b)); return j; }
        if (op == "-" && IsItems(a) && IsItems(b))
        {
            var drop = new HashSet<object>(AsMany(b));
            var r = new Many();
            foreach (object x in AsMany(a)) if (!drop.Contains(x)) r.Add(x);
            return r;
        }
        if (op == "*" && (IsItems(a) && b is float || a is float && IsItems(b)))
        {
            object item = a is float ? b : a;
            float times = a is float f ? f : (float)b;
            if (times < 0f || Mathf.Abs(times - Mathf.Round(times)) > 1e-4f) throw new Error($"repeat a whole number of times, not {F(times)}");
            if (times > 1000f) throw new Error("at most 1000 copies");
            var r = new Many();
            for (int i = 0; i < (int)Mathf.Round(times); i++) r.AddRange(AsMany(item));
            return r;
        }
        if (a is Many || b is Many) // broadcast
        {
            var la = a as Many;
            var lb = b as Many;
            if (la != null && lb != null && la.Count != lb.Count) throw new Error($"lists of {la.Count} and {lb.Count} don't line up");
            int n = la != null ? la.Count : lb.Count;
            var r = new Many(n);
            for (int i = 0; i < n; i++) r.Add(Binary(op, la != null ? la[i] : a, lb != null ? lb[i] : b));
            return r;
        }
        switch (op)
        {
            case "==": return Same(a, b);
            case "!=": return !Same(a, b);
            case "&&": return Truthy(a) && Truthy(b);
            case "||": return Truthy(a) || Truthy(b);
        }
        if (op == "+" && (a is string || b is string)) return Show(a) + Show(b);
        if (a is Vector3 || b is Vector3)
        {
            if (op == "<" || op == ">" || op == "<=" || op == ">=") throw new Error("compare lengths, not vectors: |v| < 5");
            Vector3 x = Vec(a), y = Vec(b);
            switch (op)
            {
                case "+": return x + y;
                case "-": return x - y;
                case "*": return Vector3.Scale(x, y);
                case "/":
                    if (y.x == 0f || y.y == 0f || y.z == 0f) throw new Error("divide by zero");
                    return new Vector3(x.x / y.x, x.y / y.y, x.z / y.z);
                case "%": return new Vector3(Mod(x.x, y.x), Mod(x.y, y.y), Mod(x.z, y.z));
            }
        }
        float p = Num(a, "left of " + op), q = Num(b, "right of " + op);
        switch (op)
        {
            case "+": return p + q;
            case "-": return p - q;
            case "*": return p * q;
            case "/": if (q == 0f) throw new Error("divide by zero"); return p / q;
            case "%": return Mod(p, q);
            case "<": return p < q;
            case ">": return p > q;
            case "<=": return p <= q;
            case ">=": return p >= q;
        }
        throw new Error($"no '{op}' for {TypeName(a)} and {TypeName(b)}");
    }

    // Things, genes, amounts... or a list of them: what +, - and * n treat as items, not numbers.
    static bool IsItems(object v)
    {
        if (v == null || IsValue(v) || v is Space) return false;
        if (!(v is Many m)) return true;
        foreach (object x in m) if (x == null || IsValue(x) || x is Many) return false;
        return true;
    }

    static float Mod(float a, float b) => b != 0f ? a - b * Mathf.Floor(a / b) : throw new Error("divide by zero");

    static object Map(object v, Func<object, object> f)
    {
        if (!(v is Many m)) return f(v);
        var r = new Many(m.Count);
        foreach (object x in m) r.Add(Map(x, f));
        return r;
    }

    static object Abs(object v) => v is Vector3 vec ? vec.magnitude : (object)Mathf.Abs(Num(v, "|x|"));
    static object Negate(object v) => W.Operate("*", v, -1f) ?? (v is Vector3 vec ? -vec : (object)-Num(v, "-x"));

    public static bool Truthy(object v) => v switch
    {
        null => false,
        bool b => b,
        float f => f != 0f,
        string s => s.Length > 0,
        Many m => m.Count > 0,
        UnityEngine.Object o => o != null,
        _ => true,
    };

    static bool Same(object a, object b)
    {
        if (a == null || b == null) return a == null && b == null;
        if (a is float || a is bool || b is float || b is bool)
            return (a is float || a is bool) && (b is float || b is bool) && Mathf.Abs(Num(a, "") - Num(b, "")) < 1e-5f;
        if (a is Vector3 va && b is Vector3 vb) return (va - vb).sqrMagnitude < 1e-8f;
        if (a is string sa && b is string sb) return string.Equals(sa, sb, StringComparison.OrdinalIgnoreCase);
        if (a is string ka) return W.Is(b, ka);
        if (b is string kb) return W.Is(a, kb);
        return Equals(a, b);
    }

    // ================= conversions =================

    public static float Num(object v, string what) => v switch
    {
        float f => f,
        bool b => b ? 1f : 0f,
        int i => i,
        double d => (float)d,
        _ => throw new Error($"{(string.IsNullOrEmpty(what) ? "that" : what)} should be a number, not {TypeName(v)}"),
    };

    public static int Int(object v, string what) => Mathf.RoundToInt(Num(v, what));

    public static Vector3 Vec(object v) => v switch
    {
        Vector3 vec => vec,
        float f => new Vector3(f, f, f),
        _ => W.Position(v) ?? throw new Error($"expected a vector, not {TypeName(v)}"),
    };

    public static Many AsMany(object v) => v as Many ?? (v == null ? new Many() : new Many { v });

    static bool IsValue(object v) => v == null || v is float || v is bool || v is string || v is Vector3;

    public static string TypeName(object v) => v switch
    {
        null => "nothing",
        float _ => "a number",
        bool _ => "true/false",
        string _ => "text",
        Vector3 _ => "a vector",
        Many m => $"a list of {m.Count}",
        Space s => s.name,
        _ => W.KindName(v) ?? v.GetType().Name,
    };

    static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public static Prop PropOf(object v, string name)
    {
        if (v == null) return null;
        foreach (Prop p in Props)
            if (Eq(p.name, name) && p.on(v)) return p;
        return null;
    }

    static bool IsPropName(string name) => Props.Exists(p => Eq(p.name, name));

    // ================= text =================

    public static string F(float f) => f.ToString(Mathf.Abs(f) >= 100f ? "0" : "0.##", CultureInfo.InvariantCulture);
    public static string F(Vector3 v) => $"({F(v.x)}, {F(v.y)}, {F(v.z)})";
    static string Show(object v) => v is string s ? s : Summary(v);

    /// <summary>A value in one line.</summary>
    public static string Summary(object v)
    {
        switch (v)
        {
            case null: return "nothing";
            case float f: return F(f);
            case bool b: return b ? "true" : "false";
            case string s: return s;
            case Vector3 vec: return F(vec);
            case Many m:
                if (m.Count == 0) return "nothing (empty list)";
                if (m.Count == 1) return "[" + Summary(m[0]) + "]";
                if (!IsValue(m[0]) && W.KindName(m[0]) != null) return Counted(m);
                var sb = new StringBuilder("[");
                for (int i = 0; i < m.Count && i < 8; i++) sb.Append(i > 0 ? ", " : "").Append(Summary(m[i]));
                if (m.Count > 8) sb.Append(", ...");
                return sb.Append("]  (").Append(m.Count).Append(')').ToString();
        }
        return W.Describe(v) ?? v.ToString();
    }

    // Counts by key, most first: "12 things: 10 redbloodcell, 2 whitebloodcell".
    static List<KeyValuePair<string, int>> Tally(IEnumerable<string> keys)
    {
        var counts = new Dictionary<string, int>();
        var order = new List<string>();
        foreach (string k in keys)
        {
            if (!counts.ContainsKey(k)) { counts[k] = 0; order.Add(k); }
            counts[k]++;
        }
        var r = order.ConvertAll(k => new KeyValuePair<string, int>(k, counts[k]));
        r.Sort((a, b) => b.Value.CompareTo(a.Value));
        return r;
    }

    static IEnumerable<string> MainKinds(Many m) { foreach (object x in m) yield return W.KindName(x) ?? TypeName(x); }
    static IEnumerable<string> AllKindsIn(Many m) { foreach (object x in m) foreach (string k in W.KindsOf(x)) yield return k; }

    static string Counted(Many m)
    {
        if (m.Count == 1) return W.Describe(m[0]) ?? Summary(m[0]);
        List<KeyValuePair<string, int>> t = Tally(MainKinds(m));
        if (t.Count == 1) return m.Count + " " + t[0].Key;
        var sb = new StringBuilder().Append(m.Count).Append(" things: ");
        for (int i = 0; i < t.Count && i < 5; i++) sb.Append(i > 0 ? ", " : "").Append(t[i].Value).Append(' ').Append(t[i].Key);
        if (t.Count > 5) sb.Append(", ...");
        return sb.ToString();
    }

    static string Unknown(string name, IEnumerable<string> known)
    {
        string best = null;
        int bestD = int.MaxValue;
        foreach (string k in known)
        {
            int d = Distance(name.ToLowerInvariant(), k.ToLowerInvariant());
            if (d < bestD) { bestD = d; best = k; }
        }
        return best != null && bestD <= Mathf.Max(1, name.Length / 3) ? $"unknown '{name}' (did you mean {best}?)" : $"unknown '{name}'";
    }

    static string NoMember(object v, string name)
    {
        var list = new List<Suggestion>();
        MembersOf(v, list);
        var names = list.ConvertAll(s => s.text);
        if (v is Many) names.AddRange(W.Kinds);
        string u = Unknown(name, names);
        return $"{TypeName(v)} has no '{name}'" + (u.Contains("did you mean") ? u.Substring(u.IndexOf(" (", StringComparison.Ordinal)) : "");
    }

    static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
                d[i, j] = Mathf.Min(Mathf.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }

    // ================= built-in list operations, functions, words =================

    public static void EnsureCore()
    {
        if (s_core) return;
        s_core = true;

        AddOp("count", "", "how many", (e, m, a) => (float)m.Count);
        AddOp("mix", "", "shuffled (then .(index < 5) keeps five at random)", (e, m, a) => Shuffled(m));
        AddOp("random", "(n)", "one at random, or n of them", (e, m, a) =>
            a.Length == 0 ? (m.Count == 0 ? null : m[UnityEngine.Random.Range(0, m.Count)]) : Take(Shuffled(m), Int(Eval(a[0], e), "n")));
        AddOp("first", "(n)", "the first one, or the first n", (e, m, a) =>
            a.Length == 0 ? (m.Count == 0 ? null : m[0]) : Take(m, Int(Eval(a[0], e), "n")));
        AddOp("last", "(n)", "the last one, or the last n", (e, m, a) =>
        {
            if (a.Length == 0) return m.Count == 0 ? null : m[m.Count - 1];
            int n = Mathf.Clamp(Int(Eval(a[0], e), "n"), 0, m.Count);
            return new Many(m.GetRange(m.Count - n, n));
        });
        AddOp("reverse", "", "back to front", (e, m, a) => { var r = new Many(m); r.Reverse(); return r; });
        AddOp("sort", "(key)", "smallest first, by a key per element: sort(dist), sort(-pos.y)", (e, m, a) => Sorted(e, m, a.Length > 0 ? a[0] : null), perElement: true);
        AddOp("min", "(key)", "the smallest; with a key, the element with the smallest: min(dist)", (e, m, a) => m.Count == 0 ? null : Sorted(e, m, a.Length > 0 ? a[0] : null)[0], perElement: true);
        AddOp("max", "(key)", "the largest; with a key, the element with the largest", (e, m, a) =>
        {
            if (m.Count == 0) return null;
            Many s = Sorted(e, m, a.Length > 0 ? a[0] : null);
            return s[s.Count - 1];
        }, perElement: true);
        AddOp("sum", "", "all added up", (e, m, a) => Sum(m));
        AddOp("mean", "", "the average", (e, m, a) => m.Count == 0 ? (object)0f : Binary("/", Sum(m), (float)m.Count));
        AddOp("where", "(cond)", "the ones where cond holds (same as .(cond))", (e, m, a) => Where(m, One(a, "where"), e), perElement: true, needsArgs: true);
        AddOp("map", "(expr)", "each one's expr: map(|pos - me.pos|)", (e, m, a) =>
        {
            Node n = One(a, "map");
            var r = new Many(m.Count);
            for (int i = 0; i < m.Count; i++) r.Add(Each(e, n, m[i], i));
            return r;
        }, perElement: true, needsArgs: true);
        AddOp("do", "(a = b, ...)", "runs statements on each: do(pos += up*5, scale *= 2)", (e, m, a) =>
        {
            if (a.Length == 0) throw new Error("do(...) needs something to do");
            if (e.dry) { e.Say($"do on {m.Count}"); return m; }
            for (int i = 0; i < m.Count; i++)
                foreach (Node n in a) Each(e, n, m[i], i, true);
            e.Say($"done on {m.Count}", Tone.Result);
            return m;
        }, perElement: true, needsArgs: true);
        AddOp("print", "", "prints each one", (e, m, a) =>
        {
            if (m.Count == 0) { e.Say("nothing (empty list)", Tone.Result); return m; }
            if (e.dry) { e.Say($"print {m.Count}"); return m; }
            for (int i = 0; i < m.Count && i < 60; i++) e.Say(W.Describe(m[i]) ?? Summary(m[i]), Tone.Result);
            if (m.Count > 60) e.Say($"... and {m.Count - 60} more", Tone.Result);
            return m;
        });
        AddOp("kinds", "", "the kinds in it, with counts", (e, m, a) =>
        {
            List<KeyValuePair<string, int>> t = Tally(AllKindsIn(m));
            var r = new Many();
            var sb = new StringBuilder();
            foreach (var kv in t) { sb.Append(sb.Length > 0 ? ", " : "").Append(kv.Key).Append(' ').Append(kv.Value); r.Add(kv.Key); }
            e.Say(sb.Length > 0 ? sb.ToString() : "no kinds", Tone.Result);
            return r;
        });

        AddFn("random", "(a, b)", "a random number: 0-1, 0-a or a-b", (e, a) =>
            a.Length == 0 ? UnityEngine.Random.value
            : a.Length == 1 ? UnityEngine.Random.Range(0f, Num(a[0], "a"))
            : (object)UnityEngine.Random.Range(Num(a[0], "a"), Num(a[1], "b")));
        AddFn("sphere", "(r)", "a random point within r of (0,0,0): me.pos + sphere(20)", (e, a) =>
            UnityEngine.Random.insideUnitSphere * (a.Length > 0 ? Num(a[0], "r") : 1f));
        AddFn("abs", "(x)", "size of a number, length of a vector (also |x|)", (e, a) => Map(Arg(a, 0, "abs"), Abs));
        Math1("sqrt", "(x)", "square root", Mathf.Sqrt);
        Math1("sin", "(deg)", "sine of degrees", x => Mathf.Sin(x * Mathf.Deg2Rad));
        Math1("cos", "(deg)", "cosine of degrees", x => Mathf.Cos(x * Mathf.Deg2Rad));
        Math1("round", "(x)", "nearest whole number", Mathf.Round);
        Math1("floor", "(x)", "whole number below", Mathf.Floor);
        Math1("ceil", "(x)", "whole number above", Mathf.Ceil);
        AddFn("min", "(a, b)", "the smaller", (e, a) => Binary("<", Arg(a, 0, "min"), Arg(a, 1, "min")) is bool lt && lt ? a[0] : a[1]);
        AddFn("max", "(a, b)", "the larger", (e, a) => Binary(">", Arg(a, 0, "max"), Arg(a, 1, "max")) is bool gt && gt ? a[0] : a[1]);
        AddFn("clamp", "(x, a, b)", "x kept between a and b", (e, a) => Mathf.Clamp(Num(Arg(a, 0, "clamp"), "x"), Num(Arg(a, 1, "clamp"), "a"), Num(Arg(a, 2, "clamp"), "b")));
        AddFn("lerp", "(a, b, t)", "from a to b by t (0-1)", (e, a) =>
            Binary("+", Arg(a, 0, "lerp"), Binary("*", Binary("-", Arg(a, 1, "lerp"), a[0]), Num(Arg(a, 2, "lerp"), "t"))));
        AddFn("dot", "(a, b)", "dot product", (e, a) => Vector3.Dot(Vec(Arg(a, 0, "dot")), Vec(Arg(a, 1, "dot"))));
        AddFn("cross", "(a, b)", "cross product", (e, a) => Vector3.Cross(Vec(Arg(a, 0, "cross")), Vec(Arg(a, 1, "cross"))));
        AddFn("norm", "(v)", "the same direction, length 1", (e, a) => Map(Arg(a, 0, "norm"), v => Vec(v).normalized));
        AddFn("dist", "(a, b)", "distance between two points or things", (e, a) => Vector3.Distance(Vec(Arg(a, 0, "dist")), Vec(Arg(a, 1, "dist"))));
        AddFn("print", "(x, ...)", "prints values", (e, a) =>
        {
            e.Say(string.Join(" ", Array.ConvertAll(a, Show)), Tone.Result);
            return a.Length == 1 ? a[0] : null;
        });
        AddFn("clear", "()", "clears the log", (e, a) => { if (!e.dry) e.clear?.Invoke(); e.reported = true; return null; });
        AddFn("help", "(x)", "what you can do with x (a thing, a list, a word)", (e, a) =>
        {
            if (a.Length == 0) { Help(e); return null; }
            var list = new List<Suggestion>();
            MembersOf(a[0], list);
            e.Say($"{TypeName(a[0])}:", Tone.Result);
            foreach (Suggestion s in list) e.Say($"  .{s.text}  {s.help}");
            return null;
        });

        AddWord("true", "yes", e => true);
        AddWord("false", "no", e => false);
        AddWord("pi", "3.14159", e => Mathf.PI);
        AddWord("time", "seconds since play started", e => Time.time);
        AddWord("help", "how the command line works", e => { Help(e); return null; });
        AddWord("vars", "your variables", e =>
        {
            if (Vars.Count == 0) e.Say("no variables yet (x = all.cell.nearest)", Tone.Result);
            foreach (var kv in Vars) e.Say($"{kv.Key} = {Summary(kv.Value)}", Tone.Result);
            return null;
        });
    }

    static readonly string[] HelpLines =
    {
        "all                      everything; shrink it with dots",
        "all.redbloodcell         a kind      all.(dist < 20)  a condition per element",
        "all.mix.(index < 5)      five at random  (.random(5) .nearest(3) .first .sort(dist) .count)",
        "me.pos += me.forward*10  change a property:  =  +=  -=  *=  /=",
        "me.inventory += 2*glucose,   += dna-kill,  -= dna.kill      me.speed *= 2",
        "all.cell.kill            verbs: kill, delete;  .print lists them",
        "spawn(cell, aim, 5)      x = all.cell.nearest(3);  x.do(pos += up*10)",
        "|v| length,  aim = the point under the crosshair,  target = the thing there",
        "help(me), help(all.cell): what works on it.   Tab completes, Up/Down history, ; splits",
    };

    static void Help(Env e) { foreach (string l in HelpLines) e.Say(l, Tone.Result); }

    public static void AddOp(string name, string args, string help, Func<Env, Many, Node[], object> run, bool perElement = false, bool needsArgs = false) =>
        ListOps[name] = new ListOp { name = name, args = args, help = help, run = run, perElement = perElement, needsArgs = needsArgs };

    public static void AddFn(string name, string args, string help, Func<Env, object[], object> run) =>
        Fns[name] = new Fn { name = name, args = args, help = help, run = run };

    public static void AddWord(string name, string help, Func<Env, object> get) =>
        Words[name] = new Word { name = name, help = help, get = get };

    // A number function, elementwise over lists.
    static void Math1(string name, string args, string help, Func<float, float> f) =>
        AddFn(name, args, help, (e, a) => Map(Arg(a, 0, name), v => f(Num(v, "x"))));

    public static object Arg(object[] a, int i, string fn) =>
        i < a.Length ? a[i] : throw new Error($"{fn}{(Fns.TryGetValue(fn, out Fn f) ? f.args : "( )")} needs {i + 1} argument{(i > 0 ? "s" : "")}");

    static Node One(Node[] a, string name) => a.Length == 1 ? a[0] : throw new Error($"{name}( ) takes one thing");

    public static Many Shuffled(Many m)
    {
        var r = new Many(m);
        for (int i = r.Count - 1; i > 0; i--)
        {
            int j = UnityEngine.Random.Range(0, i + 1);
            (r[i], r[j]) = (r[j], r[i]);
        }
        return r;
    }

    public static Many Take(Many m, int n) => new Many(m.GetRange(0, Mathf.Clamp(n, 0, m.Count)));

    /// <summary>Sorted by a key per element (numbers, text, vectors by length; 'keyOf' for a computed one); stable.</summary>
    public static Many Sorted(Env e, Many m, Node key, Func<object, float> keyOf = null)
    {
        var keys = new object[m.Count];
        for (int i = 0; i < m.Count; i++)
            keys[i] = keyOf != null ? keyOf(m[i]) : key != null ? Each(e, key, m[i], i) : m[i];
        var order = new int[m.Count];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(order, (x, y) =>
        {
            int c = keys[x] is string sx && keys[y] is string sy ? string.Compare(sx, sy, StringComparison.OrdinalIgnoreCase)
                  : keys[x] is Vector3 || keys[y] is Vector3 ? Vec(keys[x]).sqrMagnitude.CompareTo(Vec(keys[y]).sqrMagnitude)
                  : Num(keys[x], "the sort key").CompareTo(Num(keys[y], "the sort key"));
            return c != 0 ? c : x.CompareTo(y);
        });
        var r = new Many(m.Count);
        foreach (int i in order) r.Add(m[i]);
        return r;
    }

    static object Sum(Many m)
    {
        if (m.Count == 0) return 0f;
        object total = m[0];
        for (int i = 1; i < m.Count; i++) total = Binary("+", total, m[i]);
        return total;
    }

    // ================= completion =================

    public struct Suggestion { public string text, help, tail; } // tail: typed after it when taken ("(" for what needs arguments)

    /// <summary>Suggestions for the word at the caret (after a dot: what the value before it has; else words,
    /// variables, functions and, inside .( ), the element's properties). Returns where that word starts.</summary>
    public static int Complete(string line, int caret, List<Suggestion> into)
    {
        into.Clear();
        EnsureCore();
        caret = Mathf.Clamp(caret, 0, line.Length);
        int ws = caret;
        while (ws > 0 && IsWordChar(line[ws - 1])) ws--;
        if (ws > 1 && line[ws - 1] == '-')
        {
            int w0 = ws - 1;
            while (w0 > 0 && IsWordChar(line[w0 - 1])) w0--;
            if (w0 < ws - 1 && IsHyphenPrefix(line.Substring(w0, caret - w0))) ws = w0;
        }
        if (ws < caret && char.IsDigit(line[ws]) || InString(line, ws)) return ws;

        var e = new Env { dry = true };
        var found = new List<Suggestion>();
        try
        {
            e.scope = ScopeAt(line, ws, e);
            if (ws > 0 && line[ws - 1] == '.')
            {
                int start = ChainStart(line, ws - 1);
                if (start < 0 || start >= ws - 1) return ws;
                MembersOf(Eval(new Parser(line.Substring(start, ws - 1 - start)).Expression(), e), found);
            }
            else WordsAt(e, found);
        }
        catch (Exception) { return ws; } // half-typed: nothing to offer
        Rank(found, line.Substring(ws, caret - ws), into);
        return ws;
    }

    static bool InString(string s, int at)
    {
        char open = '\0';
        for (int i = 0; i < at; i++)
        {
            if (open == '\0' && (s[i] == '"' || s[i] == '\'')) open = s[i];
            else if (s[i] == open) open = '\0';
        }
        return open != '\0';
    }

    // The element scopes open at 'pos' (inside .( ) or sort( ) etc.), innermost last, with the first element of each
    // list as 'it' (what completion shows the properties of).
    static Scope ScopeAt(string line, int pos, Env e)
    {
        var open = new List<int>();
        char quote = '\0';
        for (int i = 0; i < pos; i++)
        {
            char c = line[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c == '"' || c == '\'') quote = c;
            else if (c == '(') open.Add(i);
            else if (c == ')' && open.Count > 0) open.RemoveAt(open.Count - 1);
        }
        foreach (int p in open)
        {
            int dot = -1;
            if (p > 0 && line[p - 1] == '.') dot = p - 1;
            else
            {
                int w = p;
                while (w > 0 && IsWordChar(line[w - 1])) w--;
                if (w < p && w > 0 && line[w - 1] == '.' && ListOps.TryGetValue(line.Substring(w, p - w), out ListOp op) && op.perElement) dot = w - 1;
            }
            if (dot < 0) continue;
            int start = ChainStart(line, dot);
            if (start < 0 || start >= dot) continue;
            Many list = AsMany(Eval(new Parser(line.Substring(start, dot - start)).Expression(), e));
            e.scope = new Scope { it = list.Count > 0 ? list[0] : null, index = 0, up = e.scope };
        }
        return e.scope;
    }

    // Where the chain of dots ending at 'end' starts: all.cell.(x).mix -> the 'a' of all.
    static int ChainStart(string s, int end)
    {
        int i = end;
        while (i > 0)
        {
            char c = s[i - 1];
            if (IsWordChar(c))
            {
                while (i > 0 && IsWordChar(s[i - 1])) i--;
                while (i > 1 && s[i - 1] == '-' && IsWordChar(s[i - 2])) // dna-kill
                {
                    int j = i - 1;
                    while (j > 0 && IsWordChar(s[j - 1])) j--;
                    if (!IsHyphenWord(s.Substring(j, ReadWord(s, i) - j))) break;
                    i = j;
                }
            }
            else if (c == ')' || c == ']')
            {
                int depth = 0, k = i - 1;
                for (; k >= 0; k--)
                {
                    if (s[k] == ')' || s[k] == ']') depth++;
                    else if ((s[k] == '(' || s[k] == '[') && --depth == 0) break;
                }
                if (k < 0) return -1;
                i = k;
                if (i > 0 && IsWordChar(s[i - 1])) continue; // a call: take its name too
            }
            else break;
            if (i > 0 && s[i - 1] == '.') { i--; continue; }
            break;
        }
        return i;
    }

    /// <summary>What can follow a dot after 'v'.</summary>
    public static void MembersOf(object v, List<Suggestion> into)
    {
        void Offer(string text, string help, string tail = null) => into.Add(new Suggestion { text = text, help = help, tail = tail });
        if (v is Space space)
        {
            foreach (var kv in space.members) Offer(kv.Key, Summary(kv.Value));
            return;
        }
        if (v is Many m)
        {
            foreach (var kv in Tally(AllKindsIn(m))) Offer(kv.Key, $"kind: {kv.Value} here");
            foreach (ListOp op in ListOps.Values) Offer(op.name, op.args + "  " + op.help, op.needsArgs ? "(" : null);
            foreach (Verb verb in Verbs.Values) if (Any(m, verb.on)) Offer(verb.name, "verb: " + verb.help);
            foreach (Prop p in Props) if (Any(m, p.on)) Offer(p.name, "each one's " + p.help);
            return;
        }
        if (v == null) return;
        foreach (Prop p in Props)
            if (p.on(v)) Offer(p.name, p.help + (p.add != null ? "  (+= / -=)" : p.set != null ? "" : "  (read)"));
        foreach (Verb verb in Verbs.Values) if (verb.on(v)) Offer(verb.name, "verb: " + verb.help);
        if (ListOps.TryGetValue("print", out ListOp print)) Offer(print.name, print.help);
    }

    // Samples up to 64 elements (a property or verb on any of them is offered).
    static bool Any(Many m, Func<object, bool> on)
    {
        int step = Mathf.Max(1, m.Count / 64);
        for (int i = 0; i < m.Count; i += step)
            if (m[i] != null && on(m[i])) return true;
        return false;
    }

    static void WordsAt(Env e, List<Suggestion> into)
    {
        void Offer(string text, string help, string tail = null) => into.Add(new Suggestion { text = text, help = help, tail = tail });
        if (e.scope != null)
        {
            Offer("index", "its place in the list (0 first)");
            Offer("it", "the element itself");
            if (e.scope.it is object it)
                foreach (Prop p in Props) if (p.on(it)) Offer(p.name, "its " + p.help);
            foreach (string k in W.Kinds) Offer(k, "is it one (true / false)");
        }
        foreach (var kv in Vars) Offer(kv.Key, "yours: " + Summary(kv.Value));
        foreach (Word w in Words.Values) Offer(w.name, w.help);
        foreach (Fn f in Fns.Values) Offer(f.name, f.args + "  " + f.help, "(");
    }

    static IEnumerable<string> Candidates()
    {
        foreach (string k in Vars.Keys) yield return k;
        foreach (string k in Words.Keys) yield return k;
        foreach (string k in Fns.Keys) yield return k;
        foreach (string k in W.Kinds) yield return k;
    }

    // Starts-with first (shorter first), then contains; one of each text.
    static void Rank(List<Suggestion> found, string prefix, List<Suggestion> into)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var contains = new List<Suggestion>();
        foreach (Suggestion s in found)
        {
            if (string.IsNullOrEmpty(s.text) || !seen.Add(s.text)) continue;
            if (prefix.Length == 0 || s.text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) into.Add(s);
            else if (prefix.Length > 1 && s.text.IndexOf(prefix, StringComparison.OrdinalIgnoreCase) >= 0) contains.Add(s);
        }
        if (prefix.Length > 0) into.Sort((a, b) => a.text.Length != b.text.Length ? a.text.Length.CompareTo(b.text.Length) : string.CompareOrdinal(a.text, b.text));
        into.AddRange(contains);
        // Only the word itself, already typed out: nothing to offer.
        if (into.Count == 1 && string.Equals(into[0].text, prefix, StringComparison.OrdinalIgnoreCase) && into[0].tail == null) into.Clear();
    }
}
