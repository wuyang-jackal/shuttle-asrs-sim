using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ShuttleRack.EditorTools
{
    /// <summary>
    /// 台阶面 / 车轮接触面 —— “先登记样件，再批量删同类件”的工具。
    ///
    /// 用法：
    ///   1) 在场景里选中“你认为正确的那一类物体”（可以多选，也可以框选一整排）；
    ///   2) 菜单【工具/穿梭车货架/诊断/7-登记选中物体为样件】——只登记、不删除，
    ///      控制台会打印每层匹配到多少个，供你核对；
    ///   3) 核对无误后点【工具/穿梭车货架/诊断/8-按样件删除 2~6 层同类件】——
    ///      会弹确认框，确认后逐个删除（可 Ctrl+Z 整体撤销，并且删除前会自动备份场景文件）。
    ///
    /// 识别规则：不看名字，只看几何特征 —— 网格顶点数相同、本地包围盒尺寸相同（±2cm）、
    /// 本地缩放相同，即认为是“同类件”。
    /// </summary>
    public static class StepSurfaceTools
    {
        private const string MenuRoot = "工具/穿梭车货架/";
        private const string SampleFile = "样件登记.txt";

        /// <summary>一个样件的几何特征。</summary>
        private class Sample
        {
            public string name;
            public int verts;
            public Vector3 size;    // 本地包围盒尺寸 × 缩放（世界尺度）
            public Vector3 scale;   // 本地缩放
        }

        // ==================================================================
        // 7. 登记选中物体为样件（只读，不修改场景）
        // ==================================================================
//         [MenuItem(MenuRoot + "诊断/3-登记选中物体为样件", false, 30)]
        public static void RegisterSelection()
        {
            var sel = Selection.transforms;
            if (sel == null || sel.Length == 0)
            {
                EditorUtility.DisplayDialog("登记样件", "请先在场景里选中要作为“样件”的物体，再点这个菜单。", "好");
                return;
            }

            var samples = new List<Sample>();
            var sb = new StringBuilder();
            sb.AppendLine("# 台阶面样件登记  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("# 格式：顶点数|尺寸x,尺寸y,尺寸z|缩放x,缩放y,缩放z|名字");
            sb.AppendLine("# 删除时按“顶点数 + 尺寸(±2cm) + 缩放”匹配同类件，不看名字。");

            foreach (var t in sel)
            {
                if (t == null) continue;
                int verts;
                Vector3 localSize;
                if (!GetShape(t, out verts, out localSize)) continue;

                Vector3 scale = t.lossyScale;
                Vector3 size = new Vector3(Mathf.Abs(localSize.x * scale.x),
                                           Mathf.Abs(localSize.y * scale.y),
                                           Mathf.Abs(localSize.z * scale.z));

                samples.Add(new Sample { name = t.name, verts = verts, size = size, scale = t.localScale });
                sb.AppendLine(string.Format("{0}|{1:0.00},{2:0.00},{3:0.00}|{4:0.000},{5:0.000},{6:0.000}|{7}",
                    verts, size.x, size.y, size.z, t.localScale.x, t.localScale.y, t.localScale.z, t.name));
            }

            if (samples.Count == 0)
            {
                EditorUtility.DisplayDialog("登记样件", "选中的物体里没有带网格的物体（MeshFilter），没法作为样件。", "好");
                return;
            }

            string path = Path.Combine(ProjectRoot(), SampleFile);
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));

            // ---- 干跑：统计其它楼层能匹配到多少 ----
            var matches = FindMatches(samples, null);
            var byLevel = new Dictionary<int, int>();
            foreach (var m in matches)
            {
                int lv = LevelOf(m.position.y);
                if (lv < 1) continue;
                byLevel[lv] = (byLevel.ContainsKey(lv) ? byLevel[lv] : 0) + 1;
            }

            var report = new StringBuilder();
            report.AppendLine("已登记 " + samples.Count + " 个样件：");
            foreach (var s in samples) report.AppendLine("   " + s.name + "  顶点 " + s.verts +
                "  尺寸 " + Fmt(s.size));
            report.AppendLine();
            report.AppendLine("同类件（不含样件本身）合计 " + matches.Count + " 个：");
            foreach (var kv in byLevel) report.AppendLine("   第 " + kv.Key + " 层：" + kv.Value + " 个");
            report.AppendLine();
            report.AppendLine("样件清单已写入工程根目录：" + SampleFile);
            report.AppendLine("核对无误后，再点【诊断/8-按样件删除 2~6 层同类件】。");

            Debug.Log("[样件登记]\n" + report);
            EditorUtility.DisplayDialog("登记样件（未删除任何物体）", report.ToString(), "好");
        }

        // ==================================================================
        // 8. 按样件删除 2~6 层同类件（可撤销，删除前备份场景）
        // ==================================================================
//         [MenuItem(MenuRoot + "诊断/4-按样件删除 2~6 层同类件", false, 31)]
        public static void DeleteMatches()
        {
            var samples = LoadSamples();
            if (samples.Count == 0)
            {
                EditorUtility.DisplayDialog("删除同类件",
                    "还没登记样件。请先选中正确的那类物体，点【诊断/7-登记选中物体为样件】。", "好");
                return;
            }

            var matches = FindMatches(samples, null);
            var targets = new List<Transform>();
            var byLevel = new Dictionary<int, int>();
            foreach (var m in matches)
            {
                int lv = LevelOf(m.position.y);
                if (lv < 2) continue;                 // 只删 2~6 层
                targets.Add(m);
                byLevel[lv] = (byLevel.ContainsKey(lv) ? byLevel[lv] : 0) + 1;
            }

            if (targets.Count == 0)
            {
                EditorUtility.DisplayDialog("删除同类件", "2~6 层没有匹配到同类件。", "好");
                return;
            }

            var msg = new StringBuilder();
            msg.AppendLine("准备删除 " + targets.Count + " 个物体：");
            foreach (var kv in byLevel) msg.AppendLine("   第 " + kv.Key + " 层：" + kv.Value + " 个");
            msg.AppendLine();
            msg.AppendLine("样件特征：" + Fmt(samples[0].size) + "  顶点 " + samples[0].verts);
            msg.AppendLine();
            msg.AppendLine("删除前会自动备份场景文件，删除后可以 Ctrl+Z 撤销。确定继续吗？");

            if (!EditorUtility.DisplayDialog("确认删除", msg.ToString(), "删除", "取消")) return;

            // ---- 备份场景文件 ----
            string scenePath = SceneManager.GetActiveScene().path;
            string backup = BackupScene(scenePath);

            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("删除台阶面同类件");

            int done = 0;
            foreach (var t in targets)
            {
                if (t == null) continue;
                Undo.DestroyObjectImmediate(t.gameObject);
                done++;
            }

            Undo.CollapseUndoOperations(group);
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            string tail = string.IsNullOrEmpty(backup) ? "（场景备份失败，请自行确认）" : ("场景已备份到：" + backup);
            Debug.Log("[删除同类件] 已删除 " + done + " 个。按 Ctrl+Z 可整体撤销。" + tail);
            EditorUtility.DisplayDialog("删除完成",
                "已删除 " + done + " 个物体。\n\n按 Ctrl+Z 可整体撤销。\n" + tail, "好");
        }

        // ==================================================================
        // 9. 恢复到“最初一个物体都没删”的状态（撤回全部删除）
        // ==================================================================
//         [MenuItem(MenuRoot + "诊断/5-恢复到最初状态（撤回全部删除）", false, 32)]
        public static void RestoreAllRemoved()
        {
            GameObject root = FindPrefabInstanceRoot();
            if (root == null)
            {
                EditorUtility.DisplayDialog("恢复到最初状态", "没找到货架预制体实例根物体。", "好");
                return;
            }

            // 注意：2022.3 里 GetRemovedGameObjects 返回 List<RemovedGameObject>，
            // 其中 assetGameObject 是预制体里的原型物体，instanceGameObject 是场景里那个（已删）。
            var removed = PrefabUtility.GetRemovedGameObjects(root);
            if (removed == null || removed.Count == 0)
            {
                EditorUtility.DisplayDialog("恢复到最初状态", "现在没有被删除的物体，已经是完好的状态。", "好");
                return;
            }

            // 分类统计，便于确认要恢复的到底是什么
            int trans = 0, lon = 0, other = 0;
            foreach (var item in removed)
            {
                GameObject go = item != null ? item.assetGameObject : null;
                if (go == null) continue;
                int verts;
                Vector3 size;
                bool has = GetShape(go.transform, out verts, out size);
                if (has && verts == 2684 && Mathf.Abs(size.x - 0.16f) <= 0.02f) trans++;
                else if (has && verts == 5368) lon++;
                else other++;
            }

            string msg = "被删除的物体共 " + removed.Count + " 个：\n" +
                         "   横向轨道本体（2684）：" + trans + " 个\n" +
                         "   纵向轨道（5368）：" + lon + " 个\n" +
                         "   其它零件：" + other + " 个\n\n" +
                         "恢复后场景就回到“你一个物体都没删”的状态。确定吗？";

            if (!EditorUtility.DisplayDialog("恢复到最初状态", msg, "全部恢复", "取消")) return;

            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("恢复到最初状态");

            int done = 0;
            foreach (var item in removed)
            {
                GameObject go = item != null ? item.assetGameObject : null;
                if (go == null) continue;
                PrefabUtility.RevertRemovedGameObject(root, go, InteractionMode.AutomatedAction);
                done++;
            }
            Undo.CollapseUndoOperations(group);
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            Debug.Log("[恢复到最初状态] 已恢复 " + done + " 个被删物体。");
            EditorUtility.DisplayDialog("恢复完成",
                "已恢复 " + done + " 个被删物体，场景回到最初状态。\n\n可 Ctrl+Z 撤销。", "好");
        }

        // ==================================================================
        // 10. 重新选定横向轨道（把你选中的物体重新命名为 横向轨道P.A）
        // ==================================================================
//         [MenuItem(MenuRoot + "诊断/6-重新选定横向轨道（按选中物体命名）", false, 33)]
        public static void RenameTransverseRails()
        {
            var sel = new List<Transform>();
            foreach (var t in Selection.transforms)
            {
                int v;
                Vector3 s;
                if (t != null && GetShape(t, out v, out s)) sel.Add(t);
            }

            if (sel.Count < 2)
            {
                EditorUtility.DisplayDialog("重新选定横向轨道",
                    "请先在场景里选中“真正的横向轨道”物体（P1、P2 两条排一起选，至少两个），再点这个菜单。", "好");
                return;
            }

            // ---- 按 Z 分成两排：找相邻 Z 之间最大的间隔作为分界 ----
            var byZ = new List<Transform>(sel);
            byZ.Sort((a, b) => a.position.z.CompareTo(b.position.z));
            float maxGap = 0f;
            int split = -1;
            for (int i = 1; i < byZ.Count; i++)
            {
                float gap = byZ[i].position.z - byZ[i - 1].position.z;
                if (gap > maxGap) { maxGap = gap; split = i; }
            }
            if (split <= 0 || maxGap < 1.0f)
            {
                EditorUtility.DisplayDialog("重新选定横向轨道",
                    "没分出两排：选中的物体在 Z 方向上只集中在一条带上。\n\n" +
                    "请把 P1、P2 两条换轨排的物体一起选中（两排 Z 相差约 4.7 米），再试一次。", "好");
                return;
            }

            var row1 = byZ.GetRange(0, split);                 // Z 更小的那排 = P1
            var row2 = byZ.GetRange(split, byZ.Count - split);

            var plan = new List<Transform>();
            var names = new List<string>();
            CollectRow(row1, 1, plan, names);
            CollectRow(row2, 2, plan, names);

            // ---- 预览 ----
            var sb = new StringBuilder();
            sb.AppendLine("将把下面这些物体命名为横向轨道（每个轨位一个）：");
            for (int i = 0; i < plan.Count; i++)
            {
                if (i >= 24) continue;
                sb.AppendLine("   " + names[i] + "  ←  " + plan[i].name +
                    "    x=" + plan[i].position.x.ToString("0.00") +
                    "  z=" + plan[i].position.z.ToString("0.00"));
            }
            if (plan.Count > 24) sb.AppendLine("   …… 共 " + plan.Count + " 个");
            sb.AppendLine();
            sb.AppendLine("P1 排 " + CountPrefix(names, "横向轨道1.") + " 个，P2 排 " +
                          CountPrefix(names, "横向轨道2.") + " 个。");
            sb.AppendLine("命名后可以 Ctrl+Z 撤销。确定吗？");

            if (!EditorUtility.DisplayDialog("重新选定横向轨道", sb.ToString(), "命名", "取消")) return;

            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("重新命名横向轨道");

            for (int i = 0; i < plan.Count; i++)
            {
                Undo.RegisterCompleteObjectUndo(plan[i].gameObject, "重新命名横向轨道");
                plan[i].gameObject.name = names[i];
                EditorUtility.SetDirty(plan[i].gameObject);
            }

            Undo.CollapseUndoOperations(group);
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            Debug.Log("[重新命名横向轨道] 已命名 " + plan.Count + " 个。");
            EditorUtility.DisplayDialog("命名完成",
                "已把 " + plan.Count + " 个物体命名为 横向轨道P.A。\n\n" +
                "现在可以直接 Play，程序会按这些物体建立换轨排。\n" +
                "如果车在换轨排上位置有偏移，告诉我，我调 transverseZShift 或改成按包围盒中心取点。", "好");
        }

        /// <summary>一排里按 X 聚列（每列只留 Z 最小的那个），X 从大到小 = A 从 1 到 9。</summary>
        private static void CollectRow(List<Transform> row, int p, List<Transform> plan, List<string> names)
        {
            row.Sort((a, b) => a.position.x.CompareTo(b.position.x));
            var cols = new List<Transform>();
            float lastX = 0f;
            foreach (var t in row)
            {
                if (cols.Count == 0 || Mathf.Abs(t.position.x - lastX) > 0.45f)
                {
                    cols.Add(t);
                    lastX = t.position.x;
                }
                else if (t.position.z < cols[cols.Count - 1].position.z)
                {
                    cols[cols.Count - 1] = t;       // 同一轨位有两条时，统一取 Z 小的那条
                }
            }

            cols.Sort((a, b) => b.position.x.CompareTo(a.position.x));
            for (int i = 0; i < cols.Count; i++)
            {
                plan.Add(cols[i]);
                names.Add("横向轨道" + p + "." + (i + 1));
            }
        }

        private static int CountPrefix(List<string> names, string prefix)
        {
            int n = 0;
            foreach (var s in names) if (s.StartsWith(prefix)) n++;
            return n;
        }

        /// <summary>找到场景里带“被删子物体”记录的那个预制体实例根（货架模型）。</summary>
        private static GameObject FindPrefabInstanceRoot()
        {
            foreach (var r in SceneManager.GetActiveScene().GetRootGameObjects())
            {
                if (!PrefabUtility.IsPartOfPrefabInstance(r)) continue;
                var removed = PrefabUtility.GetRemovedGameObjects(r);
                if (removed != null && removed.Count > 0) return r;
            }
            return null;
        }

        // ==================================================================
        // 内部实现
        // ==================================================================
        private static List<Transform> FindMatches(List<Sample> samples, List<Transform> exclude)
        {
            var result = new List<Transform>();
            var roots = SceneManager.GetActiveScene().GetRootGameObjects();
            var all = new List<Transform>();
            foreach (var r in roots) Collect(r.transform, all);

            foreach (var t in all)
            {
                if (exclude != null && exclude.Contains(t)) continue;
                int verts;
                Vector3 localSize;
                if (!GetShape(t, out verts, out localSize)) continue;

                Vector3 scale = t.lossyScale;
                Vector3 size = new Vector3(Mathf.Abs(localSize.x * scale.x),
                                           Mathf.Abs(localSize.y * scale.y),
                                           Mathf.Abs(localSize.z * scale.z));

                foreach (var s in samples)
                {
                    if (verts != s.verts) continue;
                    if (Mathf.Abs(size.x - s.size.x) > 0.02f) continue;
                    if (Mathf.Abs(size.y - s.size.y) > 0.02f) continue;
                    if (Mathf.Abs(size.z - s.size.z) > 0.02f) continue;
                    if (Mathf.Abs(t.localScale.x - s.scale.x) > 0.01f) continue;
                    if (Mathf.Abs(t.localScale.y - s.scale.y) > 0.01f) continue;
                    if (Mathf.Abs(t.localScale.z - s.scale.z) > 0.01f) continue;
                    result.Add(t);
                    break;
                }
            }
            return result;
        }

        private static void Collect(Transform t, List<Transform> list)
        {
            list.Add(t);
            for (int i = 0; i < t.childCount; i++) Collect(t.GetChild(i), list);
        }

        /// <summary>取网格顶点数与本地包围盒尺寸；没有网格返回 false。</summary>
        private static bool GetShape(Transform t, out int verts, out Vector3 size)
        {
            verts = 0;
            size = Vector3.zero;

            var mf = t.GetComponent<MeshFilter>();
            Mesh mesh = mf != null ? mf.sharedMesh : null;
            if (mesh == null)
            {
                var smr = t.GetComponent<SkinnedMeshRenderer>();
                if (smr != null) mesh = smr.sharedMesh;
            }
            if (mesh == null) return false;

            verts = mesh.vertexCount;
            size = mesh.bounds.size;
            return true;
        }

        private static List<Sample> LoadSamples()
        {
            var list = new List<Sample>();
            string path = Path.Combine(ProjectRoot(), SampleFile);
            if (!File.Exists(path)) return list;

            foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                var parts = line.Split('|');
                if (parts.Length < 3) continue;

                var s = new Sample();
                if (!int.TryParse(parts[0], out s.verts)) continue;
                s.size = ParseVec3(parts[1]);
                s.scale = ParseVec3(parts[2]);
                s.name = parts.Length > 3 ? parts[3] : "";
                list.Add(s);
            }
            return list;
        }

        private static Vector3 ParseVec3(string text)
        {
            var p = text.Split(',');
            if (p.Length < 3) return Vector3.one;
            float x, y, z;
            float.TryParse(p[0], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out x);
            float.TryParse(p[1], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out y);
            float.TryParse(p[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out z);
            return new Vector3(x, y, z);
        }

        private static string Fmt(Vector3 v)
        {
            return string.Format("{0:0.00} × {1:0.00} × {2:0.00}", v.x, v.y, v.z);
        }

        // ==================================================================
        // 11. 按已命名的 横向轨道P.1 补全其余轨位的命名
        // ==================================================================
//         [MenuItem(MenuRoot + "诊断/7-按样件补全横向轨道命名", false, 34)]
        public static void FillTransverseRails()
        {
            string report;
            var todo = PlanFillTransverse(out report);

            if (!EditorUtility.DisplayDialog("补全横向轨道命名", report, "命名", "取消")) return;
            ApplyFill(todo, false);
        }

        /// <summary>批处理入口：-executeMethod ShuttleRack.EditorTools.StepSurfaceTools.BatchFillRails</summary>
        public static void BatchFillRails()
        {
            // 批处理模式下 Unity 默认开的是空场景，必须先把货架场景打开
            string scenePath = "Assets/Scenes/" + "\u0030\u0030\u0033\u002D\u0033\u53f7" + ".unity";
            if (File.Exists(Path.Combine(ProjectRoot(), scenePath)))
            {
                EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                Debug.Log("[补全横向轨道] 已打开场景：" + scenePath);
            }
            else
            {
                Debug.LogError("[补全横向轨道] 找不到场景：" + scenePath);
            }

            string report;
            var todo = PlanFillTransverse(out report);

            string outPath = Path.Combine(ProjectRoot(), "横向轨道补全报告.txt");
            File.WriteAllText(outPath, report, new UTF8Encoding(false));
            Debug.Log("[补全横向轨道] " + report.Replace("\n", " | "));

            if (todo.Count > 0)
            {
                ApplyFill(todo, true);
                EditorSceneManager.SaveScene(SceneManager.GetActiveScene());
                Debug.Log("[补全横向轨道] 已命名并保存场景：" + todo.Count + " 个。");
            }
            else
            {
                Debug.Log("[补全横向轨道] 没有需要补全的物体。");
            }
        }

        private class FillItem
        {
            public Transform t;
            public string name;
        }

        /// <summary>只算不改：以现有 横向轨道P.A 为样件，找同款物体补全同一排的 A。</summary>
        private static List<FillItem> PlanFillTransverse(out string report)
        {
            var todo = new List<FillItem>();

            var roots = SceneManager.GetActiveScene().GetRootGameObjects();
            var all = new List<Transform>();
            foreach (var r in roots) Collect(r.transform, all);

            // 1) 找出已经命名的横向轨道，按排号分组，取 A=1 的作为样件
            var named = new Dictionary<string, Transform>();
            var rx = new Regex("^" + Regex.Escape("横向轨道") + @"\s*(\d+)\s*\.\s*(\d+)(?:\s*\(\d+\))?$");
            foreach (var t in all)
            {
                var m = rx.Match(t.name);
                if (m.Success) named[m.Groups[1].Value + "_" + m.Groups[2].Value] = t;
            }

            var sb = new StringBuilder();
            sb.AppendLine("已命名：" + named.Count + " 个");
            if (named.Count == 0)
            {
                sb.AppendLine("还没有任何 横向轨道P.A，请先用菜单 10 命名至少一根。");
                report = sb.ToString();
                return todo;
            }

            var rows = new List<int>();
            foreach (var key in named.Keys)
            {
                int p = int.Parse(key.Split('_')[0]);
                if (!rows.Contains(p)) rows.Add(p);
            }
            rows.Sort();

            foreach (int p in rows)
            {
                // 样件：优先取 A=1 的那根
                Transform sample = null;
                if (named.ContainsKey(p + "_1")) sample = named[p + "_1"];
                if (sample == null)
                {
                    foreach (var kv in named)
                        if (kv.Key.StartsWith(p + "_")) { sample = kv.Value; break; }
                }
                if (sample == null) continue;

                int verts;
                Vector3 localSize;
                if (!GetShape(sample, out verts, out localSize))
                {
                    sb.AppendLine("P" + p + "：样件 " + sample.name + " 没有网格，跳过。");
                    continue;
                }
                Vector3 scale = sample.lossyScale;
                Vector3 world = new Vector3(Mathf.Abs(localSize.x * scale.x),
                                            Mathf.Abs(localSize.y * scale.y),
                                            Mathf.Abs(localSize.z * scale.z));
                float sampleZ = sample.position.z;

                // 2) 同款：顶点数相同、尺寸相同、缩放相同、Z 在同一排（±0.9 m）
                var cands = new List<Transform>();
                foreach (var t in all)
                {
                    if (t == sample) continue;
                    if (Mathf.Abs(t.position.z - sampleZ) > 0.9f) continue;
                    int v2;
                    Vector3 s2;
                    if (!GetShape(t, out v2, out s2)) continue;
                    if (v2 != verts) continue;
                    Vector3 w2 = new Vector3(Mathf.Abs(s2.x * t.lossyScale.x),
                                             Mathf.Abs(s2.y * t.lossyScale.y),
                                             Mathf.Abs(s2.z * t.lossyScale.z));
                    if (Mathf.Abs(w2.x - world.x) > 0.02f) continue;
                    if (Mathf.Abs(w2.y - world.y) > 0.02f) continue;
                    if (Mathf.Abs(w2.z - world.z) > 0.02f) continue;
                    if (Mathf.Abs(t.localScale.x - sample.localScale.x) > 0.01f) continue;
                    if (Mathf.Abs(t.localScale.y - sample.localScale.y) > 0.01f) continue;
                    if (Mathf.Abs(t.localScale.z - sample.localScale.z) > 0.01f) continue;
                    cands.Add(t);
                }

                // 3) 按 X 聚成列（0.45 m 内算同一列，取最接近样件 Z 的那条），再按 X 从大到小 = A 从 1 到 9
                cands.Sort((a, b) => a.position.x.CompareTo(b.position.x));
                var cols = new List<Transform>();
                float lastX = 0f;
                foreach (var t in cands)
                {
                    if (cols.Count == 0 || Mathf.Abs(t.position.x - lastX) > 0.45f)
                    {
                        cols.Add(t);
                        lastX = t.position.x;
                    }
                    else if (Mathf.Abs(t.position.z - sampleZ) < Mathf.Abs(cols[cols.Count - 1].position.z - sampleZ))
                    {
                        cols[cols.Count - 1] = t;
                    }
                }
                cols.Add(sample);
                cols.Sort((a, b) => b.position.x.CompareTo(a.position.x));

                // 样件本身可能有一个几乎重合的“孪生件”，只保留一个，避免多出一列
                var uniq = new List<Transform>();
                foreach (var t in cols)
                {
                    if (uniq.Count > 0 && Mathf.Abs(t.position.x - uniq[uniq.Count - 1].position.x) <= 0.45f) continue;
                    uniq.Add(t);
                }
                cols = uniq;

                sb.AppendLine();
                sb.AppendLine("P" + p + " 排：样件 " + sample.name + "（v=" + verts + "，尺寸 " + Fmt(world) +
                              "，z=" + sampleZ.ToString("0.000") + "），同款 " + (cols.Count) + " 个：");
                for (int i = 0; i < cols.Count; i++)
                {
                    int a = i + 1;
                    string want = "横向轨道" + p + "." + a;
                    bool already = cols[i].name == want;
                    sb.AppendLine("   A=" + a + "  x=" + cols[i].position.x.ToString("0.000") +
                                  "  z=" + cols[i].position.z.ToString("0.000") +
                                  "  现名=" + cols[i].name + (already ? "（已是）" : ""));
                    if (!already)
                    {
                        var item = new FillItem();
                        item.t = cols[i];
                        item.name = want;
                        todo.Add(item);
                    }
                }
            }

            sb.AppendLine();
            sb.AppendLine("共需改名 " + todo.Count + " 个。");
            report = sb.ToString();
            return todo;
        }

        private static void ApplyFill(List<FillItem> todo, bool quiet)
        {
            if (todo.Count == 0) return;

            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("补全横向轨道命名");

            foreach (var it in todo)
            {
                Undo.RegisterCompleteObjectUndo(it.t.gameObject, "补全横向轨道命名");
                it.t.gameObject.name = it.name;
                EditorUtility.SetDirty(it.t.gameObject);
            }

            Undo.CollapseUndoOperations(group);
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            if (!quiet)
                EditorUtility.DisplayDialog("补全横向轨道", "已命名 " + todo.Count + " 个物体。\n\n可 Ctrl+Z 撤销。", "好");
        }

        /// <summary>
        /// 批处理入口：重算 transverseZShift 并清掉旧校准。
        /// 原理：每根横向轨道都由左右两根细长台阶面组成，节点应落在两根的中点。
        /// </summary>
        public static void BatchFixTransverseZ()
        {
            string scenePath = "Assets/Scenes/" + "\u0030\u0030\u0033\u002D\u0033\u53f7" + ".unity";
            EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);

            var grid = UnityEngine.Object.FindObjectOfType<RackGrid>();
            if (grid == null)
            {
                Debug.LogError("[横向轴线] 场景里找不到 RackGrid。");
                return;
            }

            var roots = SceneManager.GetActiveScene().GetRootGameObjects();
            var all = new List<Transform>();
            foreach (var r in roots) Collect(r.transform, all);

            var rx = new Regex("^" + Regex.Escape("横向轨道") + @"\s*(\d+)\s*\.\s*(\d+)(?:\s*\(\d+\))?$");
            var sb = new StringBuilder();
            var shifts = new List<float>();

            foreach (var t in all)
            {
                if (!rx.IsMatch(t.name)) continue;

                int verts;
                Vector3 localSize;
                if (!GetShape(t, out verts, out localSize)) continue;
                Vector3 scale = t.lossyScale;
                Vector3 world = new Vector3(Mathf.Abs(localSize.x * scale.x),
                                            Mathf.Abs(localSize.y * scale.y),
                                            Mathf.Abs(localSize.z * scale.z));

                // 找同款、同列（X 相差 <0.1）、Z 相差 0.9~1.3 的另一根台阶面
                float bestD = float.MaxValue;
                float partnerZ = float.NaN;
                foreach (var u in all)
                {
                    if (u == t) continue;
                    if (Mathf.Abs(u.position.x - t.position.x) > 0.6f) continue;
                    float dz = u.position.z - t.position.z;
                    float adz = Mathf.Abs(dz);
                    if (adz < 0.9f || adz > 1.3f) continue;
                    int v2;
                    Vector3 s2;
                    if (!GetShape(u, out v2, out s2)) continue;
                    if (v2 != verts) continue;
                    Vector3 w2 = new Vector3(Mathf.Abs(s2.x * u.lossyScale.x),
                                             Mathf.Abs(s2.y * u.lossyScale.y),
                                             Mathf.Abs(s2.z * u.lossyScale.z));
                    if (Mathf.Abs(w2.y - world.y) > 0.02f) continue;
                    if (Mathf.Abs(w2.z - world.z) > 0.02f) continue;
                    if (adz < bestD) { bestD = adz; partnerZ = u.position.z; }
                }

                if (float.IsNaN(partnerZ))
                {
                    sb.AppendLine(t.name + "  x=" + t.position.x.ToString("0.000") +
                                  "  z=" + t.position.z.ToString("0.000") + "  没找到对侧台阶面");
                    continue;
                }

                float mid = (t.position.z + partnerZ) * 0.5f;
                float shift = mid - t.position.z;
                shifts.Add(shift);
                sb.AppendLine(t.name + "  z=" + t.position.z.ToString("0.000") +
                              "  对侧=" + partnerZ.ToString("0.000") +
                              "  中点=" + mid.ToString("0.000") +
                              "  需要位移=" + shift.ToString("0.000"));
            }

            if (shifts.Count == 0)
            {
                Debug.LogError("[横向轴线] 一根对侧台阶面都没找到。\n" + sb);
                return;
            }

            float sum = 0f;
            foreach (var s in shifts) sum += s;
            float avg = sum / shifts.Count;

            sb.AppendLine();
            sb.AppendLine("共 " + shifts.Count + " 根，平均位移 = " + avg.ToString("0.000") +
                          "；旧 transverseZShift = " + grid.transverseZShift.ToString("0.000") +
                          "，旧校准条数 = " + (grid.transverseCalib == null ? 0 : grid.transverseCalib.Count));

            Undo.RecordObject(grid, "重算横向轴线");
            grid.transverseZShift = avg;
            if (grid.transverseCalib != null) grid.transverseCalib.Clear();
            EditorUtility.SetDirty(grid);
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene());

            File.WriteAllText(Path.Combine(ProjectRoot(), "横向轴线报告.txt"), sb.ToString(), new UTF8Encoding(false));
            Debug.Log("[横向轴线] 新 transverseZShift = " + avg.ToString("0.000") + "，已清空旧校准。");
        }

        /// <summary>
        /// 批处理入口：把现有 横向轨道P.A 按“排 + 列”重新归一化命名（去重、纠正错号）。
        /// </summary>
        public static void BatchNormalizeTransverse()
        {
            string scenePath = "Assets/Scenes/" + "\u0030\u0030\u0033\u002D\u0033\u53f7" + ".unity";
            EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);

            var sb = new StringBuilder();
            int renamed = NormalizeTransverseNames(sb);

            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene());
            File.WriteAllText(Path.Combine(ProjectRoot(), "横向轨道归一化报告.txt"), sb.ToString(), new UTF8Encoding(false));
            Debug.Log("[归一化横向轨道] 完成，改名 " + renamed + " 个。\n" + sb);
        }

        /// <summary>
        /// 工具栏入口：横向轨道去重 —— 每列只保留一根命名为 横向轨道P.A（取 Z 最小的那根），
        /// 同列的另一根改名成 重复件-P-A-k，这样每个轨位名字都唯一，寻路不可能选错一根。
        /// </summary>
//         [MenuItem(MenuRoot + "诊断/8-横向轨道去重（每列只留一根命名）", false, 35)]
        public static void DedupeTransverseRails()
        {
            var sb = new StringBuilder();
            int renamed = NormalizeTransverseNames(sb);

            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene());
            File.WriteAllText(Path.Combine(ProjectRoot(), "横向轨道去重报告.txt"), sb.ToString(), new UTF8Encoding(false));
            Debug.Log("[横向轨道去重]\n" + sb);

            EditorUtility.DisplayDialog("横向轨道去重",
                "改名 " + renamed + " 个（每列只留一根 横向轨道P.A）。\n\n" + sb.ToString() +
                "\n详情也写进了工程根的 横向轨道去重报告.txt。", "好");
        }

        /// <summary>
        /// 真正的归一化逻辑：按“排（Z 间隔 > 1.0）+ 列（X 间隔 > 0.45）”重新编号，
        /// 每列里 Z 最小的那根叫 横向轨道P.A，其余叫 重复件-P-A-k。返回改名的个数。
        /// </summary>
        private static int NormalizeTransverseNames(StringBuilder sb)
        {
            var roots = SceneManager.GetActiveScene().GetRootGameObjects();
            var all = new List<Transform>();
            foreach (var r in roots) Collect(r.transform, all);

            var rx = new Regex("^" + Regex.Escape("横向轨道") + @"\s*(\d+)\s*\.\s*(\d+)(?:\s*\(\d+\))?$");
            var live = new List<Transform>();
            foreach (var t in all) if (rx.IsMatch(t.name)) live.Add(t);

            int renamed = 0;
            sb.AppendLine("现有命名件：" + live.Count + " 个");

            // 按 Z 分排（间隔 > 1.0 视为另一排）
            var byZ = new List<Transform>(live);
            byZ.Sort((a, b) => a.position.z.CompareTo(b.position.z));
            var rowGroups = new List<List<Transform>>();
            foreach (var t in byZ)
            {
                if (rowGroups.Count == 0 ||
                    Mathf.Abs(t.position.z - rowGroups[rowGroups.Count - 1][0].position.z) > 1.0f)
                    rowGroups.Add(new List<Transform>());
                rowGroups[rowGroups.Count - 1].Add(t);
            }

            int p = 0;
            foreach (var group in rowGroups)
            {
                p++;
                // 按 X 聚列
                var byX = new List<Transform>(group);
                byX.Sort((a, b) => a.position.x.CompareTo(b.position.x));
                var cols = new List<List<Transform>>();
                foreach (var t in byX)
                {
                    if (cols.Count == 0 ||
                        Mathf.Abs(t.position.x - cols[cols.Count - 1][0].position.x) > 0.45f)
                        cols.Add(new List<Transform>());
                    cols[cols.Count - 1].Add(t);
                }

                cols.Sort((a, b) => b[0].position.x.CompareTo(a[0].position.x));   // X 大 = A 小
                sb.AppendLine("第 " + p + " 排：z≈" + group[0].position.z.ToString("0.000") +
                              "，聚出 " + cols.Count + " 列");

                for (int i = 0; i < cols.Count; i++)
                {
                    int a = i + 1;
                    string want = "横向轨道" + p + "." + a;

                    // 同一列里往往有左右两根台阶面（X 相同、Z 差约 1.02）。固定把 Z 最小的那根当锚点：
                    // 这样节点 Z = 锚点 Z + transverseZShift 一定落在两条台阶面正中；
                    // 否则排序不定，万一选了对侧那根，节点就会整体偏一根（1 米多），车会开到货架里去。
                    cols[i].Sort((a1, b1) => a1.position.z.CompareTo(b1.position.z));

                    for (int k = 0; k < cols[i].Count; k++)
                    {
                        var t = cols[i][k];
                        string target = (k == 0) ? want : "重复件-" + p + "-" + a + "-" + k;
                        if (t.name == target) continue;
                        Undo.RegisterCompleteObjectUndo(t.gameObject, "归一化横向轨道");
                        sb.AppendLine("   " + t.name + "  →  " + target +
                                      "  x=" + t.position.x.ToString("0.000"));
                        t.gameObject.name = target;
                        EditorUtility.SetDirty(t.gameObject);
                        renamed++;
                    }
                }
            }

            return renamed;
        }

        /// <summary>按世界高度粗分楼层：第 1 层≈-0.1，往上每层约 1.5 米。</summary>
        private static int LevelOf(float y)
        {
            if (y < 0.5f) return 1;
            return Mathf.Max(2, Mathf.RoundToInt((y - 1.3f) / 1.45f) + 2);
        }

        // ==================================================================
        // 12. 删除 2~6 层的“横向轨道贴面（膜）”  —— 与第 1 层用户手动删掉的那批同款
        //     特征：网格顶点 2684，世界尺寸 0.160 × 1.320 × 0.190（不看名字、不看缩放）
        //     两个入口：BatchScanFilms 只扫描出报告；BatchDeleteFilms 扫描 + 备份 + 删除 + 保存
        // ==================================================================
        private const int FilmVerts = 2684;
        private static readonly Vector3 FilmSize = new Vector3(0.160f, 1.320f, 0.190f);

        /// <summary>批处理入口（只扫描，不改场景）：-executeMethod ShuttleRack.EditorTools.StepSurfaceTools.BatchScanFilms</summary>
        public static void BatchScanFilms() { RunFilmJob(false); }

        /// <summary>批处理入口（扫描 + 备份 + 删除 + 保存）：-executeMethod ShuttleRack.EditorTools.StepSurfaceTools.BatchDeleteFilms</summary>
        public static void BatchDeleteFilms() { RunFilmJob(true); }

        private static void RunFilmJob(bool doDelete)
        {
            const string scenePath = "Assets/Scenes/\u0030\u0030\u0033\u002D\u0033\u53f7.unity";
            Scene sc = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            if (!sc.IsValid())
            {
                Debug.LogError("[台阶面] 打不开场景：" + scenePath);
                return;
            }

            var all = new List<Transform>();
            foreach (var r in sc.GetRootGameObjects()) Collect(r.transform, all);

            var byLevel = new Dictionary<int, List<Transform>>();
            int scanned = 0;
            foreach (var t in all)
            {
                int verts; Vector3 localSize;
                if (!GetShape(t, out verts, out localSize)) continue;
                if (verts != FilmVerts) continue;

                Vector3 s = t.lossyScale;
                Vector3 size = new Vector3(Mathf.Abs(localSize.x * s.x),
                                           Mathf.Abs(localSize.y * s.y),
                                           Mathf.Abs(localSize.z * s.z));
                if (Mathf.Abs(size.x - FilmSize.x) > 0.02f) continue;
                if (Mathf.Abs(size.y - FilmSize.y) > 0.02f) continue;
                if (Mathf.Abs(size.z - FilmSize.z) > 0.02f) continue;

                scanned++;
                int lv = LevelOf(t.position.y);
                if (lv < 2) continue;
                if (!byLevel.ContainsKey(lv)) byLevel[lv] = new List<Transform>();
                byLevel[lv].Add(t);
            }

            var sb = new StringBuilder();
            sb.AppendLine("台阶面（横向轨道贴面）扫描报告 —— " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("识别规则：网格顶点 = " + FilmVerts + "，世界尺寸 = " + Fmt(FilmSize) + "（±0.02），不看名字");
            sb.AppendLine("场景：" + scenePath + "    全场景同类件共 " + scanned + " 个");
            sb.AppendLine();

            int total = 0;
            var ordered = new List<int>(byLevel.Keys);
            ordered.Sort();
            foreach (int lv in ordered)
            {
                var list = byLevel[lv];
                total += list.Count;

                float minX = float.MaxValue, maxX = float.MinValue;
                float minZ = float.MaxValue, maxZ = float.MinValue;
                float minY = float.MaxValue, maxY = float.MinValue;
                foreach (var t in list)
                {
                    var p = t.position;
                    minX = Mathf.Min(minX, p.x); maxX = Mathf.Max(maxX, p.x);
                    minZ = Mathf.Min(minZ, p.z); maxZ = Mathf.Max(maxZ, p.z);
                    minY = Mathf.Min(minY, p.y); maxY = Mathf.Max(maxY, p.y);
                }

                sb.AppendLine("第 " + lv + " 层：" + list.Count + " 个");
                sb.AppendLine(string.Format("    X {0:F3} ~ {1:F3}    Y {2:F3} ~ {3:F3}    Z {4:F3} ~ {5:F3}",
                    minX, maxX, minY, maxY, minZ, maxZ));
                int show = Mathf.Min(5, list.Count);
                for (int i = 0; i < show; i++)
                    sb.AppendLine(string.Format("    · {0,-24} {1}", list[i].name, list[i].position.ToString("F3")));
                if (list.Count > show) sb.AppendLine("    · …（其余 " + (list.Count - show) + " 个）");
                sb.AppendLine();
            }
            sb.AppendLine("2~6 层合计：" + total + " 个");

            string report = Path.Combine(ProjectRoot(), "台阶面删除报告-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
            File.WriteAllText(report, sb.ToString(), new UTF8Encoding(false));
            Debug.Log("[台阶面] " + sb + "\n报告：" + report);

            if (!doDelete)
            {
                Debug.Log("[台阶面] 只扫描，没有改动场景。");
                return;
            }

            if (total == 0) { Debug.LogWarning("[台阶面] 没有可删的。"); return; }

            string backup = BackupScene(scenePath);

            int done = 0;
            foreach (int lv in ordered)
                foreach (var t in byLevel[lv])
                {
                    if (t == null) continue;
                    Undo.DestroyObjectImmediate(t.gameObject);
                    done++;
                }

            EditorSceneManager.MarkSceneDirty(sc);
            EditorSceneManager.SaveScene(sc);
            Debug.Log("[台阶面] 已删除 " + done + " 个并保存场景。备份：" + backup + "\n报告：" + report);
        }

        private static string ProjectRoot()
        {
            return Directory.GetParent(Application.dataPath).FullName;
        }

        /// <summary>把当前场景文件复制一份到 _改前备份，返回备份路径。</summary>
        private static string BackupScene(string scenePath)
        {
            try
            {
                if (string.IsNullOrEmpty(scenePath)) return null;
                string src = Path.Combine(ProjectRoot(), scenePath);
                if (!File.Exists(src)) return null;

                string dir = Path.Combine(ProjectRoot(), "_改前备份");
                Directory.CreateDirectory(dir);
                string dst = Path.Combine(dir, "场景-删除前-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".unity");
                File.Copy(src, dst, false);
                return dst;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[删除同类件] 备份场景失败：" + e.Message);
                return null;
            }
        }
    }
}
