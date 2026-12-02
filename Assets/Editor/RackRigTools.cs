using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace ShuttleRack.EditorTools
{
    /// <summary>
    /// 穿梭车货架 —— 编辑期工具。
    /// 菜单：工具 / 穿梭车货架
    /// </summary>
    public static class RackRigTools
    {
        private const string MenuRoot = "工具/穿梭车货架/";

        // ------------------------------------------------------------------
        // 1. 导出场景结构
        // ------------------------------------------------------------------
//         [MenuItem(MenuRoot + "诊断/1-导出场景结构", false, 10)]
        public static void ExportSceneStructure()
        {
            var sb = new StringBuilder();
            var roots = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects();

            int totalObjects = 0;
            sb.AppendLine("# 场景结构导出");
            sb.AppendLine("# 场景: " + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
            sb.AppendLine("# 时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("# 根物体数: " + roots.Length);
            sb.AppendLine();

            // --- 概览：所有物体的名字前缀统计 ---
            var prefixCount = new Dictionary<string, int>();
            var all = new List<GameObject>();
            foreach (var r in roots) Collect(r.transform, all);
            totalObjects = all.Count;

            foreach (var go in all)
            {
                string key = StripTrailingNumbers(go.name);
                int c;
                prefixCount.TryGetValue(key, out c);
                prefixCount[key] = c + 1;
            }

            sb.AppendLine("## 名称前缀统计 (共 " + totalObjects + " 个物体)");
            var sorted = new List<KeyValuePair<string, int>>(prefixCount);
            sorted.Sort((a, b) => b.Value.CompareTo(a.Value));
            foreach (var kv in sorted)
                sb.AppendLine(string.Format("  {0,6}  {1}", kv.Value, kv.Key));
            sb.AppendLine();

            // --- 详细层级（每个物体 1 行，便于工具分析） ---
            sb.AppendLine("## 详细层级");
            sb.AppendLine("## 格式: 缩进 = 层级 | 名称 | 世界坐标 | 本地缩放 | 网格 | 顶点数 | 本地包围盒尺寸 | 组件");
            foreach (var r in roots)
                DumpRecursive(sb, r.transform, 0);

            string outPath = Path.Combine(Directory.GetParent(Application.dataPath).FullName, "scene-structure.txt");
            File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));

            Debug.Log("[RackRigTools] 场景结构已导出 -> " + outPath + "\n物体总数: " + totalObjects);
            EditorUtility.RevealInFinder(outPath);
        }

        private static void Collect(Transform t, List<GameObject> into)
        {
            into.Add(t.gameObject);
            for (int i = 0; i < t.childCount; i++) Collect(t.GetChild(i), into);
        }

        private static void DumpRecursive(StringBuilder sb, Transform t, int depth)
        {
            try
            {
                var go = t.gameObject;
                var meshFilter = go.GetComponent<MeshFilter>();
                var mesh = meshFilter != null ? meshFilter.sharedMesh : null;

                string meshInfo = "-";
                string vertInfo = "-";
                string boundsInfo = "-";
                if (mesh != null)
                {
                    meshInfo = mesh.name;
                    vertInfo = mesh.vertexCount.ToString();
                    var b = mesh.bounds.size;
                    var ls = t.lossyScale;
                    boundsInfo = string.Format("{0:F3}x{1:F3}x{2:F3} (缩放后 {3:F3}x{4:F3}x{5:F3})",
                        b.x, b.y, b.z, b.x * Mathf.Abs(ls.x), b.y * Mathf.Abs(ls.y), b.z * Mathf.Abs(ls.z));
                }

                var comps = new List<string>();
                foreach (var c in go.GetComponents<Component>())
                {
                    if (c == null) { comps.Add("<MissingScript>"); continue; }
                    comps.Add(c.GetType().Name);
                }

                sb.Append(new string(' ', depth * 2));
                sb.Append(go.name);
                sb.Append("  |  ").Append(Fmt(t.position));
                sb.Append("  |  ").Append(Fmt(t.localScale));
                sb.Append("  |  ").Append(meshInfo);
                sb.Append("  |  v=").Append(vertInfo);
                sb.Append("  |  ").Append(boundsInfo);
                sb.Append("  |  ").Append(string.Join(",", comps.ToArray()));
                if (!go.activeSelf) sb.Append("  [inactive]");
                sb.AppendLine();
            }
            catch (Exception e)
            {
                sb.Append(new string(' ', depth * 2)).Append("<ERROR " + e.Message + ">").AppendLine();
            }

            for (int i = 0; i < t.childCount; i++)
                DumpRecursive(sb, t.GetChild(i), depth + 1);
        }

        private static string Fmt(Vector3 v)
        {
            return string.Format("({0:F3}, {1:F3}, {2:F3})", v.x, v.y, v.z);
        }

        private static string StripTrailingNumbers(string s)
        {
            int end = s.Length;
            while (end > 0 && (char.IsDigit(s[end - 1]) || s[end - 1] == '.')) end--;
            return end == s.Length ? s : s.Substring(0, end);
        }

        // ------------------------------------------------------------------
        // 2. 解包货架预制体
        // ------------------------------------------------------------------
        // 已从菜单移除（无用项，代码保留备查）
        // [MenuItem(MenuRoot + "诊断/2-解包货架预制体", false, 11)]
        public static void UnpackRackPrefab()
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            var roots = scene.GetRootGameObjects();

            var instanceRoots = new List<GameObject>();
            foreach (var go in roots)
            {
                if (PrefabUtility.IsPartOfPrefabInstance(go))
                {
                    var root = PrefabUtility.GetOutermostPrefabInstanceRoot(go);
                    if (root != null && !instanceRoots.Contains(root)) instanceRoots.Add(root);
                }
            }

            if (instanceRoots.Count == 0)
            {
                EditorUtility.DisplayDialog("穿梭车货架", "当前场景里没有找到预制体实例。", "好");
                return;
            }

            bool ok = EditorUtility.DisplayDialog(
                "穿梭车货架",
                "即将把以下预制体实例完全解包：\n\n" +
                string.Join("\n", instanceRoots.ConvertAll(r => "  - " + r.name).ToArray()) +
                "\n\n解包后所有子物体都变成普通 GameObject，可以直接挂脚本。\n此操作不可撤销，请确认已保存场景。",
                "解包", "取消");
            if (!ok) return;

            Undo.SetCurrentGroupName("解包货架预制体");
            int group = Undo.GetCurrentGroup();

            int logCount = 0;
            foreach (var root in instanceRoots)
            {
                var children = new List<GameObject>();
                for (int i = 0; i < root.transform.childCount; i++)
                    children.Add(root.transform.GetChild(i).gameObject);

                PrefabUtility.UnpackPrefabInstance(root, PrefabUnpackMode.Completely, InteractionMode.UserAction);
                logCount += children.Count + 1;
            }

            Undo.CollapseUndoOperations(group);
            EditorSceneManager.MarkSceneDirty(scene);

            Debug.Log("[RackRigTools] 已解包预制体，涉及约 " + logCount + " 个物体。请保存场景 (Ctrl+S)。");
        }

        // ------------------------------------------------------------------
        // 3. 统计信息（快速自查）
        // ------------------------------------------------------------------
        // 已从菜单移除（无用项，代码保留备查）
        // [MenuItem(MenuRoot + "诊断/3-统计场景物体", false, 12)]
        public static void CountObjects()
        {
            var roots = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects();
            var all = new List<GameObject>();
            foreach (var r in roots) Collect(r.transform, all);

            var prefixCount = new Dictionary<string, int>();
            foreach (var go in all)
            {
                string key = StripTrailingNumbers(go.name);
                int c;
                prefixCount.TryGetValue(key, out c);
                prefixCount[key] = c + 1;
            }

            var sb = new StringBuilder();
            sb.AppendLine("场景根物体: " + roots.Length + "，物体总数: " + all.Count);
            var sorted = new List<KeyValuePair<string, int>>(prefixCount);
            sorted.Sort((a, b) => b.Value.CompareTo(a.Value));
            foreach (var kv in sorted)
                sb.AppendLine(string.Format("  {0,6}  {1}", kv.Value, kv.Key));

            Debug.Log("[RackRigTools] 场景物体统计\n" + sb);
            EditorUtility.DisplayDialog("穿梭车货架", sb.ToString(), "好");
        }
        // ------------------------------------------------------------------
        // 4. 货物存放逻辑说明（文字说明窗口）
        // ------------------------------------------------------------------
        [MenuItem(MenuRoot + "说明/1-货物存放逻辑说明", false, 13)]
        public static void ShowCargoPolicy()
        {
            CargoPolicyWindow.Open();
        }
    }

    /// <summary>
    /// 「货物存放逻辑」说明窗口：把当前仿真用的存放策略写成文字，答辩时可以照着讲。
    /// </summary>
    public class CargoPolicyWindow : EditorWindow
    {
        private Vector2 _scroll;

        public static void Open()
        {
            var w = GetWindow<CargoPolicyWindow>(false, "货物存放逻辑", true);
            w.minSize = new Vector2(620f, 480f);
            w.Show();
        }

        public static string PolicyText()
        {
            var sb = new StringBuilder();
            sb.AppendLine("穿梭车货架 —— 货物存放逻辑（当前仿真实际采用的规则）");
            sb.AppendLine();
            sb.AppendLine("零、一句话总览");
            sb.AppendLine("  六个楼层就是六个区（A~F）。入货口的货随机分到六类里的一类，只能进自己那一层；");
            sb.AppendLine("  层里按「同品类挨着放 + 靠提升机 + 低列号」挑货位；出库按「就近 + 先进先出」挑货；");
            sb.AppendLine("  小车全程用 A* 规划，绕开已经存了货的货位。");
            sb.AppendLine();
            sb.AppendLine("一、为什么这么存（真实仓储的做法）");
            sb.AppendLine("  这是真实仓库最常用的「分区分类存放（zone / class-based storage）」：按品类把库房");
            sb.AppendLine("  切成若干区，一个区只放一类货，作业只在区内进行。好处是拣货路线短、互不干扰、");
            sb.AppendLine("  好盘点。电商仓的典型组合是「分区强制 + 取位就近 + ABC 热区」，本仿真取前两条，");
            sb.AppendLine("  再补一条「同品类连续码放」。");
            sb.AppendLine("  对本项目还有一层现实意义：每层只有一条纵向单车道、六层共用两台提升机，");
            sb.AppendLine("  把不同品类摊到不同楼层，等于把车流分散到六个独立平面上，减少同层会车。");
            sb.AppendLine();
            sb.AppendLine("二、区与楼层的对应（固定，不可越区）");
            sb.AppendLine("    A 区 = 第 1 层    B 区 = 第 2 层    C 区 = 第 3 层");
            sb.AppendLine("    D 区 = 第 4 层    E 区 = 第 5 层    F 区 = 第 6 层");
            sb.AppendLine("  两台提升机的井道都在库前区偏端部：1 号 (A=3, B=1)、2 号 (A=8, B=1)；");
            sb.AppendLine("  出入库口排在 B=0 那一排（(2,0) 出货、(4,0)/(6,0) 取货）。");
            sb.AppendLine("  ★ 库前理货区：第 1 层的 B=0（站台排）、B=1（提升机排）、B=2（第一条横向轨道 P1");
            sb.AppendLine("    的库前侧）这三排整段不存货，留作收货/暂存/发货的缓冲通道；货架区从 B=3 开始。");
            sb.AppendLine("    第 2~6 层没有站台，B=1/B=2 仍可存货（B=0 那一排各层都不算货位）。");
            sb.AppendLine("  ★ 双提升机分区绑定（真实多穿库的做法：每台提升机负责一片货架、并做负载均衡）：");
            sb.AppendLine("    以两台梯的中线（A=5）为界，A 列 1~5 归 1 号梯、6~9 归 2 号梯；");
            sb.AppendLine("    货从哪台梯上楼，就只存在它负责的那片里，车搬货不出片——");
            sb.AppendLine("    杜绝“从 1 号梯上楼、被搬到 2 号梯旁边”的横穿全库搬运。");
            sb.AppendLine("    做法：任务一生成就带 liftIndex（0=1 号梯、1=2 号梯），小车换层时只锁那一台；");
            sb.AppendLine("    万一那台等满 25 秒还轮不上，才放开绑定临时改用另一台（日志写“暂时不再绑分区”）。");
            sb.AppendLine("  入货口来的每一件货，都按 1/6 的等概率随机落成 A~F 中的一类（用固定种子播种，");
            sb.AppendLine("  同一次运行可复现）。入库任务只允许进它所属的那一层，绝不会被放到别的楼层。");
            sb.AppendLine("  六类货在场景里用六种箱体颜色区分：A 黄、B 蓝、C 绿、D 橙、E 紫、F 红。");
            sb.AppendLine();
            sb.AppendLine("三、层内怎么挑货位（存放代价，越小越优先）");
            sb.AppendLine("    代价 = 到【它绑定那台】提升机的步数 × 6  ← 就近：两台提升机都在库前区(B=1)，");
            sb.AppendLine("                                            货先占离自己那片提升机最近的格子");
            sb.AppendLine("         + 同一排已摆件数 × 55              ← 散开：不要让整排摆满变成一堵墙");
            sb.AppendLine("         - 同品类相邻货位数 × 45            ← 连续码放：挨着自己的同类放");
            sb.AppendLine("         + (列号 × 10 + 段号) × 0.2         ← 确定性：列号小的先放，避免随机抖动");
            sb.AppendLine("         + 本层在途存货任务数 × 3000        ← 楼层级限流：这层在途入库单越多，越不愿");
            sb.AppendLine("                                            再往这层加单（同层挑格时它是常数，不影响");
            sb.AppendLine("                                            同层内的先后）。真正的限流是同层最多 2 张");
            sb.AppendLine("                                            在途入库单（MaxOpenStoreJobs）。");
            sb.AppendLine("  挑之前要做三道体检（任何一条不过就换下一个格子）：");
            sb.AppendLine("  ① 被别的货围死、车开不进去的格子直接跳过；");
            sb.AppendLine("  ② 摆上去以后，这一层所有空位和所有已存货位必须仍然「从提升机开得到」；");
            sb.AppendLine("  ③ 无阻塞存放（blockage-free）：这一层【每一件】货，都必须还能被驮着货的车");
            sb.AppendLine("     只走空格子开到站台。因为空车车壳顶 0.130 < 托盘底 0.160，空车能从已存货的");
            sb.AppendLine("     托盘下方钻过去，所以“开得进去”不等于“开得出来”——货一旦被夹在两件货中间，");
            sb.AppendLine("     车举升之后就再也退不出来了（前后两件货都在同一高度带）。");
            sb.AppendLine("     参考：《Blockage-free storage assignment and storage/retrieval scheduling in");
            sb.AppendLine("     autonomous vehicle storage and retrieval systems》。");
            sb.AppendLine();
            sb.AppendLine("四、开局布局（点运行后每一层都有货）");
            sb.AppendLine("  逐层摆：A 区（第 1 层）initialPerLevelA = 8 件，B~F 各 initialPerLevel = 5 件，");
            sb.AppendLine("  合计 33 件，六层全都有货。摆法与运行时完全一致（同一个存放代价函数），");
            sb.AppendLine("  第 1 层 B≤2 的库前理货区、两台提升机的井道列（A=3、A=8 整列）、端口格、待避格都不摆；");
            sb.AppendLine("  1 号提升机的 3×3 九宫格只在【第 1 层】禁摆；第 2~6 层与 2 号梯一致，只禁梯口格（8.2）；");
            sb.AppendLine("  离换轨排轴线不到 1.49 m 的格子整排留空，但【两条换轨排中间】的第 3、4 根纵向轨道");
            sb.AppendLine("  不做留空——两侧都能取放，所以每列中段可放两件（2026-12-02 用户要求）。");
            sb.AppendLine("  合法货位数量：第 1 层 21 个，第 2~6 层各 34 个。");
            sb.AppendLine("  结果写入项目根目录 cargo-layout.txt（首行标记形如 # v8 zone-layout lifts=3,1;8,1）；");
            sb.AppendLine("  文件存在就照它复现，删掉即按当前策略重新生成。旧格式文件、或者提升机挪过位置的");
            sb.AppendLine("  ／旧文件都会自动作废重排（不用手动删）。");
            sb.AppendLine();
            sb.AppendLine("五、出库怎么挑货（就近拣选 + 先进先出）");
            sb.AppendLine("    出库代价 = 到提升机的平面距离 + (层号 - 1) × 6");
            sb.AppendLine("             - min(6, 存放时长 × 0.2)     ← 先进先出，存久了的略微优先");
            sb.AppendLine("             + 与已派出的出库任务同片 × 8  ← 别四台车挤在同一个 3×3");
            sb.AppendLine("  即优先取「低层、靠提升机」的货，单趟行程短、占提升机时间少。");
            sb.AppendLine();
            sb.AppendLine("六、货物编号与精准取货");
            sb.AppendLine("  每件货有两套标识：");
            sb.AppendLine("    · 终身编号：#0001 起（编号固定，跟货走，货池大小见 Inspector 的 cargoUnitCount）；");
            sb.AppendLine("    · 库位码：A-03-2 = 区字母-列号(两位)-段号，随搬动实时更新；不在货位时显示");
            sb.AppendLine("      「不在货位」。");
            sb.AppendLine("  默认不显示编号，避免场景里全是字；在 Hierarchy / Scene 里选中某件货，Scene 视图");
            sb.AppendLine("  才会在这件货上方显示「#0007  A-03-2  第1层 A区」，Inspector 里也能看到。");
            sb.AppendLine("  取货：菜单「工具/精准取货/1-输入编号取货」，输入 7 或 #0007 即可。");
            sb.AppendLine("  规则：结束当前任务后立即前往（不打断在途任务）；优先级最高（Priority +10000），");
            sb.AppendLine("  比普通出库先派；若这件货正被别的车搬着，就等它入库后再派；已在出货口或还没入场");
            sb.AppendLine("  则直接提示，不派单。「2-打开货物清单」可看全部货的库位并一键「去取」。");
            sb.AppendLine();
            sb.AppendLine("七、A* 避障与货位封锁");
            sb.AppendLine("  路径规划从 Dijkstra 改为 A*（启发式 = 到目标的直线距离），并支持「禁行格」谓词。");
            sb.AppendLine("  规划时把「当前层上已经存着货的货位格」全部视为禁行，只有本次的目标格豁免");
            sb.AppendLine("  （不然取货时反而进不去）。占位按 (格, 层) 记，因为六层共用同一张节点图。");
            sb.AppendLine("  车每走一格都会重规划一次，所以货位占用中途变化也能立刻绕开。");
            sb.AppendLine();
            sb.AppendLine("八、端口规则（取货口 / 出货口）");
            sb.AppendLine("  取货口（端口 2、端口 3）：始终保持有货。一空就补一件，保证小车永远有入库活；");
            sb.AppendLine("      补进来的每件货都当场随机分配品类。");
            sb.AppendLine("  出货口（端口 1）：平时无货。小车把货送到才出现，卡车拉走后消失。");
            sb.AppendLine();
            sb.AppendLine("九、精准放货：指定下一个待取货物（工具菜单，编辑器里下指令）");
            sb.AppendLine("  菜单「工具/精准放货/1-指定下一个待取货物...」（和「工具/精准取货」是一对：");
            sb.AppendLine("  精准取货 = 立刻把某件货取出来；精准放货 = 指定下一件补到取货口的货放哪儿）。");
            sb.AppendLine("  先选品类 A~F（楼层由品类固定：A→1 层 … F→6 层），再选哪个取货口");
            sb.AppendLine("  （任一 / 端口2(4,0) / 端口3(6,0)），");
            sb.AppendLine("  然后在合法货位列表里点一个，或直接输纵向轨道编号 x.x.x 点「按编号校验」。");
            sb.AppendLine("  列表里的位置都过了一遍：规则允许摆、现在没货、而且车只走空格子确实开得到");
            sb.AppendLine("  （单向换轨排也按规则算），所以标「取不出来」的选不了。");
            sb.AppendLine("  点了「下设这份申请」以后，该取货口的货被取走、要补下一件时，生成的就是你指定的");
            sb.AppendLine("  品类，落位也钉在你选的那根轨道上（运行时还会再过一遍“放进去还取得出来”的体检，");
            sb.AppendLine("  不通过就改回自动选位并写日志）。申请单存在 EditorPrefs（键 ShuttleRack.ManualCargoOrder），");
            sb.AppendLine("  用一次就自动清掉；「2-撤销指定货物」可以手动作废。");
            sb.AppendLine();
            sb.AppendLine("十、相关参数在哪里改");
            sb.AppendLine("  Assets/Scripts/CargoLogistics.cs：StorageCost()、SameFamilyNeighbors()、");
            sb.AppendLine("      IsBlockedByStoredCargo()、TryAllocStorageCell()、IsReachableFromLift()、");
            sb.AppendLine("      FirstRackUnitUnclaimed()、BuildInitialLayout()、TryRequestPickup()；");
            sb.AppendLine("  Assets/Scripts/RackGrid.cs：FindPath()（A*，含 blocked 禁行谓词）；");
            sb.AppendLine("  Assets/Scripts/CargoUnit.cs：FamilyColors 六色、Code/LocationCode 编号与库位码；");
            sb.AppendLine("  Assets/Scripts/PalletFactory.cs：调试用木托盘（无托盘模板时自动生成）；");
            sb.AppendLine("  Inspector（ShuttleDirector）：cargoUnitCount、initialPerLevel、initialPerLevelA、");
            sb.AppendLine("      storageLevels、storageRows、outboundHoldTime、recycleDelay、resetPause。");
            return sb.ToString();
        }

        private void OnGUI()
        {
            EditorGUILayout.Space();
            _scroll = EditorGUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));
            EditorGUILayout.TextArea(PolicyText(), GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();

            EditorGUILayout.Space();
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("保存为 10-货物存放逻辑说明.md", GUILayout.Height(24)))
            {
                string root = Directory.GetParent(Application.dataPath).FullName;
                string path = Path.Combine(root, "10-货物存放逻辑说明.md");
                File.WriteAllText(path, PolicyText(), new UTF8Encoding(false));
                EditorUtility.RevealInFinder(path);
            }
            if (GUILayout.Button("复制到剪贴板", GUILayout.Height(24)))
            {
                EditorGUIUtility.systemCopyBuffer = PolicyText();
            }
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.Space();
        }
    }
}

