using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

/// <summary>
/// Stamps transparent objects and world-space UI into the camera depth texture just before post-processing, so depth
/// of field sees them instead of whatever lies behind. Only the depth texture post reads is touched. Texture alpha
/// below the cutoff doesn't count, so glyphs and sprites stamp their own shapes.
/// </summary>
public class TransparentDepthForPostFeature : ScriptableRendererFeature
{
    [System.Serializable]
    public class Settings
    {
        [Tooltip("Layers stamped into depth (world-space UI is usually on UI).")]
        public LayerMask layerMask = ~0;
        [Range(0f, 1f), Tooltip("Texture alpha below this doesn't stamp (glyph edges, soft sprite borders).")]
        public float alphaCutoff = 0.1f;
        [Tooltip("REQUIRED FOR BUILDS: Hidden/TransparentDepthForPost, so it isn't stripped.")]
        public Shader shader;
        [Tooltip("Paint everything that gets stamped magenta, to check what the pass picks up.")]
        public bool debugShowStamped;
    }

    public Settings settings = new Settings();
    StampPass _pass;
    static readonly int CutoffId = Shader.PropertyToID("_TransparentDepthCutoff"), UseTextureId = Shader.PropertyToID("_TransparentDepthUseTexture");

    public override void Create()
    {
        Shader shader = settings.shader;
#if UNITY_EDITOR
        if (!shader) shader = Shader.Find("Hidden/TransparentDepthForPost");
#endif
        _pass?.Dispose();
        _pass = shader ? new StampPass(shader) { renderPassEvent = RenderPassEvent.BeforeRenderingPostProcessing } : null;
        if (!shader) Debug.LogError("TransparentDepthForPostFeature: assign Hidden/TransparentDepthForPost to Shader.");
    }

    protected override void Dispose(bool disposing) => _pass?.Dispose();

    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
    {
        CameraType type = renderingData.cameraData.cameraType;
        if (_pass == null || type == CameraType.Preview || type == CameraType.Reflection) return;
        Shader.SetGlobalFloat(CutoffId, settings.alphaCutoff);
        _pass.layerMask = settings.layerMask;
        _pass.debug = settings.debugShowStamped;
        renderer.EnqueuePass(_pass);
    }

    class StampPass : ScriptableRenderPass
    {
        public LayerMask layerMask;
        public bool debug;
        // An override material, not an override shader: in this URP version override-shader renderer lists drew
        // nothing. UI and text still get their texture from the canvas; lit transparents see its white _MainTex.
        readonly Material _material;
        // Lit transparents stamp solid; untagged passes (UI, TextMeshPro, sprites) cut by texture alpha.
        static readonly ShaderTagId[] LitTags = { new ShaderTagId("UniversalForward"), new ShaderTagId("UniversalForwardOnly") };
        static readonly ShaderTagId[] UnlitTags = { new ShaderTagId("SRPDefaultUnlit") };
        class PassData { public RendererListHandle lit, unlit; }
        public StampPass(Shader shader)
        {
            _material = CoreUtils.CreateEngineMaterial(shader);
            ConfigureInput(ScriptableRenderPassInput.Depth); // make sure the depth texture exists
        }
        public void Dispose() => CoreUtils.Destroy(_material);
        public override void RecordRenderGraph(RenderGraph graph, ContextContainer frame)
        {
            var resources = frame.Get<UniversalResourceData>();
            TextureHandle depth = resources.cameraDepthTexture;
            if (!depth.IsValid()) return;
            // URP keeps the depth texture as a real depth buffer or an R32 colour copy, by platform and setup: stamp it
            // whichever way it is (shader passes 0 / 1 / 2; 3 = the debug view).
            bool isDepth = graph.GetTextureDesc(depth).depthBufferBits != DepthBits.None;
            AddPass(graph, frame, "Transparent Depth For Post", depth, isDepth, isDepth ? 0 : SystemInfo.usesReversedZBuffer ? 1 : 2);
            if (debug && resources.activeColorTexture.IsValid())
                AddPass(graph, frame, "Transparent Depth For Post (Debug)", resources.activeColorTexture, false, 3);
        }
        void AddPass(RenderGraph graph, ContextContainer frame, string name, TextureHandle target, bool asDepth, int shaderPass)
        {
            var filtering = new FilteringSettings(new RenderQueueRange(2501, 3999), layerMask); // not Overlay (full-screen quads)
            using var builder = graph.AddRasterRenderPass<PassData>(name, out var data);
            data.lit = graph.CreateRendererList(List(LitTags, frame, filtering, shaderPass));
            data.unlit = graph.CreateRendererList(List(UnlitTags, frame, filtering, shaderPass));
            builder.UseRendererList(data.lit);
            builder.UseRendererList(data.unlit);
            if (asDepth) builder.SetRenderAttachmentDepth(target, AccessFlags.ReadWrite);
            else builder.SetRenderAttachment(target, 0, AccessFlags.ReadWrite);
            builder.AllowPassCulling(false);
            builder.AllowGlobalStateModification(true);
            builder.SetRenderFunc(static (PassData d, RasterGraphContext ctx) =>
            {
                ctx.cmd.SetGlobalFloat(UseTextureId, 0f);
                ctx.cmd.DrawRendererList(d.lit);
                ctx.cmd.SetGlobalFloat(UseTextureId, 1f);
                ctx.cmd.DrawRendererList(d.unlit);
            });
        }
        RendererListParams List(ShaderTagId[] tags, ContextContainer frame, FilteringSettings filtering, int shaderPass)
        {
            var renderingData = frame.Get<UniversalRenderingData>();
            DrawingSettings drawing = RenderingUtils.CreateDrawingSettings(tags[0], renderingData, frame.Get<UniversalCameraData>(),
                                                                           frame.Get<UniversalLightData>(), SortingCriteria.CommonTransparent);
            for (int i = 1; i < tags.Length; i++) drawing.SetShaderPassName(i, tags[i]);
            drawing.overrideMaterial = _material;
            drawing.overrideMaterialPassIndex = shaderPass;
            return new RendererListParams(renderingData.cullResults, drawing, filtering);
        }
    }
}
