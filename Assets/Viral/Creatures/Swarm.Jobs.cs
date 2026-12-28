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

// The swarm's Burst jobs (Swarm.cs): spatial hash, obstacles, steering (fly / walk), the near-camera pass.
public partial class Swarm
{
    // ------------------------------------------------------------------ jobs

    static int Hash(int3 c) => (int)((uint)c.x * 73856093u ^ (uint)c.y * 19349663u ^ (uint)c.z * 83492791u);

    static float U(uint seed, uint k) => hash(uint2(seed, k)) * (1f / 4294967296f);

    [BurstCompile]
    struct KeyJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<float3> pos;
        [WriteOnly] public NativeArray<int> key;
        public int mask;
        public void Execute(int i) => key[i] = Hash((int3)floor(pos[i] / CellSize)) & mask;
    }

    // Counting sort of agent indices by bucket: deterministic (in index order), O(n + buckets).
    [BurstCompile]
    struct SortJob : IJob
    {
        [ReadOnly] public NativeArray<int> key;
        public NativeArray<int> start, count, sorted;
        public int n; // rows in use (the arrays are the capacity)
        public void Execute()
        {
            for (int b = 0; b < count.Length; b++) count[b] = 0;
            for (int i = 0; i < n; i++) count[key[i]]++;
            int sum = 0;
            for (int b = 0; b < count.Length; b++) { start[b] = sum; sum += count[b]; count[b] = 0; }
            for (int i = 0; i < n; i++) { int b = key[i]; sorted[start[b] + count[b]++] = i; }
        }
    }

    [BurstCompile]
    struct ObstacleGridJob : IJob
    {
        [ReadOnly] public NativeArray<float4> spheres;
        public NativeArray<int> head;
        public NativeList<int> next, sphere;
        public void Execute()
        {
            for (int b = 0; b < head.Length; b++) head[b] = -1;
            next.Clear();
            sphere.Clear();
            for (int s = 0; s < spheres.Length; s++)
            {
                float r = spheres[s].w + ObstaclePadding + Lookahead;
                int3 lo = (int3)floor((spheres[s].xyz - r) / ObstacleCell), hi = (int3)floor((spheres[s].xyz + r) / ObstacleCell);
                for (int z = lo.z; z <= hi.z; z++)
                for (int y = lo.y; y <= hi.y; y++)
                for (int x = lo.x; x <= hi.x; x++)
                {
                    int b = Hash(int3(x, y, z)) & ObstacleMask;
                    next.Add(head[b]);
                    sphere.Add(s);
                    head[b] = next.Length - 1;
                }
            }
        }
    }

    // Octahedral 16:16 unit vector (the draw's up: FarFieldCore.hlsl's SwarmUp decodes it).
    static uint PackUp(float3 n)
    {
        n /= abs(n.x) + abs(n.y) + abs(n.z);
        float2 e = n.z >= 0f ? n.xy : (1f - abs(n.yx)) * select(float2(-1f), float2(1f), n.xy >= 0f);
        uint2 q = (uint2)round(saturate(e * 0.5f + 0.5f) * 65535f);
        return q.x | (q.y << 16);
    }

    [BurstCompile]
    struct SteerJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<float3> pos, vel;
        [ReadOnly] public NativeArray<float4> goals;
        [ReadOnly] public NativeArray<uint> seed;
        [ReadOnly] public NativeArray<ushort> group;
        [ReadOnly] public NativeArray<byte> kind, alive;
        [ReadOnly] public NativeArray<float> readyAt;
        [ReadOnly] public NativeArray<int> groupCount; // last tick's members per group (GroupJob)
        public int wildKinds, followKinds;
        public NativeQueue<Event>.ParallelWriter events;
        public float3 camera;
        public int tick;
        [ReadOnly] public NativeArray<int> sorted, start, count;
        [ReadOnly] public NativeArray<float4> spheres;
        [ReadOnly] public NativeArray<int> sphereSlot, obsHead, obsNext, obsSphere;
        [ReadOnly] public NativeArray<CellField.Cell> cells;
        [ReadOnly] public NativeArray<CellField.Grid> grids;
        [ReadOnly] public NativeArray<float> nodes;
        public Vessel.FlowField flow;
        public bool hasFlow;
        public float dt, time;
        [ReadOnly] public NativeArray<float4> stir; // Stir pulses: where + when, then reach / push / speed / settle
        public float3 player, playerVel;           // this machine's player, through the blood (hunting schools' anchors)
        public bool hasPlayer;
        [ReadOnly] public NativeArray<float4> players, playerVels; // every player (this machine's first): parting, startle, hunting
        public int playerCount;
        public float now;                          // Time.time (the pulses' clock)
        [ReadOnly] public NativeArray<float4> kindParams; // schools: cruise, spacing, shy, part radius
        public int schoolKinds, huntKinds;
        [ReadOnly] public NativeArray<float4> anchorPose, anchorVel; // per anchor: position + spread, velocity + wandering
        public int mask;
        [WriteOnly] public NativeArray<float3> posOut, velOut;
        [WriteOnly] public NativeArray<Instance> instances; // the draw buffer's rows, written here: no main-thread pass
        // Own row only (read + write).
        public NativeArray<byte> state;
        public NativeArray<int> cellSlot, cellGen;
        public NativeArray<float3> local;
        public NativeArray<float> timer;

        public void Execute(int i)
        {
            float3 p = pos[i], v = vel[i];
            uint s = seed[i];
            if (alive[i] == 0) // a free row: not drawn, not anyone's neighbour
            {
                posOut[i] = float3(Nowhere);
                velOut[i] = 0f;
                instances[i] = new Instance { prev = float3(Nowhere), cur = float3(Nowhere), seedKind = DeadBit };
                return;
            }
            // Far away and not this one's turn: coast on its velocity + the blood (a walker rides its cell the same way
            // next turn: it's held in the cell's space).
            if (state[i] == Fly && distancesq(p, camera) > FarTick * FarTick && (tick + i) % FarEvery != 0)
            {
                float3 coast = p + (v + (hasFlow ? flow.Sample(p) : 0f)) * dt;
                if (hasFlow && ((followKinds >> kind[i] & 1) == 0 || goals[group[i]].w == 0f) && flow.SwallowedByBreach(coast))
                    events.Enqueue(new Event { agent = i, type = EventAbyss, point = coast });
                timer[i] -= dt;
                posOut[i] = coast;
                velOut[i] = v;
                instances[i] = new Instance { prev = p, cur = coast, seedKind = (s & ~7u) | kind[i], up = PackUp(float3(0f, 1f, 0f)) };
                return;
            }
            float t = timer[i] - dt;
            float3 next, nv, up = float3(0f, 1f, 0f);
            if ((schoolKinds >> kind[i] & 1) != 0) SchoolStep(i, s, p, v, out next, out nv);
            else if (state[i] == Walk && WalkStep(i, s, p, v, ref t, out next, out nv, out up)) { }
            else FlyStep(i, s, p, v, ref t, out next, out nv);
            if (state[i] == Fly && hasFlow && ((followKinds >> kind[i] & 1) == 0 || goals[group[i]].w == 0f) && flow.SwallowedByBreach(next))
                events.Enqueue(new Event { agent = i, type = EventAbyss, point = next });
            timer[i] = t;
            velOut[i] = nv;
            posOut[i] = next;
            instances[i] = new Instance { prev = p, cur = next, seedKind = (s & ~7u) | kind[i], up = PackUp(up) };
        }

        // ---------------- flying ----------------

        void FlyStep(int i, uint s, float3 p, float3 v, ref float t, out float3 next, out float3 nv)
        {
            state[i] = Fly;
            float mySpeed = Speed * (0.75f + 0.5f * U(s, 1));

            // Goal: the group's (if it has one), offset by a personal spot so a group is a cloud, not a point. Arrive:
            // slow near it.
            float4 goal = goals[group[i]];
            float3 want = 0f;
            float toGoal = 0f;
            if (goal.w > 0f)
            {
                float spread = GroupSpread * max(1f, pow(groupCount[group[i]] / SpreadPer, 1f / 3f));
                float3 spot = goal.xyz + (float3(U(s, 2), U(s, 3), U(s, 4)) - 0.5f) * spread;
                float3 to = spot - p;
                toGoal = length(to);
                want = toGoal > 1e-3f ? to / toGoal * mySpeed * saturate(toGoal / 20f) : 0f;
            }

            // Wander: a few personal slow waves (frequencies and phases from the seed), so no two drift alike.
            float3 f = 0.15f + float3(U(s, 7), U(s, 8), U(s, 9)) * 0.25f, ph = float3(U(s, 10), U(s, 11), U(s, 12)) * 6.2832f;
            want += sin(time * f + ph) * mySpeed * Wander;

            // Tired: head for the nearest landable cell in this bucket and land on it (one with a goal: only near it).
            int land = -1;
            if (t <= 0f && (goal.w == 0f || toGoal < FollowRest))
            {
                // Its cell, remembered while it heads there; looked for again every 8th tick (staggered: 27 buckets each).
                land = cellSlot[i];
                if (land < 0 || land >= cells.Length || cells[land].alive == 0 || ((int)(time * TickRate) + (int)(s & 7u)) % 8 == 0)
                    cellSlot[i] = land = NearestLandable(p);
                if (land >= 0)
                {
                    CellField.Cell c = cells[land];
                    float3 toCell = c.position - p;
                    want = normalizesafe(toCell) * mySpeed;
                    if (TryLand(i, s, land, p, ref t, out float3 landed)) { next = landed; nv = 0f; return; }
                }
            }

            float3 avoid = Neighbours(i, p, v, mySpeed);
            want = AroundCells(p, s, want, land);

            float3 startle = Startle(i, p, mySpeed, 0f, out float fright);
            float3 target = want + avoid + startle;
            float tl = length(target), cap = mySpeed * (1.5f + 1.5f * fright);
            if (tl > cap) target *= cap / tl;
            nv = v + (target - v) * saturate((TurnRate + 6f * fright) * dt); // relative to the blood; startled = quick
            next = p + (nv + (hasFlow ? flow.Sample(p) : 0f)) * dt; // carried by it
        }

        // The nearest landable cell within SeekRange, from the 27 obstacle buckets round it (each 32 m; a cell is in every
        // bucket its padded sphere touches, so one bucket alone only saw cells within ~8 m).
        int NearestLandable(float3 p)
        {
            int best = -1;
            float bestD = SeekRange;
            int3 c = (int3)floor(p / ObstacleCell);
            for (int z = -1; z <= 1; z++)
            for (int y = -1; y <= 1; y++)
            for (int x = -1; x <= 1; x++)
            {
                int ob = Hash(c + int3(x, y, z)) & ObstacleMask;
                for (int e = obsHead[ob]; e >= 0; e = obsNext[e])
                {
                    int slot = sphereSlot[obsSphere[e]];
                    CellField.Cell cell = cells[slot];
                    if (cell.alive == 0 || cell.grid < 0) continue;
                    float d = distance(p, cell.position) - cell.radius;
                    if (d < bestD) { bestD = d; best = slot; }
                }
            }
            return best;
        }

        // Close enough to the cell's walk field: held on it from now on.
        bool TryLand(int i, uint s, int slot, float3 p, ref float t, out float3 landed)
        {
            landed = p;
            CellField.Cell c = cells[slot];
            float3 lp = CellField.ToLocal(c, p);
            if (!CellField.Sample(grids[c.grid], nodes, lp, out float value, out float3 g)) return false;
            if (value * c.meshScale > LandReach + Clearance) return false;
            float3 n = normalizesafe(g);
            local[i] = lp - n * (value - Clearance / c.meshScale);
            landed = CellField.ToWorld(c, local[i]);
            cellSlot[i] = slot;
            cellGen[i] = c.generation;
            state[i] = Walk;
            t = RestTime * (0.5f + U(s, 20 + (uint)(time * 7f)));
            return true;
        }

        // ---------------- walking ----------------

        // False when the cell is gone (or its field): the agent flies on from where it was.
        // Cells: slide round on a personal side when heading in; pushed out when inside the padding (not 'land', the one
        // being landed on).
        float3 AroundCells(float3 p, uint s, float3 want, int land)
        {
            int ob = Hash((int3)floor(p / ObstacleCell)) & ObstacleMask;
            float side = U(s, 6) < 0.5f ? -1f : 1f;
            for (int e = obsHead[ob]; e >= 0; e = obsNext[e])
            {
                if (sphereSlot[obsSphere[e]] == land) continue;
                float4 sp = spheres[obsSphere[e]];
                float3 q = p - sp.xyz;
                float dq = length(q), r = sp.w + ObstaclePadding;
                if (dq > r + 6f || dq < 1e-4f) continue;
                float3 n = q / dq;
                float into = dot(want, -n);
                if (into > 0f)
                {
                    float3 slide = want + n * into;
                    if (lengthsq(slide) < 1e-4f) slide = cross(n, float3(0f, side, 0f));
                    want = lerp(want, normalize(slide) * length(want), saturate((r + 6f - dq) / 6f));
                }
                if (dq < r) want += n * (r - dq) / dt * 0.25f;
            }
            return want;
        }

        // A schooling agent (Behaviour.School: antibody schools, exosome shoals; the user: "a fish flock type of
        // motion"): boids over the same <= 8 neighbours as Neighbours: kept 'spacing' apart (any kind), heading matched
        // and drawn to the middle (its own kind), cruising a slow current shared by position and time (a whole school
        // meanders as one), round cells, parting round the player (Startle, at least 'shy' however slowly it moves:
        // "split around you if they go through you"). Never lands.
        void SchoolStep(int i, uint s, float3 p, float3 v, out float3 next, out float3 nv)
        {
            state[i] = Fly;
            float urgency = 0f;
            float4 kp = kindParams[kind[i]];
            float cruise = kp.x * (0.9f + 0.2f * U(s, 1)), spacing = max(kp.y, 0.1f);
            float3 sep = 0f, heading = 0f, middle = 0f;
            int mates = 0, seen = 0;
            float reach = spacing * SchoolReach;
            int3 c = (int3)floor(p / CellSize);
            for (int z = -1; z <= 1 && seen < MaxNeighbours; z++)
            for (int y = -1; y <= 1 && seen < MaxNeighbours; y++)
            for (int x = -1; x <= 1 && seen < MaxNeighbours; x++)
            {
                int b = Hash(c + int3(x, y, z)) & mask;
                for (int k = start[b], e = k + count[b]; k < e && seen < MaxNeighbours; k++)
                {
                    int j = sorted[k];
                    if (j == i) continue;
                    float3 dp = pos[j] - p;
                    float d2 = lengthsq(dp);
                    if (d2 > reach * reach) continue;
                    seen++;
                    float d = sqrt(d2);
                    if (d < spacing && d > 1e-4f) { float q = 1f - d / spacing; sep -= dp / d * (q * q); } // soft
                    if (kind[j] != kind[i]) continue;
                    heading += vel[j];
                    middle += dp;
                    mates++;
                }
            }
            bool hunter = (huntKinds >> kind[i] & 1) != 0;
            float3 part = hunter ? 0f : Part(p, v, kp.w, kp.z, out urgency);
            float3 f = 0.2f + float3(U(s, 7), U(s, 8), U(s, 9)) * 0.3f, ph = float3(U(s, 10), U(s, 11), U(s, 12)) * 6.2832f;
            float3 sway = sin(time * f + ph) * (cruise * SchoolWobble); // its own slow sway
            float3 want;
            int g = group[i];
            if (g > 0 && g < anchorVel.Length && anchorVel[g].w > 0.5f)
            {
                // In a wandering anchor (Swarm.Anchors.cs): its velocity through the blood here + back toward its own slot
                // in the formation (seeded, in the anchor's heading frame, longer along the motion: a school).
                float4 ap = anchorPose[g], av = anchorVel[g];
                float3 fwd = normalizesafe(av.xyz, float3(0f, 0f, 1f)), side = normalizesafe(cross(float3(0f, 1f, 0f), fwd), float3(1f, 0f, 0f)), up = cross(fwd, side);
                float3 o = (float3(U(s, 40), U(s, 41), U(s, 42)) * 2f - 1f) * float3(1f, 0.7f, 1.5f);
                float3 slot = ap.xyz + (side * o.x + up * o.y + fwd * o.z) * (ap.w * pow(U(s, 43), 1f / 3f));
                float3 here = av.xyz - (hasFlow ? flow.Sample(p) : 0f);
                float3 back = (slot - p) * SlotGain;
                float bl = length(back);
                if (bl > cruise * 1.2f) back *= cruise * 1.2f / bl;
                want = here + back * (1f - urgency) + sway;
                if (mates > 0) want = lerp(want, heading / mates, SchoolAlign * 0.4f); // still a school: matched heading
            }
            else
            {
                want = Current(p) * cruise + sway;
                if (mates > 0)
                {
                    want = lerp(want, heading / mates, SchoolAlign);                  // matched heading
                    want += middle / mates * (SchoolCohesion * (1f - urgency));       // drawn together (not while parting)
                }
            }
            want += sep * cruise * SchoolSeparation;
            float wl = length(want), cap = cruise * 1.4f;
            if (wl > cap) want *= cap / wl;
            want += part * (cruise * PartPush);
            float hunting = 0f;
            if (hunter)
            {
                want = Hunt(i, p, cruise, want, out hunting);
                want += sep * cruise * SchoolSeparation * hunting; // still spaced while chasing (else they piled into one point)
            }
            want = AroundCells(p, s, want, -1);
            float3 startle = Startle(i, p, cruise, kp.z, hunter, out float fright) * 0.5f; // parting does most of it
            float3 target = want + startle;
            float tl = length(target);
            cap = cruise * (1.4f + 0.6f * fright + (HuntSpeed - 1f) * hunting); // no darting off: a school flows round
            if (tl > cap) target *= cap / tl;
            nv = v + (target - v) * saturate((SchoolTurn + 1.5f * urgency + 3f * fright) * dt); // relative to the blood
            next = p + (nv + (hasFlow ? flow.Sample(p) : 0f)) * dt;            // carried by it
        }

        // Parting (the user: "huge fast moving clusters that actually parted to move around you"): its course relative
        // to the player over the next PartHorizon s; if that passes within 'radius', it steers sideways, out to the side
        // its miss already leans (so a school splits down the middle and closes up behind), harder the sooner and
        // closer. 'urgency' 0..1 (x shy).
        float3 Part(float3 p, float3 v, float radius, float shy, out float urgency)
        {
            urgency = 0f;
            if (radius <= 0f || shy <= 0f) return 0f;
            float3 best = 0f;
            for (int k = 0; k < playerCount; k++)
            {
                float3 side = PartFrom(p, v, players[k].xyz, playerVels[k].xyz, radius, shy, out float u);
                if (u > urgency) { urgency = u; best = side; }
            }
            return best;
        }

        // Parting from one player (the most urgent one wins).
        float3 PartFrom(float3 p, float3 v, float3 player, float3 playerVel, float radius, float shy, out float urgency)
        {
            urgency = 0f;
            float3 rel = p - player, rv = v - playerVel;
            float a = lengthsq(rv);
            float tc = a > 1e-4f ? clamp(-dot(rel, rv) / a, 0f, PartHorizon) : 0f;
            float3 miss = rel + rv * tc;
            float md = length(miss);
            if (md >= radius) return 0f;
            float3 course = a > 1e-4f ? rv * rsqrt(a) : float3(0f, 0f, 1f);
            float3 side = md > 1e-3f ? miss / md : normalizesafe(cross(course, float3(0f, 1f, 0f)), float3(1f, 0f, 0f));
            side = normalizesafe(side - course * dot(side, course), side); // sideways, not braking
            float u = (1f - md / radius) * (1f - 0.6f * tc / PartHorizon);
            urgency = u * u * (3f - 2f * u) * shy; // eased in: no jerk as the course first grazes the radius
            return side * urgency;
        }

        // A hunting school's member (antibodies): the player in sight -> after it (aimed ahead along its motion; within
        // RecruitRange it asks to become a real antibody: EventRecruit). Blended over its want (alignment spreads the turn
        // through the school, so it veers as one). Distant calls: the anchor's (AnchorHunt). 'hunting' 0..1.
        float3 Hunt(int i, float3 p, float cruise, float3 want, out float hunting)
        {
            hunting = 0f;
            int near = -1;
            float nearest = float.MaxValue;
            for (int k = 0; k < playerCount; k++)
            {
                float dk = distancesq(p, players[k].xyz);
                if (dk < nearest) { nearest = dk; near = k; }
            }
            if (near >= 0)
            {
                float3 player = players[near].xyz, playerVel = playerVels[near].xyz;
                float d = distance(p, player);
                if (d < HuntSight)
                {
                    float3 aim = player + playerVel * min(d / max(cruise * HuntSpeed, 0.1f), HuntLead);
                    if (d < RecruitRange) events.Enqueue(new Event { agent = i, type = EventRecruit, point = p });
                    hunting = smoothstep(HuntSight, HuntSight * 0.6f, d);
                    return lerp(want, normalizesafe(aim - p) * cruise * HuntSpeed, hunting);
                }
            }
            return want; // calls in the distance: the anchor answers them (Swarm.Anchors.cs: AnchorHunt)
        }

        // The slow current schools cruise: a smooth unit field of position (~CurrentScale) and time, the same for
        // neighbours, so a school bends along lazy curves together.
        float3 Current(float3 p)
        {
            float3 q = p * CurrentScale + float3(0.013f, 0.011f, 0.017f) * time;
            float3 d = float3(sin(q.y) + sin(q.z * 0.7f + 1.3f), sin(q.z) + sin(q.x * 0.8f + 2.1f), sin(q.x) + sin(q.y * 0.6f + 0.4f));
            return normalizesafe(d, float3(0f, 0f, 1f));
        }

        // How the world stirs this agent (World/Stir): away from the player (out of its path, more ahead of it, harder
        // the faster it swims, at least 'minScare' however slow) and from pulse fronts that have reached it. 'fright'
        // 0..1 (followers a third).
        float3 Startle(int i, float3 p, float mySpeed, float minScare, out float fright) => Startle(i, p, mySpeed, minScare, false, out fright);

        // 'fearless': not of the player (hunters), only pulses.
        float3 Startle(int i, float3 p, float mySpeed, float minScare, bool fearless, out float fright)
        {
            fright = 0f;
            float3 push = 0f;
            for (int pl = 0; pl < playerCount && !fearless; pl++)
            {
                float3 playerVel = playerVels[pl].xyz;
                float speed = length(playerVel), range = StartleRange + speed * 0.25f;
                float3 d = p - players[pl].xyz;
                float dist = length(d);
                if (dist < range && dist > 1e-3f)
                {
                    float3 dir = speed > 0.5f ? playerVel / speed : 0f;
                    float3 away = normalizesafe(d - dir * dot(d, dir) * 0.6f, d / dist);
                    float k = 1f - dist / range;
                    float f = k * k * max(minScare, saturate(0.3f + speed / 25f));
                    push += away * f;
                    fright = max(fright, f);
                }
            }
            for (int k = 0; k < Stir.PulseCount; k++)
            {
                float4 at = stir[k], info = stir[Stir.PulseCount + k];
                float age = now - at.w, reach = info.x * StartlePulseReach;
                if (info.y <= 0f || age < 0f || age > 1.5f) continue;
                float3 d = p - at.xyz;
                float r = length(d);
                if (r > reach || r < 1e-3f || info.z * age < r) continue; // out of reach, or the front isn't there yet
                float f = (1f - r / reach) * saturate(1.5f - age);
                push += d / r * f;
                fright = max(fright, f);
            }
            float scale = goals[group[i]].w > 0f ? FollowerStartle : 1f; // any pinned group (yours, a squad, another player's)
            fright = saturate(fright * scale);
            return push * (mySpeed * StartlePush * scale);
        }

        bool WalkStep(int i, uint s, float3 p, float3 v, ref float t, out float3 next, out float3 nv, out float3 up)
        {
            next = p; nv = v; up = float3(0f, 1f, 0f);
            int slot = cellSlot[i];
            if (slot < 0 || slot >= cells.Length) return false;
            CellField.Cell c = cells[slot];
            if (c.alive == 0 || c.generation != cellGen[i] || c.grid < 0) { t = FlyTime * 0.5f; return false; }
            CellField.Grid grid = grids[c.grid];

            // Where the held point is now (the cell moved), and the surface there.
            float3 lp = local[i];
            float3 here = CellField.ToWorld(c, lp);
            if (!CellField.Sample(grid, nodes, lp, out _, out float3 g0)) return false;
            float3 n = CellField.NormalToWorld(c, g0);

            // Wander the tangent plane: personal slow waves, steered round neighbours.
            float mySpeed = WalkSpeed * (0.7f + 0.6f * U(s, 13));
            float3 f = 0.2f + float3(U(s, 14), U(s, 15), U(s, 16)) * 0.3f, ph = float3(U(s, 17), U(s, 18), U(s, 19)) * 6.2832f;
            float3 want = sin(time * f + ph) * mySpeed + Neighbours(i, here, v, mySpeed) * 0.5f;
            want -= n * dot(want, n);
            nv = v - n * dot(v, n);
            nv += (want - nv) * saturate(TurnRate * dt);

            // Wild and ready, at the end of a rest: ask to go in (the main thread checks the cell and the population; if
            // it's refused, or for now, it takes off as usual).
            if (t <= 0f && (wildKinds >> kind[i] & 1) != 0 && time >= readyAt[i])
                events.Enqueue(new Event { agent = i, slot = slot, point = here - n * Clearance, normal = n });
            float4 goal = goals[group[i]];
            if (goal.w > 0f && distance(here, goal.xyz) > FollowLeave) t = 0f; // its goal moved off: follow it
            float3 startle = Startle(i, here, mySpeed, 0f, out float fright);
            if (fright > StartleTakeoff) { t = 0f; nv += startle - n * dot(startle, n); } // scattered: off, away from the scare
            if (t <= 0f) // rested: off again, away from the surface, with the cell's own motion
            {
                state[i] = Fly;
                t = FlyTime * (0.5f + U(s, 21 + (uint)(time * 5f)));
                nv = n * TakeoffSpeed + nv;
                next = here + (nv + c.velocity) * dt;
                return true;
            }

            // Step, then back onto the field at the clearance.
            float3 lq = CellField.ToLocal(c, here + nv * dt);
            if (!CellField.Sample(grid, nodes, lq, out float value, out float3 g)) return false;
            float3 nm = normalizesafe(g);
            lq -= nm * (value - Clearance / c.meshScale);
            local[i] = lq;
            next = CellField.ToWorld(c, lq);
            up = CellField.NormalToWorld(c, nm);
            return true;
        }

        // ---------------- neighbours ----------------

        // Time to collision (see it coming, sidestep), plus a hard push when overlapping.
        float3 Neighbours(int i, float3 p, float3 v, float mySpeed)
        {
            float3 avoid = 0f;
            float minD = AgentRadius * 2f;
            int3 c = (int3)floor(p / CellSize);
            int seen = 0;
            for (int z = -1; z <= 1 && seen < MaxNeighbours; z++)
            for (int y = -1; y <= 1 && seen < MaxNeighbours; y++)
            for (int x = -1; x <= 1 && seen < MaxNeighbours; x++)
            {
                int b = Hash(c + int3(x, y, z)) & mask;
                for (int k = start[b], e = k + count[b]; k < e && seen < MaxNeighbours; k++)
                {
                    int j = sorted[k];
                    if (j == i) continue;
                    float3 dp = pos[j] - p;
                    float d2 = lengthsq(dp);
                    if (d2 > 9f * minD * minD) continue; // another cell's agent hashed here, or far
                    seen++;
                    float dist = sqrt(d2);
                    if (dist < minD && dist > 1e-4f) avoid -= dp / dist * (minD - dist) / dt * 0.5f;
                    float3 dv = vel[j] - v;
                    float a = lengthsq(dv), bb = dot(dp, dv);
                    if (a < 1e-4f || bb >= 0f) continue; // not closing
                    float tc = -bb / a;
                    if (tc > AvoidHorizon) continue;
                    float3 miss = dp + dv * tc;
                    float md = length(miss);
                    if (md >= minD * 1.5f) continue;
                    float3 away = md > 1e-4f ? -miss / md : normalize(cross(dp, float3(0f, 1f, 0f)) + 1e-3f);
                    avoid += away * (1f - tc / AvoidHorizon) * mySpeed;
                }
            }
            return avoid;
        }
    }

    int _tick;

    JobHandle Schedule(float dt, JobHandle poses)
    {
        JobHandle h = new KeyJob { pos = _pos, key = _key, mask = _mask }.Schedule(_n, 512);
        h = new SortJob { key = _key, start = _start, count = _count, sorted = _sorted, n = _n }.Schedule(h);
        Vessel vessel = Vessel.Active;
        Vessel.FlowField flow = default;
        bool hasFlow = vessel && vessel.FlowData(ref _flowTable, ref _currentsTable, out flow);
        if (!hasFlow) flow.radius = _noRadius;
        if (!flow.currents.IsCreated) { flow.currents = _stir.Reinterpret<float4>(); flow.streams = flow.vortices = flow.breaches = 0; } // every container assigned
        Stir.Refresh();
        Stir.Copy(_stir);
        EnsureKinds();
        for (int k = 0; k < _kinds.Length && k < MaxKinds; k++) _kindParams[k] = _kinds[k].school; // the last job is done with it
        bool hasPlayer = Stir.Player(out Vector3 playerPos, out Vector3 playerVel);
        int playerCount = Stir.Players(_players, _playerVels);
        JobHandle steer = new SteerJob
        {
            stir = _stir.Reinterpret<float4>(), player = playerPos, playerVel = playerVel, hasPlayer = hasPlayer, now = Time.time,
            players = _players.Reinterpret<float4>(), playerVels = _playerVels.Reinterpret<float4>(), playerCount = playerCount,
            kindParams = _kindParams, schoolKinds = _schoolKinds, huntKinds = _huntKinds, anchorPose = _anchorPose, anchorVel = _anchorVel,
            camera = SimulationTicker.CameraPosition, tick = _tick++,
            pos = _pos, vel = _vel, seed = _seed, group = _group, kind = _kind, alive = _alive, readyAt = _readyAt, goals = _goals, groupCount = _groupCount,
            wildKinds = _wildKinds, followKinds = _followKinds, events = _events.AsParallelWriter(), instances = _instances,
            sorted = _sorted, start = _start, count = _count, mask = _mask, spheres = _spheres.AsArray(), sphereSlot = _sphereSlot.AsArray(),
            obsHead = _obsHead, obsNext = _obsNext.AsArray(), obsSphere = _obsSphere.AsArray(), dt = dt, time = _time,
            posOut = _pos2, velOut = _vel2, state = _state, cellSlot = _cellSlot, cellGen = _cellGen, local = _local, timer = _timer,
            cells = _cells.cells.AsArray(), grids = _cells.grids.AsArray(), nodes = _cells.nodes.AsArray(), flow = flow, hasFlow = hasFlow,
        }.Schedule(_n, 256, JobHandle.CombineDependencies(h, poses));
        _legCamera = SimulationTicker.CameraPosition;
        JobHandle near = new NearJob { instances = _instances, kinds = _legKinds, centre = _legCamera, range2 = LegDistance * LegDistance * LegKeep * LegKeep, found = _legCandidates, n = _n, keep = 1024 }
            .Schedule(steer);
        JobHandle groups = new GroupJob { pos = _pos2, group = _group, alive = _alive, min = _groupMin, max = _groupMax, count = _groupCount, n = _n }
            .Schedule(steer);
        return JobHandle.CombineDependencies(near, groups);
    }

    // Per group (but none): members and their bounds, for command mode's squads.
    [BurstCompile]
    struct GroupJob : IJob
    {
        [ReadOnly] public NativeArray<float3> pos;
        [ReadOnly] public NativeArray<ushort> group;
        [ReadOnly] public NativeArray<byte> alive;
        public NativeArray<float3> min, max;
        public NativeArray<int> count;
        public int n;
        public void Execute()
        {
            for (int g = 0; g < count.Length; g++) { count[g] = 0; min[g] = float3(float.MaxValue); max[g] = float3(float.MinValue); }
            for (int i = 0; i < n; i++)
            {
                int g = group[i];
                if (g == NoGroup || alive[i] == 0) continue;
                count[g]++;
                min[g] = math.min(min[g], pos[i]);
                max[g] = math.max(max[g], pos[i]);
            }
        }
    }

    // Agents of legged kinds within LegDistance of the camera (one pass; the main thread picks the nearest).
    [BurstCompile]
    struct NearJob : IJob
    {
        [ReadOnly] public NativeArray<Instance> instances;
        public int kinds;
        public float3 centre;
        public float range2;
        public NativeList<long> found;
        public int n, keep;
        public void Execute()
        {
            found.Clear();
            for (int i = 0; i < n; i++)
            {
                Instance r = instances[i];
                float d2 = distancesq(r.cur, centre);
                if ((r.seedKind & DeadBit) == 0 && (kinds >> (int)(r.seedKind & 3u) & 1) != 0 && d2 < range2)
                    found.Add((long)asuint(d2) << 32 | (uint)i); // a positive float's bits sort like the float
            }
            // Nearest first, a pool's worth (on the worker: 20k followers in range sorted on the main thread was ~2 ms).
            found.Sort();
            if (found.Length > keep) found.ResizeUninitialized(keep);
        }
    }
}
