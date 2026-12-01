using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

// For each "Combined Mesh..." name: moves the original objects into a disabled parent, and puts
// a single object using that mesh from the project in their place, at world 0,0,0.
// Place this file inside an "Editor" folder.
public class CombinedMeshGrouper : EditorWindow
{
    const string GroupSuffix = " (Originals)";
    const string ReplacementSuffix = " (Replaced)";

    string meshPrefix = "Combined Mesh";
    bool deleteOriginals = false;
    bool createMissingAssets = false;
    string savePath = "Assets/Meshes";

    [MenuItem("Tools/Combined Mesh Grouper")]
    static void Open()
    {
        GetWindow<CombinedMeshGrouper>("Mesh Grouper").minSize = new Vector2(380, 220);
    }

    void OnGUI()
    {
        GUILayout.Label("Combined Mesh Grouper", EditorStyles.boldLabel);
        meshPrefix = EditorGUILayout.TextField("Mesh Name Prefix", meshPrefix);
        deleteOriginals = EditorGUILayout.Toggle("Delete Originals", deleteOriginals);
        createMissingAssets = EditorGUILayout.Toggle(
            new GUIContent("Create Missing Assets",
                "If a mesh exists only in the scene, save a copy of it into the project."),
            createMissingAssets);
        if (createMissingAssets)
            savePath = EditorGUILayout.TextField("Save Path", savePath);

        EditorGUILayout.Space();

        if (EditorApplication.isPlayingOrWillChangePlaymode)
        {
            EditorGUILayout.HelpBox("Exit Play Mode first.", MessageType.Warning);
            return;
        }
        if (PrefabStageUtility.GetCurrentPrefabStage() != null)
        {
            EditorGUILayout.HelpBox("Close Prefab Mode first. This tool works on scenes.", MessageType.Warning);
            return;
        }

        if (GUILayout.Button("Move Originals And Replace", GUILayout.Height(30)))
        {
            Run();
            GUIUtility.ExitGUI();
        }
    }

    void Run()
    {
        if (string.IsNullOrEmpty(meshPrefix))
        {
            Debug.LogError("Mesh Name Prefix can't be empty.");
            return;
        }
        if (createMissingAssets && savePath != "Assets" && !savePath.StartsWith("Assets/"))
        {
            Debug.LogError("Save Path must be inside the Assets folder.");
            return;
        }

        // One group per mesh name across all loaded scenes. Visible objects come first.
        var groups = FindObjects()
            .GroupBy(mf => mf.sharedMesh.name)
            .Select(g => g.OrderByDescending(IsVisible).ToList())
            .ToList();

        if (groups.Count == 0)
        {
            Debug.Log($"No objects found with a mesh name starting with '{meshPrefix}'.");
            return;
        }

        int total = groups.Sum(g => g.Count);
        if (!EditorUtility.DisplayDialog("Combined Mesh Grouper",
                $"Found {total} object(s) using {groups.Count} mesh name(s). Save your scene first. Continue?",
                "Continue", "Cancel"))
            return;

        Undo.IncrementCurrentGroup();
        Undo.SetCurrentGroupName("Group Combined Meshes");
        int undoGroup = Undo.GetCurrentGroup();

        int done = 0, skipped = 0;
        try
        {
            Dictionary<string, List<Mesh>> projectMeshes = IndexProjectMeshes(
                new HashSet<string>(groups.Select(g => g[0].sharedMesh.name)));

            for (int i = 0; i < groups.Count; i++)
            {
                string meshName = groups[i][0].sharedMesh.name;
                if (EditorUtility.DisplayCancelableProgressBar("Grouping meshes",
                        $"{meshName} ({i + 1}/{groups.Count})", (float)i / groups.Count))
                    break;

                try
                {
                    if (ProcessGroup(groups[i], meshName, projectMeshes)) done++;
                    else skipped++;
                }
                catch (Exception e)
                {
                    Debug.LogError($"Failed on '{meshName}': {e}");
                    skipped++;
                }
            }
        }
        finally
        {
            EditorUtility.ClearProgressBar();
            AssetDatabase.SaveAssets();
            Undo.CollapseUndoOperations(undoGroup);
        }

        Debug.Log($"Grouping finished. Groups replaced: {done}, skipped: {skipped}.");
    }

    List<MeshFilter> FindObjects()
    {
        var result = new List<MeshFilter>();
        for (int i = 0; i < SceneManager.sceneCount; i++)
        {
            Scene scene = SceneManager.GetSceneAt(i);
            if (!scene.isLoaded) continue;

            foreach (GameObject root in scene.GetRootGameObjects())
            {
                // Don't process the output of an earlier run.
                if (root.name.EndsWith(GroupSuffix)) continue;

                foreach (MeshFilter mf in root.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (!mf.name.EndsWith(ReplacementSuffix) &&
                        mf.GetComponent<MeshRenderer>() != null && mf.sharedMesh != null &&
                        mf.sharedMesh.name.StartsWith(meshPrefix, StringComparison.Ordinal))
                        result.Add(mf);
                }
            }
        }
        return result;
    }

    static bool IsVisible(MeshFilter mf)
    {
        return mf.gameObject.activeInHierarchy && mf.GetComponent<MeshRenderer>().enabled;
    }

    // Finds the single replacement made by an earlier run, if there is one.
    static MeshFilter FindReplacement(string meshName)
    {
        for (int i = 0; i < SceneManager.sceneCount; i++)
        {
            Scene scene = SceneManager.GetSceneAt(i);
            if (!scene.isLoaded) continue;

            foreach (GameObject root in scene.GetRootGameObjects())
            {
                foreach (MeshFilter mf in root.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (mf.name == meshName + ReplacementSuffix && mf.sharedMesh != null) return mf;
                }
            }
        }
        return null;
    }

    // Looks through the project once for meshes with the wanted names.
    static Dictionary<string, List<Mesh>> IndexProjectMeshes(HashSet<string> names)
    {
        var index = new Dictionary<string, List<Mesh>>();
        var paths = AssetDatabase.FindAssets("t:Mesh", new[] { "Assets" })
            .Select(AssetDatabase.GUIDToAssetPath)
            .Distinct();

        foreach (string path in paths)
        {
            // Scene files can't be loaded this way.
            if (path.EndsWith(".unity")) continue;

            foreach (Mesh mesh in AssetDatabase.LoadAllAssetsAtPath(path).OfType<Mesh>())
            {
                if (!names.Contains(mesh.name)) continue;
                if (!index.TryGetValue(mesh.name, out var list))
                    index[mesh.name] = list = new List<Mesh>();
                list.Add(mesh);
            }
        }
        return index;
    }

    bool ProcessGroup(List<MeshFilter> members, string meshName,
        Dictionary<string, List<Mesh>> projectMeshes)
    {
        MeshFilter existing = FindReplacement(meshName);
        Mesh mesh = existing != null ? existing.sharedMesh : ResolveMesh(members, meshName, projectMeshes);
        if (mesh == null) return false;

        // Same name doesn't guarantee same geometry.
        if (members.Any(m => m.sharedMesh != mesh &&
                (m.sharedMesh.vertexCount != mesh.vertexCount ||
                 m.sharedMesh.subMeshCount != mesh.subMeshCount)))
        {
            Debug.LogWarning($"Skipped '{meshName}': objects use different meshes that share this name.",
                members[0]);
            return false;
        }

        bool anyVisible = members.Any(IsVisible);
        var memberScenes = members.Select(m => m.gameObject.scene).ToList();
        Scene scene;

        if (existing != null)
        {
            scene = existing.gameObject.scene;
            if (anyVisible)
            {
                Undo.RecordObject(existing.gameObject, "Show Replacement");
                existing.gameObject.SetActive(true);
            }
        }
        else
        {
            scene = members[0].gameObject.scene;
            CreateReplacement(members, meshName, mesh, anyVisible);
        }

        // One disabled parent per scene, so originals never have to change scenes.
        var holders = new Dictionary<Scene, Transform>();

        foreach (MeshFilter member in members)
        {
            if (member == null) continue;
            GameObject obj = member.gameObject;

            // Prefab contents can't be rearranged, so those objects only stop rendering.
            bool locked = PrefabUtility.IsPartOfPrefabInstance(obj) &&
                          (!PrefabUtility.IsOutermostPrefabInstanceRoot(obj) || obj.transform.childCount > 0);
            if (locked)
            {
                var old = obj.GetComponent<MeshRenderer>();
                Undo.RecordObject(old, "Disable Renderer");
                old.enabled = false;
                PrefabUtility.RecordPrefabInstancePropertyModifications(old);
                Debug.LogWarning($"'{obj.name}' is locked in a prefab. Its renderer was disabled instead.", obj);
                continue;
            }

            // Children stay where they were; only the original itself is moved or deleted.
            while (obj.transform.childCount > 0)
            {
                Transform child = obj.transform.GetChild(0);
                Undo.SetTransformParent(child, obj.transform.parent, "Keep Child");
                if (child.parent == null && child.gameObject.scene != obj.scene)
                    SceneManager.MoveGameObjectToScene(child.gameObject, obj.scene);
            }

            if (deleteOriginals)
                Undo.DestroyObjectImmediate(obj);
            else
                Undo.SetTransformParent(obj.transform, GetHolder(meshName, obj.scene, holders), "Move Original");
        }

        foreach (Scene changed in memberScenes.Append(scene).Distinct())
            EditorSceneManager.MarkSceneDirty(changed);
        return true;
    }

    // Creates the replacement where the first original sits in the hierarchy.
    static void CreateReplacement(List<MeshFilter> members, string meshName, Mesh mesh, bool visible)
    {
        Material[] materials = CollectMaterials(members, mesh.subMeshCount);
        var source = members[0].GetComponent<MeshRenderer>();
        Transform place = source.transform.parent;
        int siblingIndex = source.transform.GetSiblingIndex();

        var replacement = new GameObject(meshName + ReplacementSuffix);
        Undo.RegisterCreatedObjectUndo(replacement, "Create Replacement");
        SceneManager.MoveGameObjectToScene(replacement, source.gameObject.scene);

        Transform t = replacement.transform;
        if (place != null)
        {
            t.SetParent(place, false);
            t.position = Vector3.zero;
            t.rotation = Quaternion.identity;
            Vector3 scale = place.lossyScale;
            t.localScale = new Vector3(1f / scale.x, 1f / scale.y, 1f / scale.z);

            // Some parent transforms can't be cancelled out. Use the scene root then.
            for (int i = 0; i < 16; i++)
            {
                if (Mathf.Abs(t.localToWorldMatrix[i] - Matrix4x4.identity[i]) <= 0.001f) continue;

                t.SetParent(null, false);
                t.localPosition = Vector3.zero;
                t.localRotation = Quaternion.identity;
                t.localScale = Vector3.one;
                Debug.LogWarning($"'{replacement.name}' was put at the scene root to keep it at 0,0,0.",
                    replacement);
                break;
            }
        }
        t.SetSiblingIndex(siblingIndex);

        replacement.layer = source.gameObject.layer;
        replacement.tag = source.gameObject.tag;
        GameObjectUtility.SetStaticEditorFlags(replacement,
            GameObjectUtility.GetStaticEditorFlags(source.gameObject) & ~StaticEditorFlags.BatchingStatic);

        replacement.AddComponent<MeshFilter>().sharedMesh = mesh;
        var renderer = replacement.AddComponent<MeshRenderer>();
        renderer.sharedMaterials = materials;
        renderer.shadowCastingMode = source.shadowCastingMode;
        renderer.receiveShadows = source.receiveShadows;

        // If every original was hidden, keep the result hidden too.
        replacement.SetActive(visible);
    }

    // Finds or creates the disabled parent that holds the originals.
    static Transform GetHolder(string meshName, Scene scene, Dictionary<Scene, Transform> holders)
    {
        if (holders.TryGetValue(scene, out Transform holder)) return holder;

        GameObject root = scene.GetRootGameObjects()
            .FirstOrDefault(r => r.name == meshName + GroupSuffix);
        if (root == null)
        {
            root = new GameObject(meshName + GroupSuffix);
            Undo.RegisterCreatedObjectUndo(root, "Create Originals Parent");
            SceneManager.MoveGameObjectToScene(root, scene);
            root.SetActive(false);
        }
        holders[scene] = root.transform;
        return root.transform;
    }

    Mesh ResolveMesh(List<MeshFilter> members, string meshName,
        Dictionary<string, List<Mesh>> projectMeshes)
    {
        // Prefer a project asset that the objects already use.
        var used = members.Select(m => m.sharedMesh).Where(m => AssetDatabase.Contains(m))
            .Where(m => AssetDatabase.GetAssetPath(m).StartsWith("Assets/"))
            .Distinct().ToList();
        if (used.Count == 1) return used[0];

        projectMeshes.TryGetValue(meshName, out var matches);
        if (used.Count > 1 || (matches != null && matches.Count > 1))
        {
            Debug.LogWarning($"Skipped '{meshName}': several project meshes have this name.", members[0]);
            return null;
        }
        if (matches != null) return matches[0];

        if (!createMissingAssets)
        {
            Debug.LogWarning($"Skipped '{meshName}': no mesh with this name found in the project. " +
                             "Turn on Create Missing Assets to save it.", members[0]);
            return null;
        }

        if (members.Select(m => m.sharedMesh).Distinct().Count() > 1)
        {
            Debug.LogWarning($"Skipped '{meshName}': objects use different meshes that share this name.",
                members[0]);
            return null;
        }

        Directory.CreateDirectory(savePath);
        AssetDatabase.Refresh();

        string fileName = string.Join("_", meshName.Split(
            Path.GetInvalidFileNameChars().Concat(new[] { ':', '/', '\\' }).ToArray()));
        string path = AssetDatabase.GenerateUniqueAssetPath($"{savePath}/{fileName}.asset");

        Mesh copy = Instantiate(members[0].sharedMesh);
        AssetDatabase.CreateAsset(copy, path);
        return copy;
    }

    // Builds one material per submesh. Static-batched renderers record which submeshes they use.
    static Material[] CollectMaterials(List<MeshFilter> members, int subMeshCount)
    {
        var result = new Material[subMeshCount];

        foreach (MeshFilter member in members)
        {
            var renderer = member.GetComponent<MeshRenderer>();
            var data = new SerializedObject(renderer);
            SerializedProperty first = data.FindProperty("m_StaticBatchInfo.firstSubMesh");
            SerializedProperty count = data.FindProperty("m_StaticBatchInfo.subMeshCount");
            int offset = first != null && count != null && count.intValue > 0 ? first.intValue : 0;

            Material[] materials = renderer.sharedMaterials;
            for (int i = 0; i < materials.Length && offset + i < subMeshCount; i++)
            {
                if (result[offset + i] == null) result[offset + i] = materials[i];
            }
        }

        Material fallback = result.FirstOrDefault(m => m != null);
        if (result.Any(m => m == null))
        {
            Debug.LogWarning($"Some material slots of '{members[0].sharedMesh.name}' couldn't be matched. " +
                             "Check its materials.", members[0]);
            for (int i = 0; i < result.Length; i++)
                if (result[i] == null) result[i] = fallback;
        }
        return result;
    }
}
