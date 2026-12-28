using UnityEngine;

/// <summary>
/// Antibodies in schools (the user: "antibody swarms that flow around in a fish flock type of motion", beside the single
/// ones drifting about, which stay ImmuneSystem's GameObjects: chase, stick, hold). A <see cref="SchoolKind"/> whose look
/// is the real antibody: <see cref="AntibodyMesh"/> (near beaded, far coarse) in <c>Custom/Antibody</c> with
/// FAR_POSE_SWARM, so it wiggles like the single ones; laid flat, arms first, the stem trailing like a tail.
/// </summary>
public class AntibodySchool : SchoolKind
{
    public override AgentLook BuildLook()
    {
        Shader shader = Shader.Find("Custom/Antibody");
        if (!shader) return null;
        Mesh near = AntibodyMesh.Build(1f), far = AntibodyMesh.Build(0.35f);
        Matrix4x4 lay = Matrix4x4.Rotate(Quaternion.Euler(90f, 0f, 0f)); // +Y (the arms) along the motion, the Y flat
        AgentLook.Part Part(Mesh mesh) => new AgentLook.Part
        {
            mesh = mesh, submesh = 0, material = Material(shader), local = lay, normal = lay.inverse.transpose,
        };
        return new AgentLook
        {
            near = new[] { Part(near) }, far = Part(far), ownsMeshes = true,
            radius = near.bounds.center.magnitude + near.bounds.extents.magnitude,
        };
    }

    static Material Material(Shader shader)
    {
        var m = new Material(shader) { name = "Agent Antibody", hideFlags = HideFlags.DontSave, enableInstancing = true };
        m.EnableKeyword("FAR_POSE_SWARM");
        return m;
    }
}
