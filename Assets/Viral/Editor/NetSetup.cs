using System;
using System.IO;
using System.Text;
using PurrNet;
using PurrNet.Prediction;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

/// <summary>
/// Builds the multiplayer prediction setup (Net/CLAUDE.md, PurrDiction): request Temp/ClaudeNetSetup.request (edit mode)
/// or the menu Viral/Net/Build Prediction Setup; report in Temp/ClaudeNetSetup.txt. Idempotent:
/// <list type="number">
/// <item>The scene's player -> Prefabs/Virus.prefab (the scene keeps an instance), with a "View" node holding its model
/// (PredictedTransform smooths it between ticks; an identity node in single player).</item>
/// <item>Prefabs/PlayerNet.prefab = a variant + OrganismPrediction, PredictedTransform (graphics = View), NetPlayer;
/// its controls disabled (NetPlayer turns them on for the owner).</item>
/// <item>Net/PredictedPrefabs.asset (PlayerNet), Net/PlayerInterpolation.asset.</item>
/// <item>Net/Network.prefab: tick 50 (the physics step) + "Prediction" (PredictionManager: Unity 3D physics,
/// PredictedPlayerSpawner with 4 spawn points round it; NetSession places it at the player before a session).</item>
/// </list>
/// Saves the scene.
/// </summary>
[InitializeOnLoad]
public static class NetSetup
{
    const string Request = "Temp/ClaudeNetSetup.request", Report = "Temp/ClaudeNetSetup.txt";
    const string BasePath = "Assets/Viral/Prefabs/Virus.prefab", NetPath = "Assets/Viral/Prefabs/PlayerNet.prefab";
    const string PrefabsPath = "Assets/Viral/Net/PredictedPrefabs.asset", InterpPath = "Assets/Viral/Net/PlayerInterpolation.asset";
    const string NetworkPath = "Assets/Viral/Net/Network.prefab";
    static readonly Type[] LocalOnly = { typeof(VirusMovement), typeof(VirusRope), typeof(FocusSweep), typeof(InjectionDrill), typeof(WorldButton) };

    static NetSetup() => EditorApplication.update += Poll;

    static void Poll()
    {
        if (!File.Exists(Request) || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling) return;
        File.Delete(Request);
        Build();
    }

    [MenuItem("Viral/Net/Build Prediction Setup")]
    public static void Build()
    {
        var log = new StringBuilder();
        try { Run(log); log.AppendLine("done"); }
        catch (Exception e) { log.AppendLine("FAILED: " + e); Debug.LogException(e); }
        File.WriteAllText(Report, log.ToString());
        Debug.Log("NetSetup:\n" + log);
    }

    static void Run(StringBuilder log)
    {
        // 1. The scene's player as a prefab, with a View node round its model.
        VirusMovement player = null;
        foreach (VirusMovement v in Object.FindObjectsByType<VirusMovement>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (!v.GetComponent<NetPlayer>()) { player = v; break; }
        if (!player) throw new Exception("no scene player (VirusMovement) in the open scene");
        GameObject virus = player.gameObject;
        if (!PrefabUtility.IsPartOfPrefabInstance(virus))
        {
            PrefabUtility.SaveAsPrefabAssetAndConnect(virus, BasePath, InteractionMode.AutomatedAction);
            log.AppendLine($"scene player '{virus.name}' -> {BasePath}");
        }
        GameObject contents = PrefabUtility.LoadPrefabContents(BasePath);
        try
        {
            if (!contents.transform.Find("View"))
            {
                Transform model = contents.transform.Find("model");
                if (!model) throw new Exception("the player has no 'model' child to put under View");
                var view = new GameObject("View").transform;
                view.SetParent(contents.transform, false);
                view.SetSiblingIndex(model.GetSiblingIndex());
                model.SetParent(view, true);
                PrefabUtility.SaveAsPrefabAsset(contents, BasePath);
                log.AppendLine("View node added (model under it)");
            }
        }
        finally { PrefabUtility.UnloadPrefabContents(contents); }

        // 2. Interpolation settings + the network player variant.
        var interp = AssetDatabase.LoadAssetAtPath<TransformInterpolationSettings>(InterpPath);
        if (!interp)
        {
            interp = ScriptableObject.CreateInstance<TransformInterpolationSettings>();
            AssetDatabase.CreateAsset(interp, InterpPath);
        }
        interp.useInterpolation = true;
        interp.positionInterpolation = new PredictedInterpolation
        {
            correctionRateMinMax = new Vector2(6f, 16f),
            correctionBlendMinMax = new Vector2(0.1f, 3f),
            teleportThresholdMinMax = new Vector2(0.005f, 12f),
        };
        interp.rotationInterpolation = new PredictedInterpolation
        {
            correctionRateMinMax = new Vector2(6f, 16f),
            correctionBlendMinMax = new Vector2(2f, 35f),
            teleportThresholdMinMax = new Vector2(0.25f, 90f),
        };
        EditorUtility.SetDirty(interp);
        var basePrefab = AssetDatabase.LoadAssetAtPath<GameObject>(BasePath);
        var inst = (GameObject)PrefabUtility.InstantiatePrefab(basePrefab);
        try
        {
            if (!inst.GetComponent<OrganismPrediction>()) inst.AddComponent<OrganismPrediction>();
            var pt = inst.GetComponent<PredictedTransform>() ? inst.GetComponent<PredictedTransform>() : inst.AddComponent<PredictedTransform>();
            var so = new SerializedObject(pt);
            so.FindProperty("_graphics").objectReferenceValue = inst.transform.Find("View");
            so.FindProperty("_floatAccuracy").intValue = (int)FloatAccuracy.Purrfect;
            so.FindProperty("_interpolationSettings").objectReferenceValue = interp;
            so.ApplyModifiedPropertiesWithoutUndo();
            if (!inst.GetComponent<NetPlayer>()) inst.AddComponent<NetPlayer>();
            foreach (Type t in LocalOnly)
                foreach (Component c in inst.GetComponentsInChildren(t, true))
                    if (c is Behaviour b) b.enabled = false;
            PrefabUtility.SaveAsPrefabAsset(inst, NetPath);
            log.AppendLine($"{NetPath}: variant + OrganismPrediction, PredictedTransform, NetPlayer; controls off");
        }
        finally { Object.DestroyImmediate(inst); }
        var netPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(NetPath);

        // 3. The predicted prefabs list.
        var prefabs = AssetDatabase.LoadAssetAtPath<PredictedPrefabs>(PrefabsPath);
        if (!prefabs)
        {
            prefabs = ScriptableObject.CreateInstance<PredictedPrefabs>();
            AssetDatabase.CreateAsset(prefabs, PrefabsPath);
        }
        var ps = new SerializedObject(prefabs);
        ps.FindProperty("_autoGenerate").boolValue = false;
        SerializedProperty list = ps.FindProperty("_newPrefabs");
        list.arraySize = 1;
        list.GetArrayElementAtIndex(0).FindPropertyRelative("prefab").objectReferenceValue = netPrefab;
        ps.ApplyModifiedPropertiesWithoutUndo();
        log.AppendLine($"{PrefabsPath}: PlayerNet");

        // 4. The network prefab: tick 50, the prediction manager + player spawner.
        GameObject net = PrefabUtility.LoadPrefabContents(NetworkPath);
        try
        {
            NetworkManager nm = net.GetComponent<NetworkManager>();
            var ns = new SerializedObject(nm);
            SerializedProperty tick = ns.FindProperty("_tickRate");
            if (tick != null) { tick.intValue = 50; ns.ApplyModifiedPropertiesWithoutUndo(); log.AppendLine("tick rate 50"); }
            else log.AppendLine("WARNING: NetworkManager has no _tickRate");

            Transform pred = net.transform.Find("Prediction");
            if (!pred) { pred = new GameObject("Prediction").transform; pred.SetParent(net.transform, false); }
            PredictionManager pm = pred.GetComponent<PredictionManager>() ? pred.GetComponent<PredictionManager>() : pred.gameObject.AddComponent<PredictionManager>();
            var pms = new SerializedObject(pm);
            pms.FindProperty("_physicsProvider").intValue = (int)PredictionPhysicsProvider.UnityPhysics3D;
            pms.FindProperty("_predictedPrefabs").objectReferenceValue = prefabs;
            SerializedProperty view = pms.FindProperty("_updateViewMode");
            if (view != null) view.intValue = (int)UpdateViewMode.LateUpdate;
            SerializedProperty queue = pms.FindProperty("_inputQueueSettings");
            if (queue != null)
            {
                queue.FindPropertyRelative("extrapolateForMissing").boolValue = true;
                queue.FindPropertyRelative("minInputs").intValue = 1;
                queue.FindPropertyRelative("maxInputs").intValue = 2;
            }
            pms.ApplyModifiedPropertiesWithoutUndo();

            PredictedPlayerSpawner spawner = pred.GetComponent<PredictedPlayerSpawner>() ? pred.GetComponent<PredictedPlayerSpawner>() : pred.gameObject.AddComponent<PredictedPlayerSpawner>();
            var ss = new SerializedObject(spawner);
            ss.FindProperty("_playerPrefab").objectReferenceValue = netPrefab;
            ss.FindProperty("_destroyOnDisconnect").boolValue = true;
            SerializedProperty points = ss.FindProperty("spawnPoints");
            points.arraySize = 4;
            for (int i = 0; i < 4; i++)
            {
                string name = "Spawn " + i;
                Transform sp = pred.Find(name);
                if (!sp) { sp = new GameObject(name).transform; sp.SetParent(pred, false); }
                float a = i * Mathf.PI * 0.5f;
                sp.localPosition = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)) * (i == 0 ? 0f : 3f); // the first right there
                points.GetArrayElementAtIndex(i).objectReferenceValue = sp;
            }
            ss.ApplyModifiedPropertiesWithoutUndo();
            PrefabUtility.SaveAsPrefabAsset(net, NetworkPath);
            log.AppendLine($"{NetworkPath}: Prediction (PredictionManager 3D physics, PredictedPlayerSpawner, 4 spawn points)");
        }
        finally { PrefabUtility.UnloadPrefabContents(net); }

        AssetDatabase.SaveAssets();
        var scene = EditorSceneManager.GetActiveScene();
        // 5. The network in the scene, inactive (NetSession wakes it for a session): its identities are scene objects.
        bool placed = false;
        foreach (NetworkManager m in Object.FindObjectsByType<NetworkManager>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (m.gameObject.scene == scene) placed = true;
        if (!placed)
        {
            var go = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(NetworkPath), scene);
            go.SetActive(false);
            log.AppendLine("Network placed in the scene (inactive)");
        }
        EditorSceneManager.MarkSceneDirty(scene);
        EditorSceneManager.SaveScene(scene);
        log.AppendLine($"scene saved: {scene.path}");
    }
}
