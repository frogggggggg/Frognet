using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Temp/ClaudeWalk.request (edit mode): crawls virtual walkers over the red cell, a white cell, a chunk, a cube, a
/// cylinder and a stretched cube (hidden objects, destroyed after) along 8 straight headings + 4 turning paths from two
/// starts each, and writes Temp/ClaudeWalk.txt: per mesh the normal's turn per step (max / mean / max change between
/// steps = a kink; rough = its second difference: facet / crease spikes), the heading's, the point's second difference,
/// the distance off the real mesh, steps per ms, and the field's build time / memory. Proves the walk is smooth without
/// playing. No A* (edit mode): Node isn't exercised. Kept apart from EditorRequests. Baseline numbers: Creatures/CLAUDE.md.
/// </summary>
[InitializeOnLoad]
static class WalkTest
{
    const string Request = "Temp/ClaudeWalk.request", Report = "Temp/ClaudeWalk.txt";
    const int Steps = 400;
    const float Step = 0.067f; // 4 m/s at 60 fps

    static readonly List<GameObject> s_made = new List<GameObject>(); // static-ok: editor test objects, destroyed when it ends
    static double s_since;                                            // static-ok: editor test timing, cleared when it ends

    static WalkTest() => EditorApplication.update += Update;

    static void Update()
    {
        if (File.Exists(Request) && !EditorApplication.isCompiling && !EditorApplication.isPlayingOrWillChangePlaymode && s_made.Count == 0)
        {
            File.Delete(Request);
            try { Setup(); }
            catch (System.Exception e) { Fail(e); return; }
            s_since = EditorApplication.timeSinceStartup;
            return;
        }
        if (s_made.Count == 0) return;
        bool ready = true;
        foreach (GameObject go in s_made)
            if (go.TryGetComponent(out Surface s) && (s.Sdf == null || !s.Sdf.Ready)) ready = false;
        if (!ready && EditorApplication.timeSinceStartup - s_since < 20) return;
        try { Run(); }
        catch (System.Exception e) { Fail(e); }
        Cleanup();
    }

    static void Fail(System.Exception e)
    {
        File.WriteAllText(Report, "FAILED: " + e);
        Debug.LogException(e);
        Cleanup();
    }

    static void Cleanup()
    {
        foreach (GameObject go in s_made) if (go) Object.DestroyImmediate(go);
        s_made.Clear();
    }

    static void Setup()
    {
        // A reload between setup and run (statics wiped) leaves hidden objects behind: clear them first.
        foreach (GameObject left in Resources.FindObjectsOfTypeAll<GameObject>())
            if (left && left.name.StartsWith("Walk test") && left.hideFlags == HideFlags.HideAndDontSave) Object.DestroyImmediate(left);
        Mesh Prefab(string path, out Vector3 scale)
        {
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            MeshFilter f = root.GetComponentInChildren<MeshFilter>();
            scale = f.transform.lossyScale;
            return f.sharedMesh;
        }
        Mesh cell = Prefab("Assets/Viral/Prefabs/Cell.prefab", out Vector3 cellScale);
        Mesh white = Prefab("Assets/Viral/Prefabs/WhiteBloodCell.prefab", out Vector3 whiteScale);
        Make("red cell", cell, cellScale);
        Make("white cell", white, whiteScale);
        Make("glucose chunk", ChunkMesh.Walk(ChunkMesh.Shape.Lumpy), Vector3.one * 3f);
        Make("cube 10", Resources.GetBuiltinResource<Mesh>("Cube.fbx"), Vector3.one * 10f);
        Make("cylinder 10", Resources.GetBuiltinResource<Mesh>("Cylinder.fbx"), Vector3.one * 10f);
        Make("cube 10x5x20", Resources.GetBuiltinResource<Mesh>("Cube.fbx"), new Vector3(10f, 5f, 20f));
    }

    static void Make(string name, Mesh mesh, Vector3 scale)
    {
        var go = new GameObject("Walk test " + name) { hideFlags = HideFlags.HideAndDontSave }; // static-ok: destroyed by Cleanup
        go.transform.position = new Vector3(1000f + s_made.Count * 100f, -500f, 0f);
        go.transform.rotation = Quaternion.Euler(20f, 35f, 10f);
        go.transform.localScale = scale;
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        var r = go.AddComponent<MeshRenderer>();
        var s = go.AddComponent<Surface>();
        s.meshRenderer = r;
        s_made.Add(go);
        _ = s.Sdf; // start building
    }

    // Per walker kind: the numbers over every path on one mesh.
    sealed class Stats
    {
        public float maxTurn, sumTurn, maxKink, maxRough, maxHeading, maxHeadingKink, maxAccel, maxOff, minStep = float.MaxValue, maxStep, ms;
        public int steps, lost;
        float _lastTurn = -1f, _lastTurn2 = -1f, _lastHeading = -1f;
        Vector3 _p0, _p1, _n, _h;
        int _k;

        public void Begin() { _lastTurn = _lastTurn2 = _lastHeading = -1f; _k = 0; }

        public void Add(Vector3 p, Vector3 n, Vector3 h, float moved, float off)
        {
            if (_k > 0)
            {
                float turn = Vector3.Angle(_n, n), heading = Vector3.Angle(_h, h);
                maxTurn = Mathf.Max(maxTurn, turn); sumTurn += turn;
                maxHeading = Mathf.Max(maxHeading, heading);
                if (_lastTurn >= 0f) maxKink = Mathf.Max(maxKink, Mathf.Abs(turn - _lastTurn));
                if (_lastTurn2 >= 0f) maxRough = Mathf.Max(maxRough, Mathf.Abs(_lastTurn - 0.5f * (_lastTurn2 + turn)));
                _lastTurn2 = _lastTurn;
                if (_lastHeading >= 0f) maxHeadingKink = Mathf.Max(maxHeadingKink, Mathf.Abs(heading - _lastHeading));
                _lastTurn = turn; _lastHeading = heading;
                minStep = Mathf.Min(minStep, moved); maxStep = Mathf.Max(maxStep, moved);
                steps++;
            }
            if (_k > 1) maxAccel = Mathf.Max(maxAccel, (p - 2f * _p1 + _p0).magnitude);
            maxOff = Mathf.Max(maxOff, off);
            _p0 = _p1; _p1 = p; _n = n; _h = h;
            _k++;
        }

        public string Line(string kind) =>
            $"  {kind,-14} normal turn/step max {maxTurn,6:0.00} mean {(steps > 0 ? sumTurn / steps : 0f),5:0.00} kink {maxKink,6:0.00} rough {maxRough,5:0.00} | heading max {maxHeading,6:0.00} kink {maxHeadingKink,6:0.00} | " +
            $"pos 2nd diff {maxAccel * 1000f,6:0.0} mm | off mesh {maxOff * 1000f,6:0.0} mm | step {minStep * 1000f,5:0.0}-{maxStep * 1000f,5:0.0} mm | " +
            $"{(ms > 0f ? steps / ms : 0f),6:0} steps/ms | lost {lost}";
    }

    static void Run()
    {
        var text = new StringBuilder();
        text.AppendLine($"Walk test {System.DateTime.Now:yyyy-MM-dd HH:mm:ss}: {Steps} steps of {Step * 1000f:0} mm, 8 straight + 4 turning paths from 2 starts per mesh.");
        text.AppendLine("Angles in degrees per step; kink = most change of that turn between consecutive steps; rough = most |turn - mean of its");
        text.AppendLine("neighbours' turns| (high-frequency: a facet / crease spike; a smooth bend of the shape itself stays low).");
        text.AppendLine("seen = the body's up after Organism's rotation easing (sharpness 8, 60 fps). Off mesh = from the real triangles.");
        foreach (GameObject go in s_made)
        {
            Surface s = go.GetComponent<Surface>();
            SurfaceSdf sdf = s.Sdf;
            Mesh mesh = s.Mesh;
            text.AppendLine();
            text.AppendLine($"{go.name.Substring(10)}: '{mesh.name}' {mesh.triangles.Length / 3} tris, scale {go.transform.lossyScale}, size {Vector3.Scale(mesh.bounds.size, go.transform.lossyScale)}");
            if (sdf == null || !sdf.Ready) { text.AppendLine("  field not ready"); continue; }
            text.AppendLine($"  field: cell {sdf.Cell * go.transform.lossyScale.x * 1000f:0} mm (world, x), {sdf.Bytes / 1024f:0} KB, built in {sdf.BuildMs:0} ms (worker, parallel); " +
                            $"half-thickness at the centre {Mathf.Abs(s.Map.SmoothDistance(mesh.bounds.center)) * go.transform.lossyScale.x * 1000f:0} mm");
            var raw = new Stats();
            var seen = new Stats();
            float body = 1f - Mathf.Exp(-8f / 60f); // Organism's rotation easing (sharpness 8) at 60 fps
            for (int start = 0; start < 2; start++)
            for (int path = 0; path < 12; path++)
            {
                Vector3 up = start == 0 ? go.transform.up : go.transform.right;
                Vector3 seek = go.GetComponent<MeshRenderer>().bounds.center + up * 50f;
                s.Map.Nearest(go.transform.InverseTransformPoint(seek), Vector3.zero, -2f, out Vector3 local, out _, out _);
                Vector3 at = go.transform.TransformPoint(local);
                Vector3 forward = Quaternion.AngleAxis(path * 360f / 8f + 7f, up) * Organism.AnyPerpendicular(up);
                float turn = path >= 8 ? (path - 9.5f) * 0.6f : 0f; // turning paths: -0.9..0.9 deg a step

                var walker = new NavSurface { hoverHeight = 0f };
                if (!walker.TryAttach(at, s, forward)) { raw.lost++; continue; }
                raw.Begin(); seen.Begin();
                Vector3 seenUp = walker.Normal;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < Steps; i++)
                {
                    if (turn != 0f) walker.SetHeading(Quaternion.AngleAxis(turn, walker.Normal) * walker.Heading);
                    if (!walker.Crawl(Step, out float moved)) { raw.lost++; break; }
                    walker.Pose(out Vector3 p, out Quaternion r);
                    watch.Stop();
                    raw.Add(p, walker.Normal, r * Vector3.forward, moved, Off(s, p));
                    seenUp = Vector3.Slerp(seenUp, walker.Normal, body).normalized;
                    seen.Add(p, seenUp, r * Vector3.forward, moved, 0f);
                    watch.Start();
                }
                raw.ms += (float)watch.Elapsed.TotalMilliseconds;
            }
            text.AppendLine(raw.Line("walk"));
            text.AppendLine(seen.Line("seen (eased)"));
        }
        File.WriteAllText(Report, text.ToString());
        Debug.Log("WalkTest: wrote " + Report);
    }

    // World distance from p to the real mesh.
    static float Off(Surface s, Vector3 p)
    {
        Transform t = s.Space;
        if (!s.Map.Nearest(t.InverseTransformPoint(p), Vector3.zero, -2f, out Vector3 q, out _, out _)) return float.MaxValue;
        return Vector3.Distance(t.TransformPoint(q), p);
    }
}
