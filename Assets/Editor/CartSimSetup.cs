using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using ShuttleRack;

namespace ShuttleRack.EditorTools
{
    /// <summary>穿梭车货架 —— 一键搭建 / 场景清理</summary>
    public static class CartSimSetup
    {
        private const string MenuRoot = "工具/穿梭车货架/";
        private const string SystemName = "\u8FD0\u52A8\u7CFB\u7EDF"; // 运动系统

        // ==================================================================
        // 搭建/1-一键搭建运动系统
        // ==================================================================
//         [MenuItem(MenuRoot + "搭建/1-一键搭建运动系统", false, 20)]
        public static void CreateSystem()
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();

            GameObject go = null;
            foreach (var r in scene.GetRootGameObjects())
                if (r.name == SystemName) { go = r; break; }

            if (go == null)
            {
                go = new GameObject(SystemName);
                Undo.RegisterCreatedObjectUndo(go, "创建运动系统");
            }

            if (go.GetComponent<RackGrid>() == null) go.AddComponent<RackGrid>();
            var dir = go.GetComponent<ShuttleDirector>();
            if (dir == null) dir = go.AddComponent<ShuttleDirector>();

            EditorSceneManager.MarkSceneDirty(scene);
            Selection.activeGameObject = go;
            EditorGUIUtility.PingObject(go);

            Debug.Log("[CartSimSetup] 已创建「" + SystemName + "」。\n" +
                      "选中它即可在 Inspector 里调整速度、轮半径、初始货位等参数。\n" +
                      "直接按 Play 就会自动：解算网格 → 生成小车结构 → 隐藏原小车/托盘 → 开始取放货循环。");
        }

        // ==================================================================
        // 5-清理场景（隐藏模型带进来的垃圾物体、多余相机与灯光）
        // ==================================================================
//         [MenuItem(MenuRoot + "搭建/2-清理场景（垃圾物体 / 多余相机灯光）", false, 21)]
        public static void CleanScene()
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            var roots = scene.GetRootGameObjects();

            var toDisable = new List<GameObject>();
            var cameras = new List<GameObject>();
            var lights = new List<GameObject>();

            foreach (var root in roots)
            {
                var all = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    var go = all[i].gameObject;
                    if (go == null) continue;

                    // 远离货架的垃圾物体
                    if (Mathf.Abs(go.transform.position.x) > 60f || Mathf.Abs(go.transform.position.z) > 60f)
                    {
                        toDisable.Add(go);
                        continue;
                    }
                    // 模型里带进来的相机 / 灯光（只处理预制体里面的，别动场景自己的 Main Camera）
                    if (root.name != "Main Camera" && root.name != "Directional Light" && go != root)
                    {
                        if (go.GetComponent<Camera>() != null) { cameras.Add(go); continue; }
                        if (go.GetComponent<Light>() != null) { lights.Add(go); continue; }
                    }
                }
            }

            int n = 0;
            foreach (var go in toDisable) { if (go.activeSelf) { Undo.RecordObject(go, "禁用垃圾物体"); go.SetActive(false); n++; } }
            foreach (var go in cameras) { if (go.activeSelf) { Undo.RecordObject(go, "禁用多余相机"); go.SetActive(false); n++; } }
            foreach (var go in lights) { if (go.activeSelf) { Undo.RecordObject(go, "禁用多余灯光"); go.SetActive(false); n++; } }

            EditorSceneManager.MarkSceneDirty(scene);
            Debug.Log(string.Format("[CartSimSetup] 已禁用 {0} 个物体（垃圾 {1}，相机 {2}，灯光 {3}）。\n" +
                                    "注意：该模型里约 283 个物体飘在很远处，留着会拖慢渲染。",
                                    n, toDisable.Count, cameras.Count, lights.Count));
        }

        // ==================================================================
        // 6-还原被隐藏的物体
        // ==================================================================
//         [MenuItem(MenuRoot + "搭建/3-显示全部物体（还原清理）", false, 22)]
        public static void RestoreAll()
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            int n = 0;
            foreach (var root in scene.GetRootGameObjects())
            {
                var all = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    if (!all[i].gameObject.activeSelf) { all[i].gameObject.SetActive(true); n++; }
                }
            }
            EditorSceneManager.MarkSceneDirty(scene);
            Debug.Log("[CartSimSetup] 已重新显示 " + n + " 个物体。");
        }
    }
}
