using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace ShuttleRack.EditorTools
{
    /// <summary>
    /// 场景几何审计：把每个带网格物体的世界包围盒、局部缩放、顶点数、完整路径导出成文本，
    /// 供离线分析（找缺失的对侧件、找竖直立柱的实际高度）。
    /// 只读，不修改场景。
    /// </summary>
    public static class SceneAudit
    {
        const string ScenePath = "Assets/Scenes/003-3号.unity";

//         [MenuItem("工具/穿梭车货架/诊断/9-导出场景几何审计", false, 36)]
        public static void ExportAudit()
        {
            string path = Run(false);
            EditorUtility.RevealInFinder(path);
        }

        /// <summary>批处理入口：-executeMethod ShuttleRack.EditorTools.SceneAudit.BatchAudit</summary>
        public static void BatchAudit()
        {
            try
            {
                Run(true);
            }
            catch (Exception e)
            {
                Debug.LogError("[审计] 失败：" + e);
                EditorApplication.Exit(1);
            }
        }

        static string Run(bool quit)
        {
            if (EditorSceneManager.GetActiveScene().path != ScenePath)
            {
                EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            }

            var all = new List<Row>();
            var renderers = UnityEngine.Object.FindObjectsOfType<MeshRenderer>(true);
            foreach (var mr in renderers)
            {
                var mf = mr.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null) continue;
                var b = mr.bounds;
                all.Add(new Row
                {
                    name = mr.gameObject.name,
                    path = PathOf(mr.transform),
                    center = b.center,
                    size = b.size,
                    localScale = mr.transform.lossyScale,
                    verts = mf.sharedMesh.vertexCount,
                    active = mr.gameObject.activeInHierarchy
                });
            }

            string root = Directory.GetParent(Application.dataPath) != null
                ? Directory.GetParent(Application.dataPath).FullName
                : Application.dataPath;
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string file = Path.Combine(root, "场景几何审计-" + stamp + ".txt");

            var sb = new StringBuilder();
            sb.AppendLine("# 场景几何审计");
            sb.AppendLine("# 时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("# 带网格渲染器: " + all.Count);
            sb.AppendLine("# 格式: 名称 | 世界中心(x,y,z) | 世界尺寸(x,y,z) | 缩放(x,y,z) | 顶点数 | 激活 | 路径");
            sb.AppendLine();

            all.Sort((a, b) => a.center.z != b.center.z ? a.center.z.CompareTo(b.center.z) : a.center.x.CompareTo(b.center.x));
            foreach (var r in all)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "{0} | ({1:F3}, {2:F3}, {3:F3}) | ({4:F3}, {5:F3}, {6:F3}) | ({7:F3}, {8:F3}, {9:F3}) | {10} | {11} | {12}",
                    r.name, r.center.x, r.center.y, r.center.z,
                    r.size.x, r.size.y, r.size.z,
                    r.localScale.x, r.localScale.y, r.localScale.z,
                    r.verts, r.active ? "1" : "0", r.path));
            }

            // ---- 摘要：细高件（世界包围盒）----
            sb.AppendLine();
            sb.AppendLine("## 细高件（世界高度 > 4 且 水平截面 < 0.5）");
            var posts = all.FindAll(r => r.size.y > 4f && r.size.x < 0.5f && r.size.z < 0.5f);
            posts.Sort((a, b) => a.center.x != b.center.x ? a.center.x.CompareTo(b.center.x) : a.center.z.CompareTo(b.center.z));
            sb.AppendLine("# 数量: " + posts.Count);
            foreach (var r in posts)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "{0} | 中心 ({1:F3}, {2:F3}, {3:F3}) | 尺寸 ({4:F3}, {5:F3}, {6:F3}) | 底 {7:F3} 顶 {8:F3} | v={9}",
                    r.name, r.center.x, r.center.y, r.center.z, r.size.x, r.size.y, r.size.z,
                    r.center.y - r.size.y * 0.5f, r.center.y + r.size.y * 0.5f, r.verts));
            }

            // ---- 摘要：第二排换轨排（P2）附近 ----
            sb.AppendLine();
            sb.AppendLine("## 第二排换轨排附近（z ∈ [-5.0, -2.4]，|y| < 0.8）");
            var near2 = all.FindAll(r => r.center.z > -5.0f && r.center.z < -2.4f && Mathf.Abs(r.center.y) < 0.8f);
            near2.Sort((a, b) => a.center.z.CompareTo(b.center.z));
            sb.AppendLine("# 数量: " + near2.Count);
            foreach (var r in near2)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "{0} | ({1:F3}, {2:F3}, {3:F3}) | ({4:F3}, {5:F3}, {6:F3}) | v={7} | {8}",
                    r.name, r.center.x, r.center.y, r.center.z, r.size.x, r.size.y, r.size.z, r.verts, r.active ? "1" : "0"));
            }

            // ---- 摘要：第一排换轨排附近（P1，作对照）----
            sb.AppendLine();
            sb.AppendLine("## 第一排换轨排附近（z ∈ [-9.4, -7.4]，|y| < 0.8）");
            var near1 = all.FindAll(r => r.center.z > -9.4f && r.center.z < -7.4f && Mathf.Abs(r.center.y) < 0.8f);
            near1.Sort((a, b) => a.center.z.CompareTo(b.center.z));
            sb.AppendLine("# 数量: " + near1.Count);
            foreach (var r in near1)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "{0} | ({1:F3}, {2:F3}, {3:F3}) | ({4:F3}, {5:F3}, {6:F3}) | v={7} | {8}",
                    r.name, r.center.x, r.center.y, r.center.z, r.size.x, r.size.y, r.size.z, r.verts, r.active ? "1" : "0"));
            }

            File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
            Debug.Log("[审计] 已写出 " + file + "（物体 " + all.Count + "，细高件 " + posts.Count + "）");

            if (quit) EditorApplication.Exit(0);
            return file;
        }

        static string PathOf(Transform t)
        {
            var sb = new StringBuilder(t.name);
            var p = t.parent;
            int guard = 0;
            while (p != null && guard++ < 32)
            {
                sb.Insert(0, p.name + "/");
                p = p.parent;
            }
            return sb.ToString();
        }

        class Row
        {
            public string name;
            public string path;
            public Vector3 center;
            public Vector3 size;
            public Vector3 localScale;
            public int verts;
            public bool active;
        }
    }
}
