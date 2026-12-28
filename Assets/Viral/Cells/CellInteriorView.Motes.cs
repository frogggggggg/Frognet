using System;
using System.Collections.Generic;
using UnityEngine;

// The stores as motes (MotesPerSlot per full slot), each kept from birth to end, so changes are seen moving, never
// popping in or out (rules: Cells/CLAUDE.md). Homes sampled once per mesh inside its real shape; driven by claims on
// CellInterior's flow ledger (used / made per organelle kind, moved per port), not the store's net change; leftover
// mismatch (> 1.5 motes) squared from a working maker / user, else the membrane. Honey made rides its stream into the
// pool round the nucleus and stays; spent honey with no sink drains where it lies. The CPU writes a mote only on those
// events; the shader eases and wobbles. Cost per shown cell: O(256 x substances) a frame; a nearest pick O(256) / event.
public partial class CellInteriorView
{
    const int MotesPerCell = 256, HomeCount = 384, MoteStride = 80, MaxKinds = 16;
    const float MoteSize = 0.03f, MotesPerSlot = 40f, MoteSpeed = 0.22f; // speed: frame units / s between spots
    const float RestSeconds = 14f; // a resting mote drifts to a spot nearby about this often
    const int MovesPerFrame = 2;   // most motes of one substance born / sent off per cell per frame
    const float DrainSeconds = 2.5f, StrandLetGo = 0.35f;

    // One mote on the GPU: from 'from' to 'to' over time.y seconds from time.x (eased, bowed), then rests (end 0), is
    // swallowed (1), fades (2) or drains in place (3, honey). from / to .w: seed of the body it's tied to (-1 none).
    // time: x start (Time.time = _Time.y), y duration, z end, w frame slot. look: x SubstanceLook, y size (0 none),
    // z seed, w 1 = born (grows in over the trip's start).
    struct Mote { public Vector4 from, to, time, look, color; }

    enum MoteState : byte { Free, Settling, Resting, Leaving }

    sealed class Motes
    {
        public readonly Mote[] gpu = new Mote[MotesPerCell];
        public readonly Substance[] sub = new Substance[MotesPerCell];
        public readonly MoteState[] state = new MoteState[MotesPerCell];
        public readonly int[] home = new int[MotesPerCell];
        public readonly float[] end = new float[MotesPerCell];
        public readonly uint[] honey = new uint[MotesPerCell]; // global indices of the honey motes (the shader's list)
        public int honeyCount;
        public bool dirty = true, filled;
        public Vector3[] homes; // frame
        public float[] depth;   // frame units under the membrane
        public bool[] taken;
        public readonly List<int> near = new List<int>(), open = new List<int>(), edge = new List<int>();

        /// <summary>The home nearest 'p' at least 'minDepth' deep ('p' itself until homes exist).</summary>
        public Vector3 Snap(Vector3 p, float minDepth)
        {
            int best = homes == null ? -1 : Nearest(p, minDepth);
            return best >= 0 ? homes[best] : p;
        }

        public int Nearest(Vector3 p, float minDepth = float.MinValue)
        {
            int best = -1;
            float bestD = float.MaxValue;
            for (int i = 0; i < homes.Length; i++)
                if (depth[i] >= minDepth && (homes[i] - p).sqrMagnitude < bestD) { bestD = (homes[i] - p).sqrMagnitude; best = i; }
            return best;
        }

        // The free home of 'list' nearest 'p' (-1: none).
        public int NearestFree(List<int> list, Vector3 p)
        {
            int best = -1;
            float bestD = float.MaxValue;
            foreach (int h in list)
                if (!taken[h] && (homes[h] - p).sqrMagnitude < bestD) { bestD = (homes[h] - p).sqrMagnitude; best = h; }
            return best;
        }

        // The membrane-side home furthest along a frame direction.
        public int EdgeToward(Vector3 direction)
        {
            int best = edge[0];
            float bestD = float.MinValue;
            foreach (int i in edge)
                if (Vector3.Dot(homes[i], direction) > bestD) { bestD = Vector3.Dot(homes[i], direction); best = i; }
            return best;
        }

        public int Free()
        {
            for (int i = 0; i < MotesPerCell; i++) if (state[i] == MoteState.Free) return i;
            return -1;
        }
    }

    // Per mesh (its SurfaceMap): points inside, mesh space, w depth under the surface.
    static readonly Dictionary<SurfaceMap, Vector4[]> s_meshHomes = new Dictionary<SurfaceMap, Vector4[]>();
    static readonly Mote[] s_noMotes = new Mote[MotesPerCell]; // static-ok: all zero, never written

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetMoteStatics() => s_meshHomes.Clear();

    readonly Substance[] _kinds = new Substance[MaxKinds];
    readonly float[] _want = new float[MaxKinds];
    readonly int[] _have = new int[MaxKinds];
    int _kindCount;
    uint _rng = 0x2545F491u;

    float Next() => Hash(ref _rng);

    static float Hash(ref uint v)
    {
        v ^= v << 13;
        v ^= v >> 17;
        v ^= v << 5;
        return (v & 0xffffff) / 16777216f;
    }

    // Homes inside the cell (once): via its SurfaceMap (waits while it builds), else the frame's ball. Lists: open
    // (outside the nucleus), near (the band round it, where honey pools), edge (the shallowest third: membrane crossings).
    void Homes(Shown s, Matrix4x4 meshToFrame)
    {
        Motes m = s.motes;
        if (m.homes != null) return;
        Surface surface = s.mesh.GetComponent<Surface>();
        if (!surface) surface = s.cell.GetComponentInChildren<Surface>();
        SurfaceMap map = surface ? surface.Map : null;
        if (surface && map != null && !map.Ready) return;

        Vector4[] points = map != null ? MeshHomes(map, s.mesh.sharedMesh.bounds) : null;
        int n = points != null ? points.Length : HomeCount;
        m.homes = new Vector3[n];
        m.depth = new float[n];
        m.taken = new bool[n];
        float scale = new Vector3(meshToFrame.m00, meshToFrame.m01, meshToFrame.m02).magnitude;
        uint rng = 0x9E3779B9u;
        for (int i = 0; i < n; i++)
        {
            if (points != null) { m.homes[i] = meshToFrame.MultiplyPoint3x4(points[i]); m.depth[i] = points[i].w * scale; continue; }
            Vector3 p;
            do p = new Vector3(Hash(ref rng), Hash(ref rng), Hash(ref rng)) * 2f - Vector3.one;
            while (p.sqrMagnitude > 1f);
            m.homes[i] = p * 0.92f;
            m.depth[i] = 1f - p.magnitude * 0.92f;
        }

        m.near.Clear(); m.open.Clear(); m.edge.Clear();
        for (int i = 0; i < n; i++)
        {
            float r = m.homes[i].magnitude;
            if (r >= NucleusSize + 0.03f && r <= NucleusSize + 0.2f) m.near.Add(i);
            if (r >= NucleusSize + 0.08f) m.open.Add(i);
        }
        if (m.open.Count == 0) for (int i = 0; i < n; i++) m.open.Add(i);
        if (m.near.Count == 0) m.near.AddRange(m.open);
        var depths = new float[m.open.Count];
        for (int i = 0; i < depths.Length; i++) depths[i] = m.depth[m.open[i]];
        Array.Sort(depths);
        foreach (int i in m.open) if (m.depth[i] <= depths[depths.Length / 3]) m.edge.Add(i);
    }

    // Behind the nearest surface point's normal, at least 4.5% of the size deep.
    static Vector4[] MeshHomes(SurfaceMap map, Bounds b)
    {
        if (s_meshHomes.TryGetValue(map, out Vector4[] known)) return known;
        Vector3 e = b.extents;
        float margin = 0.045f * Mathf.Max(e.x, Mathf.Max(e.y, e.z));
        var points = new List<Vector4>(HomeCount);
        uint rng = 0x51ED270Bu;
        for (int tries = 0; tries < HomeCount * 40 && points.Count < HomeCount; tries++)
        {
            Vector3 p = b.min + Vector3.Scale(b.size, new Vector3(Hash(ref rng), Hash(ref rng), Hash(ref rng)));
            if (!map.Nearest(p, Vector3.zero, -2f, out Vector3 q, out Vector3 normal, out _)) continue;
            Vector3 d = p - q;
            if (Vector3.Dot(d, normal) < 0f && d.magnitude >= margin) points.Add(new Vector4(p.x, p.y, p.z, d.magnitude));
        }
        if (points.Count == 0) points.Add(new Vector4(b.center.x, b.center.y, b.center.z, margin));
        return s_meshHomes[map] = points.ToArray();
    }

    void UpdateMotes(Shown s, int placed, Matrix4x4 toFrame)
    {
        Motes m = s.motes;
        if (m.homes == null) return;
        CellInterior cell = s.cell;
        float now = Time.time;

        // Trips ending; then how many of each substance the stores call for, against how many are in (or coming in).
        _kindCount = 0;
        float perUnit = MotesPerSlot / Mathf.Max(cell.Capacity, 1e-3f), total = 0f;
        foreach (StoreSlot slot in cell.store)
        {
            int k = slot.Empty ? -1 : Kind(SubstanceCatalog.Find(slot.substance));
            if (k < 0) continue;
            _want[k] += slot.amount * perUnit;
            total += slot.amount * perUnit;
        }
        for (int i = 0; i < MotesPerCell; i++)
        {
            if (m.state[i] == MoteState.Settling && now >= m.end[i]) m.state[i] = MoteState.Resting;
            else if (m.state[i] == MoteState.Leaving && now >= m.end[i])
            {
                m.state[i] = MoteState.Free;
                m.sub[i] = null;
                m.gpu[i].look.y = 0f;
                m.dirty = true;
            }
            if (m.state[i] == MoteState.Settling || m.state[i] == MoteState.Resting) Tally(m.sub[i], 1);
        }
        float fit = total > MotesPerCell * 0.9f ? MotesPerCell * 0.9f / total : 1f;

        if (!m.filled)
        {
            // First look: everything already there, resting; flows from before don't count.
            cell.ForgetFlows();
            for (int k = 0; k < _kindCount; k++)
                while (_have[k] < Mathf.RoundToInt(_want[k] * fit) && Rest(s, _kinds[k])) _have[k]++;
            m.filled = true;
        }
        else
        {
            Flows(s, placed, toFrame, 1f / perUnit);
            // Whatever the flows didn't cover (stores set directly, rounding): a working maker / user, else the membrane.
            for (int k = 0; k < _kindCount; k++)
            {
                float want = _want[k] * fit;
                if (want > _have[k] + 1.5f)
                {
                    int o = PickBody(placed, -1, _kinds[k], true);
                    Vector4 from = o >= 0 ? _placed[o].at : Pack(m.homes[m.edge[(int)(Next() * m.edge.Count) % m.edge.Count]], -1f);
                    if (Arrive(s, _kinds[k], from)) _have[k]++;
                }
                else if (want < _have[k] - 1.5f)
                {
                    int o = PickBody(placed, -1, _kinds[k], false); // a user swallows it (end 1), else out the membrane (2)
                    if (o >= 0 ? Leave(s, _kinds[k], _placed[o].at, 1f) : Leave(s, _kinds[k], new Vector4(0f, 0f, 0f, -2f), 2f)) _have[k]--;
                }
            }
        }

        // Stirring (honey stays put: the liquid moved around too much).
        float chance = Time.deltaTime / RestSeconds;
        for (int i = 0; i < MotesPerCell; i++)
            if (m.state[i] == MoteState.Resting && m.sub[i].look != SubstanceLook.Honey && Next() < chance) Wander(s, i);
    }

    // What actually moved since the last frame, one mote per 'unit': each organelle's used inputs swallowed into one
    // of its bodies, its outputs coming out of one, each membrane flow crossing where it faces.
    void Flows(Shown s, int placed, Matrix4x4 toFrame, float unit)
    {
        CellInterior cell = s.cell;
        for (int g = 0; g < cell.organelles.Count; g++)
        {
            CellInterior.Organelles group = cell.organelles[g];
            OrganelleType type = group.type;
            if (!type || PickBody(placed, g, null, false) < 0) continue;
            for (int k = 0; group.used != null && k < group.used.Length && k < type.inputs.Length; k++)
            {
                Substance sub = SubstanceCatalog.Find(type.inputs[k].substance);
                for (int t = CellInterior.Claim(ref group.used[k], unit, MovesPerFrame); t > 0; t--)
                    if (Leave(s, sub, _placed[PickBody(placed, g, null, false)].at, 1f)) Tally(sub, -1);
            }
            for (int k = 0; group.made != null && k < group.made.Length && k < type.outputs.Length; k++)
            {
                Substance sub = SubstanceCatalog.Find(type.outputs[k].substance);
                for (int t = CellInterior.Claim(ref group.made[k], unit, MovesPerFrame); t > 0; t--)
                    if (Arrive(s, sub, _placed[PickBody(placed, g, null, false)].at)) Tally(sub, 1);
            }
        }
        IReadOnlyList<CellInterior.Port> ports = cell.Ports;
        for (int p = 0; p < ports.Count; p++)
        {
            int n = cell.ClaimPort(p, unit, MovesPerFrame);
            if (n == 0) continue;
            CellInterior.Port port = ports[p];
            Substance sub = SubstanceCatalog.Find(port.substance);
            Vector4 spot = Pack(s.motes.homes[s.motes.EdgeToward(toFrame.MultiplyVector(port.direction))], -1f);
            for (int t = 0; t < n; t++)
                if (port.rate >= 0f ? Arrive(s, sub, spot) : Leave(s, sub, spot, 2f)) Tally(sub, port.rate >= 0f ? 1 : -1);
        }
    }

    // A random placed body: of organelle group 'group' (>= 0), else a working one making / using 'sub'. -1: none.
    int PickBody(int placed, int group, Substance sub, bool makes)
    {
        int count = 0;
        for (int o = 0; o < placed; o++) if (Matches(o, group, sub, makes)) count++;
        if (count == 0) return -1;
        int pick = (int)(Next() * count) % count;
        for (int o = 0; o < placed; o++) if (Matches(o, group, sub, makes) && pick-- == 0) return o;
        return -1;
    }

    bool Matches(int o, int group, Substance sub, bool makes)
    {
        if (group >= 0) return _placed[o].group == group;
        if (_placed[o].activity <= 0.02f) return false;
        foreach (SubstanceAmount a in makes ? _placed[o].type.outputs : _placed[o].type.inputs) if (a.substance == sub.name) return true;
        return false;
    }

    void Tally(Substance sub, int by)
    {
        int k = Kind(sub);
        if (k >= 0) _have[k] += by;
    }

    int Kind(Substance sub)
    {
        if (sub == null) return -1;
        for (int k = 0; k < _kindCount; k++) if (_kinds[k] == sub) return k;
        if (_kindCount >= MaxKinds) return -1;
        _kinds[_kindCount] = sub;
        _want[_kindCount] = 0f;
        _have[_kindCount] = 0;
        return _kindCount++;
    }

    // A mote placed straight at a home (the view opening).
    bool Rest(Shown s, Substance sub)
    {
        Motes m = s.motes;
        int i = m.Free(), home = PickHome(m, HomesFor(s, sub));
        if (i < 0 || home < 0) return false;
        Vector4 at = Pack(m.homes[home], -1f);
        StartTrip(s, i, sub, at, at, 0f, false, 0.01f);
        m.gpu[i].time.x = Time.time - 1f;
        m.state[i] = MoteState.Resting;
        return true;
    }

    // A new mote: from 'from' (grows in as it leaves) to a free home; honey made with a nucleus rides its stream to
    // the free near-band home nearest its pool point.
    bool Arrive(Shown s, Substance sub, Vector4 from)
    {
        Motes m = s.motes;
        bool stream = sub.look == SubstanceLook.Honey && from.w >= 0f && s.cell.HasNucleus;
        int i = m.Free(), home = stream ? m.NearestFree(m.near, PoolPoint(from)) : PickHome(m, HomesFor(s, sub));
        if (i < 0 || home < 0) return false;
        Vector4 to = Pack(m.homes[home], -1f);
        StartTrip(s, i, sub, from, to, 0f, true, Trip(from, to, 1f));
        m.state[i] = MoteState.Settling;
        return true;
    }

    // A mote used up: the available one of 'sub' nearest 'to' is sucked there and swallowed (end 1) or fades (2).
    // to.w == -2: the one nearest the membrane goes out through it (honey just thins where it lies: end 3).
    bool Leave(Shown s, Substance sub, Vector4 to, float end)
    {
        Motes m = s.motes;
        bool anywhere = to.w < -1.5f;
        float now = Time.time, bestD = float.MaxValue;
        int best = -1;
        Vector3 bestAt = default;
        for (int i = 0; i < MotesPerCell; i++)
        {
            // Resting, or settling once past growing in (a mote still growing out of its maker would jump to full size).
            if (m.sub[i] != sub || !(m.state[i] == MoteState.Resting || m.state[i] == MoteState.Settling
                && (m.gpu[i].look.w < 0.5f || now - m.gpu[i].time.x > m.gpu[i].time.y * 0.3f))) continue;
            Vector3 at = Where(m, i, now);
            float d = anywhere ? m.depth[m.home[i]] : (at - (Vector3)to).sqrMagnitude;
            if (d < bestD) { bestD = d; best = i; bestAt = at; }
        }
        if (best < 0) return false;

        Vector4 from = Pack(bestAt, -1f);
        if (anywhere && sub.look == SubstanceLook.Honey) { to = from; end = 3f; }
        else if (anywhere) to = Pack(m.homes[m.EdgeToward(bestAt)], -1f);
        m.taken[m.home[best]] = false;
        // A pull is quicker than drifting (it's sucked).
        StartTrip(s, best, sub, from, to, end, false, end > 2.5f ? DrainSeconds : Mathf.Clamp(Vector3.Distance(from, to) / (MoteSpeed * 1.6f), 0.6f, 4f));
        m.state[best] = MoteState.Leaving;
        return true;
    }

    // Where mote i is now (frame units): the shader's MoteAt without the wobble (<= 0.02), so a moving mote can be
    // picked and sent on from where it really is.
    static Vector3 Where(Motes m, int i, float now)
    {
        if (m.state[i] == MoteState.Resting) return m.homes[m.home[i]];
        Mote g = m.gpu[i];
        float k = Mathf.Clamp01((now - g.time.x) / Mathf.Max(g.time.y, 1e-3f)), seed = g.look.z;
        Vector3 a = (Vector3)g.from + Drift(g.from.w, now), b = (Vector3)g.to + Drift(g.to.w, now), ab = b - a;
        Vector3 perp = Perp(ab);
        bool honey = Mathf.Abs(g.look.x - (float)SubstanceLook.Honey) < 0.5f;
        if (g.time.z > 0.5f) // leaving: slow to let go, then rushes, curling in
            return Vector3.Lerp(a, b, k * k * (0.35f + 0.65f * k)) + perp * (Mathf.Sin(k * Mathf.PI) * (1f - k) * (seed - 0.5f) * 0.5f * ab.magnitude);
        float u = k * k * (3f - 2f * k);
        if (honey && g.look.w > 0.5f && g.from.w >= 0f) return HoneyPath(a, b, u, g.from.w, now);
        return Vector3.Lerp(a, b, u) + perp * (Mathf.Sin(k * Mathf.PI) * (seed - 0.5f) * (honey ? 0.1f : 0.3f) * ab.magnitude);
    }

    static Vector3 Perp(Vector3 ab)
    {
        Vector3 perp = new Vector3(-ab.y, ab.x, 0f);
        return perp.sqrMagnitude > 1e-8f ? perp.normalized : Vector3.right;
    }

    // CellInterior.hlsl's HoneyBow + HoneyPath: the curve honey rides from its maker into the pool.
    static Vector3 HoneyPath(Vector3 a, Vector3 b, float u, float seed, float t)
    {
        float arc = 0.08f * Mathf.Sin(t * 0.25f + seed * 9f), wave = 0.025f * Mathf.Sin(t * 0.5f + seed * 5f);
        return Vector3.Lerp(a, b, u) + Perp(b - a) * ((b - a).magnitude * (arc * 4f * u * (1f - u) + wave * Mathf.Sin(6.2832f * u)));
    }

    // CellInterior.hlsl's CellDrift.
    static Vector3 Drift(float seed, float t) => seed < 0f ? Vector3.zero
        : new Vector3(Mathf.Sin(t * 0.37f + seed * 6.283f), Mathf.Sin(t * 0.29f + seed * 17.31f), 0.5f * Mathf.Sin(t * 0.23f + seed * 31.7f)) * 0.025f;

    // Honey streams show only where honey rides them: per maker, the span [tail, head] of its path (0 at the maker, 1
    // at the pool) its riding drops cover. A drop's strand reaches back to the maker until StrandLetGo of its trip, then
    // the tail follows it in, so a stream pours while honey comes and drains away after. O(waves x 256) a frame.
    void StreamSpans(Shown s, int firstWave)
    {
        Motes m = s.motes;
        float now = Time.time;
        for (int w = firstWave; w < _waveCount; w++)
        {
            if (_waves[w].to.w < 0.5f) continue;
            float tail = 1f, head = 0f;
            for (int i = 0; i < MotesPerCell; i++)
            {
                Mote g = m.gpu[i];
                if (m.state[i] != MoteState.Settling || m.sub[i] == null || m.sub[i].look != SubstanceLook.Honey
                    || g.look.w < 0.5f || g.from != _waves[w].from) continue;
                float k = Mathf.Clamp01((now - g.time.x) / Mathf.Max(g.time.y, 1e-3f)), back = Mathf.Clamp01((k - StrandLetGo) / (1f - StrandLetGo));
                head = Mathf.Max(head, k * k * (3f - 2f * k));
                tail = Mathf.Min(tail, back * back * (3f - 2f * back));
            }
            _waves[w].to.w = head > tail + 1e-3f ? 1f : 0f;
            _waves[w].info.x = tail;
            _waves[w].info.y = head;
        }
    }

    // Where a body's honey stream joins the pool round the nucleus (frame).
    static Vector3 PoolPoint(Vector3 body) => (body.sqrMagnitude > 1e-6f ? body.normalized : Vector3.right) * (NucleusSize + 0.1f);

    // The honey motes' list for the shader (rebuilt when this cell's motes changed).
    static void HoneyList(Shown s)
    {
        Motes m = s.motes;
        m.honeyCount = 0;
        for (int i = 0; i < MotesPerCell; i++)
            if (m.state[i] != MoteState.Free && m.sub[i] != null && m.sub[i].look == SubstanceLook.Honey)
                m.honey[m.honeyCount++] = (uint)(s.slot * MotesPerCell + i);
    }

    // A resting mote drifting to a free home within 0.35.
    void Wander(Shown s, int i)
    {
        Motes m = s.motes;
        List<int> list = HomesFor(s, m.sub[i]);
        Vector3 at = m.homes[m.home[i]];
        for (int t = 0; t < 6; t++)
        {
            int h = list[(int)(Next() * list.Count) % list.Count];
            if (m.taken[h] || (m.homes[h] - at).sqrMagnitude > 0.35f * 0.35f) continue;
            Vector4 from = Pack(at, -1f), to = Pack(m.homes[h], -1f);
            m.taken[m.home[i]] = false;
            StartTrip(s, i, m.sub[i], from, to, 0f, false, Trip(from, to, 0.35f));
            m.state[i] = MoteState.Settling;
            return;
        }
    }

    static float Trip(Vector4 from, Vector4 to, float pace) => Mathf.Clamp(Vector3.Distance(from, to) / (MoteSpeed * pace), 0.8f, 10f);

    // Writes mote i's trip. A new mote gets its seed and size; a moving one keeps them (and so its wobble).
    void StartTrip(Shown s, int i, Substance sub, Vector4 from, Vector4 to, float end, bool born, float duration)
    {
        Motes m = s.motes;
        float now = Time.time;
        Vector4 look = m.gpu[i].look;
        if (m.state[i] == MoteState.Free)
            look = new Vector4((float)sub.look, MoteSize * Mathf.Lerp(0.7f, 1.2f, Next()) * (sub.look == SubstanceLook.Honey ? 1.3f : 1f), Next(), 0f);
        look.w = born ? 1f : 0f;
        m.gpu[i] = new Mote { from = from, to = to, time = new Vector4(now, duration, end, s.slot), look = look, color = Pack((Vector4)sub.color, 1f) };
        m.sub[i] = sub;
        m.end[i] = now + duration;
        if (end == 0f) m.taken[m.home[i] = Mathf.Max(0, m.Nearest(to))] = true;
        m.dirty = true;
    }

    List<int> HomesFor(Shown s, Substance sub) => sub != null && sub.look == SubstanceLook.Honey && s.cell.HasNucleus ? s.motes.near : s.motes.open;

    int PickHome(Motes m, List<int> list)
    {
        if (list.Count == 0) return -1;
        int h = -1;
        for (int t = 0; t < 8; t++)
        {
            h = list[(int)(Next() * list.Count) % list.Count];
            if (!m.taken[h]) return h;
        }
        return h;
    }
}
