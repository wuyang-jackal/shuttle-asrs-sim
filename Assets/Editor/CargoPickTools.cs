using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;
using ShuttleRack;

namespace ShuttleRack.EditorTools
{
    /// <summary>
    /// 工具菜单：按货物编号「精准取货」+ 货物清单。
    ///
    /// 用法：先点 Play 让仿真跑起来，再点菜单。输入编号 → 立刻排队；
    /// 小车结束当前任务后马上开过去取这一件，取完送到出库口。
    /// </summary>
    public static class CargoPickTools
    {
        // 与「工具/穿梭车货架」同级、排在其下方（穿梭车货架的子项优先级最小为 10，故取 12 起，
        // 差值小于 10，Unity 不会在这里插分隔线，菜单读起来是连续的两块）。
        const string Root = "工具/精准取货/";

        static ShuttleDirector FindDirector()
        {
            ShuttleDirector d = Object.FindObjectOfType<ShuttleDirector>();
            if (d == null)
                Debug.LogWarning("[精准取货] 场景里没有找到 ShuttleDirector，先在场景里搭好穿梭车货架。");
            return d;
        }

        [MenuItem(Root + "1-输入编号取货", false, 12)]
        public static void PickupBySerial()
        {
            ShuttleDirector d = FindDirector();
            if (d == null) return;

            if (!Application.isPlaying || d.Logistics == null)
            {
                EditorUtility.DisplayDialog("精准取货",
                    "请先点 Play 运行仿真（货物编号要在运行中才有效）。", "好");
                return;
            }

            int maxSerial = d.Logistics.Units.Count;
            string s = EditorInputDialog.Show("精准取货",
                "输入货物编号（1 ~ " + maxSerial + "，也可以写成 #0007）：", "");
            if (string.IsNullOrEmpty(s)) return;

            string digits = s.Replace("#", "").Replace("＃", "").Trim();
            int serial;
            if (!int.TryParse(digits, out serial))
            {
                EditorUtility.DisplayDialog("精准取货", "「" + s + "」不是有效的货物编号。", "好");
                return;
            }

            string msg;
            bool ok = d.Logistics.TryRequestPickup(serial, out msg);
            if (ok)
            {
                Debug.Log("[精准取货] " + msg);
                CargoUnit u = d.Logistics.FindBySerial(serial);
                if (u != null) Selection.activeObject = u.gameObject;
            }
            else
            {
                Debug.Log("[精准取货-未受理] " + msg);
            }
            EditorUtility.DisplayDialog(ok ? "已受理" : "未受理", msg, "好");
        }

        [MenuItem(Root + "2-打开货物清单", false, 13)]
        public static void OpenCargoList()
        {
            CargoListWindow.Open();
        }

        [MenuItem(Root + "3-把货物清单写到日志", false, 14)]
        public static void DumpCargoList()
        {
            ShuttleDirector d = FindDirector();
            if (d == null) return;
            if (!Application.isPlaying || d.Logistics == null)
            {
                EditorUtility.DisplayDialog("货物清单", "请先点 Play 运行仿真。", "好");
                return;
            }

            Debug.Log("\n" + BuildListText(d.Logistics, false));
        }

        [MenuItem(Root + "4-清空待取队列", false, 15)]
        public static void ClearQueue()
        {
            ShuttleDirector d = FindDirector();
            if (d == null || d.Logistics == null) return;
            int n = d.Logistics.ManualQueueCount;
            d.Logistics.ClearManualQueue();
            EditorUtility.DisplayDialog("精准取货", "已清空 " + n + " 条待取申请（已经在路上的任务不受影响）。", "好");
        }

        [MenuItem(Root + "4-清空待取队列", true)]
        static bool ClearQueueValidate()
        {
            ShuttleDirector d = Object.FindObjectOfType<ShuttleDirector>();
            return d != null && d.Logistics != null && d.Logistics.ManualQueueCount > 0;
        }

        // ------------------------------------------------------------------
        internal static string BuildListText(CargoLogistics logistics, bool onlyInRack)
        {
            if (logistics == null) return "（仿真还没开始）";

            IList<CargoUnit> units = logistics.Units;
            var sb = new StringBuilder();
            sb.AppendLine("货物清单（共 " + units.Count + " 件；货架内 " +
                          CountInRack(units) + " 件；精准取货排队 " + logistics.ManualQueueCount + " 单）");
            sb.AppendLine("编号\t区\t库位\t状态\t品类");
            for (int i = 0; i < units.Count; i++)
            {
                CargoUnit u = units[i];
                if (u == null) continue;
                if (onlyInRack && (u.Cell == null || u.Hidden || u.Carried)) continue;
                sb.AppendLine(string.Format("{0}\t{1}\t{2}\t{3}\t{4}",
                    u.Code, u.ZoneLetter, u.LocationCode, u.StatusText,
                    CargoUnit.FamilyLabel(u.Family)));
            }
            return sb.ToString();
        }

        static int CountInRack(IList<CargoUnit> units)
        {
            int n = 0;
            for (int i = 0; i < units.Count; i++)
            {
                CargoUnit u = units[i];
                if (u != null && u.Cell != null && !u.Hidden && u.Carrier == null) n++;
            }
            return n;
        }
    }

    /// <summary>货物清单窗口：按编号/库位看点检，可一键「去取」。</summary>
    public class CargoListWindow : EditorWindow
    {
        Vector2 _scroll;
        bool _onlyInRack = true;

        public static void Open()
        {
            var w = GetWindow<CargoListWindow>("货物清单");
            w.minSize = new Vector2(560f, 320f);
            w.Repaint();
        }

        void OnInspectorUpdate() { Repaint(); }

        void OnGUI()
        {
            ShuttleDirector d = Object.FindObjectOfType<ShuttleDirector>();
            if (d == null || !Application.isPlaying || d.Logistics == null)
            {
                EditorGUILayout.HelpBox("请先点 Play 运行仿真。运行后这里会实时刷新每件货的库位。", MessageType.Info);
                return;
            }

            CargoLogistics lg = d.Logistics;

            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("货物 " + lg.Units.Count + " 件", GUILayout.Width(90f));
                EditorGUILayout.LabelField("精准取货排队 " + lg.ManualQueueCount + " 单", GUILayout.Width(160f));
                _onlyInRack = GUILayout.Toggle(_onlyInRack, "只看货架内", GUILayout.Width(90f));
                if (GUILayout.Button("复制清单", GUILayout.Width(80f)))
                    EditorGUIUtility.systemCopyBuffer = CargoPickTools.BuildListText(lg, _onlyInRack);
                if (GUILayout.Button("写到日志", GUILayout.Width(80f)))
                    Debug.Log("\n" + CargoPickTools.BuildListText(lg, _onlyInRack));
            }

            EditorGUILayout.Space();
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                GUILayout.Label("编号", EditorStyles.toolbarButton, GUILayout.Width(64f));
                GUILayout.Label("区", EditorStyles.toolbarButton, GUILayout.Width(56f));
                GUILayout.Label("库位", EditorStyles.toolbarButton, GUILayout.Width(110f));
                GUILayout.Label("状态", EditorStyles.toolbarButton, GUILayout.Width(90f));
                GUILayout.Label("品类", EditorStyles.toolbarButton, GUILayout.Width(90f));
                GUILayout.Label("", EditorStyles.toolbarButton, GUILayout.Width(120f));
            }

            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            IList<CargoUnit> units = lg.Units;
            for (int i = 0; i < units.Count; i++)
            {
                CargoUnit u = units[i];
                if (u == null) continue;
                if (_onlyInRack && (u.Cell == null || u.Hidden || u.Carried)) continue;

                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label(u.Code, GUILayout.Width(64f));
                    GUILayout.Label(u.ZoneLetter, GUILayout.Width(56f));
                    GUILayout.Label(u.LocationCode, GUILayout.Width(110f));
                    GUILayout.Label(u.StatusText, GUILayout.Width(90f));
                    GUILayout.Label(CargoUnit.FamilyLabel(u.Family), GUILayout.Width(90f));

                    bool canPick = u.Cell != null && !u.Hidden && u.Carrier == null &&
                                   (u.Port == null || u.Port.mode != PortMode.Outbound);
                    using (new EditorGUI.DisabledScope(!canPick))
                    {
                        if (GUILayout.Button("去取", GUILayout.Width(60f)))
                        {
                            string msg;
                            bool ok = lg.TryRequestPickup(u.Serial, out msg);
                            Debug.Log((ok ? "[精准取货] " : "[精准取货-未受理] ") + msg);
                        }
                    }
                    if (GUILayout.Button("选中", GUILayout.Width(60f)))
                        Selection.activeObject = u.gameObject;
                }
            }
            EditorGUILayout.EndScrollView();
        }
    }
}
