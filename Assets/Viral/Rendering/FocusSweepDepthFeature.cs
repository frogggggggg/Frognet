using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

/// <summary>
/// For FocusSweep's outlines, only while a sweep shows (FocusSweep.AnyShowing): draws transparents (queues 2501-3999,
/// so not the Overlay sweep quad) into an R16 linear-depth texture (_TransparentSceneDepthTexture, cleared to 1 = none)
/// before URP's transparent pass, tested against opaque depth but not writing it; and asks URP for the depth and
/// normals textures. Off, nothing reads them, and requesting normals makes URP redraw every opaque for its prepass.
/// </summary>
public class FocusSweepDepthFeature : ScriptableRendererFeature
{
    [System.Serializable]
    public class Settings
    {
        [Tooltip("Hidden/FocusSweepDepth. Required for builds (a shader found only by name may be stripped).")]
        public Shader transparentDepthShader;
        [Tooltip("Custom/FocusSweep. Not drawn here: a build reference only.")]
        public Shader screenInvertSweepShader;
    }

    public Settings settings = new Settings();
    Material _material;
    DepthPass _pass;
    static readonly int AvailableId = Shader.PropertyToID("_TransparentDepthAvailable");

    public override void Create()
    {
        CoreUtils.Destroy(_material);
        _material = null;
        _pass = null;
        Shader.SetGlobalFloat(AvailableId, 0f);
        Shader shader = settings.transparentDepthShader;
#if UNITY_EDITOR
        if (!shader) shader = Shader.Find("Hidden/FocusSweepDepth");
#endif
        if (!shader) { Debug.LogError("FocusSweepDepthFeature: assign Hidden/FocusSweepDepth to Transparent Depth Shader."); return; }
        _material = CoreUtils.CreateEngineMaterial(shader);
        _pass = new DepthPass(_material) { renderPassEvent = RenderPassEvent.BeforeRenderingTransparents };
    }

    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
    {
        bool on = _pass != null && FocusSweep.AnyShowing;
        Shader.SetGlobalFloat(AvailableId, on ? 1f : 0f);
        if (on) renderer.EnqueuePass(_pass);
    }

    protected override void Dispose(bool disposing)
    {
        Shader.SetGlobalFloat(AvailableId, 0f);
        CoreUtils.Destroy(_material);
    }

    class DepthPass : ScriptableRenderPass
    {
        readonly Material _override;
        static readonly int TextureId = Shader.PropertyToID("_TransparentSceneDepthTexture");
        static readonly ShaderTagId[] Tags = { new ShaderTagId("UniversalForward"), new ShaderTagId("UniversalForwardOnly"), new ShaderTagId("SRPDefaultUnlit") };
        class PassData { public RendererListHandle list; }
        public DepthPass(Material material)
        {
            _override = material;
            ConfigureInput(ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Normal); // the sweep samples both
        }
        public override void RecordRenderGraph(RenderGraph graph, ContextContainer frame)
        {
            var renderingData = frame.Get<UniversalRenderingData>();
            var cameraData = frame.Get<UniversalCameraData>();
            RenderTextureDescriptor desc = cameraData.cameraTargetDescriptor;
            desc.msaaSamples = 1;
            desc.depthBufferBits = 0;
            desc.graphicsFormat = GraphicsFormat.R16_SFloat;
            TextureHandle target = UniversalRenderer.CreateRenderGraphTexture(graph, desc, "_TransparentSceneDepthTexture", false);
            DrawingSettings drawing = RenderingUtils.CreateDrawingSettings(Tags[0], renderingData, cameraData, frame.Get<UniversalLightData>(), SortingCriteria.CommonTransparent);
            for (int i = 1; i < Tags.Length; i++) drawing.SetShaderPassName(i, Tags[i]);
            drawing.overrideMaterial = _override;
            drawing.overrideMaterialPassIndex = 0;
            using var builder = graph.AddRasterRenderPass<PassData>("Focus Sweep - Transparent Depth", out var data);
            data.list = graph.CreateRendererList(new RendererListParams(renderingData.cullResults, drawing, new FilteringSettings(new RenderQueueRange(2501, 3999), ~0)));
            builder.UseRendererList(data.list);
            builder.SetRenderAttachment(target, 0, AccessFlags.Write);
            builder.SetRenderAttachmentDepth(frame.Get<UniversalResourceData>().activeDepthTexture, AccessFlags.Read); // test, don't write
            builder.SetGlobalTextureAfterPass(target, TextureId);
            builder.AllowPassCulling(false); // read later by the sweep's material
            builder.SetRenderFunc(static (PassData d, RasterGraphContext ctx) =>
            {
                ctx.cmd.ClearRenderTarget(false, true, Color.white); // 1 = no transparent geometry
                ctx.cmd.DrawRendererList(d.list);
            });
        }
    }
}
