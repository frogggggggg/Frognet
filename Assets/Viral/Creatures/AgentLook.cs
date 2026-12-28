using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// How a kind of swarm agent is drawn, derived from its prefab (the GameObject creature's own look), so a new kind needs
/// no art of its own. Near: every MeshRenderer submesh of the prefab as a part, with its matrix in the root's space and
/// its material converted; far: the far field's shrink-wrap of the whole prefab (one light mesh) in its main material.
/// Conversion as the far field's stand-ins: a cell-family material (has _NoiseScale) is copied onto Custom/FarFieldCell
/// (the cells' own CellShade), anything else becomes Custom/FarField in its colours; both with FAR_POSE_SWARM, so they
/// pose from the swarm's buffers (FarFieldCore.hlsl). Transparent materials (the crystal shell) are left out. Built once
/// per kind (~10 ms shrink-wrap for a ~1k-triangle prefab).
/// </summary>
public sealed class AgentLook
{
    public struct Part
    {
        public Mesh mesh;
        public int submesh;
        public Material material;
        public Matrix4x4 local, normal; // the part in the agent's space; its inverse transpose for normals
    }

    public Part[] near;
    public Part far;
    public float radius = 1f; // bounding radius at scale 1 (culling)
    public bool ownsMeshes;   // built in code for this look (SchoolKind.BuildLook): destroyed with it

    static readonly int NoiseScaleId = Shader.PropertyToID("_NoiseScale"), ColorId = Shader.PropertyToID("_Color"),
                        BaseColorId = Shader.PropertyToID("_BaseColor"), DeepColorId = Shader.PropertyToID("_DeepColor"),
                        RimId = Shader.PropertyToID("_Rim");
    const string PoseKeyword = "FAR_POSE_SWARM";

    /// <summary>'farDetail': the far shrink-wrap's icosphere level (2 = 320 triangles; 0 = 20, for kinds seen as dots
    /// from far off in their thousands: schools).</summary>
    public static AgentLook FromPrefab(GameObject prefab, int farDetail = 2)
    {
        var look = new AgentLook();
        Shader cell = Shader.Find("Custom/FarFieldCell"), plain = Shader.Find("Custom/FarField");
        if (!prefab || !plain) return look;
        var parts = new List<Part>();
        Matrix4x4 toRoot = prefab.transform.worldToLocalMatrix;
        Material main = null;
        foreach (MeshRenderer r in prefab.GetComponentsInChildren<MeshRenderer>(true))
        {
            if (!r.enabled || !r.TryGetComponent(out MeshFilter filter) || !filter.sharedMesh) continue;
            Mesh mesh = filter.sharedMesh;
            Matrix4x4 local = toRoot * r.transform.localToWorldMatrix;
            Material[] mats = r.sharedMaterials;
            for (int s = 0; s < mesh.subMeshCount && s < mats.Length; s++)
            {
                Material src = mats[s];
                if (!src || src.renderQueue >= 2500) continue; // transparent: left out
                if (main == null || (!main.HasProperty(NoiseScaleId) && src.HasProperty(NoiseScaleId))) main = src;
                parts.Add(new Part { mesh = mesh, submesh = s, material = Convert(src, cell, plain), local = local, normal = local.inverse.transpose });
                Bounds b = mesh.GetSubMesh(s).bounds;
                for (int c = 0; c < 8; c++)
                {
                    Vector3 corner = b.center + Vector3.Scale(b.extents, new Vector3((c & 1) == 0 ? -1 : 1, (c & 2) == 0 ? -1 : 1, (c & 4) == 0 ? -1 : 1));
                    look.radius = Mathf.Max(look.radius, local.MultiplyPoint3x4(corner).magnitude);
                }
            }
        }
        look.near = parts.ToArray();
        Mesh wrap = FarField.ShrinkWrap(prefab, farDetail, out _);
        if (wrap && main) look.far = new Part { mesh = wrap, submesh = 0, material = Convert(main, cell, plain), local = Matrix4x4.identity, normal = Matrix4x4.identity };
        else if (parts.Count > 0) look.far = parts[0];
        return look;
    }

    static Material Convert(Material src, Shader cell, Shader plain)
    {
        Material m;
        if (cell && cell.isSupported && src.HasProperty(NoiseScaleId))
        {
            m = new Material(cell) { name = "Agent " + src.name, hideFlags = HideFlags.DontSave };
            m.CopyPropertiesFromMaterial(src); // lumps, mottle, bands, rim
        }
        else
        {
            m = new Material(plain) { name = "Agent " + src.name, hideFlags = HideFlags.DontSave };
            Color color = src.HasProperty(ColorId) ? src.GetColor(ColorId) : src.HasProperty(BaseColorId) ? src.GetColor(BaseColorId) : Color.grey;
            Color deep = src.HasProperty(DeepColorId) ? src.GetColor(DeepColorId) : color * 0.3f;
            color.a = 1f;
            Color shade = Color.Lerp(color * 0.3f, deep, 0.35f);
            shade.a = 1f;
            m.SetColor(ColorId, color);
            m.SetColor(DeepColorId, shade);
            m.SetFloat(RimId, 0.35f);
        }
        m.shaderKeywords = new[] { PoseKeyword }; // only the pose: a copied _SPACE_* / sweep keyword means nothing here
        m.enableInstancing = true;
        return m;
    }

    /// <summary>Every part scaled by 'size' about the agent's origin (SchoolKind.size).</summary>
    public void Scale(float size)
    {
        if (Mathf.Approximately(size, 1f)) return;
        Matrix4x4 s = Matrix4x4.Scale(Vector3.one * size);
        if (near != null) for (int i = 0; i < near.Length; i++) { near[i].local = s * near[i].local; near[i].normal = near[i].local.inverse.transpose; }
        far.local = s * far.local;
        far.normal = far.local.inverse.transpose;
        radius *= size;
    }

    public void Destroy()
    {
        void Kill(Object o) { if (o) Object.Destroy(o); }
        if (near != null) foreach (Part p in near) { Kill(p.material); if (ownsMeshes) Kill(p.mesh); }
        Kill(far.material);
        if (ownsMeshes) { Kill(far.mesh); return; }
        if (far.mesh && (near == null || near.Length == 0 || far.mesh != near[0].mesh)) Kill(far.mesh);
    }
}
