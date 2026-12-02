// 补全纵向轨道列1（A=1）第3~6层缺失的结构
//
// 判据（实测）：
//   1) 第1、2层里「列1」与「列2」同名轨道的世界包围盒中心差是恒定平移，实测 (1.8798, -0.0074, 0.0237)，9 组完全一致；
//   2) 列1 第3~6层无任何 5368v 轨道 / 68v 跑轮台阶面 / 48v 支撑长梁，只剩 24v 细条与空物体；
//   3) 列2 第3~6层结构齐全（第3层每个位置被历史工具重复复制成 3 份）。
// 做法：把「列1 第2层」的每个货位单元原样复制到第3~6层，位置用同行位移
//       dt(b,c) = 列2 轨道(b,c)中心 - 列2 轨道(b,2)中心 平移，因此逐层结构与第1、2层完全一致。
//
// 用法：工具/穿梭车货架/补全/1-预览（只写日志） 2-执行并保存场景 3-删除补全件（还原）
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace RackFill
{
    public static class RailFillTools
    {
        const string MenuRoot = "\u5DE5\u5177/\u7A7F\u68AD\u8F66\u8D27\u67B6/\u8865\u5168/";
        const string ScenePath = "Assets/Scenes/003-3\u53F7.unity";
        const string LogName = "\u8865\u5168\u5217\u0031\u8F68\u9053\u65E5\u5FD7.txt";
        const int RailVerts = 5368;
        const int PlateVerts = 68;
        const int BeamVerts = 48;
        const int SliverVerts = 8;
        const float CellYLow = 0.45f;   // 相对第2层轨道中心的向下搜索范围
        const float CellYHigh = 0.35f;
        const float CellXHalf = 1.00f;

        static readonly Regex RailRx = new Regex("^\u7EB5\u5411\u8F68\u9053(\\d+)\\.(\\d+)\\.(\\d+)$");
        static readonly Regex FilledRx = new Regex("^(\u7EB5\u5411\u8F68\u9053|\u53F0\u9636\u9762|\u6A2A\u6881|\u8D34\u7247)1\\.[1-5]\\.[3-6](_\\d+)?$");
        static readonly string RailPrefix = "\u7EB5\u5411\u8F68\u9053";
        static readonly string PlatePrefix = "\u53F0\u9636\u9762";
        static readonly string BeamPrefix = "\u6A2A\u6881";
        static readonly string SliverPrefix = "\u8D34\u7247";

        class Piece
        {
            public Transform tf;
            public int verts;
            public int a, b, c;
            public Vector3 center;
        }

        class Plan
        {
            public Transform src;
            public string name;
            public Vector3 pos;
            public int cell;
            public int layer;
        }

        // ---------------------------------------------------------------- menu
//         [MenuItem(MenuRoot + "1-\u9884\u89C8\u8865\u5168\u65B9\u6848", false, 70)]
        static void MenuPreview() { Run(false); }

//         [MenuItem(MenuRoot + "2-\u6267\u884C\u8865\u5168\u5E76\u4FDD\u5B58\u573A\u666F", false, 71)]
        static void MenuApply()
        {
            if (!EditorUtility.DisplayDialog("\u8865\u5168\u5217\u0031\u8F68\u9053",
                "\u5C06\u4E3A\u7EB5\u5411\u8F68\u9053\u5217\u0031\u7684\u7B2C3~6\u5C42\u65B0\u5EFA\u7F3A\u5931\u7684\u8F68\u9053\u7ED3\u6784\u5E76\u4FDD\u5B58\u573A\u666F\u3002", "\u6267\u884C", "\u53D6\u6D88"))
                return;
            Run(true);
        }

//         [MenuItem(MenuRoot + "3-\u5220\u9664\u8865\u5168\u4EF6\uFF08\u8FD8\u539F\uFF09", false, 72)]
        static void MenuRemove()
        {
            if (!EditorUtility.DisplayDialog("\u5220\u9664\u8865\u5168\u4EF6",
                "\u5220\u9664 1.B.3~6 \u7684\u8F68\u9053/\u53F0\u9636\u9762/\u6A2A\u6881/\u8D34\u7247\u8865\u5168\u4EF6\uFF0C\u8FD8\u539F\u573A\u666F\u3002", "\u5220\u9664", "\u53D6\u6D88"))
                return;
            RemoveFilled(true);
        }

        // ---------------------------------------------------------------- batch
        public static void BatchFill() { Batch(true); }
        public static void BatchPreview() { Batch(false); }

        static void Batch(bool apply)
        {
            try { Run(apply); }
            catch (Exception e)
            {
                var sb = new StringBuilder();
                sb.AppendLine("[FATAL] " + e);
                Flush(sb);
                throw;
            }
        }

        // ---------------------------------------------------------------- core
        static void Run(bool apply)
        {
            var sb = new StringBuilder();
            var scene = EnsureScene();
            sb.AppendLine("scene = " + scene.path + "  (apply=" + apply + ")");

            var all = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            sb.AppendLine("transforms = " + all.Length);

            var byKey = new Dictionary<string, Piece>();
            var rails = new List<Piece>();
            foreach (var t in all)
            {
                var m = RailRx.Match(t.name);
                if (!m.Success) continue;
                int v = Verts(t);
                if (v != RailVerts) continue;
                var r = t.GetComponent<Renderer>();
                if (r == null) continue;
                var p = new Piece
                {
                    tf = t, verts = v, center = r.bounds.center,
                    a = int.Parse(m.Groups[1].Value),
                    b = int.Parse(m.Groups[2].Value),
                    c = int.Parse(m.Groups[3].Value)
                };
                rails.Add(p);
                string k = p.a + "_" + p.b + "_" + p.c;
                if (!byKey.ContainsKey(k)) byKey[k] = p;
            }
            sb.AppendLine("rails found = " + rails.Count);
            if (rails.Count == 0) { sb.AppendLine("[ABORT] \u573A\u666F\u91CC\u6CA1\u6709\u8F68\u9053\uFF0C\u8BF7\u5148\u6253\u5F00 " + ScenePath); Flush(sb); return; }

            // ---- 1) 列2 -> 列1 的恒定平移
            var dxs = new List<float>(); var dys = new List<float>(); var dzs = new List<float>();
            for (int c = 1; c <= 2; c++)
                for (int b = 0; b <= 5; b++)
                {
                    if (!byKey.ContainsKey("1_" + b + "_" + c) || !byKey.ContainsKey("2_" + b + "_" + c)) continue;
                    dxs.Add(byKey["1_" + b + "_" + c].center.x - byKey["2_" + b + "_" + c].center.x);
                    dys.Add(byKey["1_" + b + "_" + c].center.y - byKey["2_" + b + "_" + c].center.y);
                    dzs.Add(byKey["1_" + b + "_" + c].center.z - byKey["2_" + b + "_" + c].center.z);
                }
            if (dxs.Count < 6) { sb.AppendLine("[ABORT] \u5217\u0031/\u5217\u0032 \u7B2C1~2\u5C42\u540C\u540D\u8F68\u9053\u914D\u5BF9\u4E0D\u591F\u3002"); Flush(sb); return; }
            float dx = Median(dxs), dy = Median(dys), dz = Median(dzs);
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "delta(col2->col1) = ({0:F4},{1:F4},{2:F4})  maxDev=({3:F4},{4:F4},{5:F4})  n={6}",
                dx, dy, dz, MaxAbsDev(dxs, dx), MaxAbsDev(dys, dy), MaxAbsDev(dzs, dz), dxs.Count));

            // ---- 2) 逐行位移 dt(b,c) = 列2(b,c) - 列2(b,2)，直接用列2 的真实层高变化
            var dt = new Dictionary<string, Vector3>();
            for (int b = 1; b <= 5; b++)
            {
                if (!byKey.ContainsKey("2_" + b + "_2")) { sb.AppendLine("  ! \u7F3A\u5217\u0032\u7B2C2\u5C42\u8F68\u9053 2." + b + ".2\uFF0C\u8BE5\u884C\u8DF3\u8FC7"); continue; }
                var baseP = byKey["2_" + b + "_2"];
                for (int c = 3; c <= 6; c++)
                {
                    if (!byKey.ContainsKey("2_" + b + "_" + c)) { sb.AppendLine("  ! \u7F3A\u5217\u00322." + b + "." + c); continue; }
                    dt[b + "_" + c] = byKey["2_" + b + "_" + c].center - baseP.center;
                }
            }

            // ---- 3) 列1 第2层各货位单元（轨道 + 台阶面/长梁/贴片）
            var cellCenter = new Dictionary<int, Vector3>();
            var cellRail = new Dictionary<int, Piece>();
            for (int b = 1; b <= 5; b++)
            {
                Piece p = null;
                if (byKey.ContainsKey("1_" + b + "_2")) p = byKey["1_" + b + "_2"];
                else if (byKey.ContainsKey("1_" + b + "_1")) p = byKey["1_" + b + "_1"];
                if (p == null) { sb.AppendLine("  ! \u5217\u0031 \u6CA1\u6709 B" + b + " \u7B2C1/2\u5C42\u8F68\u9053\uFF0C\u65E0\u6CD5\u53D6\u6A21\u677F"); continue; }
                cellRail[b] = p;
                cellCenter[b] = p.center;
            }
            if (cellCenter.Count == 0) { sb.AppendLine("[ABORT] \u5217\u0031 \u53D6\u4E0D\u5230\u6A21\u677F\u3002"); Flush(sb); return; }

            float yLo = float.MaxValue, yHi = float.MinValue, zLo = float.MaxValue, zHi = float.MinValue;
            foreach (var cc in cellCenter.Values)
            {
                yLo = Mathf.Min(yLo, cc.y); yHi = Mathf.Max(yHi, cc.y);
                zLo = Mathf.Min(zLo, cc.z); zHi = Mathf.Max(zHi, cc.z);
            }
            float yMin = yLo - CellYLow, yMax = yHi + CellYHigh;

            // 收集列1 第2层货位内的结构件（轨道 5368v / 台阶面 68v / 长梁 48v / 贴片 8v）
            var srcByCell = new Dictionary<int, List<Piece>>();
            for (int b = 1; b <= 5; b++) srcByCell[b] = new List<Piece>();
            int skippedBand = 0;
            foreach (var t in all)
            {
                int v = Verts(t);
                if (v != RailVerts && v != PlateVerts && v != BeamVerts && v != SliverVerts) continue;
                var rm = RailRx.Match(t.name);
                bool isRail = rm.Success;
                if (isRail && int.Parse(rm.Groups[1].Value) != 1) continue;   // 只要列1 的轨道
                var r = t.GetComponent<Renderer>();
                if (r == null) continue;
                var ctr = r.bounds.center;
                if (ctr.y < yMin || ctr.y > yMax) continue;                    // 限定在第2层这一带
                int bestB = 0; float bestD = float.MaxValue;
                for (int b = 1; b <= 5; b++)
                {
                    if (!cellCenter.ContainsKey(b)) continue;
                    var cc = cellCenter[b];
                    float dxAbs = Mathf.Abs(ctr.x - cc.x);
                    if (dxAbs > CellXHalf) continue;
                    float d = dxAbs * 1.0f + Mathf.Abs(ctr.z - cc.z) * 1.0f + Mathf.Abs(ctr.y - cc.y) * 0.5f;
                    if (d < bestD) { bestD = d; bestB = b; }
                }
                if (bestB == 0) { skippedBand++; continue; }
                if (isRail && cellRail.ContainsKey(bestB) && cellRail[bestB].tf != t) continue; // 同格只取模板轨道
                srcByCell[bestB].Add(new Piece { tf = t, verts = v, center = ctr, a = 1, b = bestB });
            }
            sb.AppendLine("band skipped = " + skippedBand);
            int srcCount = 0;
            for (int b = 5; b >= 1; b--)
            {
                var list = srcByCell[b];
                list.Sort((x, y) => x.tf.name.CompareTo(y.tf.name));
                srcCount += list.Count;
                var desc = new List<string>();
                foreach (var q in list) desc.Add(PartTag(q.verts) + ":" + q.tf.name);
                sb.AppendLine("  cell B" + b + " (" + list.Count + " pcs) " + string.Join(", ", desc.ToArray()));
            }
            sb.AppendLine("source pieces = " + srcCount);

            // ---- 4) 生成计划
            var existing = new HashSet<string>();
            foreach (var t in all) existing.Add(t.name);
            var plan = new List<Plan>();
            Transform host = cellRail.Count > 0 ? cellRail[1].tf.parent : null;

            for (int c = 3; c <= 6; c++)
                for (int b = 5; b >= 1; b--)
                {
                    string key = b + "_" + c;
                    if (!dt.ContainsKey(key)) continue;
                    if (!srcByCell.ContainsKey(b) || srcByCell[b].Count == 0) continue;
                    if (existing.Contains(RailPrefix + "1." + b + "." + c))
                    {
                        sb.AppendLine("  \u5DF2\u5B58\u5728\uFF0C\u8DF3\u8FC7 1." + b + "." + c);
                        continue;   // 该货位已有轨道：视为已补全，避免重复执行时叠加副本
                    }
                    var shift = dt[key];
                    foreach (var q in srcByCell[b])
                    {
                        string baseName = PartName(q.verts) + "1." + b + "." + c;
                        string nm = baseName;
                        int idx = 1;
                        while (existing.Contains(nm)) { idx++; nm = baseName + "_" + idx; }
                        plan.Add(new Plan { src = q.tf, name = nm, pos = q.tf.position + shift, cell = b, layer = c });
                        existing.Add(nm);
                    }
                }

            sb.AppendLine("plan = " + plan.Count + " objects");
            foreach (var pl in plan)
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  PLAN {0,-14} <- {1,-16} @({2:F3},{3:F3},{4:F3})  cell={5} layer={6}",
                    pl.name, pl.src.name, pl.pos.x, pl.pos.y, pl.pos.z, pl.cell, pl.layer));

            var created = new List<GameObject>();
            if (apply)
            {
                foreach (var pl in plan)
                {
                    var go = MakeCopy(pl.src, pl.name, pl.pos, host);
                    if (go != null) created.Add(go);
                }
                sb.AppendLine("created = " + created.Count);
            }

            // ---- 5) 验收
            sb.AppendLine("=== verify (\u6BCF\u5C42\u540C\u540D\u8F68\u9053 + \u8BE5\u4F4D\u7684\u53F0\u9636\u9762/\u957F\u6881) ===");
            var after = new Dictionary<string, Piece>();
            var allAfter = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            foreach (var t in allAfter)
            {
                var m = RailRx.Match(t.name);
                if (!m.Success || Verts(t) != RailVerts) continue;
                var r = t.GetComponent<Renderer>();
                if (r == null) continue;
                string k = m.Groups[1].Value + "_" + m.Groups[2].Value + "_" + m.Groups[3].Value;
                if (!after.ContainsKey(k)) after[k] = new Piece { tf = t, verts = RailVerts, center = r.bounds.center };
            }
            int miss = 0;
            for (int c = 1; c <= 6; c++)
                for (int b = 5; b >= 1; b--)
                {
                    string k = "1_" + b + "_" + c;
                    if (!after.ContainsKey(k)) { sb.AppendLine("  \u7F3A 1." + b + "." + c); miss++; continue; }
                    var p = after[k];
                    var cnt = CountParts(p, allAfter);
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "  OK 1.{0}.{1} @({2:F3},{3:F3},{4:F3})  \u53F0\u9636\u9762={5} \u957F\u6881={6}", b, c,
                        p.center.x, p.center.y, p.center.z, cnt[0], cnt[1]));
                }
            sb.AppendLine("missing rails = " + miss);

            // 分层结构统计（列1 带内，按最近层归并）
            var layerY = new Dictionary<int, float>();
            for (int c = 1; c <= 6; c++)
            {
                float sum = 0f; int n = 0;
                for (int b = 1; b <= 5; b++)
                {
                    string k = "1_" + b + "_" + c;
                    if (!after.ContainsKey(k)) continue;
                    sum += after[k].center.y; n++;
                }
                if (n > 0) layerY[c] = sum / n;
            }
            sb.AppendLine("=== 分层结构统计（列1 带内 x 1.5~2.8）===");
            for (int c = 1; c <= 6; c++)
            {
                if (!layerY.ContainsKey(c)) { sb.AppendLine("  L" + c + ": (\u65E0\u8F68\u9053)"); continue; }
                float yc = layerY[c];
                int railN = 0, plateN = 0, beamN = 0, sliverN = 0, otherN = 0;
                foreach (var t in allAfter)
                {
                    var rr = t.GetComponent<Renderer>();
                    if (rr == null) continue;
                    var ctr = rr.bounds.center;
                    if (ctr.x < 1.5f || ctr.x > 2.8f) continue;
                    if (ctr.y < yc - 0.55f || ctr.y > yc + 0.45f) continue;
                    int v = Verts(t);
                    if (v == RailVerts) railN++;
                    else if (v == PlateVerts) plateN++;
                    else if (v == BeamVerts) beamN++;
                    else if (v == SliverVerts) sliverN++;
                    else otherN++;
                }
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  L{0}: y={1:F3}  轨道={2} 台阶面={3} 长梁={4} 贴片={5} 其它={6}",
                    c, yc, railN, plateN, beamN, sliverN, otherN));
            }

            if (apply && created.Count > 0)
            {
                EditorSceneManager.MarkSceneDirty(scene);
                EditorSceneManager.SaveScene(scene, ScenePath);
                sb.AppendLine("scene saved -> " + ScenePath);
            }
            Flush(sb);
        }

        static int[] CountParts(Piece rail, Transform[] all)
        {
            int plate = 0, beam = 0;
            foreach (var t in all)
            {
                int v = Verts(t);
                if (v != PlateVerts && v != BeamVerts) continue;
                var r = t.GetComponent<Renderer>();
                if (r == null) continue;
                var d = r.bounds.center - rail.center;
                if (Mathf.Abs(d.x) > CellXHalf || Mathf.Abs(d.z) > 0.85f) continue;
                if (d.y > 0.10f || d.y < -0.35f) continue;
                if (v == PlateVerts) plate++; else beam++;
            }
            return new int[] { plate, beam };
        }

        static void RemoveFilled(bool save)
        {
            var sb = new StringBuilder();
            var scene = EnsureScene();
            var victims = new List<GameObject>();
            foreach (var t in UnityEngine.Object.FindObjectsOfType<Transform>(true))
                if (FilledRx.IsMatch(t.name)) victims.Add(t.gameObject);
            sb.AppendLine("\u5220\u9664\u8865\u5168\u4EF6 " + victims.Count + " \u4E2A");
            foreach (var go in victims)
            {
                sb.AppendLine("  - " + go.name);
                UnityEngine.Object.DestroyImmediate(go);
            }
            if (save && victims.Count > 0)
            {
                EditorSceneManager.MarkSceneDirty(scene);
                EditorSceneManager.SaveScene(scene, ScenePath);
                sb.AppendLine("scene saved.");
            }
            Flush(sb);
        }

        // ---------------------------------------------------------------- X 型连接件
//         [MenuItem(MenuRoot + "4-\u8865\u7B2C1\u5217\u7B2C3~6\u5C42\u7684X\u578B\u8FDE\u63A5\u4EF6", false, 73)]
        static void MenuX()
        {
            if (!EditorUtility.DisplayDialog("X \u578B\u8FDE\u63A5\u4EF6",
                "\u628A\u5217\u0031\u7B2C2\u5C42\u5404\u8D27\u4F4D\u91CC\u7684 X \u578B\u8FDE\u63A5\u4EF6\u590D\u5236\u5230\u7B2C3~6\u5C42\u7684\u5BF9\u5E94\u4F4D\u7F6E\uFF0C\u5E76\u4FDD\u5B58\u573A\u666F\u3002", "\u6267\u884C", "\u53D6\u6D88"))
                return;
            XFill(true);
        }

        public static void BatchXFill() { XFill(true); }
        public static void BatchXPreview() { XFill(false); }

        static void XFill(bool apply)
        {
            var sb = new StringBuilder();
            var scene = EnsureScene();
            var all = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            var byKey = new Dictionary<string, Piece>();
            foreach (var t in all)
            {
                var m = RailRx.Match(t.name);
                if (!m.Success || Verts(t) != RailVerts) continue;
                var r = t.GetComponent<Renderer>();
                if (r == null) continue;
                string k = int.Parse(m.Groups[1].Value) + "_" + int.Parse(m.Groups[2].Value) + "_" + int.Parse(m.Groups[3].Value);
                if (!byKey.ContainsKey(k))
                    byKey[k] = new Piece { tf = t, verts = RailVerts, center = r.bounds.center };
            }
            sb.AppendLine("scene = " + scene.path + "  (apply=" + apply + ")  rails=" + byKey.Count);

            var cellCenter = new Dictionary<int, Vector3>();
            for (int b = 1; b <= 5; b++)
            {
                if (byKey.ContainsKey("1_" + b + "_2")) cellCenter[b] = byKey["1_" + b + "_2"].center;
                else if (byKey.ContainsKey("1_" + b + "_1")) cellCenter[b] = byKey["1_" + b + "_1"].center;
            }

            var dt = new Dictionary<string, Vector3>();
            for (int b = 1; b <= 5; b++)
            {
                if (!byKey.ContainsKey("2_" + b + "_2")) continue;
                var baseP = byKey["2_" + b + "_2"].center;
                for (int c = 3; c <= 6; c++)
                    if (byKey.ContainsKey("2_" + b + "_" + c))
                        dt[b + "_" + c] = byKey["2_" + b + "_" + c].center - baseP;
            }
            if (cellCenter.Count == 0 || dt.Count == 0) { sb.AppendLine("[ABORT] \u7F3A\u6A21\u677F\u6216\u7F3A\u5217\u0032\u5C42\u8F68\u9053\u3002"); Flush(sb); return; }

            float yLo = float.MaxValue, yHi = float.MinValue;
            foreach (var v in cellCenter.Values) { yLo = Mathf.Min(yLo, v.y); yHi = Mathf.Max(yHi, v.y); }

            // 源件：24 顶点、水平投影近方形的薄板（size.z≈0.077 的细长条各层都有，要排除）
            var srcByCell = new Dictionary<int, List<Piece>>();
            for (int b = 1; b <= 5; b++) srcByCell[b] = new List<Piece>();
            foreach (var t in all)
            {
                if (Verts(t) != 24) continue;
                var r = t.GetComponent<Renderer>();
                if (r == null) continue;
                var ctr = r.bounds.center;
                if (ctr.y < yLo - CellYLow || ctr.y > yHi + CellYHigh) continue;
                if (r.bounds.size.z <= 0.5f) continue;
                int bestB = 0; float bestD = float.MaxValue;
                for (int b = 1; b <= 5; b++)
                {
                    if (!cellCenter.ContainsKey(b)) continue;
                    var cc = cellCenter[b];
                    if (Mathf.Abs(ctr.x - cc.x) > CellXHalf) continue;
                    float dz = Mathf.Abs(ctr.z - cc.z);
                    if (dz > 1.60f) continue;
                    if (dz < bestD) { bestD = dz; bestB = b; }
                }
                if (bestB == 0) continue;
                srcByCell[bestB].Add(new Piece { tf = t, verts = 24, center = ctr, a = 1, b = bestB });
            }
            int srcCount = 0;
            for (int b = 5; b >= 1; b--)
            {
                srcByCell[b].Sort((x, y) => x.tf.name.CompareTo(y.tf.name));
                srcCount += srcByCell[b].Count;
                var desc = new List<string>();
                foreach (var q in srcByCell[b])
                    desc.Add(string.Format(CultureInfo.InvariantCulture, "{0}@({1:F3},{2:F3})", q.tf.name, q.center.x, q.center.z));
                sb.AppendLine("  cell B" + b + " (" + srcByCell[b].Count + " pcs) " + string.Join(", ", desc.ToArray()));
            }
            sb.AppendLine("source X pieces = " + srcCount);

            var existing = new HashSet<string>();
            foreach (var t in all) existing.Add(t.name);
            var plan = new List<Plan>();
            Transform host = byKey.ContainsKey("1_1_2") ? byKey["1_1_2"].tf.parent : null;
            for (int c = 3; c <= 6; c++)
                for (int b = 5; b >= 1; b--)
                {
                    if (!dt.ContainsKey(b + "_" + c) || srcByCell[b].Count == 0) continue;
                    string baseName = "\u0058\u8FDE\u63A5\u4EF6" + "1." + b + "." + c;
                    if (existing.Contains(baseName)) { sb.AppendLine("  \u5DF2\u5B58\u5728\uFF0C\u8DF3\u8FC7 " + baseName); continue; }
                    int n = 0;
                    foreach (var q in srcByCell[b])
                    {
                        n++;
                        string nm = (n == 1) ? baseName : baseName + "_" + n;
                        plan.Add(new Plan { src = q.tf, name = nm, pos = q.tf.position + dt[b + "_" + c], cell = b, layer = c });
                        existing.Add(nm);
                    }
                }
            sb.AppendLine("plan = " + plan.Count);
            foreach (var pl in plan)
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  PLAN {0,-16} <- {1,-16} @({2:F3},{3:F3},{4:F3})  cell={5} layer={6}",
                    pl.name, pl.src.name, pl.pos.x, pl.pos.y, pl.pos.z, pl.cell, pl.layer));

            if (apply)
            {
                int made = 0;
                foreach (var pl in plan) if (MakeCopy(pl.src, pl.name, pl.pos, host) != null) made++;
                sb.AppendLine("created = " + made);
            }

            sb.AppendLine("=== \u9010\u5C42 X \u4EF6\u7EDF\u8BA1\uFF08\u5217\u0031 \u5E26\u5185 x 1.5~2.8\uFF09===");
            var afterAll = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            var railY = new Dictionary<int, float>();
            foreach (var t in afterAll)
            {
                var m = RailRx.Match(t.name);
                if (!m.Success || Verts(t) != RailVerts || int.Parse(m.Groups[1].Value) != 1) continue;
                var r = t.GetComponent<Renderer>();
                if (r == null) continue;
                int lv = int.Parse(m.Groups[3].Value);
                if (!railY.ContainsKey(lv)) railY[lv] = r.bounds.center.y;
            }
            for (int c = 1; c <= 6; c++)
            {
                if (!railY.ContainsKey(c)) { sb.AppendLine("  L" + c + ": (\u65E0\u8F68\u9053)"); continue; }
                int n = 0;
                foreach (var t in afterAll)
                {
                    if (Verts(t) != 24) continue;
                    var r = t.GetComponent<Renderer>();
                    if (r == null) continue;
                    var ctr = r.bounds.center;
                    if (ctr.x < 1.5f || ctr.x > 2.8f) continue;
                    if (ctr.y < railY[c] - 0.55f || ctr.y > railY[c] + 0.45f) continue;
                    if (r.bounds.size.z <= 0.5f) continue;
                    n++;
                }
                sb.AppendLine("  L" + c + ": X \u4EF6 = " + n);
            }

            if (apply && plan.Count > 0)
            {
                EditorSceneManager.MarkSceneDirty(scene);
                EditorSceneManager.SaveScene(scene, ScenePath);
                sb.AppendLine("scene saved -> " + ScenePath);
            }
            Flush(sb);
        }

        // ---------------------------------------------------------------- 提升机位置
//         [MenuItem(MenuRoot + "5-\u628A\u4E24\u53F0\u63D0\u5347\u673A\u632A\u5230(A=3,B=1)/(A=8,B=1)", false, 74)]
        static void MenuLift()
        {
            if (!EditorUtility.DisplayDialog("\u63D0\u5347\u673A\u4F4D\u7F6E",
                "\u6309 ShuttleDirector.MigrateLiftCells \u7684\u89C4\u5219\uFF0C\u628A\u300C\u63D0\u5347\u673A\u300D\u653E\u5230 (A=3,B=1)\u3001\u300C\u63D0\u5347\u673A2\u300D\u653E\u5230 (A=8,B=1)\u3002", "\u6267\u884C", "\u53D6\u6D88"))
                return;
            MoveLifts(true);
        }

        public static void BatchMoveLifts() { MoveLifts(true); }

        static void MoveLifts(bool apply)
        {
            var sb = new StringBuilder();
            var scene = EnsureScene();
            var all = UnityEngine.Object.FindObjectsOfType<Transform>(true);

            Transform l1 = null, l2 = null;
            var railByKey = new Dictionary<string, Piece>();
            foreach (var t in all)
            {
                if (t.name == "\u63D0\u5347\u673A") { l1 = t; continue; }
                if (t.name == "\u63D0\u5347\u673A2") { l2 = t; continue; }
                var m = RailRx.Match(t.name);
                if (!m.Success || Verts(t) != RailVerts) continue;
                var r = t.GetComponent<Renderer>();
                if (r == null) continue;
                string k = int.Parse(m.Groups[1].Value) + "_" + int.Parse(m.Groups[2].Value) + "_" + int.Parse(m.Groups[3].Value);
                if (!railByKey.ContainsKey(k)) railByKey[k] = new Piece { tf = t, verts = RailVerts, center = r.bounds.center };
            }
            sb.AppendLine("lift1 = " + (l1 != null ? l1.name + " @(" + l1.position.x.ToString("F3") + "," + l1.position.y.ToString("F3") + "," + l1.position.z.ToString("F3") + ")" : "null"));
            sb.AppendLine("lift2 = " + (l2 != null ? l2.name + " @(" + l2.position.x.ToString("F3") + "," + l2.position.y.ToString("F3") + "," + l2.position.z.ToString("F3") + ")" : "null"));

            bool ok1 = MoveOne(l1, all, railByKey, 2, 1, 3, 1, sb);
            bool ok2 = MoveOne(l2, all, railByKey, 7, 3, 8, 1, sb);

            if (apply)
            {
                // 同步序列化字段：RackLift.cell 与 ShuttleDirector.liftCell / liftCell2，
                // 否则进 Play 时 RackLift.Awake 会按旧单元格把提升机摆回去。
                SyncCell(l1, 3, 1, sb);
                SyncCell(l2, 8, 1, sb);
                var dir = UnityEngine.Object.FindObjectOfType<ShuttleRack.ShuttleDirector>();
                if (dir == null)
                {
                    // FindObjectOfType 会跳过未激活物体，这里用全量搜索兜底
                    foreach (var d in Resources.FindObjectsOfTypeAll<ShuttleRack.ShuttleDirector>())
                    {
                        if (d == null || d.gameObject == null) continue;
                        if (!d.gameObject.scene.IsValid() || d.gameObject.scene != scene) continue;
                        dir = d; break;
                    }
                }
                if (dir != null)
                {
                    var so = new SerializedObject(dir);
                    SetCellProp(so, "liftCell", 3, 1, sb);
                    SetCellProp(so, "liftCell2", 8, 1, sb);
                    so.ApplyModifiedPropertiesWithoutUndo();
                    EditorUtility.SetDirty(dir);
                }
                else sb.AppendLine("  ! 场景里没有 ShuttleDirector，跳过 liftCell 同步");
            }

            if (apply && (ok1 || ok2))
            {
                EditorSceneManager.MarkSceneDirty(scene);
                EditorSceneManager.SaveScene(scene, ScenePath);
                sb.AppendLine("scene saved -> " + ScenePath);
            }
            Flush(sb);
        }

        /// <summary>把一台提升机摆到目标单元格：XZ 对齐该格轨道的包围盒中心（与现有摆放习惯一致），Y 不动。</summary>
        static bool MoveOne(Transform lift, Transform[] all, Dictionary<string, Piece> rails, int fromA, int fromB, int toA, int toB, StringBuilder sb)
        {
            if (lift == null) { sb.AppendLine("  (\u6CA1\u6709\u8FD9\u53F0\u63D0\u5347\u673A\uFF0C\u8DF3\u8FC7)"); return false; }
            Vector3 cTo;
            if (!TryCellCenter(all, rails, toA, toB, sb, out cTo))
            {
                sb.AppendLine("  ! \u76EE\u6807\u683C " + toA + "." + toB + " \u6CA1\u6709\u4EFB\u4F55\u5C42\u7684\u8F68\u9053\uFF0C\u8DF3\u8FC7 " + lift.name);
                return false;
            }
            var p = lift.position;
            var np = new Vector3(cTo.x, p.y, cTo.z);
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "  {0}: ({1:F3},{2:F3},{3:F3})  [{4}.{5}] -> ({6:F3},{7:F3},{8:F3})  [{9}.{10}]",
                lift.name, p.x, p.y, p.z, fromA, fromB, np.x, np.y, np.z, toA, toB));
            lift.position = np;
            EditorUtility.SetDirty(lift);
            return true;
        }

        /// <summary>取某格轨道包围盒中心：优先第 1 层，第 1 层被删过就依次用更高层（同格各层 XZ 差 &lt;2mm）。</summary>
        static bool TryCellCenter(Transform[] all, Dictionary<string, Piece> rails, int a, int b, StringBuilder sb, out Vector3 c)
        {
            for (int layer = 1; layer <= 6; layer++)
            {
                string want = "\u7EB5\u5411\u8F68\u9053" + a + "." + b + "." + layer;
                foreach (var t in all)
                {
                    if (t.name != want) continue;
                    var r = t.GetComponent<Renderer>();
                    if (r == null) continue;
                    c = r.bounds.center;
                    sb.AppendLine("    \u53C2\u8003\u8F68\u9053 " + want + " v=" + Verts(t) + " center=(" +
                        c.x.ToString("F3") + "," + c.y.ToString("F3") + "," + c.z.ToString("F3") + ")");
                    return true;
                }
                string k = a + "_" + b + "_" + layer;
                if (rails.ContainsKey(k)) { c = rails[k].center; return true; }
            }
            c = Vector3.zero;
            return false;
        }

        static void SyncCell(Transform lift, int a, int b, StringBuilder sb)
        {
            if (lift == null) return;
            var rl = lift.GetComponentInChildren<ShuttleRack.RackLift>(true);
            if (rl == null) { sb.AppendLine("  ! " + lift.name + " 上找不到 RackLift，跳过 cell 同步"); return; }
            var so = new SerializedObject(rl);
            SetCellProp(so, "cell", a, b, sb);
            so.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(rl);
        }

        static void SetCellProp(SerializedObject so, string path, int a, int b, StringBuilder sb)
        {
            var p = so.FindProperty(path);
            if (p == null) { sb.AppendLine("  ! \u5B57\u6BB5 " + path + " \u4E0D\u5B58\u5728"); return; }
            p.vector2IntValue = new Vector2Int(a, b);
            sb.AppendLine("  " + path + " -> (" + a + "," + b + ")");
        }

        // ---------------------------------------------------------------- 一次跑完
        public static void BatchBoth() { XFill(true); MoveLifts(true); }

        /// <summary>临时诊断：把场景里所有纵向轨道/提升机的真实名字、顶点数、包围盒中心写进日志。</summary>
        public static void BatchDiag()
        {
            var sb = new StringBuilder();
            var scene = EnsureScene();
            var all = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            sb.AppendLine("scene = " + scene.path + "  transforms = " + all.Length);
            int n = 0;
            foreach (var t in all)
            {
                if (!t.name.StartsWith("\u7EB5\u5411\u8F68\u9053")) continue;
                var r = t.GetComponent<Renderer>();
                var c = r != null ? r.bounds.center : Vector3.zero;
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "RAIL {0,-18} v={1,-6} center=({2:F3},{3:F3},{4:F3}) act={5} parent={6}",
                    t.name, Verts(t), c.x, c.y, c.z, t.gameObject.activeInHierarchy, t.parent != null ? t.parent.name : "-"));
                n++;
            }
            sb.AppendLine("rail transforms = " + n);
            foreach (var t in all)
                if (t.name.StartsWith("\u63D0\u5347\u673A"))
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "LIFT {0} @({1:F3},{2:F3},{3:F3}) act={4}",
                        t.name, t.position.x, t.position.y, t.position.z, t.gameObject.activeInHierarchy));
            Flush(sb);
        }

        /// <summary>校验：按层统计列1 带内各顶点数的件数，看 3~6 层是否与 1、2 层一致。</summary>
        public static void BatchVerify()
        {
            var sb = new StringBuilder();
            var scene = EnsureScene();
            var all = UnityEngine.Object.FindObjectsOfType<Transform>(true);

            var railY = new Dictionary<int, List<float>>();
            foreach (var t in all)
            {
                var m = RailRx.Match(t.name);
                if (!m.Success || Verts(t) != RailVerts || int.Parse(m.Groups[1].Value) != 1) continue;
                var r = t.GetComponent<Renderer>();
                if (r == null) continue;
                int lv = int.Parse(m.Groups[3].Value);
                if (!railY.ContainsKey(lv)) railY[lv] = new List<float>();
                railY[lv].Add(r.bounds.center.y);
            }
            var yOf = new Dictionary<int, float>();
            foreach (var kv in railY) yOf[kv.Key] = Median(kv.Value);

            sb.AppendLine("=== \u5217\u0031 \u5404\u5C42\u96C6\u4E2D\u5EA6\uFF08\u9876\u70B9\u6570 \u2192 \u4EF6\u6570\uFF09===");
            for (int c = 1; c <= 6; c++)
            {
                var hist = new SortedDictionary<int, int>();
                int total = 0;
                foreach (var t in all)
                {
                    string nm = t.name;
                    bool mine = nm.StartsWith("\u7ACB\u65B9\u4F53") || nm.StartsWith("\u7EB5\u5411\u8F68\u9053")
                             || nm.StartsWith("\u53F0\u9636\u9762") || nm.StartsWith("\u6A2A\u6881")
                             || nm.StartsWith("\u8D34\u7247") || nm.StartsWith("\u0058\u8FDE\u63A5\u4EF6");
                    if (!mine) continue;
                    var r = t.GetComponent<Renderer>();
                    if (r == null) continue;
                    var ctr = r.bounds.center;
                    if (ctr.x < 1.40f || ctr.x > 2.90f) continue;
                    if (!yOf.ContainsKey(c)) continue;
                    if (Mathf.Abs(ctr.y - yOf[c]) > 0.75f) continue;
                    int v = Verts(t);
                    if (!hist.ContainsKey(v)) hist[v] = 0;
                    hist[v]++;
                    total++;
                }
                var parts = new List<string>();
                foreach (var kv in hist) parts.Add(kv.Key + "v x" + kv.Value);
                sb.AppendLine("  L" + c + " (y=" + (yOf.ContainsKey(c) ? yOf[c].ToString("F3") : "?") + ") total=" + total + "  " + string.Join(", ", parts.ToArray()));
            }

            sb.AppendLine("=== \u9010\u5C42 X \u578B\u8FDE\u63A5\u4EF6\u6570 ===");
            for (int c = 1; c <= 6; c++)
            {
                int n = 0;
                foreach (var t in all)
                {
                    if (Verts(t) != 24) continue;
                    var r = t.GetComponent<Renderer>();
                    if (r == null) continue;
                    var ctr = r.bounds.center;
                    if (ctr.x < 1.40f || ctr.x > 2.90f) continue;
                    if (r.bounds.size.z <= 0.5f) continue;
                    if (!yOf.ContainsKey(c) || Mathf.Abs(ctr.y - yOf[c]) > 0.75f) continue;
                    n++;
                }
                sb.AppendLine("  L" + c + " X = " + n);
            }
            Flush(sb);
        }

        // ---------------------------------------------------------------- helpers
        static Scene EnsureScene()
        {
            var sc = SceneManager.GetActiveScene();
            if (sc.path == ScenePath) return sc;
            return EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
        }

        static string PartTag(int verts)
        {
            if (verts == RailVerts) return "\u8F68\u9053";
            if (verts == PlateVerts) return "\u53F0";
            if (verts == BeamVerts) return "\u6881";
            if (verts == SliverVerts) return "\u8D34";
            return "?";
        }

        static string PartName(int verts)
        {
            if (verts == RailVerts) return RailPrefix;
            if (verts == PlateVerts) return PlatePrefix;
            if (verts == BeamVerts) return BeamPrefix;
            if (verts == SliverVerts) return SliverPrefix;
            return "\u8865\u5168\u4EF6";
        }

        static int Verts(Transform t)
        {
            var mf = t.GetComponent<MeshFilter>();
            if (mf == null || mf.sharedMesh == null) return -1;
            return mf.sharedMesh.vertexCount;
        }

        static GameObject MakeCopy(Transform src, string name, Vector3 worldPos, Transform host)
        {
            var srf = src.GetComponent<MeshFilter>();
            var srr = src.GetComponent<MeshRenderer>();
            if (srf == null || srf.sharedMesh == null || srr == null) return null;
            var go = new GameObject(name);
            go.layer = src.gameObject.layer;
            var mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = srf.sharedMesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterials = srr.sharedMaterials;
            mr.shadowCastingMode = srr.shadowCastingMode;
            mr.receiveShadows = srr.receiveShadows;
            mr.lightProbeUsage = srr.lightProbeUsage;
            mr.reflectionProbeUsage = srr.reflectionProbeUsage;
            mr.enabled = srr.enabled;
            go.isStatic = src.gameObject.isStatic;
            var tf = go.transform;
            if (host != null) tf.SetParent(host, false);
            tf.localScale = src.localScale;
            tf.rotation = src.rotation;
            tf.position = worldPos;
            return go;
        }

        static float Median(List<float> xs)
        {
            xs.Sort();
            int n = xs.Count;
            if (n == 0) return 0f;
            return (n % 2 == 1) ? xs[n / 2] : 0.5f * (xs[n / 2 - 1] + xs[n / 2]);
        }

        static float MaxAbsDev(List<float> xs, float m)
        {
            float r = 0f;
            foreach (var x in xs) r = Mathf.Max(r, Mathf.Abs(x - m));
            return r;
        }

        static void Flush(StringBuilder sb)
        {
            string root = Directory.GetParent(Application.dataPath).FullName;
            File.WriteAllText(Path.Combine(root, LogName), sb.ToString(), new UTF8Encoding(false));
            Debug.Log("[RailFill] " + sb.ToString());
        }
    }
}
