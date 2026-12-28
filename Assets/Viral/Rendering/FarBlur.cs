using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

/// <summary>
/// Distance softness: far pixels (vessel wall, far cells) lean toward a half-res blur of far pixels only, so the scene
/// reads microscopic and near things stay crisp without haloing onto the background. Replaces URP's depth of field (it
/// blurred transparents wrongly and its Gaussian maxes at radius 1.5). Injected from code into every base Game camera
/// with post-processing (Game view, ShotRequest's camera) before transparents, so the virus shell, particles, rope
/// blood and world UI draw sharp on top. Off in orthographic views and faded out by the focus sweep (close-up X-ray).
/// Cost: ~4 full-screen-ish passes, three at half res; no per-frame allocations.
/// </summary>
public static class FarBlur
{
    const float Start = 60f;       // linear eye depth (m) where softening begins
    const float End = 450f;        // ... and where it's full
    const float Strength = 1f;     // blend toward the blur at full distance (0..1)
    const float Radius = 1f;       // kernel spread in half-res texels at 1080p (scaled by height: same look at any res)
    const float FocusGoneAt = 0.5f; // focus-sweep progress at which the blur is gone

    /// <summary>Perf's experiments turn it off.</summary>
    public static bool Enabled = true;

    static Material s_material; // static-ok: built lazily, destroyed before an assembly reload, rebuilt when destroyed
    static BlurPass s_pass;     // static-ok: stateless apart from the per-camera strength, rebuilt lazily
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
        // Base Game cameras with post on: the main camera (also in the edit-mode Game view) and ShotRequest's copy of it.
        // Not the Scene view, previews, reflections, overlay cameras or orthographic views (focus mode's camera).
        if (!Enabled || camera.cameraType != CameraType.Game || camera.orthographic) return;
        if (!camera.TryGetComponent(out UniversalAdditionalCameraData data) || data.renderType != CameraRenderType.Base ||
            !data.renderPostProcessing || data.scriptableRenderer == null) return;
        float strength = Strength * (1f - Mathf.Clamp01(FocusSweep.Coverage / FocusGoneAt));
        if (strength <= 0.001f) return;
        if (!s_material)
        {
            Shader shader = Shader.Find("Hidden/FarBlur");
            if (!shader || !shader.isSupported)
            {
                if (!s_missingLogged) Debug.LogError("FarBlur: Hidden/FarBlur missing (ViralBuildAssets keeps it in builds).");
                s_missingLogged = true;
                return;
            }
            s_material = CoreUtils.CreateEngineMaterial(shader);
        }
        s_pass ??= new BlurPass { renderPassEvent = RenderPassEvent.BeforeRenderingTransparents };
        s_pass.strength = strength;
        data.scriptableRenderer.EnqueuePass(s_pass);
    }

    sealed class BlurPass : ScriptableRenderPass
    {
        public float strength;
        const int DownPass = 0, BlurPassIndex = 1, CompositePass = 2;
        static readonly int InputId = Shader.PropertyToID("_FarBlurInput"), DepthId = Shader.PropertyToID("_FarBlurDepth"),
                            ParamsId = Shader.PropertyToID("_FarBlurParams"), SizeId = Shader.PropertyToID("_FarBlurSize"),
                            StepId = Shader.PropertyToID("_FarBlurStep");
        static readonly ProfilingSampler Sampler = new ProfilingSampler("Far Blur");
        static MaterialPropertyBlock s_block; // static-ok: scratch, copied into each draw

        class PassData
        {
            public TextureHandle input, depth;
            public Material material;
            public int pass;
            public Vector4 parameters, size, step;
        }

        public override void RecordRenderGraph(RenderGraph graph, ContextContainer frame)
        {
            var resources = frame.Get<UniversalResourceData>();
            if (resources.isActiveTargetBackBuffer || !s_material) return; // nothing to sample
            TextureHandle color = resources.activeColorTexture, depth = resources.activeDepthTexture;
            if (!color.IsValid() || !depth.IsValid()) return;
            if (graph.GetTextureDesc(color).msaaSamples != MSAASamples.None || graph.GetTextureDesc(depth).msaaSamples != MSAASamples.None) return;

            RenderTextureDescriptor desc = frame.Get<UniversalCameraData>().cameraTargetDescriptor;
            int w = desc.width, h = desc.height, hw = (w + 1) / 2, hh = (h + 1) / 2;
            desc.width = hw;
            desc.height = hh;
            desc.msaaSamples = 1;
            desc.depthBufferBits = 0;
            desc.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat; // premultiplied colour + weight in alpha
            TextureHandle a = UniversalRenderer.CreateRenderGraphTexture(graph, desc, "_FarBlurA", false, FilterMode.Bilinear);
            TextureHandle b = UniversalRenderer.CreateRenderGraphTexture(graph, desc, "_FarBlurB", false, FilterMode.Bilinear);

            var parameters = new Vector4(Start, 1f / (End - Start), strength, 0f);
            float spread = Radius * h / 1080f;
            var half = new Vector4(1f / hw, 1f / hh, 0f, 0f);
            Add(graph, "Far Blur Down", color, depth, a, AccessFlags.Write, DownPass, parameters, half, new Vector4(0f, 0f, w - 1, h - 1));
            Add(graph, "Far Blur H", a, TextureHandle.nullHandle, b, AccessFlags.Write, BlurPassIndex, parameters, half, new Vector4(spread / hw, 0f, 0f, 0f));
            Add(graph, "Far Blur V", b, TextureHandle.nullHandle, a, AccessFlags.Write, BlurPassIndex, parameters, half, new Vector4(0f, spread / hh, 0f, 0f));
            Add(graph, "Far Blur Composite", a, depth, color, AccessFlags.ReadWrite, CompositePass, parameters,
                new Vector4(0.5f / hw, 0.5f / hh, 0f, 0f), Vector4.zero); // SV_Position is full res
        }

        static void Add(RenderGraph graph, string name, TextureHandle input, TextureHandle depth, TextureHandle target, AccessFlags access,
                        int pass, Vector4 parameters, Vector4 size, Vector4 step)
        {
            using var builder = graph.AddRasterRenderPass<PassData>(name, out var data, Sampler);
            data.input = input;
            data.depth = depth;
            data.material = s_material;
            data.pass = pass;
            data.parameters = parameters;
            data.size = size;
            data.step = step;
            builder.UseTexture(input, AccessFlags.Read);
            if (depth.IsValid()) builder.UseTexture(depth, AccessFlags.Read);
            builder.SetRenderAttachment(target, 0, access);
            builder.SetRenderFunc(static (PassData d, RasterGraphContext ctx) => Draw(d, ctx));
        }

        static void Draw(PassData d, RasterGraphContext ctx)
        {
            RenderTexture input = d.input;
            if (!input || !d.material) return;
            s_block ??= new MaterialPropertyBlock();
            s_block.Clear();
            s_block.SetTexture(InputId, input);
            if (d.depth.IsValid())
            {
                RenderTexture depth = d.depth;
                if (!depth) return;
                s_block.SetTexture(DepthId, depth, RenderTextureSubElement.Depth);
            }
            s_block.SetVector(ParamsId, d.parameters);
            s_block.SetVector(SizeId, d.size);
            s_block.SetVector(StepId, d.step);
            ctx.cmd.DrawProcedural(Matrix4x4.identity, d.material, d.pass, MeshTopology.Triangles, 3, 1, s_block);
        }
    }
}
