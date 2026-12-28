using System;
using UnityEditor;
using UnityEngine;

/// <summary>Default inspector (it draws [SerializeReference] steps) + an Add Step menu per mode, which it lacks.
/// Every CameraBehaviour subclass shows up in the menu by itself.</summary>
[CustomEditor(typeof(UniversalCamera))]
public class UniversalCameraEditor : Editor
{
    public override void OnInspectorGUI()
    {
        DrawDefaultInspector();
        var rig = (UniversalCamera)target;
        EditorGUILayout.Space();
        for (int i = 0; i < rig.modes.Count; i++)
        {
            UniversalCamera.CameraMode mode = rig.modes[i];
            if (!GUILayout.Button("Add Step to " + mode.name)) continue;
            var menu = new GenericMenu();
            foreach (Type type in TypeCache.GetTypesDerivedFrom<UniversalCamera.CameraBehaviour>())
            {
                if (type.IsAbstract) continue;
                menu.AddItem(new GUIContent(ObjectNames.NicifyVariableName(type.Name)), false, () =>
                {
                    Undo.RecordObject(rig, "Add Camera Step");
                    mode.behaviours.Add((UniversalCamera.CameraBehaviour)Activator.CreateInstance(type));
                    EditorUtility.SetDirty(rig);
                });
            }
            menu.ShowAsContext();
        }
    }
}
