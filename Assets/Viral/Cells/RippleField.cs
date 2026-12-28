using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Every rippling Surface's live ripples (Surface.Ripples.cs: the same list the cell shader draws) in one global shader
/// list, so anything drawn near a cell rides the waves in its vertex stage (RippleField.hlsl); nothing per object.
/// Uploaded once a frame while any are live, grouped by cell (a vertex loops only its own cell's ripples); past
/// MaxCells the nearest cells to the camera win, past Max ripples the rest wait. Cost O(rippling surfaces x 64) a frame.
/// </summary>
public static class RippleField
{
    const int Max = 256;      // = RIPPLE_FIELD_MAX
    const int MaxCells = 32;  // = RIPPLE_FIELD_CELLS
    const float Influence = 2f; // how far from a cell's surface things still ride its ripples (world units)

    static bool s_uploadedEmpty, s_uploading;
    static float[] s_distance = new float[MaxCells]; // static-ok: scratch, grow-only, filled every upload
    static int[] s_order = new int[MaxCells];        // static-ok: scratch, grow-only, filled every upload
    static readonly Vector4[] s_points = new Vector4[Max], s_shape = new Vector4[Max], s_shape2 = new Vector4[Max], // static-ok: scratch, rewritten every upload
                              s_cells = new Vector4[MaxCells], s_ranges = new Vector4[MaxCells]; // static-ok: scratch

    static readonly int PointsId = Shader.PropertyToID("_RippleFieldWavePoints"), ShapeId = Shader.PropertyToID("_RippleFieldWaveShape"),
                        Shape2Id = Shader.PropertyToID("_RippleFieldWaveShape2"), CellsId = Shader.PropertyToID("_RippleFieldCells"),
                        RangesId = Shader.PropertyToID("_RippleFieldCellRange"), CellCountId = Shader.PropertyToID("_RippleFieldCellCount"),
                        InfluenceId = Shader.PropertyToID("_RippleFieldInvInfluence");

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        s_uploadedEmpty = s_uploading = false;
        EnsureUpload();
    }

    /// <summary>Hooks the per-frame upload (Surface.OnEnable too: a script reload empties the render event).</summary>
    internal static void EnsureUpload()
    {
        if (s_uploading) return;
        s_uploading = true;
        RenderPipelineManager.beginContextRendering -= Upload;
        RenderPipelineManager.beginContextRendering += Upload;
    }

    // Once per frame before any camera renders.
    static void Upload(ScriptableRenderContext context, List<Camera> cameras)
    {
        List<Surface> surfaces = Surface.s_rippling;
        int groups = surfaces.Count;
        if (s_order.Length < groups) { s_order = new int[groups * 2]; s_distance = new float[groups * 2]; }
        Vector3 eye = SimulationTicker.CameraPosition;
        for (int g = 0; g < groups; g++)
        {
            Surface s = surfaces[g];
            s_order[g] = g;
            s_distance[g] = s && s._rippleCount > 0 ? (s.Space.TransformPoint(s._wave.centre) - eye).sqrMagnitude : float.MaxValue;
        }
        // More rippling cells than the shader takes: the nearest to the camera.
        if (groups > MaxCells) Array.Sort(s_distance, s_order, 0, groups);

        float now = Time.time; // URP drives _Time.y from Time.time in play mode
        int cells = 0, written = 0;
        for (int g = 0; g < groups && cells < MaxCells && written < Max; g++)
        {
            Surface s = surfaces[s_order[g]];
            if (!s || s._rippleCount == 0) continue;
            Transform space = s.Space;
            Surface.WaveShape w = s._wave;
            Vector3 centre = space.TransformPoint(w.centre);
            // Each ripple carries its own radius (the cell isn't a sphere: one radius per cell, taken from whichever
            // ripple came first, jumped whenever that ripple changed and everything riding the waves jumped with it).
            int first = written;
            float minR = float.MaxValue, maxR = 0f;
            for (int i = 0; i < s._rippleCount && written < Max; i++)
            {
                Surface.Ripple r = s._ripples[i];
                if (now > r.end) continue;
                Vector3 p = space.TransformPoint(r.local);
                float radius = (p - centre).magnitude;
                minR = Mathf.Min(minR, radius);
                maxR = Mathf.Max(maxR, radius);
                s_points[written] = new Vector4(p.x, p.y, p.z, r.start);
                s_shape[written] = new Vector4(w.k, w.speed, w.invW2, w.decay);
                s_shape2[written++] = new Vector4(w.r0, w.ramp, r.strength * w.amplitude, radius);
            }
            if (written > first)
            {
                s_cells[cells] = new Vector4(centre.x, centre.y, centre.z, maxR);
                s_ranges[cells++] = new Vector4(first, written - first, minR, maxR);
            }
        }

        if (cells == 0)
        {
            if (!s_uploadedEmpty) Shader.SetGlobalFloat(CellCountId, 0f);
            s_uploadedEmpty = true;
            return;
        }
        s_uploadedEmpty = false;
        // Always full-length arrays: the first upload fixes the global array size.
        Shader.SetGlobalVectorArray(PointsId, s_points);
        Shader.SetGlobalVectorArray(ShapeId, s_shape);
        Shader.SetGlobalVectorArray(Shape2Id, s_shape2);
        Shader.SetGlobalVectorArray(CellsId, s_cells);
        Shader.SetGlobalVectorArray(RangesId, s_ranges);
        Shader.SetGlobalFloat(CellCountId, cells);
        Shader.SetGlobalFloat(InfluenceId, 1f / Influence);
    }
}
