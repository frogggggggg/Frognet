using UnityEngine;

/// <summary>
/// The menu scene's backdrop (the user: "the blue grid hacker information space"): focus mode's terminal view held over
/// the whole screen (its FocusSweep, triggered on), with some of the game's things moving through it, outlined as focus
/// mode shows the world: red cells drifting and tumbling past (copies of the cell's mesh, wrapped round when they leave
/// the space) and real swarm schools (an exosome shoal, antibody schools) flocking round pins that loop slowly. Set up by
/// Editor/MenuSceneSetup. Cost: a handful of transforms a frame + the swarm's usual cost for a few hundred agents.
/// </summary>
public sealed class MenuBackdrop : MonoBehaviour
{
    [Tooltip("The terminal view, held on (focus mode's screen effect).")] public FocusSweep sweep;
    [Tooltip("Cells drifting through the space.")] public Transform[] cells;
    [Tooltip("The space the cells wrap round in (centre and half size).")] public Bounds space = new Bounds(new Vector3(0f, 0f, 30f), new Vector3(40f, 18f, 25f));

    static readonly (string kind, int count, float radius, float period)[] Schools =
    {
        ("Exosome", 220, 9f, 70f), ("Antibody", 60, 7f, 55f), ("Antibody", 45, 11f, 90f),
    };

    Transform[] _pins;
    Vector3[] _drift, _spin;
    float _t;

    void Start()
    {
        if (sweep) sweep.Trigger(true);
        _drift = new Vector3[cells != null ? cells.Length : 0];
        _spin = new Vector3[_drift.Length];
        var rng = new System.Random(4021);
        float R() => (float)rng.NextDouble();
        for (int i = 0; i < _drift.Length; i++)
        {
            _drift[i] = new Vector3(0.6f + R() * 1.2f, (R() - 0.5f) * 0.3f, (R() - 0.5f) * 0.4f); // all one way, like the blood
            _spin[i] = new Vector3(R() - 0.5f, R() - 0.5f, R() - 0.5f) * 25f;
        }
        Swarm.Make();
        _pins = new Transform[Schools.Length];
        for (int i = 0; i < Schools.Length; i++)
        {
            _pins[i] = new GameObject("Backdrop school " + i).transform;
            _pins[i].SetParent(transform, false);
            _pins[i].position = Loop(i, 0f);
            Swarm.Flock(Swarm.KindOf(Schools[i].kind), Schools[i].count, _pins[i]);
        }
    }

    void Update()
    {
        float dt = Time.deltaTime;
        _t += dt;
        for (int i = 0; i < _drift.Length; i++)
        {
            Transform c = cells[i];
            if (!c) continue;
            Vector3 p = c.position + _drift[i] * dt;
            if (p.x > space.max.x) p.x = space.min.x; // out one side, back in the other
            c.SetPositionAndRotation(p, Quaternion.Euler(_spin[i] * dt) * c.rotation);
        }
        if (_pins != null) for (int i = 0; i < _pins.Length; i++) if (_pins[i]) _pins[i].position = Loop(i, _t);
    }

    // A slow figure-of-eight through the space for school i.
    Vector3 Loop(int i, float t)
    {
        float a = Mathf.PI * 2f * t / Schools[i].period + i * 2.1f, r = Schools[i].radius;
        Vector3 c = space.center + new Vector3((i - 1) * 6f, (i - 1) * 2f, i * 4f);
        return c + new Vector3(Mathf.Sin(a) * r * 1.6f, Mathf.Sin(a * 2f) * r * 0.4f, Mathf.Cos(a) * r);
    }
}
