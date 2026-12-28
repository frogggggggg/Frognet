/// <summary>
/// A mid-play script reload ("Recompile And Continue Playing") calls OnDisable on everything, then OnEnable in the new
/// domain (no Awake / Start). <see cref="Pending"/> is true from just before that reload, so an OnDisable can tell it
/// apart from gameplay switching the object off and skip gameplay side effects (finishing a swallow, letting go of a
/// catch). Always false in a build.
/// </summary>
public static class ScriptReload
{
    public static bool Pending { get; private set; } // static-ok: only ever set just before a domain reload, which clears it

#if UNITY_EDITOR
    [UnityEditor.InitializeOnLoadMethod]
    static void Hook() => UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += () => Pending = true;
#endif
}
