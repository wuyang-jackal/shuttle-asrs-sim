using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace ShuttleRack.EditorTools
{
    /// <summary>
    /// 轨道截面分析（标定用）。
    ///
    /// 目的：量出「纵向轨道 / 横向轨道」的真实几何 —— 顶面高度、左右两条轨的间距，
    /// 用来填 CartRig 的 gaugeLongitudinal / gaugeTransverse，以及校准小车高度。
    ///
    /// 用法：在 Hierarchy 里选中一个纵向轨道和一个横向轨道物体（可多选），
    ///       然后执行菜单。也支持 Ctrl 多选。
    /// </summary>
    public static class RailProbe
    {
        const string MenuPath = "\u5DE5\u5177/\u7A7F\u68AD\u8F66\u8D27\u67B6/\u8BCA\u65AD/2-\u5206\u6790\u8F68\u9053\u622A\u9762\uFF08\u6807\u5B9A\u7528\uFF09";

        const int BucketCount = 10;   // 只输出顶点最多的前 N 个高度层

//         [MenuItem(MenuPath, false, 20)]
        public static void Probe()
        {
            var targets = new List<Transform>();
            foreach (var go in Selection.gameObjects)
            {
                var t = go.GetComponentInChildren<MeshFilter>();
                if (t != null && t.sharedMesh != null) targets.Add(t.transform);
            }

            if (targets.Count == 0)
            {
                // 没选中就自动各找一个
                var a = FindFirstWithMesh(RackGrid.LongPrefix);
                var b = FindFirstWithMesh(RackGrid.TransPrefix);
                if (a != null) targets.Add(a);
                if (b != null) targets.Add(b);
            }

            if (targets.Count == 0)
            {
                EditorUtility.DisplayDialog("\u8F68\u9053\u622A\u9762\u5206\u6790",
                    "没有找到带网格的轨道物体。\n请在 Hierarchy 里手动选中一个「纵向轨道」或「横向轨道」再执行。", "\u597D");
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine("# 轨道截面分析");
            sb.AppendLine();

            for (int i = 0; i < targets.Count; i++) Analyze(targets[i], sb);

            string outPath = Path.Combine(Directory.GetParent(Application.dataPath).FullName, "rail-probe.txt");
            File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));

            Debug.Log("[RailProbe] 分析完成，结果写入：\n" + outPath + "\n\n" + sb.ToString());
            EditorUtility.RevealInFinder(outPath);
        }

        // ------------------------------------------------------------------
        static void Analyze(Transform t, StringBuilder sb)
        {
            var mf = t.GetComponent<MeshFilter>();
            Mesh mesh = mf.sharedMesh;
            Matrix4x4 m = t.localToWorldMatrix;
            Vector3[] vs = mesh.vertices;

            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);

            // 世界坐标顶点
            var wp = new Vector3[vs.Length];
            for (int i = 0; i < vs.Length; i++)
            {
                wp[i] = m.MultiplyPoint3x4(vs[i]);
                min = Vector3.Min(min, wp[i]);
                max = Vector3.Max(max, wp[i]);
            }

            sb.AppendFormat("=== {0}  (网格 {1}，{2} 顶点) ===\n", t.name, mesh.name, vs.Length);
            sb.AppendFormat("  世界包围盒  center={0}  size={1}\n",
                ((min + max) * 0.5f).ToString("F3"), (max - min).ToString("F3"));
            sb.AppendFormat("  X {0:F3} ~ {1:F3}    Y {2:F3} ~ {3:F3}    Z {4:F3} ~ {5:F3}\n",
                min.x, max.x, min.y, max.y, min.z, max.z);
            sb.AppendFormat("  物体位置 {0}   本地缩放 {1}\n", t.position.ToString("F3"), t.localScale.ToString("F3"));

            // ---- 按世界 Y 分层，找"水平面" ----
            float span = Mathf.Max(max.y - min.y, 1e-4f);
            float step = Mathf.Max(span / 200f, 0.005f);
            int nB = Mathf.CeilToInt(span / step) + 1;

            var cnt = new int[nB];
            var bMinX = new float[nB]; var bMaxX = new float[nB];
            var bMinZ = new float[nB]; var bMaxZ = new float[nB];
            for (int i = 0; i < nB; i++) { bMinX[i] = float.MaxValue; bMaxX[i] = float.MinValue; bMinZ[i] = float.MaxValue; bMaxZ[i] = float.MinValue; }

            for (int i = 0; i < wp.Length; i++)
            {
                int b = Mathf.Clamp(Mathf.FloorToInt((wp[i].y - min.y) / step), 0, nB - 1);
                cnt[b]++;
                if (wp[i].x < bMinX[b]) bMinX[b] = wp[i].x;
                if (wp[i].x > bMaxX[b]) bMaxX[b] = wp[i].x;
                if (wp[i].z < bMinZ[b]) bMinZ[b] = wp[i].z;
                if (wp[i].z > bMaxZ[b]) bMaxZ[b] = wp[i].z;
            }

            var order = new List<int>();
            for (int i = 0; i < nB; i++) if (cnt[i] > 0) order.Add(i);
            order.Sort((x, y) => cnt[y].CompareTo(cnt[x]));

            sb.AppendLine("  --- 顶点最密的水平层（前 " + BucketCount + " 层，很可能是支撑面/轨道面）---");
            sb.AppendLine("      世界Y     顶点数      X跨度     Z跨度     中心X     中心Z");
            int show = Mathf.Min(BucketCount, order.Count);
            for (int k = 0; k < show; k++)
            {
                int b = order[k];
                float y0 = min.y + b * step;
                float cx = (bMinX[b] + bMaxX[b]) * 0.5f;
                float cz = (bMinZ[b] + bMaxZ[b]) * 0.5f;
                sb.AppendFormat("   {0,8:F3}   {1,7}   {2,8:F3}  {3,8:F3}   {4,8:F3}  {5,8:F3}\n",
                    y0, cnt[b], bMaxX[b] - bMinX[b], bMaxZ[b] - bMinZ[b], cx, cz);
            }

            // ---- 顶部 30% 区域里，沿 X 和 Z 的分布，用来找"左右两条轨" ----
            float cutY = Mathf.Lerp(min.y, max.y, 0.70f);
            sb.AppendLine("  --- 顶部 30%（Y > " + cutY.ToString("F2") + "）的 X 分布（每 0.05 一格）---");
            sb.AppendLine("      世界X     顶点数");

            var xCnt = new Dictionary<int, int>();
            var zCnt = new Dictionary<int, int>();
            for (int i = 0; i < wp.Length; i++)
            {
                if (wp[i].y < cutY) continue;
                int xi = Mathf.FloorToInt(wp[i].x / 0.05f);
                int zi = Mathf.FloorToInt(wp[i].z / 0.05f);
                xCnt[xi] = (xCnt.TryGetValue(xi, out int c1) ? c1 : 0) + 1;
                zCnt[zi] = (zCnt.TryGetValue(zi, out int c2) ? c2 : 0) + 1;
            }

            var xKeys = new List<int>(xCnt.Keys); xKeys.Sort();
            foreach (var k in xKeys)
                if (xCnt[k] >= Mathf.Max(4, wp.Length / 500))
                    sb.AppendFormat("   {0,8:F3}   {1,7}\n", k * 0.05f, xCnt[k]);

            sb.AppendLine("  --- 顶部 30% 的 Z 分布（每 0.05 一格）---");
            sb.AppendLine("      世界Z     顶点数");
            var zKeys = new List<int>(zCnt.Keys); zKeys.Sort();
            foreach (var k in zKeys)
                if (zCnt[k] >= Mathf.Max(4, wp.Length / 500))
                    sb.AppendFormat("   {0,8:F3}   {1,7}\n", k * 0.05f, zCnt[k]);

            sb.AppendLine();
        }

        // ------------------------------------------------------------------
        static Transform FindFirstWithMesh(string prefix)
        {
            foreach (Transform t in RackGrid.AllTransforms())
            {
                if (!t.name.StartsWith(prefix)) continue;
                var mf = t.GetComponent<MeshFilter>();
                if (mf != null && mf.sharedMesh != null) return t;
            }
            return null;
        }
    }
}
