using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

/// <summary>
/// Soft outlines: a thin line on the near side of every depth step (silhouettes, one thing in front of another), made by
/// darkening that pixel's own colour (a multiply, so a darker shade of what's there, never black), fading out with
/// distance so far things stay soft. One full-screen pass of 5 depth loads a pixel (Hidden/SoftOutline), before
/// transparents and the far blur. Injected from code like FarBlur: base Game cameras with post-processing, not
/// orthographic views (focus mode has its own outlines), faded out by the focus sweep. No per-frame allocations.
/// </summary>
public static class SoftOutline
{
    const float Width = 1f;          // line offset in pixels at 1080p (scaled by height, rounded, at least 1)
    const float FadeStart = 30f;     // linear eye depth (m) where lines start to fade ...
    const float FadeEnd = 160f;      // ... and are gone (the far blur takes over from 60 m)
    const float Darkness = 0.45f;    // a full line keeps this much of the colour
    const float FocusGoneAt = 0.5f;  // focus-sweep progress at which the lines are gone

    /// <summary>Perf's experiments turn it off.</summary>
    public static bool Enabled = true;

    static Material s_material;  // static-ok: built lazily, destroyed before an assembly reload, rebuilt when destroyed
    static OutlinePass s_pass;   // static-ok: stateless apart from the per-camera strength, rebuilt lazily
    static bool s_missingLogged; // static-ok: log once per domain

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => Enabled = true;

#if UNITY_EDITOR
    [UnityEditor.InitializeOnLoadMethod]
#endif
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Hook()
    {
        RenderPipelineManager.beginCameraRendering -= Begin;
        RenderPipelineManager.beginCameraRendering += Begin;
#if UNITY_EDITOR
        UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= Release;
        UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += Release;
#endif
    }

#if UNITY_EDITOR
    static void Release()
    {
        RenderPipelineManager.beginCameraRendering -= Begin;
        CoreUtils.Destroy(s_material);
        s_material = null;
    }
#endif

    static void Begin(ScriptableRenderContext context, Camera camera)
    {
        if (!Enabled || camera.cameraType != CameraType.Game || camera.orthographic) return;
        if (!camera.TryGetComponent(out UniversalAdditionalCameraData data) || data.renderType != CameraRenderType.Base ||
            !data.renderPostProcessing || data.scriptableRenderer == null) return;
        float strength = 1f - Mathf.Clamp01(FocusSweep.Coverage / FocusGoneAt);
        if (strength <= 0.001f) return;
        if (!s_material)
        {
            Shader shader = Shader.Find("Hidden/SoftOutline");
            if (!shader || !shader.isSupported)
            {
                if (!s_missingLogged) Debug.LogError("SoftOutline: Hidden/SoftOutline missing (ViralBuildAssets keeps it in builds).");
                s_missingLogged = true;
                return;
            }
            s_material = CoreUtils.CreateEngineMaterial(shader);
        }
        // Just before the far blur (same event): lines are drawn first, then softened with everything far.
        s_pass ??= new OutlinePass { renderPassEvent = RenderPassEvent.BeforeRenderingTransparents - 1 };
        s_pass.strength = strength;
        data.scriptableRenderer.EnqueuePass(s_pass);
    }

    sealed class OutlinePass : ScriptableRenderPass
    {
        public float strength;
        static readonly int DepthId = Shader.PropertyToID("_OutlineDepth"), ParamsId = Shader.PropertyToID("_OutlineParams"),
                            LimitId = Shader.PropertyToID("_OutlineLimit");
        static readonly ProfilingSampler Sampler = new ProfilingSampler("Soft Outline");
        static MaterialPropertyBlock s_block; // static-ok: scratch, copied into each draw

        class PassData
        {
            public TextureHandle depth;
            public Material material;
            public Vector4 parameters, limit;
        }

        public override void RecordRenderGraph(RenderGraph graph, ContextContainer frame)
        {
            var resources = frame.Get<UniversalResourceData>();
            if (resources.isActiveTargetBackBuffer || !s_material) return;
            TextureHandle color = resources.activeColorTexture, depth = resources.activeDepthTexture;
            if (!color.IsValid() || !depth.IsValid()) return;
            if (graph.GetTextureDesc(color).msaaSamples != MSAASamples.None || graph.GetTextureDesc(depth).msaaSamples != MSAASamples.None) return;
            RenderTextureDescriptor desc = frame.Get<UniversalCameraData>().cameraTargetDescriptor;

            using var builder = graph.AddRasterRenderPass<PassData>("Soft Outline", out var data, Sampler);
            data.depth = depth;
            data.material = s_material;
            data.parameters = new Vector4(Mathf.Max(1f, Mathf.Round(Width * desc.height / 1080f)), FadeStart, 1f / (FadeEnd - FadeStart), Darkness);
            data.limit = new Vector4(desc.width - 1, desc.height - 1, strength, 0f);
            builder.UseTexture(depth, AccessFlags.Read);
            builder.SetRenderAttachment(color, 0, AccessFlags.ReadWrite);
            builder.SetRenderFunc(static (PassData d, RasterGraphContext ctx) => Draw(d, ctx));
        }

        static void Draw(PassData d, RasterGraphContext ctx)
        {
            RenderTexture depth = d.depth;
            if (!depth || !d.material) return;
            s_block ??= new MaterialPropertyBlock();
            s_block.Clear();
            s_block.SetTexture(DepthId, depth, RenderTextureSubElement.Depth);
            s_block.SetVector(ParamsId, d.parameters);
            s_block.SetVector(LimitId, d.limit);
            ctx.cmd.DrawProcedural(Matrix4x4.identity, d.material, 0, MeshTopology.Triangles, 3, 1, s_block);
        }
    }
}
