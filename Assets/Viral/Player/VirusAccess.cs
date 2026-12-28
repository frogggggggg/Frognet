using UnityEngine;

/// <summary>
/// Legacy focus-mode frame (replaced by InjectionDrill); inert. Kept only because Viral.unity still holds the component
/// and VirusMovement's focus events call OpenUI / CloseUI. Delete the "VirusAccess" object and those two calls in the
/// editor, then this file.
/// </summary>
public class VirusAccess : MonoBehaviour
{
    [Tooltip("The old frame: switched off on leaving focus, as before.")] public GameObject parentObject;

    public void OpenUI() { }
    public void CloseUI() { if (parentObject) parentObject.SetActive(false); }
}
