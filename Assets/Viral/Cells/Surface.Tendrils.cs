using UnityEngine;

/// <summary>
/// Tendrils creeping over a Surface from one point (a blight gene): set once into the ripples' property block (point +
/// normal renderer-local, start time, speed, colour, radius); CellTendrils.hlsl grows them from the clock. No CPU cost
/// per frame; a second infection restarts. Saved (IWorldState; the start as an age).
/// </summary>
public partial class Surface : IWorldState
{
    static readonly int TendrilOriginId = Shader.PropertyToID("_TendrilOrigin"), TendrilNormalId = Shader.PropertyToID("_TendrilNormal"),
                        TendrilColorId = Shader.PropertyToID("_TendrilColor");

    // As set in the block (origin.w = start time, 0 = none); serialized so a script reload keeps them.
    [SerializeField, HideInInspector] Vector4 _tendrilOrigin, _tendrilNormal, _tendrilColor;

    public bool Infected => _tendrilOrigin.w > 0f;

    /// <summary>Starts tendrils at 'worldPoint' ('worldNormal' out of the surface), their front taking 'radiusTime'
    /// seconds to cross one radius of the surface.</summary>
    public void Infect(Vector3 worldPoint, Vector3 worldNormal, Color color, float radiusTime)
    {
        MeshRenderer r = Renderer;
        if (!r) return;
        Vector3 e = r.localBounds.extents, p = r.transform.InverseTransformPoint(worldPoint);
        float radius = Mathf.Max(e.x, Mathf.Max(e.y, e.z)); // renderer-local units
        Vector3 n = r.transform.localToWorldMatrix.transpose.MultiplyVector(worldNormal).normalized; // normals go by M^T
        if (QualitySettings.activeColorSpace == ColorSpace.Linear) color = color.linear; // SetVector doesn't convert
        SetTendrils(new Vector4(p.x, p.y, p.z, Mathf.Max(Time.time, 1e-3f)), new Vector4(n.x, n.y, n.z, radius / Mathf.Max(radiusTime, 0.01f)),
                    new Vector4(color.r, color.g, color.b, radius));
    }

    void SetTendrils(Vector4 origin, Vector4 normal, Vector4 color)
    {
        MeshRenderer r = Renderer;
        if (!r) return;
        EnsureRipples();
        r.GetPropertyBlock(_block);
        _block.SetVector(TendrilOriginId, _tendrilOrigin = origin);
        _block.SetVector(TendrilNormalId, _tendrilNormal = normal);
        _block.SetVector(TendrilColorId, _tendrilColor = color);
        r.SetPropertyBlock(_block);
    }

    [System.Serializable]
    struct SavedTendrils { public Vector4 origin, normal, color; public float age; }

    string IWorldState.SaveState() => Infected
        ? JsonUtility.ToJson(new SavedTendrils { origin = _tendrilOrigin, normal = _tendrilNormal, color = _tendrilColor, age = Time.time - _tendrilOrigin.w })
        : "";

    void IWorldState.LoadState(string state)
    {
        SavedTendrils t = JsonUtility.FromJson<SavedTendrils>(state);
        t.origin.w = Mathf.Max(Time.time - t.age, 1e-3f); // grown as far as it had
        SetTendrils(t.origin, t.normal, t.color);
    }

    bool IWorldState.Pinned => false;
}
