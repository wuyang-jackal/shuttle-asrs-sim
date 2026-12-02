using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using ShuttleRack;

namespace ShuttleRack.EditorTools
{
    /// <summary>
    /// 按运行时的样式，把「穿梭车」这台车在场景里重建一遍（编辑期，可存盘、可在 Inspector 里改）。
    ///
    /// ★ 血泪教训：绝不能拿 <c>srcCart.root</c> 当重建目标。
    ///   源模型「小车」常常是货架预制体里的子物体，它的 root 就是整个货架 →
    ///   一旦对它做 ClearParts，整套货架会被当场删光（2026-11-07 就是这么把场景搞没的）。
    ///   所以这里的目标一律是"场景根下、名为 穿梭车 的那个物体"，或者新建一个。
    /// </summary>
    public static class CartModelBuilder
    {
        private const string MenuRoot = "工具/穿梭车货架/";
        private const string RigRootName = "\u7A7F\u68AD\u8F66";     // 穿梭车
        private const string CartName    = "\u5C0F\u8F66";           // 小车

        // ==================================================================
//         [MenuItem(MenuRoot + "搭建/4-按运行时样式重建场景小车", false, 30)]
        public static void BuildCartModel()
        {
            if (Application.isPlaying)
            {
                EditorUtility.DisplayDialog("\u7A7F\u68AD\u8F66",
                    "运行模式下不能生成场景模型，请先停止 Play。", "\u597D");
                return;
            }

            var dir = Object.FindObjectOfType<ShuttleDirector>();
            if (dir == null)
            {
                EditorUtility.DisplayDialog("\u7A7F\u68AD\u8F66",
                    "场景里没有 ShuttleDirector，无法标定轮距。", "\u597D");
                return;
            }

            // ---------- 源模型 ----------
            Transform srcCart = RackGrid.FindByName(CartName);
            if (srcCart == null) srcCart = RackGrid.FindByNameContains(CartName);
            if (srcCart == null)
            {
                EditorUtility.DisplayDialog("\u7A7F\u68AD\u8F66",
                    "场景里找不到「" + CartName + "」物体（运行时的源模型）。\n" +
                    "没有源模型就重建不出车体，先确认货架预制体是否完整。", "\u597D");
                return;
            }

            // ---------- 目标：只认场景根下那个「穿梭车」，没有就新建 ----------
            GameObject target = null;
            var found = RackGrid.FindByName(RigRootName);
            if (found != null && found.parent == null) target = found.gameObject;

            if (target == null)
            {
                target = new GameObject(RigRootName);
                target.transform.SetParent(dir.transform, false);
            }

            // ---------- 兜底保护：目标绝不能是源模型本身，也绝不能是货架预制体 ----------
            if (target.transform == srcCart || srcCart.IsChildOf(target.transform))
            {
                EditorUtility.DisplayDialog("\u7A7F\u68AD\u8F66",
                    "源模型和目标物体是同一个（或源模型在目标里面），\n" +
                    "原地重建会把源模型自己删掉，已中止。", "\u597D");
                return;
            }

            bool isPrefabRoot = PrefabUtility.IsPartOfPrefabInstance(target) &&
                                PrefabUtility.GetOutermostPrefabInstanceRoot(target) == target;
            if (isPrefabRoot)
            {
                EditorUtility.DisplayDialog("\u7A7F\u68AD\u8F66",
                    "目标「" + target.name + "」是预制体实例的根节点，重建会破坏货架，已中止。", "\u597D");
                return;
            }

            bool goAhead = EditorUtility.DisplayDialog("\u91CD\u5EFA\u5C0F\u8F66",
                "源模型：" + Path(srcCart) + "\n" +
                "重建目标：" + Path(target.transform) + "\n\n" +
                "会清空目标下面现有的车体零件，再按运行时标定重建。\n" +
                "整台车可 Ctrl+Z 撤回。继续吗？",
                "\u91CD\u5EFA", "\u53D6\u6D88");
            if (!goAhead) return;

            Undo.RegisterFullObjectHierarchyUndo(target, "重建场景小车");
            string report = dir.BuildSceneCartModelForEditor(target.transform);

            EditorSceneManager.MarkSceneDirty(target.scene);
            Selection.activeGameObject = target;
            EditorGUIUtility.PingObject(target);

            Debug.Log("[CartModelBuilder]\n" + report);
            EditorUtility.DisplayDialog("\u5C0F\u8F66\u6A21\u578B", report, "\u597D");
        }

        static string Path(Transform t)
        {
            if (t == null) return "(空)";
            string s = t.name;
            for (var p = t.parent; p != null; p = p.parent) s = p.name + "/" + s;
            return s;
        }

        // ==================================================================
//         [MenuItem(MenuRoot + "搭建/5-删除场景小车（恢复成原始模型）", false, 31)]
        public static void DeleteCartModel()
        {
            if (Application.isPlaying)
            {
                EditorUtility.DisplayDialog("\u7A7F\u68AD\u8F66", "请先停止 Play。", "\u597D");
                return;
            }

            var found = RackGrid.FindByName(RigRootName);
            if (found == null || found.parent != null)
            {
                EditorUtility.DisplayDialog("\u7A7F\u68AD\u8F66",
                    "场景根下没有「" + RigRootName + "」，没什么可删的。", "\u597D");
                return;
            }

            bool ok = EditorUtility.DisplayDialog("\u5220\u9664\u5C0F\u8F66",
                "会删掉场景根下的「" + found.name + "」（可 Ctrl+Z 撤回）。\n" +
                "源模型「" + CartName + "」不会被碰。继续吗？", "\u5220\u9664", "\u53D6\u6D88");
            if (!ok) return;

            Undo.DestroyObjectImmediate(found.gameObject);
            EditorSceneManager.MarkSceneDirty(UnityEngine.SceneManagement.SceneManager.GetActiveScene());
            Debug.Log("[CartModelBuilder] 已删除场景小车「" + RigRootName + "」。");
        }
    }
}
