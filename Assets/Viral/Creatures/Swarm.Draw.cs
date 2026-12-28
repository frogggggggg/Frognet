using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using UnityEngine;
using static Unity.Mathematics.math;

// The swarm's drawing (Swarm.cs): kinds' looks (AgentLook), GPU cull + LOD (SwarmCull.compute), leg proxies (AgentLegs).
public partial class Swarm
{
    // ------------------------------------------------------------------ draw

    GraphicsBuffer _buffer, _visible, _counts, _entryGroup, _args;
    uint[] _argsData, _zeros;
    AgentLook[] _looks;
    Entry[] _entries; // one indirect draw each: a part of a kind's look at one LOD
    readonly Vector4[] _kindRadius = new Vector4[MaxKinds];
    ComputeShader _cull;
    int _cullKernel = -1, _finalizeKernel = -1;
    Camera _camera;
    readonly Plane[] _planes = new Plane[6];
    readonly Vector4[] _planeVectors = new Vector4[6];
    static readonly int SwarmId = Shader.PropertyToID("_Swarm"), AlphaId = Shader.PropertyToID("_SwarmAlpha"),
                        SizeId = Shader.PropertyToID("_SwarmSize"), VisibleId = Shader.PropertyToID("_SwarmVisible"),
                        BaseId = Shader.PropertyToID("_SwarmBase"), PartId = Shader.PropertyToID("_FarPart"),
                        PartNormalId = Shader.PropertyToID("_FarPartNormal"), ArgsId = Shader.PropertyToID("_Args"),
                        CountsId = Shader.PropertyToID("_Counts"), EntryGroupId = Shader.PropertyToID("_EntryGroup"),
                        CountId = Shader.PropertyToID("_Count"), CapacityId = Shader.PropertyToID("_Capacity"),
                        EntriesId = Shader.PropertyToID("_Entries"), CullAlphaId = Shader.PropertyToID("_Alpha"),
                        PlanesId = Shader.PropertyToID("_Planes"), CameraPosId = Shader.PropertyToID("_CameraPos"),
                        RangeId = Shader.PropertyToID("_Range"), KindRadiusId = Shader.PropertyToID("_KindRadius"),
                        OrthoId = Shader.PropertyToID("_Ortho"), FadeId = Shader.PropertyToID("_SwarmFade");

    struct Entry { public AgentLook.Part part; public int group; public MaterialPropertyBlock props; }

    static int KindCount()
    {
        ViralBuildAssets assets = ViralBuildAssets.Instance;
        int n = assets && assets.agentKinds != null ? assets.agentKinds.Length : 0;
        return Mathf.Clamp(n, 1, MaxKinds);
    }

    // Every kind's look, once: the draw entries (near parts -> group kind x 2, far mesh -> kind x 2 + 1) and their args.
    bool BuildLooks()
    {
        ViralBuildAssets assets = ViralBuildAssets.Instance;
        _cull = assets ? assets.swarmCull : null;
        if (!_cull || assets.agentKinds == null || assets.agentKinds.Length == 0)
        {
            Debug.LogWarning("Swarm: ViralBuildAssets needs swarmCull and agentKinds");
            return false;
        }
        _cullKernel = _cull.FindKernel("Cull");
        _finalizeKernel = _cull.FindKernel("Finalize");
        int kinds = Mathf.Min(assets.agentKinds.Length, MaxKinds);
        _looks = new AgentLook[kinds];
        var entries = new System.Collections.Generic.List<Entry>();
        for (int k = 0; k < kinds; k++)
        {
            GameObject prefab = assets.agentKinds[k];
            SchoolKind school = prefab ? prefab.GetComponent<SchoolKind>() : null;
            AgentLook look = _looks[k] = (school ? school.BuildLook() : null) ?? AgentLook.FromPrefab(prefab, school ? 0 : 2);
            if (school) look.Scale(school.size);
            // y: a school is kept at least SchoolMinPixels (radius) on screen however far (the user: "see them from any
            // distance"), drawn as its 20-triangle far mesh; others shrink away under MinPixels.
            _kindRadius[k] = new Vector4(look.radius * Size, school ? SchoolMinPixels : 0f, 0f, 0f);
            if (look.near != null) foreach (AgentLook.Part p in look.near) entries.Add(new Entry { part = p, group = k * 2 });
            if (look.far.mesh) entries.Add(new Entry { part = look.far, group = k * 2 + 1 });
        }
        _entries = entries.ToArray();
        _legKinds = 0;
        for (int k = 0; k < kinds; k++)
            if (assets.agentKinds[k] && assets.agentKinds[k].GetComponentInChildren<SpiderLegWalker>(true)) _legKinds |= 1 << k;

        _argsData = new uint[Mathf.Max(1, _entries.Length) * 5];
        var groups = new uint[Mathf.Max(1, _entries.Length)];
        for (int e = 0; e < _entries.Length; e++)
        {
            AgentLook.Part p = _entries[e].part;
            _argsData[e * 5] = p.mesh.GetIndexCount(p.submesh);
            _argsData[e * 5 + 2] = p.mesh.GetIndexStart(p.submesh);
            _argsData[e * 5 + 3] = (uint)p.mesh.GetBaseVertex(p.submesh);
            groups[e] = (uint)_entries[e].group;
            _entries[e].props = new MaterialPropertyBlock();
        }
        _args = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, _argsData.Length, sizeof(uint));
        _args.SetData(_argsData);
        _entryGroup = new GraphicsBuffer(GraphicsBuffer.Target.Structured, groups.Length, sizeof(uint));
        _entryGroup.SetData(groups);
        _counts = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxKinds * 2, sizeof(uint));
        _zeros = new uint[MaxKinds * 2];
        return true;
    }

    void DestroyLooks()
    {
        if (_looks != null) foreach (AgentLook l in _looks) l?.Destroy();
        _looks = null;
        _entries = null;
        _counts?.Release(); _entryGroup?.Release(); _args?.Release();
        _counts = _entryGroup = _args = null;
    }

    // The last tick's start and end poses (rows the SteerJob wrote) to the GPU, once per tick; drawing lerps them.
    void Upload()
    {
        if (_buffer == null || _buffer.count < _n)
        {
            _buffer?.Release();
            _visible?.Release();
            _buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _n, 32);
            _visible = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _n * MaxKinds * 2, sizeof(uint)); // a list per group
        }
        _buffer.SetData(_instances, 0, 0, _n);
    }

    void Draw(float alpha)
    {
        if (_entries == null && !BuildLooks()) { enabled = false; return; }
        if (_buffer == null || !_cull.IsSupported(_cullKernel)) return;
        if (!_camera || !_camera.isActiveAndEnabled) _camera = Camera.main;
        if (!_camera) return;

        // Cull: the group counts reset, one thread per agent appends itself to its group's list; then each draw entry
        // takes its group's count.
        _counts.SetData(_zeros);
        float pixelScale = FarField.CullView(_camera, _planes, _planeVectors);
        if (_camera.orthographic) pixelScale = _camera.pixelHeight / (2f * _camera.orthographicSize);
        Vector3 cam = _camera.transform.position;
        _cull.SetBuffer(_cullKernel, SwarmId, _buffer);
        _cull.SetBuffer(_cullKernel, VisibleId, _visible);
        _cull.SetBuffer(_cullKernel, CountsId, _counts);
        _cull.SetInt(CountId, _n);
        _cull.SetInt(CapacityId, _n);
        _cull.SetInt(EntriesId, _entries.Length);
        _cull.SetFloat(CullAlphaId, alpha);
        _cull.SetVectorArray(PlanesId, _planeVectors);
        _cull.SetVectorArray(KindRadiusId, _kindRadius);
        _cull.SetVector(CameraPosId, new Vector4(cam.x, cam.y, cam.z, pixelScale));
        _cull.SetVector(RangeId, new Vector4(DrawDistance, 0f, MinPixels, LodPixels));
        _cull.SetFloat(OrthoId, _camera.orthographic ? 1f : 0f);
        _cull.Dispatch(_cullKernel, (_n + 63) / 64, 1, 1);
        _cull.SetBuffer(_finalizeKernel, CountsId, _counts);
        _cull.SetBuffer(_finalizeKernel, EntryGroupId, _entryGroup);
        _cull.SetBuffer(_finalizeKernel, ArgsId, _args);
        _cull.Dispatch(_finalizeKernel, (_entries.Length + 63) / 64, 1, 1);

        var bounds = new Bounds(cam, Vector3.one * (DrawDistance * 2f));
        for (int e = 0; e < _entries.Length; e++)
        {
            ref Entry en = ref _entries[e];
            MaterialPropertyBlock p = en.props;
            p.SetBuffer(SwarmId, _buffer);
            p.SetBuffer(VisibleId, _visible);
            p.SetInteger(BaseId, en.group * _n);
            p.SetFloat(AlphaId, alpha);
            p.SetFloat(SizeId, Size);
            p.SetMatrix(PartId, en.part.local);
            p.SetVector(FadeId, new Vector4(_kindRadius[en.group / 2].x * pixelScale, MinPixels, _camera.orthographic ? 1f : 0f, _kindRadius[en.group / 2].y));
            p.SetMatrix(PartNormalId, en.part.normal);
            Graphics.DrawMeshInstancedIndirect(en.part.mesh, en.part.submesh, en.part.material, bounds, _args, e * 5 * sizeof(uint),
                                               p, ShadowCastingMode.Off, false);
        }
    }
    // The landed tick's nearest legged agents get (or keep) proxies; their rows are kept for placing them each frame.
    void PickLegs()
    {
        if (_legKinds == 0) return;
        _legs ??= new AgentLegs.Pool(ViralBuildAssets.Instance.agentKinds, LegsPerKind);
        _wanted.Clear();
        _legRows.Clear();
        // Agents that have legs keep them while in range (+ LegKeep): reassigning to whichever were nearest each tick
        // popped legs on and off as the camera moved. Then free proxies go to the nearest new ones within LegDistance.
        float pick2 = LegDistance * LegDistance;
        for (int pass = 0; pass < 2; pass++)
        foreach (long packed in _legCandidates) // nearest first (NearJob sorted and trimmed them)
        {
            int i = (int)(packed & 0xFFFFFFFF);
            // The candidates are last tick's: a row may have died since, or been reborn as another agent elsewhere.
            if (i >= _n || _alive[i] == 0) continue;
            Instance r = _instances[i];
            if (((Vector3)r.cur - _legCamera).sqrMagnitude > pick2 * LegKeep * LegKeep) continue; // out of range now
            bool has = _legs.For(i, _seed[i]);
            if (pass == 0 ? !has : has || math.asfloat((uint)(packed >> 32)) > pick2) continue;
            _wanted.Add((i, (int)(r.seedKind & 3u), _seed[i]));
            _legRows[i] = new LegRow { row = r, walking = _state[i] == Walk, slot = _cellSlot[i] };
        }
        _legs.Assign(_wanted);
    }


    // Every proxy onto its agent's drawn pose (the same lerp and basis as FarFieldCore's swarm pose).
    void PlaceLegs(float alpha)
    {
        if (_legs == null) return;
        foreach (AgentLegs legs in _legs.Assigned)
        {
            if (!_legRows.TryGetValue(legs.agent, out LegRow r)) continue;
            Vector3 prev = r.row.prev, cur = r.row.cur, up = UnpackUp(r.row.up);
            Vector3 motion = cur - prev, f = Vector3.ProjectOnPlane(motion, up);
            if (f.sqrMagnitude < 1e-6f) f = Vector3.ProjectOnPlane(legs.transform.forward, up); // still: keep its heading
            if (f.sqrMagnitude < 1e-6f) f = Vector3.Cross(Mathf.Abs(up.y) < 0.99f ? Vector3.up : Vector3.right, up);
            legs.Place(Vector3.Lerp(prev, cur, alpha), Quaternion.LookRotation(f, up), r.walking, up, r.walking ? _cells.TransformOf(r.slot) : null);
        }
    }

    static Vector3 UnpackUp(uint packed)
    {
        float2 e = float2(packed & 0xFFFFu, packed >> 16) / 65535f * 2f - 1f;
        float3 n = float3(e, 1f - abs(e.x) - abs(e.y));
        float t = saturate(-n.z);
        n.xy += select(float2(t), float2(-t), n.xy >= 0f);
        return normalize(n);
    }
}
