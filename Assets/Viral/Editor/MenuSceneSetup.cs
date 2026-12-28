using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

/// <summary>
/// Builds the menu scene (`Assets/Viral/MainMenu.unity`): a camera, a light, the MainMenu and its preview (a copy of the
/// player's model, Prefabs/Virus.prefab's View/model, on a pivot right of the menu), and puts it first in the build's
/// scenes (Viral.unity after). Idempotent: rebuilt from scratch each time. Menu Viral/Build Menu Scene, or
/// Temp/ClaudeMenuScene.request (not in play mode). The open scenes are left alone (built additively, saved, closed).
/// </summary>
[InitializeOnLoad]
static class MenuSceneSetup
{
    const string Request = "Temp/ClaudeMenuScene.request", ScenePath = "Assets/Viral/MainMenu.unity",
                 GamePath = "Assets/Viral/Viral.unity", PlayerPrefab = "Assets/Viral/Prefabs/Virus.prefab",
                 CellPrefab = "Assets/Viral/Prefabs/Cell.prefab", SweepMaterial = "Assets/Viral/Rendering/FocusSweep.mat";
    const int BackdropCells = 10;

    static MenuSceneSetup() => EditorApplication.update += Poll;

    static void Poll()
    {
        if (!File.Exists(Request) || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling) return;
        File.Delete(Request);
        Build();
    }

    [MenuItem("Viral/Build Menu Scene")]
    static void Build()
    {
        Scene was = SceneManager.GetActiveScene();
        Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        SceneManager.SetActiveScene(scene); // its own RenderSettings (ambient), not the open scene's
        try
        {
            // The camera: a dark plum backdrop (no sky), URP's default renderer.
            var camGo = new GameObject("Main Camera") { tag = "MainCamera" };
            SceneManager.MoveGameObjectToScene(camGo, scene);
            var cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.11f, 0.035f, 0.075f);
            cam.fieldOfView = 35f;
            cam.nearClipPlane = 0.05f;
            camGo.AddComponent<UniversalAdditionalCameraData>().renderPostProcessing = true;
            camGo.AddComponent<AudioListener>();

            var lightGo = new GameObject("Directional Light");
            SceneManager.MoveGameObjectToScene(lightGo, scene);
            var light = lightGo.AddComponent<Light>();
            light.type = LightType.Directional;
            light.color = new Color(1f, 0.957f, 0.84f);
            light.intensity = 1f;
            light.shadows = LightShadows.None;
            lightGo.transform.rotation = Quaternion.Euler(40f, -35f, 0f);

            // The preview: the player's model copied (plain objects, not a prefab instance) onto a pivot at its middle.
            var pivot = new GameObject("Preview");
            SceneManager.MoveGameObjectToScene(pivot, scene);
            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PlayerPrefab);
            Transform source = prefab ? prefab.transform.Find("View/model") ?? prefab.transform.Find("model") : null;
            if (source)
            {
                GameObject model = Object.Instantiate(source.gameObject);
                model.name = "model";
                SceneManager.MoveGameObjectToScene(model, scene);
                Bounds b = Bounds(model);
                pivot.transform.position = b.center;
                model.transform.SetParent(pivot.transform, true);
                // Framed: the virus right of the middle (the menu takes the left), its legs too (drawn on the GPU, not
                // in the bounds: they hang ~half the body's height below and spread as wide).
                float size = Mathf.Max(Mathf.Max(b.size.y, b.size.x * 0.8f), 0.1f);
                float distance = size * 0.7f / Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) * 2.1f;
                Vector3 look = b.center + Vector3.left * (size * 0.85f) + Vector3.down * (size * 0.3f);
                camGo.transform.position = look + new Vector3(0f, size * 0.12f, -distance);
                camGo.transform.LookAt(look);
                RenderSettings.ambientMode = AmbientMode.Flat;
                RenderSettings.ambientLight = new Color(0.42f, 0.28f, 0.33f);
            }
            else Debug.LogWarning("MenuSceneSetup: no View/model in " + PlayerPrefab);

            var menuGo = new GameObject("Main Menu");
            SceneManager.MoveGameObjectToScene(menuGo, scene);
            menuGo.AddComponent<MainMenu>().preview = pivot.transform;

            // The backdrop: focus mode's terminal view held on, cells drifting through it behind the virus, schools
            // (made at play: MenuBackdrop) looping in the same space.
            var sweep = camGo.AddComponent<FocusSweep>();
            sweep.point = pivot.transform;
            sweep.targetCamera = cam;
            sweep.screenInvertMaterial = AssetDatabase.LoadAssetAtPath<Material>(SweepMaterial);
            sweep.showBacks = false; // the preview keeps its shading (cell materials don't turn inside out)
            var backdrop = menuGo.AddComponent<MenuBackdrop>();
            backdrop.sweep = sweep;
            Vector3 forward = camGo.transform.forward;
            backdrop.space = new Bounds(camGo.transform.position + forward * 70f, new Vector3(70f, 26f, 30f));
            backdrop.cells = Cells(scene, backdrop.space);

            EditorSceneManager.SaveScene(scene, ScenePath);
        }
        finally
        {
            if (was.IsValid()) SceneManager.SetActiveScene(was);
            EditorSceneManager.CloseScene(scene, true);
        }

        // Menu first, the game after (anything else kept behind).
        var scenes = EditorBuildSettings.scenes.Where(s => s.path != ScenePath && s.path != GamePath).ToList();
        scenes.Insert(0, new EditorBuildSettingsScene(GamePath, true));
        scenes.Insert(0, new EditorBuildSettingsScene(ScenePath, true));
        EditorBuildSettings.scenes = scenes.ToArray();
        AssetDatabase.SaveAssets();
        Debug.Log("MenuSceneSetup: built " + ScenePath + " (first in the build)");
    }

    // Copies of the cell's look (mesh + materials, nothing else) scattered through the space.
    static Transform[] Cells(Scene scene, Bounds space)
    {
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(CellPrefab);
        MeshRenderer source = prefab ? prefab.GetComponentInChildren<MeshRenderer>() : null;
        MeshFilter mesh = source ? source.GetComponent<MeshFilter>() : null;
        if (!mesh) { Debug.LogWarning("MenuSceneSetup: no cell mesh in " + CellPrefab); return new Transform[0]; }
        var root = new GameObject("Backdrop cells");
        SceneManager.MoveGameObjectToScene(root, scene);
        var cells = new Transform[BackdropCells];
        var rng = new System.Random(77);
        float R() => (float)rng.NextDouble();
        for (int i = 0; i < BackdropCells; i++)
        {
            var go = new GameObject("Cell " + i);
            go.transform.SetParent(root.transform, false);
            go.AddComponent<MeshFilter>().sharedMesh = mesh.sharedMesh;
            go.AddComponent<MeshRenderer>().sharedMaterials = source.sharedMaterials;
            go.transform.position = space.center + Vector3.Scale(space.extents, new Vector3(R() * 2f - 1f, R() * 2f - 1f, R() * 2f - 1f));
            go.transform.rotation = Random.rotationUniform;
            go.transform.localScale = source.transform.lossyScale * (0.25f + R() * 0.2f); // the prefab's 10 filled the view: specks of the world
            cells[i] = go.transform;
        }
        return cells;
    }

    static Bounds Bounds(GameObject go)
    {
        Renderer[] rs = go.GetComponentsInChildren<Renderer>();
        if (rs.Length == 0) return new Bounds(go.transform.position, Vector3.one);
        Bounds b = rs[0].bounds;
        foreach (Renderer r in rs) b.Encapsulate(r.bounds);
        return b;
    }
}
