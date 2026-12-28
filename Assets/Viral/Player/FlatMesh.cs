using System.Collections.Generic;
using UnityEngine;

/// <summary>Flat 2D shapes in vertex colours gathered into shared lists, then written into a Mesh (head view, inventory,
/// nucleus view: Hidden/GenomeStrand into render textures). Clear, add shapes, Apply. Main thread only.</summary>
public static class FlatMesh
{
    public static readonly List<Vector3> Verts = new List<Vector3>();
    public static readonly List<Color> Colors = new List<Color>();
    public static readonly List<int> Tris = new List<int>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)] // also resets at play start
    public static void Clear() { Verts.Clear(); Colors.Clear(); Tris.Clear(); }

    /// <summary>A straight bar from a to b, 'width' across, coloured from one end to the other.</summary>
    public static void Quad(Vector2 a, Vector2 b, float width, Color ca, Color cb) => Bar(a, b, width * 0.5f, width * 0.5f, ca, cb);

    /// <summary>A four-sided piece from a (halfA either side) to b (halfB).</summary>
    public static void Taper(Vector2 a, Vector2 b, float halfA, float halfB, Color color) => Bar(a, b, halfA, halfB, color, color);

    static void Bar(Vector2 a, Vector2 b, float halfA, float halfB, Color ca, Color cb)
    {
        Vector2 d = b - a, n = d.sqrMagnitude > 1e-10f ? new Vector2(-d.y, d.x).normalized : Vector2.right;
        Pair(a, n * halfA, ca);
        Pair(b, n * halfB, cb);
        Segment(Verts.Count - 4);
    }

    // Two vertices either side of 'at'.
    static void Pair(Vector2 at, Vector2 off, Color c)
    {
        Verts.Add(at + off); Verts.Add(at - off);
        Colors.Add(c); Colors.Add(c);
    }

    // Two triangles joining the vertex pair at 'a' (a, a + 1) to the next (a + 2, a + 3).
    static void Segment(int a)
    {
        Tris.Add(a); Tris.Add(a + 1); Tris.Add(a + 2);
        Tris.Add(a + 1); Tris.Add(a + 3); Tris.Add(a + 2);
    }

    static Vector2 Dir(int i, int sides) { float a = i * Mathf.PI * 2f / sides; return new Vector2(Mathf.Cos(a), Mathf.Sin(a)); }

    public static void Disc(Vector2 centre, float radius, Color color, int sides = 16)
    {
        int start = Verts.Count;
        Verts.Add(centre);
        Colors.Add(color);
        for (int i = 0; i < sides; i++)
        {
            Verts.Add(centre + Dir(i, sides) * radius);
            Colors.Add(color);
            Tris.Add(start); Tris.Add(start + 1 + i); Tris.Add(start + 1 + (i + 1) % sides);
        }
    }

    /// <summary>A circle's outline, 'width' thick, centred on 'radius'.</summary>
    public static void Ring(Vector2 centre, float radius, float width, Color color, int sides = 64)
    {
        int start = Verts.Count;
        for (int i = 0; i <= sides; i++) Pair(centre + Dir(i, sides) * radius, Dir(i, sides) * (width * 0.5f), color);
        for (int i = 0; i < sides; i++) Segment(start + i * 2);
    }

    /// <summary>A flat ribbon through the first 'count' points, 'halfWidths' either side of each.</summary>
    public static void Ribbon(Vector2[] points, float[] halfWidths, int count, Color color)
    {
        int start = Verts.Count;
        for (int i = 0; i < count; i++)
        {
            Vector2 t = points[Mathf.Min(i + 1, count - 1)] - points[Mathf.Max(i - 1, 0)];
            Pair(points[i], new Vector2(-t.y, t.x).normalized * halfWidths[i], color);
        }
        for (int i = 0; i < count - 1; i++) Segment(start + i * 2);
    }

    public static void Apply(Mesh mesh)
    {
        mesh.Clear();
        mesh.SetVertices(Verts);
        mesh.SetColors(Colors);
        mesh.SetTriangles(Tris, 0, false);
        mesh.bounds = new Bounds(Vector3.zero, new Vector3(2f, 2f, 1f));
    }
}
