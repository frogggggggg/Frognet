using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Unity.Collections.LowLevel.Unsafe;
using UnityEditor;
using UnityEditor.Profiling;
using UnityEditorInternal;
using UnityEngine;
using Object = UnityEngine.Object;

/// <summary>
/// Small jobs another tool can ask the open editor for by dropping a file in Temp/:
///   Temp/ClaudeProfile.request  enters play mode (if not playing), runs Perf (settle 1 s, capture; content "full" adds the
///                               experiments, "seconds N" captures N s, e.g. to catch hitches; "frames" records no markers; "swarm N" spawns N swarm agents first), writes
///                               Temp/ClaudeProfile.txt and leaves play mode if it entered it. ~5 s quick, ~2 min full.
///   Temp/ClaudeBuild.request    builds the Windows player to Builds/Viral/Viral.exe ("dev": development build; IL2CPP
///                               Release when installed, "master" = IL2CPP Master (slow link), "mono" forces Mono);
///                               release builds (or "zip") also write Builds/Viral.zip without Unity's *DoNotShip* /
///                               *DontShipIt* folders. Result to Temp/ClaudeBuild.txt. Run it with -perf to capture and quit (Perf).
///   Temp/ClaudeReload.request   mid-play domain reload test -> Temp/ClaudeReload.txt (errors after it, statics + live
///                               components before -> after).
///   Temp/ClaudeStop.request     leaves play mode (and drops a pending profile).
///   Temp/ClaudePref.request     lines "Key=int": editor preferences (EditorPrefs).
///   Temp/ClaudePlayMode.request "fast": enter play mode without a domain reload (statics reset themselves: check.py lint);
///                               "slow": with one again.
///   Temp/ClaudeRefresh.request  AssetDatabase.Refresh (import + compile edited scripts without focus; not in play mode).
///   Temp/ClaudeAlloc.request    who allocates managed garbage: plays (if not playing), settles 3 s, records ~120 frames
///                               with the profiler, sums every GC.Alloc sample by the marker it's under ->
///                               Temp/ClaudeAlloc.txt (KB per frame, largest first). Content "frames N"; "stacks" adds
///                               the call sites (GC.Alloc callstacks, first game-code frames); "settle S" waits S s
///                               first (default 3); "fly V" moves the player along the loop at V m/s throughout.
///   Temp/ClaudeQuality.request  (content: a quality tier name) switches the editor's active tier and saves it.
///   Temp/ClaudeMemory.request   writes Temp/ClaudeMemory.txt: the managed heap before and after a full collect, and
///                               an estimate of the live managed bytes each Viral field holds (instance
///                               fields of every loaded script object, and statics), largest first. Content "play":
///                               census in edit mode, enter play mode, census again after PlayWarmup s, leave.
/// </summary>
[InitializeOnLoad]
static class EditorRequests
{
    const string QualityRequest = "Temp/ClaudeQuality.request";
    const string MemoryRequest = "Temp/ClaudeMemory.request", MemoryReport = "Temp/ClaudeMemory.txt";

    const string PhaseKey = "EditorRequests.memory";
    const double PlayWarmup = 40.0;

    static EditorRequests()
    {
        if (!EditorApplication.isPlayingOrWillChangePlaymode) ClearPendingPlayTests();
        EditorApplication.update += Update;
        Application.logMessageReceived += OnLog;
        EditorApplication.playModeStateChanged += state =>
        {
            s_entered = state == PlayModeStateChange.EnteredPlayMode;
            if (state == PlayModeStateChange.EnteredEditMode) ClearPendingPlayTests();
            if (state == PlayModeStateChange.EnteredPlayMode && SessionState.GetString(PhaseKey, "") == "enter")
                SessionState.SetString(PhaseKey, (EditorApplication.timeSinceStartup + PlayWarmup).ToString("R"));
        };
    }

    static void ClearPendingPlayTests()
    {
        SessionState.SetBool(AutomatedKey, false);
        SessionState.EraseString(ProfileKey);
        SessionState.EraseString(PhaseKey);
        SessionState.EraseString(PhaseKey + ".edit");
        SessionState.EraseString(ReloadKey);
        SessionState.EraseString(ReloadBefore);
        SessionState.EraseString(AllocKey);
        SessionState.EraseBool(AllocKey + ".stacks");
        SessionState.EraseFloat(AllocKey + ".settle");
        SessionState.EraseFloat(AllocKey + ".fly");
        s_allocFly = 0f;
        s_allocFlyFrame = 0;
        s_allocStacks = false;
        s_allocFirst = -1;
        s_allocFrames = 0;
        s_allocStart = 0;
        ShotRequest.ClearState();
        LegShot.ClearState();
    }

    /// <summary>Plays for a request: marked automated so the main menu stays out of the way (MainMenu reads it).</summary>
    internal static void Play()
    {
        SessionState.SetBool(AutomatedKey, true);
        EditorApplication.isPlaying = true;
    }

    const string AutomatedKey = "Viral.Automated";
    const string ProfileRequest = "Temp/ClaudeProfile.request", ProfileKey = "EditorRequests.profile";
    static bool s_entered = EditorApplication.isPlaying; // in a play session that has started (EnteredPlayMode)
    const string RefreshRequest = "Temp/ClaudeRefresh.request", PlayModeRequest = "Temp/ClaudePlayMode.request",
                 StopRequest = "Temp/ClaudeStop.request", PrefRequest = "Temp/ClaudePref.request";
    const string BuildRequest = "Temp/ClaudeBuild.request", BuildReport = "Temp/ClaudeBuild.txt",
                 BuildPath = "Builds/Viral/Viral.exe", ZipPath = "Builds/Viral.zip";

    // Windows player of the enabled Build Settings scenes into Builds/Viral (content "dev": development build, which
    // has render counts and profiler markers but runs slower). Release builds (or "zip") also package Builds/Viral.zip
    // without Unity's DoNotShip / DontShipIt backup and debug folders. Result, time, size and errors to Temp/ClaudeBuild.txt.
    // Backend: IL2CPP (C# compiled ahead of time to native code: no JIT hitches, faster scripts) when its module is
    // installed, else Mono; "mono" forces Mono. The project's own setting is IL2CPP Master (whole-program optimized: the
    // fastest, but its link step redoes everything: the first build was 17 min); these requested builds use Release
    // (incremental, a few % slower) unless the request says "master", then put the setting back. Editor stays Mono.
    static void Build(bool dev, bool forceMono = false, bool master = false, bool zip = false)
    {
        var standalone = UnityEditor.Build.NamedBuildTarget.Standalone;
        bool il2cpp = !forceMono && Il2CppInstalled();
        ScriptingImplementation backend = PlayerSettings.GetScriptingBackend(standalone);
        Il2CppCompilerConfiguration config = PlayerSettings.GetIl2CppCompilerConfiguration(standalone);
        PlayerSettings.SetScriptingBackend(standalone, il2cpp ? ScriptingImplementation.IL2CPP : ScriptingImplementation.Mono2x);
        PlayerSettings.resizableWindow = true; // windowed, it can be resized / maximized (it was off: a fixed window)
        if (il2cpp)
        {
            PlayerSettings.SetIl2CppCompilerConfiguration(standalone, master && !dev ? Il2CppCompilerConfiguration.Master : Il2CppCompilerConfiguration.Release);
            PlayerSettings.SetIl2CppCodeGeneration(standalone, UnityEditor.Build.Il2CppCodeGeneration.OptimizeSpeed);
        }
        var options = new BuildPlayerOptions
        {
            scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray(),
            locationPathName = BuildPath,
            target = BuildTarget.StandaloneWindows64,
            options = dev ? BuildOptions.Development : BuildOptions.None,
        };
        var sb = new StringBuilder();
        // Unity refuses to build over a player made with the other backend: the folder is build output only, clear it.
        string folder = Path.GetDirectoryName(BuildPath);
        bool wasMono = Directory.Exists(Path.Combine(folder, "MonoBleedingEdge")), wasIl2cpp = File.Exists(Path.Combine(folder, "GameAssembly.dll"));
        if ((il2cpp && wasMono) || (!il2cpp && wasIl2cpp)) Directory.Delete(folder, true);
        try
        {
            UnityEditor.Build.Reporting.BuildReport r = BuildPipeline.BuildPlayer(options);
            UnityEditor.Build.Reporting.BuildSummary s = r.summary;
            string zipNote = "";
            if (s.result == UnityEditor.Build.Reporting.BuildResult.Succeeded && (!dev || zip))
                zipNote = $", zip {ZipBuild(folder, ZipPath) / (1024 * 1024)} MB";
            sb.AppendLine($"{s.result} {(dev ? "development" : "release")} {(il2cpp ? (master && !dev ? "IL2CPP Master" : "IL2CPP") : "Mono")} build in {s.totalTime.TotalSeconds:0} s, " +
                          $"{s.totalSize / (1024 * 1024)} MB{zipNote}, {s.totalErrors} errors, {s.totalWarnings} warnings: {Path.GetFullPath(BuildPath)}");
            foreach (var step in r.steps)
                foreach (var m in step.messages)
                    if (m.type == LogType.Error || m.type == LogType.Exception) sb.AppendLine("  " + m.content);
        }
        catch (Exception e) { sb.AppendLine("Build threw: " + e); }
        PlayerSettings.SetScriptingBackend(standalone, backend);
        PlayerSettings.SetIl2CppCompilerConfiguration(standalone, config);
        File.WriteAllText(BuildReport, sb.ToString());
    }

    static long ZipBuild(string folder, string zipPath)
    {
        string root = Path.GetFullPath(folder).TrimEnd('\\', '/');
        string tmp = zipPath + ".tmp";
        if (File.Exists(tmp)) File.Delete(tmp);
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (string top in Directory.GetFileSystemEntries(root))
            {
                string name = Path.GetFileName(top);
                if (name.IndexOf("DoNotShip", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("DontShipIt", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (Directory.Exists(top))
                {
                    foreach (string file in Directory.GetFiles(top, "*", SearchOption.AllDirectories))
                        AddZipEntry(archive, root, file);
                }
                else
                {
                    AddZipEntry(archive, root, top);
                }
            }
        }
        if (File.Exists(zipPath)) File.Delete(zipPath);
        File.Move(tmp, zipPath);
        return new FileInfo(zipPath).Length;
    }

    static void AddZipEntry(ZipArchive archive, string root, string file)
    {
        string rel = file.Substring(root.Length + 1).Replace('\\', '/');
        ZipArchiveEntry e = archive.CreateEntry(rel, System.IO.Compression.CompressionLevel.Optimal);
        e.LastWriteTime = File.GetLastWriteTime(file);
        using (Stream src = File.OpenRead(file))
        using (Stream dst = e.Open())
            src.CopyTo(dst);
    }

    // The Windows IL2CPP player variations ship with the "Windows Build Support (IL2CPP)" module.
    static bool Il2CppInstalled()
    {
        string variations = Path.Combine(BuildPipeline.GetPlaybackEngineDirectory(BuildTarget.StandaloneWindows64, BuildOptions.None), "Variations");
        return Directory.Exists(variations) && Directory.GetDirectories(variations, "*il2cpp*").Length > 0;
    }

    // Request read (it survives the domain reload on entering play in SessionState), then started once Perf exists.
    static void Profile()
    {
        if (File.Exists(ProfileRequest))
        {
            string ask = File.ReadAllText(ProfileRequest).Trim();
            File.Delete(ProfileRequest);
            SessionState.SetString(ProfileKey, (EditorApplication.isPlaying ? "stay " : "exit ") + ask);
            if (!EditorApplication.isPlaying) Play();
            return;
        }
        string job = SessionState.GetString(ProfileKey, "");
        // Only once play has really started: isPlaying turns true at the request, before the session exists, and with
        // domain reload off Perf.I still points at last session's object then (the run started on it and was lost).
        if (job == "" || !s_entered || !Perf.I || Perf.Busy) return;
        if (job.StartsWith("exit") && !SessionState.GetBool(AutomatedKey, false)) { SessionState.EraseString(ProfileKey); return; }
        SessionState.EraseString(ProfileKey);
        bool exit = job.StartsWith("exit");
        Match seconds = Regex.Match(job, @"seconds\s+([\d.]+)"), swarm = Regex.Match(job, @"swarm\s+(\d+)");
        if (swarm.Success) Swarm.Spawn(int.Parse(swarm.Groups[1].Value));
        Perf.Run(job.Contains("full"), seconds.Success ? float.Parse(seconds.Groups[1].Value, CultureInfo.InvariantCulture) : 3f,
                 _ => { if (exit) EditorApplication.isPlaying = false; }, markers: !job.Contains("frames"));
    }

    static void Update()
    {
        // Temp/ClaudeNet.request ("host" / "join address"): NetSession reads it in play; this only starts play for it
        // (each editor, a ParrelSync clone too, has its own Temp).
        if (File.Exists("Temp/ClaudeNet.request") && !EditorApplication.isPlaying && !EditorApplication.isCompiling)
            Play();
        // Before the compiling guard: a script compile held back until play ends reads as compiling the whole time.
        if (File.Exists(StopRequest))
        {
            File.Delete(StopRequest);
            ClearPendingPlayTests();
            EditorApplication.isPlaying = false; // a stuck session ends without the user
        }
        ReloadTest();
        AllocTest();
        if (EditorApplication.isCompiling) return;
        if (File.Exists(PrefRequest)) // lines "Key=int": editor preferences (EditorPrefs), e.g. ScriptCompilationDuringPlay=1
        {
            foreach (string line in File.ReadAllLines(PrefRequest))
            {
                string[] kv = line.Split('=');
                if (kv.Length == 2 && int.TryParse(kv[1].Trim(), out int v))
                {
                    EditorPrefs.SetInt(kv[0].Trim(), v);
                    Debug.Log($"EditorRequests: editor preference {kv[0].Trim()} = {v}");
                }
            }
            File.Delete(PrefRequest);
        }
        if (File.Exists(PlayModeRequest) && !EditorApplication.isPlaying)
        {
            bool fast = !File.ReadAllText(PlayModeRequest).Contains("slow");
            File.Delete(PlayModeRequest);
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = fast ? EnterPlayModeOptions.DisableDomainReload : EnterPlayModeOptions.None;
            AssetDatabase.SaveAssets();
            Debug.Log("EditorRequests: entering play mode " + (fast ? "without a domain reload (fast)" : "with a domain reload"));
        }
        if (File.Exists(BuildRequest) && !EditorApplication.isPlaying)
        {
            string ask = File.ReadAllText(BuildRequest);
            File.Delete(BuildRequest);
            Build(ask.Contains("dev"), ask.Contains("mono"), ask.Contains("master"), ask.Contains("zip")); // now: a delayCall was lost to a script reload once and the build never ran
        }
        if (File.Exists(RefreshRequest) && !EditorApplication.isPlaying)
        {
            File.Delete(RefreshRequest);
            AssetDatabase.Refresh(); // imports + compiles changed scripts without the window having focus
            // A compile deferred during play ("Recompile After Finished Playing") isn't redone by a Refresh that finds
            // nothing new: the editor kept old assemblies and a build failed on mismatched class layouts. Force it.
            UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation();
        }
        Profile();
        if (File.Exists(QualityRequest))
        {
            string name = File.ReadAllText(QualityRequest).Trim();
            File.Delete(QualityRequest);
            int i = Array.IndexOf(QualitySettings.names, name);
            if (i < 0) Debug.LogWarning($"EditorRequests: no quality tier '{name}' ({string.Join(", ", QualitySettings.names)})");
            else
            {
                QualitySettings.SetQualityLevel(i, true);
                AssetDatabase.SaveAssets();
                Debug.Log($"EditorRequests: quality tier set to {name}");
            }
        }
        if (File.Exists(MemoryRequest) && !EditorApplication.isPlaying)
        {
            bool play = File.ReadAllText(MemoryRequest).Contains("play");
            File.Delete(MemoryRequest);
            string report = MemoryCensus();
            if (!play) { File.WriteAllText(MemoryReport, report); return; }
            SessionState.SetString(PhaseKey + ".edit", report); // survives the domain reload on entering play mode
            SessionState.SetString(PhaseKey, "enter");
            Play();
        }
        string phase = SessionState.GetString(PhaseKey, "");
        if (EditorApplication.isPlaying && double.TryParse(phase, out double due) && EditorApplication.timeSinceStartup >= due)
        {
            SessionState.EraseString(PhaseKey);
            File.WriteAllText(MemoryReport, MemoryCensus() + "\n\n==== Before play (edit mode) ====\n" +
                                            SessionState.GetString(PhaseKey + ".edit", ""));
            SessionState.EraseString(PhaseKey + ".edit");
            EditorApplication.isPlaying = false;
        }
    }

    [MenuItem("Tools/Managed Memory Census")]
    static void CensusMenu()
    {
        File.WriteAllText(MemoryReport, MemoryCensus());
        Debug.Log("Managed memory census written to " + MemoryReport);
    }

    // ---------------------------------------------------------------- memory census

    const int ObjectHeader = 16, RefSize = 8, ArrayHeader = 32;

    static readonly HashSet<object> s_seen = new HashSet<object>(RefEq.Instance);
    static readonly Dictionary<Type, FieldInfo[]> s_fields = new Dictionary<Type, FieldInfo[]>();
    static readonly Dictionary<Type, int> s_sizes = new Dictionary<Type, int>();
    static readonly Dictionary<Type, bool> s_hasRefs = new Dictionary<Type, bool>();

    static string MemoryCensus()
    {
        var sb = new StringBuilder();
        long before = GC.GetTotalMemory(false);
        long after = GC.GetTotalMemory(true);
        sb.AppendLine($"Managed memory census, {DateTime.Now:yyyy-MM-dd HH:mm:ss}, {(EditorApplication.isPlaying ? "play mode" : "edit mode")}");
        sb.AppendLine($"GC heap in use: {Mb(before)} before a full collect, {Mb(after)} after (live objects: editor + game)");
        sb.AppendLine($"Reserved (Profiler 'GC Reserved'): {Mb(UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong())}");
        sb.AppendLine();

        s_seen.Clear();
        var game = typeof(Organism).Assembly;
        var byField = new Dictionary<string, (long bytes, int owners)>();
        var byType = new Dictionary<Type, (long bytes, int count)>();

        // Statics first, so shared tables are charged to their static field and not to whichever instance reached them.
        foreach (var t in game.GetTypes())
        {
            if (t.ContainsGenericParameters) continue;
            foreach (var f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (f.IsLiteral) continue;
                object v;
                try { v = f.GetValue(null); } catch { continue; }
                long b = Size(v, f.FieldType, 0);
                if (b > 0) Add(byField, "static " + Name(t) + "." + f.Name, b);
            }
        }

        foreach (var o in Resources.FindObjectsOfTypeAll<ScriptableObject>().Cast<Object>()
                     .Concat(Resources.FindObjectsOfTypeAll<MonoBehaviour>()))
        {
            var t = o.GetType();
            if (t.Assembly != game) continue;
            long total = 0;
            foreach (var f in InstanceFields(t))
            {
                object v;
                try { v = f.GetValue(o); } catch { continue; }
                long b = Size(v, f.FieldType, 0);
                if (b <= 0) continue;
                total += b;
                Add(byField, Name(t) + "." + f.Name, b);
            }
            byType.TryGetValue(t, out var e);
            byType[t] = (e.bytes + total, e.count + 1);
        }

        long sum = byField.Values.Sum(v => v.bytes);
        sb.AppendLine($"Reachable from Viral fields: {Mb(sum)} (estimate: headers + payloads, each object counted once)");
        sb.AppendLine();
        sb.AppendLine("-- By script type (instances) --");
        foreach (var kv in byType.OrderByDescending(k => k.Value.bytes).Take(30))
            sb.AppendLine($"{Mb(kv.Value.bytes),12}  x{kv.Value.count,-6} {Name(kv.Key)}");
        sb.AppendLine();
        sb.AppendLine("-- By field (summed over instances) --");
        foreach (var kv in byField.OrderByDescending(k => k.Value.bytes).Take(60))
            sb.AppendLine($"{Mb(kv.Value.bytes),12}  x{kv.Value.owners,-6} {kv.Key}");
        s_seen.Clear();
        return sb.ToString();
    }

    static void Add(Dictionary<string, (long bytes, int owners)> d, string key, long b)
    {
        d.TryGetValue(key, out var e);
        d[key] = (e.bytes + b, e.owners + 1);
    }

    // Managed bytes reachable from v that nothing counted before. Unity objects are counted as a reference only (they
    // are walked as roots of their own); delegates as their object only.
    static long Size(object v, Type declared, int depth)
    {
        if (v == null) return 0;
        var t = v.GetType();
        if (t.IsValueType) return StructRefs(v, t, depth); // inline struct: its bytes are in the container, walk its references
        if (v is Object || v is Delegate || v is Type || v is MemberInfo) return 0;
        if (!s_seen.Add(v)) return 0;
        if (depth > 64) return ObjectHeader;

        if (v is string s) return 20 + 2L * s.Length;
        if (v is Array a)
        {
            var et = t.GetElementType();
            long bytes = ArrayHeader + (long)a.Length * ElementSize(et);
            if (HasRefs(et))
                foreach (var e in a) bytes += et.IsValueType ? StructRefs(e, et, depth + 1) : Size(e, et, depth + 1);
            return bytes;
        }

        long total = ObjectHeader;
        foreach (var f in InstanceFields(t))
        {
            total += ElementSize(f.FieldType);
            if (!HasRefs(f.FieldType)) continue;
            object fv;
            try { fv = f.GetValue(v); } catch { continue; }
            total += f.FieldType.IsValueType ? StructRefs(fv, f.FieldType, depth + 1) : Size(fv, f.FieldType, depth + 1);
        }
        return total;
    }

    // What a struct's reference fields reach (its own bytes are already in the container).
    static long StructRefs(object v, Type t, int depth)
    {
        if (v == null || !HasRefs(t) || depth > 64) return 0;
        long total = 0;
        foreach (var f in InstanceFields(t))
        {
            if (!HasRefs(f.FieldType)) continue;
            object fv;
            try { fv = f.GetValue(v); } catch { continue; }
            total += f.FieldType.IsValueType ? StructRefs(fv, f.FieldType, depth + 1) : Size(fv, f.FieldType, depth + 1);
        }
        return total;
    }

    static int ElementSize(Type t)
    {
        if (!t.IsValueType) return RefSize;
        if (s_sizes.TryGetValue(t, out int n)) return n;
        try { n = UnsafeUtility.SizeOf(t); }
        catch { n = InstanceFields(t).Sum(f => ElementSize(f.FieldType)); }
        return s_sizes[t] = Mathf.Max(1, n);
    }

    static bool HasRefs(Type t)
    {
        if (!t.IsValueType) return true;
        if (t.IsPrimitive || t.IsEnum) return false;
        if (s_hasRefs.TryGetValue(t, out bool r)) return r;
        s_hasRefs[t] = false; // guards recursion
        r = InstanceFields(t).Any(f => HasRefs(f.FieldType));
        return s_hasRefs[t] = r;
    }

    static FieldInfo[] InstanceFields(Type t)
    {
        if (s_fields.TryGetValue(t, out var fs)) return fs;
        var list = new List<FieldInfo>();
        for (var c = t; c != null && c != typeof(MonoBehaviour) && c != typeof(ScriptableObject) && c != typeof(object); c = c.BaseType)
            list.AddRange(c.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
        return s_fields[t] = list.ToArray();
    }

    static string Name(Type t) => t.FullName ?? t.Name;
    static string Mb(long b) => b >= 1 << 20 ? $"{b / 1048576.0:0.0} MB" : $"{b / 1024.0:0.0} KB";

    sealed class RefEq : IEqualityComparer<object>
    {
        public static readonly RefEq Instance = new RefEq();
        public new bool Equals(object a, object b) => ReferenceEquals(a, b);
        public int GetHashCode(object o) => RuntimeHelpers.GetHashCode(o);
    }

    // ---------------------------------------------------------------- mid-play reload test
    // Temp/ClaudeReload.request: enter play, let it settle, census every static in the game assembly + live components,
    // force a domain reload mid-play ("Recompile And Continue Playing"), wait, census again, collect every error logged
    // after the reload, write Temp/ClaudeReload.txt, stop. Phases live in SessionState (they span the reload).

    const string ReloadRequest = "Temp/ClaudeReload.request", ReloadReport = "Temp/ClaudeReload.txt";
    const string ReloadKey = "EditorRequests.reload", ReloadBefore = "EditorRequests.reloadBefore",
                 ReloadPref = "EditorRequests.reloadPref", CompileDuringPlay = "ScriptCompilationDuringPlay",
                 ReloadProbe = "Assets/Viral/Editor/ReloadProbe.cs";
    const double ReloadSettle = 8.0, ReloadAfter = 5.0, ReloadTimeout = 40.0;
    static bool s_requestedReload; // true only in the domain that asked for the reload
    static readonly List<string> s_reloadErrors = new List<string>();

    static void OnLog(string message, string stack, LogType type)
    {
        if (type == LogType.Log || type == LogType.Warning) return;
        if (!SessionState.GetString(ReloadKey, "").StartsWith("after:")) return;
        string where = stack?.Split('\n').FirstOrDefault(l => l.Contains("Assets/")) ?? "";
        lock (s_reloadErrors) s_reloadErrors.Add($"{type}: {message.Split('\n')[0]}  {where.Trim()}");
    }

    static void ReloadTest()
    {
        if (File.Exists(ReloadRequest) && !EditorApplication.isPlaying)
        {
            File.Delete(ReloadRequest);
            SessionState.SetInt(ReloadPref, EditorPrefs.GetInt(CompileDuringPlay, 0));
            // Read when play starts (set mid-play it's ignored): Recompile And Continue Playing, for this test only.
            EditorPrefs.SetInt(CompileDuringPlay, 0);
            SessionState.SetString(ReloadKey, "enter");
            Play();
            return;
        }
        string phase = SessionState.GetString(ReloadKey, "");
        if (phase == "") return;
        double now = EditorApplication.timeSinceStartup;
        if (phase == "enter")
        {
            if (s_entered) SessionState.SetString(ReloadKey, "wait:" + (now + ReloadSettle).ToString("R"));
            return;
        }
        if (phase.StartsWith("wait:"))
        {
            if (!EditorApplication.isPlaying) { FinishReload("play stopped before the reload"); return; }
            if (now < double.Parse(phase.Substring(5))) return;
            SessionState.SetString(ReloadBefore, Census());
            SessionState.SetString(ReloadKey, "reloading:" + (now + ReloadTimeout).ToString("R"));
            s_requestedReload = true;
            // A real change is what makes Unity reload (RequestScriptReload does nothing in play mode; a clean rebuild of
            // every assembly took minutes): a one-line probe in the small editor assembly, git-ignored.
            File.WriteAllText(ReloadProbe, $"static class ReloadProbe {{ const long Stamp = {DateTime.Now.Ticks}; }}\n");
            AssetDatabase.ImportAsset(ReloadProbe, ImportAssetOptions.ForceUpdate);
            return;
        }
        if (phase.StartsWith("reloading:"))
        {
            if (!s_requestedReload) // the new domain: the reload happened
            {
                lock (s_reloadErrors) s_reloadErrors.Clear();
                SessionState.SetString(ReloadKey, "after:" + (now + ReloadAfter).ToString("R"));
            }
            else if (now > double.Parse(phase.Substring(10))) FinishReload("no reload happened within the timeout");
            return;
        }
        if (phase.StartsWith("after:") && now >= double.Parse(phase.Substring(6))) FinishReload(null);
    }

    static void FinishReload(string failure)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Mid-play reload test {DateTime.Now:yyyy-MM-dd HH:mm:ss}" + (failure != null ? ": " + failure : ""));
        if (failure == null)
        {
            string[] before = SessionState.GetString(ReloadBefore, "").Split('\n'), after = Census().Split('\n');
            var was = before.Where(l => l.Contains('\t')).ToDictionary(l => l.Split('\t')[0], l => l.Split('\t')[1]);
            var now = after.Where(l => l.Contains('\t')).ToDictionary(l => l.Split('\t')[0], l => l.Split('\t')[1]);
            List<string> errors;
            lock (s_reloadErrors) errors = new List<string>(s_reloadErrors);
            sb.AppendLine($"\n== Errors after the reload: {errors.Count} ({errors.Distinct().Count()} distinct) ==");
            foreach (var g in errors.GroupBy(e => e).OrderByDescending(g => g.Count()).Take(60))
                sb.AppendLine($"{g.Count(),5}x  {g.Key}");
            sb.AppendLine("\n== Changed by the reload (before -> after); 'live' = components in the scene ==");
            foreach (string key in was.Keys.Union(now.Keys).OrderBy(k => k))
            {
                was.TryGetValue(key, out string a);
                now.TryGetValue(key, out string b);
                if (a != b) sb.AppendLine($"{key}: {a ?? "-"} -> {b ?? "-"}");
            }
        }
        File.WriteAllText(ReloadReport, sb.ToString());
        EditorPrefs.SetInt(CompileDuringPlay, SessionState.GetInt(ReloadPref, 1));
        SessionState.EraseString(ReloadKey);
        SessionState.EraseString(ReloadBefore);
        EditorApplication.isPlaying = false;
    }

    // "Type.field<TAB>value" for every static in the game assembly (collections by count, objects set / null, events by
    // handlers), then "live Type<TAB>n" for every component type with instances in the scene.
    static string Census()
    {
        var sb = new StringBuilder();
        Assembly game = typeof(Organism).Assembly;
        Type[] types;
        try { types = game.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
        foreach (Type t in types)
        {
            if (t.ContainsGenericParameters) continue;
            foreach (FieldInfo f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (f.IsLiteral || f.Name.Contains("<") && !f.Name.Contains("k__BackingField")) continue;
                object v;
                try { v = f.GetValue(null); } catch { continue; }
                string value;
                if (v is Delegate d) value = "handlers " + d.GetInvocationList().Length;
                else if (typeof(Delegate).IsAssignableFrom(f.FieldType)) value = "handlers 0";
                else if (typeof(Object).IsAssignableFrom(f.FieldType)) value = (Object)v ? "set" : "null";
                else if (v != null && !(v is string) && v.GetType().GetProperty("Count") is PropertyInfo count && count.GetIndexParameters().Length == 0)
                    value = "count " + count.GetValue(v);
                else continue; // plain values (numbers, flags) and other types: not compared
                sb.Append(t.FullName).Append('.').Append(f.Name.Replace("k__BackingField", "").Trim('<', '>')).Append('\t').Append(value).Append('\n');
            }
            if (typeof(MonoBehaviour).IsAssignableFrom(t) && !t.IsAbstract)
            {
                Object[] live = Object.FindObjectsByType(t, FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                if (live.Length > 0) sb.Append("live ").Append(t.FullName).Append('\t').Append(live.Length).Append('\n');
                InstanceCensus(t, live, sb);
            }
        }

        // What the game is doing: a system that silently lost its buffers or its footing shows here, not as an error.
        int grounded = 0;
        foreach (Organism o in Organism.All) if (o && o.OnSurface) grounded++;
        sb.Append("metric organisms on a surface\t").Append(grounded).Append(" of ").Append(Organism.All.Count).Append('\n');
        // One frame's counters are noisy: only a large drop means something stopped drawing.
        sb.Append("metric (last frame) tris / batches\t").Append(Perf.LastTris / 100000 * 100).Append("k / ")
          .Append(Perf.LastBatches / 50 * 50).Append('\n');
        return sb.ToString();
    }

    // Per component type, each runtime-only (unsaved) reference field: how many live instances have it set. Read again
    // seconds after the reload, a field set before and still empty is state the reload lost and nothing rebuilt.
    static void InstanceCensus(Type t, Object[] live, StringBuilder sb)
    {
        for (Type type = t; type != null && type != typeof(MonoBehaviour); type = type.BaseType)
            foreach (FieldInfo f in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                bool saved = (f.IsPublic || f.IsDefined(typeof(SerializeField), false) || f.IsDefined(typeof(SerializeReference), false))
                             && !f.IsDefined(typeof(NonSerializedAttribute), false);
                if (saved || f.FieldType.IsValueType && Nullable.GetUnderlyingType(f.FieldType) == null) continue;
                if (f.Name.Contains("k__BackingField") && f.FieldType.IsValueType) continue;
                int set = 0;
                foreach (Object o in live)
                {
                    object v = f.GetValue(o);
                    if (v is Object uo ? uo : v != null) set++;
                }
                sb.Append("inst ").Append(t.Name).Append('.').Append(f.Name).Append('\t').Append(set).Append('/').Append(live.Length).Append('\n');
            }
    }

    // ---------------------------------------------------------------- allocation report
    // Temp/ClaudeAlloc.request: who makes the managed garbage. Profiler on for N frames of play, then every GC.Alloc
    // sample on the main thread is summed under the marker it sits in (script methods are markers, so no deep profile).
    const string AllocRequest = "Temp/ClaudeAlloc.request", AllocReport = "Temp/ClaudeAlloc.txt", AllocKey = "EditorRequests.alloc";
    static int s_allocFirst = -1, s_allocFrames;
    static double s_allocStart;
    static bool s_allocStacks;
    static readonly Dictionary<string, float> s_allocWorst = new Dictionary<string, float>(); // static-ok: scratch, cleared per report
    static float s_allocSettle, s_allocFly;
    static int s_allocFlyFrame;
    static Vector3 s_allocFlyFrom;

    static void AllocTest()
    {
        if (File.Exists(AllocRequest) && !EditorApplication.isCompiling)
        {
            string ask = File.ReadAllText(AllocRequest);
            Match m = Regex.Match(ask, @"frames\s+(\d+)");
            File.Delete(AllocRequest);
            s_allocFrames = m.Success ? int.Parse(m.Groups[1].Value) : 120;
            SessionState.SetString(AllocKey, EditorApplication.isPlaying ? "stay" : "exit");
            SessionState.SetInt(AllocKey + ".frames", s_allocFrames);
            SessionState.SetBool(AllocKey + ".stacks", ask.Contains("stacks"));
            Match settle = Regex.Match(ask, @"settle\s+([\d.]+)"), fly = Regex.Match(ask, @"fly\s+([\d.]+)");
            SessionState.SetFloat(AllocKey + ".settle", settle.Success ? float.Parse(settle.Groups[1].Value, CultureInfo.InvariantCulture) : 3f);
            SessionState.SetFloat(AllocKey + ".fly", fly.Success ? float.Parse(fly.Groups[1].Value, CultureInfo.InvariantCulture) : 0f);
            s_allocFirst = -1;
            s_allocStart = EditorApplication.timeSinceStartup;
            if (!EditorApplication.isPlaying) Play();
            return;
        }
        string phase = SessionState.GetString(AllocKey, "");
        if (phase == "" || !s_entered) return;
        if (phase == "exit" && s_allocFirst < 0 && s_allocStart == 0 && !SessionState.GetBool(AutomatedKey, false)) { ClearPendingPlayTests(); return; }
        if (s_allocFrames == 0) s_allocFrames = SessionState.GetInt(AllocKey + ".frames", 120);
        Application.runInBackground = true; // an unfocused editor runs no play-mode frames
        s_allocFly = SessionState.GetFloat(AllocKey + ".fly", 0f);
        if (s_allocFly > 0f) AllocFly();
        if (s_allocFirst < 0)
        {
            if (s_allocStart == 0) s_allocStart = EditorApplication.timeSinceStartup;
            if (EditorApplication.timeSinceStartup - s_allocStart < SessionState.GetFloat(AllocKey + ".settle", 3f)) return; // let the world settle
            ProfilerDriver.ClearAllFrames();
            ProfilerDriver.profileEditor = false;
            s_allocStacks = SessionState.GetBool(AllocKey + ".stacks", false);
            if (s_allocStacks) ProfilerDriver.memoryRecordMode = ProfilerMemoryRecordMode.GCAlloc;
            ProfilerDriver.enabled = true;
            s_allocFirst = Time.frameCount;
            VirusMovement p = Object.FindAnyObjectByType<VirusMovement>();
            if (p) s_allocFlyFrom = p.transform.position;
            return;
        }
        if (Time.frameCount - s_allocFirst < s_allocFrames + 2) return;
        ProfilerDriver.enabled = false;
        if (s_allocStacks) ProfilerDriver.memoryRecordMode = ProfilerMemoryRecordMode.None;

        var bytes = new Dictionary<string, double>();
        s_allocWorst.Clear();
        Dictionary<string, double> sites = s_allocStacks ? new Dictionary<string, double>() : null;
        var children = new List<int>();
        int frames = 0;
        double total = 0;
        for (int f = ProfilerDriver.firstFrameIndex; f >= 0 && f <= ProfilerDriver.lastFrameIndex; f++)
            using (HierarchyFrameDataView view = ProfilerDriver.GetHierarchyFrameDataView(f, 0,
                       HierarchyFrameDataView.ViewModes.MergeSamplesWithTheSameName, HierarchyFrameDataView.columnGcMemory, false))
            {
                if (view == null || !view.valid) continue;
                frames++;
                total += Walk(view, view.GetRootItemID(), "", "", bytes, sites);
            }

        var sb = new StringBuilder();
        sb.AppendLine($"Managed allocations {DateTime.Now:yyyy-MM-dd HH:mm:ss}, main thread, {frames} frames");
        if (s_allocFly > 0f)
        {
            VirusMovement player = Object.FindAnyObjectByType<VirusMovement>();
            sb.AppendLine($"flying {s_allocFly} m/s: player moved {(player ? (player.transform.position - s_allocFlyFrom).magnitude : 0f):0} m since the capture began");
        }
        sb.AppendLine($"total {total / Math.Max(frames, 1) / 1024.0:0.0} KB per frame\n\nKB/frame  where (the marker each GC.Alloc sat in, its parent before >)");
        sb.Append("worst frame ms of game markers (WorldStreamer / FarField / Simulation / CellInterior):");
        foreach (var pair in s_allocWorst.OrderByDescending(p => p.Value).Take(8)) sb.Append($"  {pair.Key} {pair.Value:0.00}");
        sb.AppendLine().AppendLine();
        foreach (var pair in bytes.OrderByDescending(p => p.Value).Take(50))
            sb.AppendLine($"{pair.Value / Math.Max(frames, 1) / 1024.0,8:0.00}  {pair.Key}");
        if (sites != null)
        {
            sb.AppendLine().AppendLine("KB/frame  call site (innermost frames first, game code from the first Assets/ frame)");
            foreach (var pair in sites.OrderByDescending(p => p.Value).Take(80))
                sb.AppendLine($"{pair.Value / Math.Max(frames, 1) / 1024.0,8:0.00}  {pair.Key}");
        }
        File.WriteAllText(AllocReport, sb.ToString());

        bool exit = phase == "exit";
        SessionState.EraseString(AllocKey);
        SessionState.EraseBool(AllocKey + ".stacks");
        SessionState.EraseFloat(AllocKey + ".settle");
        SessionState.EraseFloat(AllocKey + ".fly");
        s_allocFly = 0f;
        s_allocFlyFrame = 0;
        s_allocStacks = false;
        s_allocFirst = -1;
        s_allocFrames = 0;
        s_allocStart = 0;
        if (exit) EditorApplication.isPlaying = false;
    }

    // The player teleported along the loop (round the vessel's axis) each new frame: streaming as if flying fast.
    static void AllocFly()
    {
        if (Time.frameCount == s_allocFlyFrame) return;
        s_allocFlyFrame = Time.frameCount;
        VirusMovement player = Object.FindAnyObjectByType<VirusMovement>();
        Vessel vessel = Vessel.Active;
        if (!player || !vessel) return;
        Organism o = player.Organism;
        if (o && o.grounded.surface.Attached) o.grounded.surface.Detach(Vector3.zero); // landed on a cell: off it
        Vector3 p = player.transform.position;
        Vector3 along = Vector3.Cross(vessel.Axis, p - vessel.LoopCentre).normalized;
        Vector3 to = p + along * (s_allocFly * Time.deltaTime);
        player.transform.position = to;
        if (player.TryGetComponent(out Rigidbody rb))
        {
            rb.position = to;
            if (!rb.isKinematic) rb.linearVelocity = along * s_allocFly;
        }
    }

    // Sums the GC.Alloc samples under 'id' into 'into' keyed by "grandparent > parent"; returns the bytes.
    // 'sites' (stacks on): also keyed by the sample's call site.
    static double Walk(HierarchyFrameDataView view, int id, string parent, string grand, Dictionary<string, double> into, Dictionary<string, double> sites)
    {
        string name = view.GetItemName(id);
        if (name == "GC.Alloc")
        {
            double b = view.GetItemColumnDataAsFloat(id, HierarchyFrameDataView.columnGcMemory);
            string key = grand == "" ? parent : grand + " > " + parent;
            into[key] = (into.TryGetValue(key, out double was) ? was : 0) + b;
            if (sites != null) Sites(view, id, key, sites);
            return b;
        }
        if (name.StartsWith("WorldStreamer.") || name.StartsWith("FarField.") || name.StartsWith("Simulation.") || name == "CellInterior.Tick")
        {
            float ms = view.GetItemColumnDataAsFloat(id, HierarchyFrameDataView.columnTotalTime);
            if (!s_allocWorst.TryGetValue(name, out float was) || ms > was) s_allocWorst[name] = ms;
        }
        var kids = new List<int>();
        view.GetItemChildren(id, kids);
        double sum = 0;
        bool root = id == view.GetRootItemID();
        foreach (int c in kids) sum += Walk(view, c, root ? parent : name, root ? grand : parent, into, sites);
        return sum;
    }

    // Each merged GC.Alloc sample's callstack: the frames up to and including the first two in Assets/ code.
    static void Sites(HierarchyFrameDataView view, int id, string marker, Dictionary<string, double> sites)
    {
        int n = view.GetItemMergedSamplesCount(id);
        var sizes = new List<double>();
        view.GetItemMergedSamplesColumnDataAsDoubles(id, HierarchyFrameDataView.columnGcMemory, sizes);
        var stack = new List<ulong>();
        var sb = new StringBuilder();
        for (int i = 0; i < n; i++)
        {
            stack.Clear();
            view.GetItemMergedSampleCallstack(id, i, stack);
            sb.Clear();
            int game = 0, shown = 0;
            foreach (ulong addr in stack)
            {
                FrameDataView.MethodInfo mi = view.ResolveMethodInfo(addr);
                if (string.IsNullOrEmpty(mi.methodName)) continue;
                bool ours = mi.sourceFileName != null && mi.sourceFileName.Replace('\\', '/').Contains("/Assets/");
                if (!ours && game == 0 && shown >= 3) continue; // deep framework frames: keep the outermost few
                if (sb.Length > 0) sb.Append(" < ");
                sb.Append(mi.methodName);
                if (ours) sb.Append(" (").Append(Path.GetFileName(mi.sourceFileName)).Append(':').Append(mi.sourceFileLine).Append(')');
                shown++;
                if (ours && ++game >= 2) break;
            }
            string key = sb.Length > 0 ? sb.ToString() : "(no stack) " + marker;
            double b = i < sizes.Count ? sizes[i] : 0;
            sites[key] = (sites.TryGetValue(key, out double was) ? was : 0) + b;
        }
    }
}
