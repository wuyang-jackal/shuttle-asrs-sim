using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using ShuttleRack;

namespace ShuttleRack.EditorTools
{
    /// <summary>
    /// 演示模式切换菜单。
    /// 编辑期点一下就把 ShuttleDirector 上的 demoMode 改掉；
    /// Play 中点击也有效，当前那一轮动作走完后就会切到新模式。
    /// </summary>
    public static class DemoModeMenu
    {
        // 工具/穿梭车货架/运行控制/演示模式/
        const string Prefix = "\u5DE5\u5177/\u7A7F\u68AD\u8F66\u8D27\u67B6/\u8FD0\u884C\u63A7\u5236/\u6F14\u793A\u6A21\u5F0F/";

        const string PathAuto     = Prefix + "\u81EA\u52A8\u5FAA\u73AF";   // 自动循环
        const string PathRetrieve = Prefix + "\u4EC5\u53D6\u8D27";          // 仅取货
        const string PathStore    = Prefix + "\u4EC5\u653E\u8D27";          // 仅放货

        // ==================================================================
        [MenuItem(Prefix + "\u81EA\u52A8\u5FAA\u73AF", false, 40)]
        static void PickAuto() { Apply(DemoMode.Auto, PathAuto); }

        [MenuItem(Prefix + "\u4EC5\u53D6\u8D27", false, 41)]
        static void PickRetrieve() { Apply(DemoMode.RetrieveOnly, PathRetrieve); }

        [MenuItem(Prefix + "\u4EC5\u653E\u8D27", false, 42)]
        static void PickStore() { Apply(DemoMode.StoreOnly, PathStore); }

        // ---- 勾选状态 ----
        [MenuItem(Prefix + "\u81EA\u52A8\u5FAA\u73AF", true)]
        static bool V1() { Menu.SetChecked(PathAuto, Current() == DemoMode.Auto); return true; }

        [MenuItem(Prefix + "\u4EC5\u53D6\u8D27", true)]
        static bool V2() { Menu.SetChecked(PathRetrieve, Current() == DemoMode.RetrieveOnly); return true; }

        [MenuItem(Prefix + "\u4EC5\u653E\u8D27", true)]
        static bool V3() { Menu.SetChecked(PathStore, Current() == DemoMode.StoreOnly); return true; }

        // ==================================================================
        static DemoMode Current()
        {
            var d = FindDirector();
            return d != null ? d.demoMode : DemoMode.Auto;
        }

        static void Apply(DemoMode mode, string path)
        {
            var d = FindDirector();
            if (d == null)
            {
                EditorUtility.DisplayDialog("\u7A7F\u68AD\u8F66\u8D27\u67B6",
                    "场景里找不到 ShuttleDirector。\n" +
                    "请先执行菜单「工具/穿梭车货架/4-一键搭建运动系统」。", "\u597D");
                return;
            }

            Undo.RecordObject(d, "\u5207\u6362\u6F14\u793A\u6A21\u5F0F");
            d.demoMode = mode;

            if (!Application.isPlaying)
            {
                EditorUtility.SetDirty(d);
                EditorSceneManager.MarkSceneDirty(d.gameObject.scene);
                Debug.Log("[DemoModeMenu] 演示模式：" + Name(mode) +
                          "\n选中的「" + d.gameObject.name + "」已切换，按 Play 即生效。");
            }
            else
            {
                Debug.Log("[DemoModeMenu] 演示模式切换为：" + Name(mode) + "（当前这一轮动作走完后生效）");
            }
        }

        static string Name(DemoMode m)
        {
            switch (m)
            {
                case DemoMode.RetrieveOnly: return "\u4EC5\u53D6\u8D27";  // 仅取货
                case DemoMode.StoreOnly: return "\u4EC5\u653E\u8D27";     // 仅放货
                default: return "\u81EA\u52A8\u5FAA\u73AF";               // 自动循环
            }
        }

        static ShuttleDirector FindDirector()
        {
            // 优先用当前选中的对象
            var sel = Selection.activeGameObject;
            if (sel != null)
            {
                var d = sel.GetComponentInParent<ShuttleDirector>();
                if (d == null) d = sel.GetComponent<ShuttleDirector>();
                if (d != null) return d;
            }

            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            foreach (var r in scene.GetRootGameObjects())
            {
                var d = r.GetComponentInChildren<ShuttleDirector>(true);
                if (d != null) return d;
            }
            return null;
        }
    }
}
