using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using ShuttleRack;

namespace ShuttleRack.EditorTools
{
    /// <summary>
    /// 三个进出货口的取货 / 出货状态切换。
    /// 菜单：工具 / 穿梭车货架 / 运行控制 / 端口状态 / 端口N / 取货（出货）
    ///
    /// 编辑期点一下改的是 ShuttleDirector.portConfigs（会存盘，下次 Play 生效）；
    /// Play 中点一下会同时改运行时的那个端口，下一轮任务就按新状态派单。
    /// </summary>
    public static class PortModeMenu
    {
        // 工具/穿梭车货架/运行控制/端口状态/
        const string Prefix = "工具/穿梭车货架/运行控制/端口状态/";

        const string P1 = Prefix + "端口1/";
        const string P2 = Prefix + "端口2/";
        const string P3 = Prefix + "端口3/";

        const string Pickup = "取货（进库）";
        const string Outbound = "出货（出库）";

        // ==================================================================
        [MenuItem(P1 + Pickup, false, 60)] static void P1In() { Apply(1, PortMode.Pickup); }
        [MenuItem(P1 + Outbound, false, 61)] static void P1Out() { Apply(1, PortMode.Outbound); }
        [MenuItem(P2 + Pickup, false, 62)] static void P2In() { Apply(2, PortMode.Pickup); }
        [MenuItem(P2 + Outbound, false, 63)] static void P2Out() { Apply(2, PortMode.Outbound); }
        [MenuItem(P3 + Pickup, false, 64)] static void P3In() { Apply(3, PortMode.Pickup); }
        [MenuItem(P3 + Outbound, false, 65)] static void P3Out() { Apply(3, PortMode.Outbound); }

        [MenuItem(P1 + Pickup, true)] static bool V1In() { Menu.SetChecked(P1 + Pickup, Current(1) == PortMode.Pickup); return true; }
        [MenuItem(P1 + Outbound, true)] static bool V1Out() { Menu.SetChecked(P1 + Outbound, Current(1) == PortMode.Outbound); return true; }
        [MenuItem(P2 + Pickup, true)] static bool V2In() { Menu.SetChecked(P2 + Pickup, Current(2) == PortMode.Pickup); return true; }
        [MenuItem(P2 + Outbound, true)] static bool V2Out() { Menu.SetChecked(P2 + Outbound, Current(2) == PortMode.Outbound); return true; }
        [MenuItem(P3 + Pickup, true)] static bool V3In() { Menu.SetChecked(P3 + Pickup, Current(3) == PortMode.Pickup); return true; }
        [MenuItem(P3 + Outbound, true)] static bool V3Out() { Menu.SetChecked(P3 + Outbound, Current(3) == PortMode.Outbound); return true; }

        // ==================================================================
        // 一眼看清三个口现在的状态
        // ==================================================================
        [MenuItem(Prefix + "打印当前端口状态", false, 80)]
        static void PrintState()
        {
            ShuttleDirector d = FindDirector();
            if (d == null) { Missing(); return; }

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("[端口状态]");

            if (Application.isPlaying && d.ports != null && d.ports.Count > 0)
            {
                for (int i = 0; i < d.ports.Count; i++)
                {
                    PortSlot p = d.ports[i];
                    sb.AppendLine(string.Format("  端口{0}  货位({1},{2})  {3}  {4}",
                        p.index, p.cell.x, p.cell.y, p.ModeName, p.unit != null ? "有货" : "空"));
                }
            }
            else
            {
                for (int i = 0; i < d.portConfigs.Count; i++)
                {
                    PortConfig c = d.portConfigs[i];
                    sb.AppendLine(string.Format("  端口{0}  货位({1},{2})  {3}",
                        i + 1, c.cell.x, c.cell.y, PortConfig.ModeName(c.mode)));
                }
            }

            sb.AppendLine("  （编号按列号 A 从小到大自动分配；取货 = 从这里进库，出货 = 从这里出库）");
            Debug.Log(sb.ToString());
        }

        // ==================================================================
        static PortMode Current(int index)
        {
            ShuttleDirector d = FindDirector();
            if (d == null) return PortMode.Pickup;

            if (Application.isPlaying && d.ports != null)
            {
                PortSlot p = d.PortByIndex(index);
                if (p != null) return p.mode;
            }

            if (index >= 1 && index <= d.portConfigs.Count) return d.portConfigs[index - 1].mode;
            return PortMode.Pickup;
        }

        static void Apply(int index, PortMode mode)
        {
            ShuttleDirector d = FindDirector();
            if (d == null) { Missing(); return; }

            Undo.RecordObject(d, "设置端口状态");

            while (d.portConfigs.Count < index) d.portConfigs.Add(new PortConfig());
            d.portConfigs[index - 1].mode = mode;

            if (Application.isPlaying) d.SetPortMode(index, mode);

            if (!Application.isPlaying)
            {
                EditorUtility.SetDirty(d);
                if (d.gameObject.scene.IsValid())
                    EditorSceneManager.MarkSceneDirty(d.gameObject.scene);
            }

            Debug.Log("[PortModeMenu] 端口" + index + " → " + PortConfig.ModeName(mode) +
                      (Application.isPlaying ? "（运行中，下一轮任务生效）" : "（已保存到场景，按 Play 生效）"));
        }

        static void Missing()
        {
            EditorUtility.DisplayDialog("穿梭车货架",
                "场景里找不到 ShuttleDirector。\n" +
                "请先执行菜单「工具/穿梭车货架/4-一键搭建运动系统」。", "好");
        }

        static ShuttleDirector FindDirector()
        {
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
