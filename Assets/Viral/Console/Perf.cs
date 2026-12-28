using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;
using Object = UnityEngine.Object;

/// <summary>
/// Every performance tool in one place, the same in the editor and in builds. Creates itself on play.
///   P  overlay: FPS (average, 1% low, worst), CPU main / render / GPU and the bottleneck, draws, GC, memory.  O copies it.
///   F8 capture: frame-time spread, every profiler marker's time per frame (inclusive), hitches with their markers,
///      world counts. F9 also runs the experiments (each system off in turn, game time frozen; ~2 min).
/// Report: Temp/ClaudeProfile.txt in the editor, perf.txt next to the player log in a build. The editor starts one from
/// Temp/ClaudeProfile.request (EditorRequests); a build from `-perf [full]`. Notes: Console/CLAUDE.md (Perf).
/// </summary>
public class Perf : MonoBehaviour
{
    const Key ToggleKey = Key.P, CopyKey = Key.O, CaptureKey = Key.F8, ExperimentsKey = Key.F9;
    const float Refresh = 0.5f, Settle = 1f, CaptureSeconds = 3f, SteadyTimeout = 30f;
    // A hitch: over this and 2.5x the running median. The editor's own frames are ~10 ms; a build's ~1.2.
    static float HitchMs => Application.isEditor ? 30f : 6f;
    const int FontSize = 17, History = 600;
    const string Good = "#9eff73", Warn = "#ffbd4d", Bad = "#ff4757", Dim = "#6f96a8";

    public static Perf I { get; private set; }
    public static bool Busy => I && I._job != null;
    /// <summary>Last frame's render counts (0 outside the editor / dev builds).</summary>
    public static long LastTris => I && I._tris.Valid ? I._tris.LastValue : 0;
    public static long LastBatches => I && I._batches.Valid ? I._batches.LastValue : 0;
    public static string ReportPath => Application.isEditor ? "Temp/ClaudeProfile.txt" : Path.Combine(Application.persistentDataPath, "perf.txt");
    static Frame s_totals; // running totals since the last sample (the experiments measure with these)
    static float[] s_med = new float[120]; // static-ok: scratch buffer, fully overwritten before each read

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { I = null; FlySpeed = 0f; s_spawnKey = null; s_spawnCount = 0; s_totals = default; s_restore = null; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (GameScene.InMenu) return; // the menu scene: runs when the game loads (GameScene)
        // A Perf still around is a leftover from an earlier play session: it never re-enables without a domain
        // reload, so I would stay null. Replace it.
        PlayObjects.DestroyLeftovers<Perf>();
        var go = PlayObjects.Make("Perf", HideFlags.DontSave);
        DontDestroyOnLoad(go);
        go.AddComponent<Perf>();
        string[] args = Environment.GetCommandLineArgs();
        // -laptop: a weak laptop's CPU, roughly (2 job workers); same settings otherwise (no quality tiers).
        if (!Application.isEditor && Array.IndexOf(args, "-laptop") >= 0) Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount = 2;
        int at = Array.IndexOf(args, "-perf");
        if (at >= 0) WorldStreamer.ForcedSeed = 1; // benchmark runs: the same world every time
        // A build started with -perf (or -perf full) captures, writes perf.txt and quits: measurable from a script.
        // -fly V: the player pushed along the loop at V m/s the whole run (streaming / far field under load); -seconds N:
        // record markers that long (a build's hitches: dev build for markers).
        if (!Application.isEditor && at >= 0)
        {
            FlySpeed = ArgFloat(args, "-fly", 0f);
            int sp = Array.IndexOf(args, "-spawn"); // -spawn <prefab key> <count>: that many round the player first
            if (sp >= 0 && sp + 2 < args.Length && int.TryParse(args[sp + 2], out int count)) { s_spawnKey = args[sp + 1]; s_spawnCount = count; }
            Run(at + 1 < args.Length && args[at + 1] == "full", ArgFloat(args, "-seconds", CaptureSeconds), _ => Application.Quit());
        }
    }

    static float ArgFloat(string[] args, string name, float fallback)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length && float.TryParse(args[i + 1], System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture, out float v) ? v : fallback;
    }

    /// <summary>While above 0 and a run is going, the player is pushed along the vessel loop at this many m/s (off any
    /// cell it stands on): measures streaming and the far field moving. Set by `-fly V`.</summary>
    public static float FlySpeed;

    // A crowd of a streamed prefab (the creatures' GameObject path at scale), placed in a 25-90 m shell round the
    // player once the streamer is up, before the steady wait. Build arg `-spawn AutoVirus 500`.
    static string s_spawnKey;
    static int s_spawnCount;

    static IEnumerator SpawnCrowd()
    {
        if (s_spawnCount <= 0) yield break;
        VirusMovement player = null;
        for (float t = 0f; t < 20f && (!WorldStreamer.Active || !(player = VirusMovement.Local)); t += Time.unscaledDeltaTime)
            { yield return null; Beat(); }
        if (!player || !WorldStreamer.Active) yield break;
        var rng = new System.Random(7);
        int made = 0;
        for (int i = 0; i < s_spawnCount; i++)
        {
            Vector3 d = new Vector3((float)rng.NextDouble() * 2f - 1f, (float)rng.NextDouble() * 2f - 1f, (float)rng.NextDouble() * 2f - 1f);
            if (d.sqrMagnitude < 1e-4f) d = Vector3.up;
            Vector3 at = player.transform.position + d.normalized * (25f + 65f * (float)rng.NextDouble());
            if (WorldStreamer.Instance.SpawnNew(s_spawnKey, at)) made++;
        }
        Debug.Log($"Perf: spawned {made} x {s_spawnKey}");
        s_spawnCount = 0;
        Beat();
    }

    static void Fly()
    {
        VirusMovement player = VirusMovement.Local;
        Vessel vessel = Vessel.Active;
        if (!player || !vessel) return;
        Organism o = player.Organism;
        if (o && o.grounded.surface.Attached) o.grounded.surface.Detach(Vector3.zero);
        Vector3 p = player.transform.position;
        Vector3 along = Vector3.Cross(vessel.Axis, p - vessel.LoopCentre).normalized;
        Vector3 to = p + along * (FlySpeed * Time.deltaTime);
        player.transform.position = to;
        if (player.TryGetComponent(out Rigidbody rb))
        {
            rb.position = to;
            if (!rb.isKinematic) rb.linearVelocity = along * FlySpeed;
        }
    }

    /// <summary>Summed frame timings (ms) over a stretch; the properties divide them out.</summary>
    public struct Frame
    {
        public double seconds, main, wait, render, gpu;
        public int frames, timed, gpuFrames;
        public double Fps => seconds > 0 ? frames / seconds : 0;
        public double Main => timed > 0 ? Math.Max(0, main - wait) / timed : 0; // minus blocking on the GPU at present
        public double Wait => timed > 0 ? wait / timed : 0;
        public double Render => timed > 0 ? render / timed : 0;
        public double Gpu => gpuFrames > 0 ? gpu / gpuFrames : 0;
    }

    readonly float[] _frames = new float[History], _sorted = new float[History];
    readonly FrameTiming[] _timing = new FrameTiming[1];
    int _count, _head, _windowFrames, _timedFrame = -1, _beatFrame, _background = -1; // _background: runInBackground before a run (-1: none)
    float _windowTime, _windowStart, _beatTime, _timeScale = -1f;
    bool _hasTiming, _markersOn = true, _profilerWas;
    Frame _window;
    ProfilerRecorder _batches, _setPass, _draws, _tris, _gcAlloc, _used, _gcUsed;
    Coroutine _job;
    string _status;
    Action<string> _done;
    Canvas _canvas;
    Text _text;
    readonly StringBuilder _sb = new StringBuilder(1024);

    void OnEnable()
    {
        I = this;
        _batches = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Batches Count");
        _setPass = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count");
        _draws = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
        _tris = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Triangles Count");
        _gcAlloc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
        _used = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Total Used Memory");
        _gcUsed = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Used Memory");
        _windowStart = Time.unscaledTime;
    }

    void OnDisable()
    {
        _batches.Dispose(); _setPass.Dispose(); _draws.Dispose(); _tris.Dispose();
        _gcAlloc.Dispose(); _used.Dispose(); _gcUsed.Dispose();
        EndRun();
        if (_canvas) Destroy(_canvas.gameObject);
        if (I == this) I = null;
    }

    // The run's coroutine checks in every time it resumes; one that stops checking in has died (an exception).
    static void Beat() { if (I) { I._beatFrame = Time.frameCount; I._beatTime = Time.realtimeSinceStartup; } }

    // A run ends (done, given up, disabled): markers off; a running experiment, time scale and runInBackground put back.
    void EndRun()
    {
        StopMarkers();
        s_restore?.Invoke();
        s_restore = null;
        Unfreeze();
        _job = null;
        _status = null;
        if (_background >= 0) Application.runInBackground = _background == 1;
        _background = -1;
    }

    // A run whose coroutine died would leave Busy set and its caller waiting forever: give up on it.
    void GiveUp()
    {
        StopCoroutine(_job);
        EndRun();
        const string text = "Perf run failed or timed out: see the Console / Editor.log for the exception.\n";
        try { File.WriteAllText(ReportPath, text); } catch (Exception) { }
        Finish(text);
    }

    void Finish(string text)
    {
        Action<string> done = _done;
        _done = null;
        done?.Invoke(text);
    }

    void Update()
    {
        if (_job != null && Time.frameCount - _beatFrame > 3 && Time.realtimeSinceStartup - _beatTime > 15f) GiveUp(); // not on a slow frame
        if (_job != null && FlySpeed > 0f) Fly();
        Keyboard k = CommandLine.Keys; // not while typing
        if (k != null)
        {
            if (k[ToggleKey].wasPressedThisFrame) { if (!_canvas) Build(); _canvas.enabled = !_canvas.enabled; }
            if (k[CopyKey].wasPressedThisFrame) GUIUtility.systemCopyBuffer = System.Text.RegularExpressions.Regex.Replace(_text ? _text.text : "", "<.*?>", "");
            if (k[CaptureKey].wasPressedThisFrame) Run(false, CaptureSeconds, null);
            if (k[ExperimentsKey].wasPressedThisFrame) Run(true, CaptureSeconds, null);
        }

        float dt = Time.unscaledDeltaTime;
        _frames[_head] = dt;
        _head = (_head + 1) % History;
        _count = Mathf.Min(_count + 1, History);
        Add(ref _window, dt);
        Add(ref s_totals, dt);
        _windowFrames++;
        _windowTime += dt;
        if (_canvas && _canvas.enabled && Time.unscaledTime - _windowStart >= Refresh)
        {
            Overlay();
            _windowStart = Time.unscaledTime;
            _window = default;
            _windowTime = 0f;
            _windowFrames = 0;
        }
    }

    // FrameTimingManager: this frame's CPU main (+ present wait), render thread and GPU times, read once a frame.
    void Add(ref Frame f, float dt)
    {
        f.frames++;
        f.seconds += dt;
        if (_timedFrame != Time.frameCount)
        {
            _timedFrame = Time.frameCount;
            FrameTimingManager.CaptureFrameTimings();
            _hasTiming = FrameTimingManager.GetLatestTimings(1, _timing) > 0;
        }
        if (!_hasTiming) return;
        FrameTiming t = _timing[0];
        f.main += t.cpuMainThreadFrameTime;
        f.wait += t.cpuMainThreadPresentWaitTime;
        f.render += t.cpuRenderThreadFrameTime;
        f.timed++;
        if (t.gpuFrameTime > 0 && t.gpuFrameTime < 1000) { f.gpu += t.gpuFrameTime; f.gpuFrames++; } // one bogus 4e11 skewed a mean
    }

    // ------------------------------------------------------------------ overlay (no OnGUI: it allocates every frame)

    void Build()
    {
        _canvas = TerminalUI.Canvas("Perf Canvas", transform, 32000);
        Destroy(_canvas.GetComponent<GraphicRaycaster>()); // read-only, never eats clicks
        Image panel = TerminalUI.Graphic<Image>("Panel", _canvas.transform, Vector2.zero, Vector2.zero);
        panel.color = TerminalUI.Panel;
        panel.raycastTarget = false;
        RectTransform rt = panel.rectTransform;
        rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0f, 1f);
        rt.anchoredPosition = new Vector2(24f, -24f);
        var fit = panel.gameObject.AddComponent<ContentSizeFitter>();
        fit.horizontalFit = fit.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
        var layout = panel.gameObject.AddComponent<VerticalLayoutGroup>();
        layout.padding = new RectOffset(14, 14, 10, 10);
        layout.childControlWidth = layout.childControlHeight = true;
        _text = TerminalUI.Graphic<Text>("Readout", rt, Vector2.zero, Vector2.zero);
        TerminalUI.Style(_text, TerminalUI.Font(TerminalUI.DefaultFonts), FontSize, TerminalUI.Text, TextAnchor.UpperLeft);
        _text.supportRichText = true;
        _text.lineSpacing = 1.1f;
        _canvas.enabled = false;
    }

    void Overlay()
    {
        Frame w = _window;
        float avgMs = _windowTime / Mathf.Max(1, _windowFrames) * 1000f;
        // 1% low: average FPS over the slowest 1% of recent frames; and the slowest frame (sorted in a reused buffer:
        // the overlay mustn't add to the GC it reports).
        Array.Copy(_frames, _sorted, _count);
        Array.Sort(_sorted, 0, _count);
        int n = Mathf.Max(1, _count / 100);
        float sum = 0f;
        for (int i = _count - n; i < _count; i++) sum += _sorted[i];
        float lowFps = n / Mathf.Max(0.00001f, sum), worstMs = _count > 0 ? _sorted[_count - 1] * 1000f : 0f;
        _sb.Clear();
        if (_status != null) _sb.Append($"<color={Warn}>{_status}</color>\n\n");
        _sb.Append($"<color={Rate(1000f / avgMs)}>{1000f / Mathf.Max(0.001f, avgMs),5:0} FPS</color>  {avgMs,5:0.0} ms\n");
        _sb.Append($"1% low <color={Rate(lowFps)}>{lowFps:0}</color>   worst <color={Rate(1000f / worstMs)}>{worstMs:0.0} ms</color>\n\n");
        _sb.Append($"CPU main   {Ms(w.Main)}" + (w.Wait >= 0.5 ? $"  <color={Dim}>+{w.Wait:0.0} waiting on GPU</color>" : "") + "\n");
        _sb.Append($"CPU render {Ms(w.Render)}\nGPU        {(w.Gpu > 0 ? Ms(w.Gpu) : $"<color={Dim}>n/a</color>")}\nbound by   {Bottleneck(w)}\n\n");
        if (_batches.Valid && _batches.LastValue > 0)
            _sb.Append($"batches {_batches.LastValue,6}   setpass {_setPass.LastValue,5}\ndraws   {_draws.LastValue,6}   tris {Count(_tris.LastValue)}\n");
        else _sb.Append($"<color={Dim}>render counts: editor / dev builds only</color>\n");
        _sb.Append($"GC alloc {Bytes(_gcAlloc.LastValue)}/frame   memory {Bytes(_used.LastValue)} (managed {Bytes(_gcUsed.LastValue)})\n\n");
        _sb.Append($"<color={Dim}>{Setup()}</color>\n");
        _sb.Append($"<color={Dim}>{ToggleKey} hide  {CopyKey} copy  {CaptureKey} capture  {ExperimentsKey} experiments</color>\n");
        _text.text = _sb.ToString();
    }

    static string Bottleneck(Frame f)
    {
        if (f.Main <= 0) return "n/a";
        if (f.Gpu <= 0) return $"CPU {f.Main:0.0} ms (no GPU timing)";
        if (f.Gpu > f.Main * 1.1 && f.Gpu > f.Render * 1.1) return "GPU (render scale / effects)";
        return f.Render > f.Main ? "render thread (too many draws)" : "CPU main (scripts / physics)";
    }

    static string Setup()
    {
        float scale = UniversalRenderPipeline.asset ? UniversalRenderPipeline.asset.renderScale : 1f;
        string vsync = QualitySettings.vSyncCount > 0 ? "on" : Application.targetFrameRate > 0 ? $"cap {Application.targetFrameRate}" : "off";
        return $"{Screen.width}x{Screen.height} @ {scale:0.##}x, quality {QualitySettings.names[QualitySettings.GetQualityLevel()]}, vsync {vsync}" +
               (SystemInfo.batteryStatus == BatteryStatus.Discharging ? ", ON BATTERY" : "") +
               $"\n{SystemInfo.graphicsDeviceName} ({SystemInfo.graphicsDeviceType}), {SystemInfo.processorType.Trim()}, " +
               $"{Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount} job workers";
    }

    static string Rate(float fps) => fps >= 55f ? Good : fps >= 30f ? Warn : Bad;
    static string Ms(double ms) => $"<color={Rate((float)(1000.0 / Math.Max(0.001, ms)))}>{ms,5:0.0} ms</color>";
    static string Count(long n) => n >= 1_000_000 ? $"{n / 1e6:0.0}M" : n >= 1000 ? $"{n / 1e3:0}k" : n.ToString();
    static string Bytes(double b) =>
        b >= 1L << 30 ? $"{b / (1L << 30):0.00} GB" : b >= 1L << 20 ? $"{b / (1L << 20):0.0} MB" : b >= 1L << 10 ? $"{b / 1024:0.0} KB" : $"{b:0} B";

    // ------------------------------------------------------------------ capture

    /// <summary>Settle, record 'seconds', and (experiments) run every experiment with game time frozen; then write the
    /// report and hand it to 'done'. False if a run is already going. markers: false records frame times only.</summary>
    public static bool Run(bool experiments, float seconds, Action<string> done, bool markers = true)
    {
        if (!I || Busy) return false;
        I._markersOn = markers && (Application.isEditor || Debug.isDebugBuild); // release builds record no markers
        Beat();
        I._done = done;
        // The editor runs no play-mode frames while unfocused unless runInBackground (off in this project): a requested
        // run sat at frame 1. On for the run, put back after.
        if (I._background < 0) I._background = Application.runInBackground ? 1 : 0;
        Application.runInBackground = true;
        I._job = I.StartCoroutine(I.RunJob(experiments, seconds));
        return true;
    }

    IEnumerator RunJob(bool experiments, float seconds)
    {
        var report = new StringBuilder();
        report.AppendLine($"Perf {DateTime.Now:yyyy-MM-dd HH:mm:ss}, {(Application.isEditor ? "editor (GPU times are noise here: measure GPU in a build)" : Debug.isDebugBuild ? "development build" : "build")}");
        report.AppendLine(Setup());
        // Steady first: entering play mode streams the world in (18 s frames in the editor) and that isn't a sample.
        // Markers record meanwhile, so the report says what the worst of those frames spent its time on.
        yield return SpawnCrowd();
        _status = "Perf: waiting for steady frames";
        StartMarkers();
        var last = new long[_markers.Count];
        var fresh = new List<int>(256);
        float from = Time.unscaledTime, worst = 0f;
        string worstTop = "";
        for (int steady = 0; steady < 30 && Time.unscaledTime - from < SteadyTimeout; )
        {
            yield return null; Beat();
            Fresh(last, fresh);
            if (Time.unscaledDeltaTime > worst) { worst = Time.unscaledDeltaTime; worstTop = Top(last, fresh, 15); }
            steady = Time.unscaledDeltaTime < 0.1f ? steady + 1 : 0;
        }
        StopMarkers();
        report.AppendLine($"Steady after {Time.unscaledTime - from:0.0} s. Worst frame while waiting {worst * 1000:0} ms (at play start: the world streaming in):");
        report.Append(worstTop);
        yield return new WaitForSecondsRealtime(Settle); Beat();
        _status = $"Perf: capturing {seconds:0} s";
        yield return Capture(seconds, report);
        if (experiments)
        {
            _timeScale = Time.timeScale;
            Time.timeScale = 0f; // the same frame keeps rendering: every sample draws the same scene
            yield return Experiments(report);
            Unfreeze();
        }
        string text = report.ToString();
        try { File.WriteAllText(ReportPath, text); Debug.Log("Perf: report written to " + Path.GetFullPath(ReportPath)); }
        catch (Exception e) { Debug.LogWarning("Perf: report not written: " + e.Message); }
        EndRun();
        Finish(text);
    }

    void Unfreeze()
    {
        if (_timeScale >= 0f) Time.timeScale = _timeScale;
        _timeScale = -1f;
    }

    // Every timing marker Unity has, summed per frame (all threads; times include children).
    readonly List<ProfilerRecorder> _markers = new List<ProfilerRecorder>();
    readonly List<string> _markerNames = new List<string>();
    // Waits, idles and whole-frame totals ("Idle" read 133 ms a frame) bury the markers that say where time goes.
    static readonly string[] FrameTotals =
    {
        "CPU Total Frame Time", "CPU Main Thread Frame Time", "CPU Render Thread Frame Time", "GPU Frame Time", "PlayerLoop",
        "UpdateScene", "UpdateSceneIfNeeded", "Application.Tick", "Application.UpdateScene", "EditorLoop",
    };

    void StartMarkers()
    {
        if (!_markersOn) return; // frames-only run
        _profilerWas = UnityEngine.Profiling.Profiler.enabled;
        UnityEngine.Profiling.Profiler.enabled = true; // in the editor markers only report while it's on
        var handles = new List<ProfilerRecorderHandle>();
        ProfilerRecorderHandle.GetAvailable(handles);
        foreach (ProfilerRecorderHandle h in handles)
        {
            ProfilerRecorderDescription d = ProfilerRecorderHandle.GetDescription(h);
            if (d.UnitType != ProfilerMarkerDataUnit.TimeNanoseconds || d.Category == ProfilerCategory.Internal || Array.IndexOf(FrameTotals, d.Name) >= 0) continue;
            // WrapAround: without it a recorder stops once its one slot is full (one reading per marker, ever).
            var r = new ProfilerRecorder(h, 1, ProfilerRecorderOptions.SumAllSamplesInFrame | ProfilerRecorderOptions.WrapAroundWhenCapacityReached);
            r.Start();
            _markers.Add(r);
            _markerNames.Add(d.Name + "  [" + d.Category.Name + "]");
        }
    }

    // Markers whose reading changed since last frame (= ran in the frame that just finished) into 'fresh'.
    void Fresh(long[] last, List<int> fresh)
    {
        fresh.Clear();
        for (int i = 0; i < _markers.Count; i++)
        {
            long v = _markers[i].LastValue;
            if (v != last[i]) { last[i] = v; fresh.Add(i); }
        }
    }

    // The frame's biggest markers (>= 0.5 ms), one per line.
    string Top(long[] last, List<int> fresh, int count)
    {
        fresh.Sort((x, y) => last[y].CompareTo(last[x]));
        var top = new StringBuilder();
        for (int j = 0; j < Mathf.Min(count, fresh.Count) && last[fresh[j]] * 1e-6 >= 0.5; j++)
            top.AppendLine($"      {last[fresh[j]] * 1e-6,9:0.00} ms  {_markerNames[fresh[j]]}");
        return top.ToString();
    }

    void StopMarkers()
    {
        if (_markers.Count == 0) return;
        foreach (ProfilerRecorder r in _markers) r.Dispose();
        _markers.Clear();
        _markerNames.Clear();
        UnityEngine.Profiling.Profiler.enabled = _profilerWas;
    }

    // Two passes: frame times with nothing recording (thousands of recorders slow the frame), then every marker.
    IEnumerator Capture(float seconds, StringBuilder report)
    {
        var ms = new List<float>(1024);
        double gc = 0, gcPeak = 0, batches = 0, setPass = 0, tris = 0;
        Frame f = default;
        for (float end = Time.unscaledTime + Mathf.Min(seconds, CaptureSeconds); Time.unscaledTime < end; )
        {
            yield return null; Beat();
            ms.Add(Time.unscaledDeltaTime * 1000f);
            Add(ref f, Time.unscaledDeltaTime);
            gc += _gcAlloc.LastValue;
            gcPeak = Math.Max(gcPeak, _gcAlloc.LastValue);
            batches += _batches.LastValue; setPass += _setPass.LastValue; tris += _tris.LastValue;
        }
        int n = Mathf.Max(1, ms.Count);
        ms.Sort();
        float median = ms.Count > 0 ? ms[n / 2] : 0f;
        report.AppendLine($"\n== Frames: {ms.Count} over {f.seconds:0.0} s, nothing recording ==");
        report.AppendLine($"mean {f.seconds * 1000 / n:0.00} ms ({f.Fps:0} fps), median {median:0.00}, 99th {(ms.Count > 0 ? ms[Mathf.Min(n - 1, n * 99 / 100)] : 0):0.00}, worst {(ms.Count > 0 ? ms[n - 1] : 0):0.00} ms");
        report.AppendLine($"CPU main {f.Main:0.00} ms (+{f.Wait:0.00} waiting on GPU), render thread {f.Render:0.00}, GPU {(f.Gpu > 0 ? f.Gpu.ToString("0.00") : "n/a")} ms -> bound by {Bottleneck(f)}");
        report.AppendLine($"per frame: {batches / n:0} batches, {setPass / n:0} setpass, {tris / n / 1000:0}k tris, GC {Bytes(gc / n)} (peak {Bytes(gcPeak)})");
        report.AppendLine($"world: {Organism.All.Count} organisms, {Surface.All.Count} surfaces, {WhiteBloodCells.All.Count} white cells, " +
                          $"{ImmuneSystem.Antibodies.Count} antibodies, {ResourceField.All.Count} chunks, {WorldStreamer.Live.Count} streamed live, {Swarm.Count} swarm agents");

        _status = $"Perf: recording markers {seconds:0} s";
        StartMarkers();
        yield return null; Beat(); // starting thousands of recorders makes a slow frame
        yield return null; Beat();
        int m = _markers.Count, frames = 0;
        var sum = new double[m];
        var max = new double[m];
        var last = new long[m];
        var recent = new List<float>(1024);
        var hitches = new List<(float ms, float median, string top)>();
        var fresh = new List<int>(256);
        for (float end = Time.unscaledTime + seconds; Time.unscaledTime < end; )
        {
            yield return null; Beat();
            float frameMs = Time.unscaledDeltaTime * 1000f;
            frames++;
            Fresh(last, fresh);
            foreach (int i in fresh)
            {
                double t = last[i] * 1e-6;
                sum[i] += t;
                if (t > max[i]) max[i] = t;
            }
            float med = RecentMedian(recent);
            if (recent.Count >= 30 && frameMs > Mathf.Max(HitchMs, med * 2.5f) && hitches.Count < 20) hitches.Add((frameMs, med, Top(last, fresh, 12)));
            recent.Add(frameMs);
        }
        string[] names = _markerNames.ToArray(); // StopMarkers clears the list
        StopMarkers();

        recent.Sort();
        int fm = Mathf.Max(1, frames);
        var order = new List<int>(m);
        for (int i = 0; i < m; i++) if (sum[i] / fm >= 0.02) order.Add(i);
        order.Sort((x, y) => sum[y].CompareTo(sum[x]));
        string MarkerLine(int i) => $"{sum[i] / fm,8:0.000} {max[i],8:0.00}  {names[i]}";
        report.AppendLine($"\n== Markers over {frames} frames: ms per frame, mean / worst (inclusive of children; {m} recorded, " +
                          $"which slowed the median frame {median:0.0} -> {(recent.Count > 0 ? recent[recent.Count / 2] : 0):0.0} ms) ==");
        for (int j = 0; j < Mathf.Min(60, order.Count); j++) report.AppendLine(MarkerLine(order[j]));
        // The game's own systems and their worker jobs, however small (the editor's UI buries them above).
        report.AppendLine("\n== Game markers (Swarm, jobs), ms per frame, mean / worst ==");
        foreach (int i in order)
            if (names[i].StartsWith("Swarm.") || names[i].Contains("Job")) report.AppendLine(MarkerLine(i));
        if (hitches.Count > 0)
        {
            report.AppendLine($"\n== Hitches (frames over {HitchMs:0} ms and 2.5x the running median): {hitches.Count} ==");
            foreach (var h in hitches) report.Append($"  {h.ms:0.0} ms (median {h.median:0.0}):\n{h.top}");
        }
    }

    // Median of the last 120 frames (copied: the list is sorted only after the capture).
    static float RecentMedian(List<float> list)
    {
        if (list.Count == 0) return 0f;
        int from = Mathf.Max(0, list.Count - 120), c = list.Count - from;
        if (s_med.Length < c) s_med = new float[c];
        list.CopyTo(from, s_med, 0, c);
        Array.Sort(s_med, 0, c);
        return s_med[c / 2];
    }

    // ------------------------------------------------------------------ experiments

    static Action s_restore; // puts back what the running experiment turned off (for a run stopped midway)

    /// <summary>One thing turned off and back on. A new system worth measuring: add one to <see cref="AllExperiments"/>
    /// (and a ProfilerMarker round its work).</summary>
    sealed class Experiment { public string name; public Action off, on; }

    // What each part of the frame costs, by elimination: one thing off at a time, against the mean of the baselines
    // right before and after it (a laptop heats and throttles over a run; an old baseline measures drift). GPU deltas
    // swing +-7 ms in the editor: measure them in a build.
    IEnumerator Experiments(StringBuilder report)
    {
        report.AppendLine().AppendLine("== Cost by elimination (each thing off on its own vs the mean of the baselines around it; negative delta = what it cost; game time frozen) ==");
        report.AppendLine($"{"experiment",-44} {"fps",6} {"GPU ms",8} {"dGPU",7} {"main ms",8} {"dMain",7}");
        List<Experiment> list = AllExperiments();
        Frame before = default, after = default, result = default;
        for (int i = 0; i < list.Count; i++)
        {
            _status = $"Perf experiment {i + 1}/{list.Count}: {list[i].name} (game time frozen)";
            if (i == 0) { yield return Sample(); before = s_totals; }
            list[i].off();
            s_restore = list[i].on;
            yield return Sample(); result = s_totals;
            list[i].on();
            s_restore = null;
            yield return Sample(); after = s_totals;
            double baseMain = (before.Main + after.Main) * 0.5, baseGpu = (before.Gpu + after.Gpu) * 0.5;
            report.AppendLine($"{list[i].name,-44} {result.Fps,6:0} {result.Gpu,8:0.00} {result.Gpu - baseGpu,7:+0.00;-0.00} {result.Main,8:0.00} {result.Main - baseMain,7:+0.00;-0.00}");
            before = after;
        }
    }

    // Settle, then s_totals = the next CaptureSeconds.
    static IEnumerator Sample()
    {
        yield return new WaitForSecondsRealtime(Settle); Beat();
        s_totals = default;
        yield return new WaitForSecondsRealtime(CaptureSeconds); Beat();
    }

    static List<Experiment> AllExperiments() => new List<Experiment>
    {
        Toggle("SSAO off", Features, f => f.isActive && f.GetType().Name == "ScreenSpaceAmbientOcclusion", (f, on) => f.SetActive(on)),
        Toggle("x-ray / stencil RenderObjects passes off", Features, f => f.isActive && f.GetType().Name == "RenderObjects", (f, on) => f.SetActive(on)),
        Toggle("TransparentDepthForPost off", Features, f => f.isActive && f is TransparentDepthForPostFeature, (f, on) => f.SetActive(on)),
        Toggle("focus sweep depth off", Features, f => f.isActive && f is FocusSweepDepthFeature, (f, on) => f.SetActive(on)),
        Toggle("far blur off", () => new[] { "far blur" }, _ => FarBlur.Enabled, (_, on) => FarBlur.Enabled = on),
        Toggle("soft outlines off", () => new[] { "outlines" }, _ => SoftOutline.Enabled, (_, on) => SoftOutline.Enabled = on),
        Toggle("post-processing off", CameraData, d => d.renderPostProcessing, (d, on) => d.renderPostProcessing = on),
        Renderers("cells hidden", "Custom/BloodCellTriplanar"),
        CellTessellation(),
        Behaviours<LegRenderer>("legs hidden"),
        Renderers("ropes hidden", "Custom/RopeBlood"),
        Renderers("crystals hidden", "Custom/AstrophageCrystalTop"),
        Toggle("sky drawn live (cache off)", () => Object.FindObjectsByType<SkyboxCache>(FindObjectsSortMode.None), c => c.useCache, (c, on) => c.useCache = on),
        SkyOff(),
        VesselWallOff(),
        Behaviours<AmbientParticles>("ambient specks off"),
        Behaviours<HoloMap>("holo map off"),
        Behaviours<FarField>("far field off"),
        Behaviours<WhiteBloodCells>("white blood cells off (sim + draw)"),
        Behaviours<ResourceField>("resource chunks off (sim + draw)"),
        Behaviours<ImmuneSystem>("immune system off (antibodies, motes)"),
    };

    // 'off' turns off every match that is on and remembers it; 'on' turns those back on.
    static Experiment Toggle<T>(string name, Func<IEnumerable<T>> find, Func<T, bool> isOn, Action<T, bool> set) where T : class
    {
        var changed = new List<T>();
        return new Experiment
        {
            name = name,
            off = () => { changed.Clear(); foreach (T t in find()) if (isOn(t)) { set(t, false); changed.Add(t); } },
            on = () => { foreach (T t in changed) if (t is Object o ? o : t != null) set(t, true); changed.Clear(); },
        };
    }

    static IEnumerable<ScriptableRendererFeature> Features()
    {
        foreach (UniversalRendererData data in Resources.FindObjectsOfTypeAll<UniversalRendererData>())
            foreach (ScriptableRendererFeature f in data.rendererFeatures)
                if (f) yield return f;
    }

    static IEnumerable<UniversalAdditionalCameraData> CameraData()
    {
        foreach (Camera c in Camera.allCameras)
            if (c.TryGetComponent(out UniversalAdditionalCameraData d)) yield return d;
    }

    // Cells drawn flat (tessellation factor 1, Phong-rounded patches) vs as tessellated: the tessellation's share of
    // "cells hidden" (the rest is their pixels). Shared materials, put back after.
    static Experiment CellTessellation()
    {
        var saved = new List<(Material m, float tess)>();
        return new Experiment
        {
            name = "cells untessellated",
            off = () =>
            {
                saved.Clear();
                foreach (Renderer r in Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
                {
                    Material m = r.sharedMaterial;
                    if (!m || !m.shader || m.shader.name != "Custom/BloodCellTriplanar" || !m.HasProperty("_TessMax")) continue;
                    float t = m.GetFloat("_TessMax");
                    if (t <= 1f) continue;
                    bool seen = false;
                    foreach (var e in saved) if (e.m == m) { seen = true; break; }
                    if (seen) continue;
                    saved.Add((m, t));
                    m.SetFloat("_TessMax", 1f);
                }
            },
            on = () => { foreach (var (m, t) in saved) if (m) m.SetFloat("_TessMax", t); saved.Clear(); },
        };
    }

    static Experiment Renderers(string name, string shader) =>
        Toggle(name, () => Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None),
               r => r.enabled && r.sharedMaterial && r.sharedMaterial.shader && r.sharedMaterial.shader.name == shader, (r, on) => r.enabled = on);

    static Experiment Behaviours<T>(string name) where T : Behaviour => // includes hidden ones, not prefab assets
        Toggle(name, Resources.FindObjectsOfTypeAll<T>, b => b.enabled && b.gameObject.scene.IsValid(), (b, on) => b.enabled = on);

    static Experiment SkyOff()
    {
        Material sky = null;
        Experiment caches = Toggle("", () => Object.FindObjectsByType<SkyboxCache>(FindObjectsSortMode.None), c => c.enabled, (c, on) => c.enabled = on);
        Experiment clears = Toggle("", () => Camera.allCameras, c => c.clearFlags == CameraClearFlags.Skybox,
                                   (c, on) => c.clearFlags = on ? CameraClearFlags.Skybox : CameraClearFlags.SolidColor);
        return new Experiment
        {
            name = "skybox off (solid colour)",
            off = () => { caches.off(); sky = RenderSettings.skybox; RenderSettings.skybox = null; clears.off(); }, // cache off first: it puts the live sky back
            on = () => { RenderSettings.skybox = sky; clears.on(); caches.on(); },
        };
    }

    // The wall alone: the sky stays off too (the vessel gives the camera back its skybox when the wall goes).
    static Experiment VesselWallOff()
    {
        Experiment sky = SkyOff();
        Vessel vessel = null;
        return new Experiment
        {
            name = "vessel wall hidden (sky still off)",
            off = () => { vessel = Vessel.Active; if (vessel) vessel.drawWall = false; sky.off(); },
            on = () => { sky.on(); if (vessel) vessel.drawWall = true; },
        };
    }
}
