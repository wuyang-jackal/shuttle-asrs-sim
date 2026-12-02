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
    /// 场景几何工具（全部可撤销）：
    /// 8  镜像复制选中物体（按换轨排轴线）—— 沿该排拟合出的轴线（含倾斜）镜像到另一侧。
    /// 9  抬高第六层层顶 —— 伸长竖直立柱 + 上移顶部构件。
    /// 10 把选中物体的顶面拉到指定高度 —— 自动识别每根物体“朝上”的那根局部轴来伸缩，
    ///    用于手工补齐没被自动识别到的立柱。
    /// </summary>
    public static class SceneGeometryTools
    {
        const string ScenePath = "Assets/Scenes/003-3号.unity";

        /// <summary>换轨排轴线相对“命名台阶面”的横向偏移（实测 0.5295：两条台阶面中心距 1.059）。</summary>
        public const float RowAxisOffset = 0.5295f;

        /// <summary>第六层层顶抬高量。</summary>
        public const float TopRaiseDelta = 0.50f;

        /// <summary>完全位于这个高度以上的构件算“顶部构件”。</summary>
        public const float TopThreshold = 7.00f;

        /// <summary>层顶目标高度（顶面拉到这个值）。</summary>
        public const float TargetTopY = 8.15f;

        // ───── 8 对照补全（两排对照：用两排真实台阶面做基准，不假设对称、不假设水平） ─────
        //
        // 用法（两步）：
        //   ① 选中第一排（P1）同一个轨位的左右两条台阶面 + 要紧邻生成的那几个模型 → 菜单 8-①
        //   ② 选中第二排（P2）同一轨位的左右两条台阶面 + 那里已经存在的那一个模型 → 菜单 8-②
        // 程序按两条台阶面算出“第一排坐标系 → 第二排坐标系”的刚体变换，
        // 再用“已经存在的那一个模型”把残余误差校正掉，然后把第一排其余模型摆到第二排对应位置。

        static Transform[] _srcRails;
        static Transform[] _srcObjs;

        // 已从菜单移除（被「搭建/8 镜像到同一排的另一侧」「搭建/9 复制到另一排」取代，代码保留备查）
        // [MenuItem("工具/穿梭车货架/搭建/8-对照补全①登记第一排（两条台阶面＋要复制的模型）", false, 30)]
        public static void RegisterSourceRow()
        {
            Transform ra, rb;
            List<Transform> objs;
            string msg;
            if (!SplitSelection(Selection.transforms, out ra, out rb, out objs, out msg))
            {
                EditorUtility.DisplayDialog("对照补全 ①", msg, "好");
                return;
            }

            _srcRails = new[] { ra, rb };
            _srcObjs = objs.ToArray();
            SaveReg();

            Vector3 mid, ex, ez;
            Frame(ra, rb, out mid, out ex, out ez);

            var names = new StringBuilder();
            for (int i = 0; i < _srcObjs.Length; i++)
                names.AppendLine("  · " + _srcObjs[i].name + "  (" + _srcObjs[i].position.x.ToString("F3", CultureInfo.InvariantCulture)
                                 + ", " + _srcObjs[i].position.z.ToString("F3", CultureInfo.InvariantCulture) + ")");

            EditorUtility.DisplayDialog("对照补全 ①",
                string.Format(CultureInfo.InvariantCulture,
                    "已登记第一排：\n轴线中点 ({0:F3}, {1:F3})　轨距 {2:F3} m\n待复制 {3} 个：\n{4}\n" +
                    "接着请选中第二排同一轨位的两条台阶面 + 那边已经存在的那 1 个模型，点“8-②…”。",
                    mid.x, mid.z, Vector3.Distance(Center(ra), Center(rb)), _srcObjs.Length, names), "好");

            Debug.Log("[对照补全] 登记第一排 " + _srcObjs.Length + " 个模型");
            LogToFile("① 登记 " + _srcObjs.Length + " 个模型："
                      + string.Join("、", System.Array.ConvertAll(_srcObjs, t => t.name))
                      + "；台阶面 " + ra.name + " / " + rb.name);
        }

        /// <summary>把每一步写进工程根的 对照补全日志.txt，便于事后核对“菜单到底跑没跑”。</summary>
        static void LogToFile(string line)
        {
            try
            {
                string root = Directory.GetParent(Application.dataPath).FullName;
                File.AppendAllText(Path.Combine(root, "对照补全日志.txt"),
                    System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + line + System.Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch (Exception) { }
        }

        // 已从菜单移除（被「搭建/8 镜像到同一排的另一侧」「搭建/9 复制到另一排」取代，代码保留备查）
        // [MenuItem("工具/穿梭车货架/搭建/8-对照补全②按第二排生成（两条台阶面＋已存在的模型）", false, 31)]
        public static void GenerateFromTargetRow()
        {
            if (_srcRails == null || _srcObjs == null || _srcObjs.Length == 0) LoadReg();
            if (_srcRails == null || _srcObjs == null || _srcObjs.Length == 0)
            {
                EditorUtility.DisplayDialog("对照补全 ②",
                    "还没有登记第一排。请先做“8-①”：选中第一排的两条台阶面 + 要复制的模型。", "好");
                return;
            }

            Transform ra2, rb2;
            List<Transform> exist;
            string msg;
            if (!SplitSelection(Selection.transforms, out ra2, out rb2, out exist, out msg))
            {
                EditorUtility.DisplayDialog("对照补全 ②", msg, "好");
                return;
            }

            string report;
            List<GameObject> created;

            // 先判一下：两次选的台阶面如果几乎在同一处，说明②很可能把①那排又选了一遍，
            // 那样算出来的映射是恒等变换，生成出来的件会跟已有件完全重合 —— 看起来就像“什么都没生成”。
            Vector3 m1, e1x, e1z, m2, e2x, e2z;
            Frame(_srcRails[0], _srcRails[1], out m1, out e1x, out e1z);
            Frame(ra2, rb2, out m2, out e2x, out e2z);
            float gap = Vector3.Distance(m1, m2);
            if (gap < 2f)
            {
                EditorUtility.DisplayDialog("对照补全 ②",
                    string.Format(CultureInfo.InvariantCulture,
                        "这两对台阶面几乎在同一处（相距 {0:F2} m），看起来 ② 选的是 ① 那一排。\n\n" +
                        "请确认：①选第一排，②选第二排同一轨位。\n若确实要重来，先点“8-③清除第一排登记”再走 ①。", gap),
                    "好");
                LogToFile("② 中止：两排中点相距 " + gap.ToString("F2", CultureInfo.InvariantCulture) + " m（疑似同一排）");
                return;
            }

            try
            {
                created = PairMap(_srcRails[0], _srcRails[1], _srcObjs, ra2, rb2, exist, out report);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                EditorUtility.DisplayDialog("对照补全 ②", "出错了：\n" + e.Message + "\n\n详情看 Console。", "好");
                return;
            }

            Debug.Log("[对照补全] " + report);
            LogToFile("② " + report);

            // 把生成的物体选中并聚焦，避免"生成了但看不见"
            if (created.Count > 0)
            {
                var arr = new UnityEngine.Object[created.Count];
                for (int i = 0; i < created.Count; i++) arr[i] = created[i];
                Selection.objects = arr;
                if (SceneView.lastActiveSceneView != null) SceneView.lastActiveSceneView.FrameSelected();
            }

            EditorUtility.DisplayDialog("对照补全 ②", report + "\n\n可 Ctrl+Z 撤销。", "好");
        }

        // ────────────────────────────────────────────────────────────────
        // 更省事的入口：只选中“缺对应件的那个物体”，自动判断它在哪一排，
        // 用两排各自的台阶面坐标系把它映射到另一排；那一排如果已经有同形件就跳过。
        // ────────────────────────────────────────────────────────────────

        /// <summary>
        /// 只读审计：把第一排（第 1 层）的每个件映射到第二排，看那边有没有同形件；
        /// 把“缺对应件”的列出来写进工程根的 对照补全报告.txt。不改场景。
        /// </summary>
        public static void BatchTwinAudit()
        {
            try
            {
                if (EditorSceneManager.GetActiveScene().path != ScenePath)
                    EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);

                Vector3 m1, ex1, ez1, m2, ex2, ez2;
                var sb = new StringBuilder();
                if (!RowFrame("横向轨道1.", out m1, out ex1, out ez1) || !RowFrame("横向轨道2.", out m2, out ex2, out ez2))
                {
                    File.WriteAllText("对照补全报告.txt", "算不出两排坐标系", new UTF8Encoding(false));
                    EditorApplication.Exit(0); return;
                }

                Quaternion R = Quaternion.LookRotation(ex2, Vector3.up) * Quaternion.Inverse(Quaternion.LookRotation(ex1, Vector3.up));
                Vector3 t = m2 - R * m1;

                var all = UnityEngine.Object.FindObjectsOfType<Transform>(true);
                int scanned = 0, ok = 0;
                var miss = new List<string>();
                for (int i = 0; i < all.Length; i++)
                {
                    var tr = all[i];
                    if (tr.GetComponent<MeshFilter>() == null) continue;
                    if (Mathf.Abs(tr.position.y + 0.25f) > 1.2f) continue;              // 第 1 层
                    if (Mathf.Abs(Vector3.Dot(Center(tr) - m1, ez1)) > 1.4f) continue;   // 第一排附近
                    string path = GetPath(tr);
                    if (path.Contains("小车") || path.Contains("提升机") || path.Contains("轿厢")) continue;

                    scanned++;
                    Vector3 p = R * Center(tr) + t;
                    if (FindSameShapeNear(p, tr) != null) { ok++; continue; }
                    Vector3 sz = WorldSizeOf(tr);
                    miss.Add(string.Format(CultureInfo.InvariantCulture,
                        "{0}  ({1:F3}, {2:F3}, {3:F3})  尺寸 {4:F2}x{5:F2}x{6:F2}  应有位置 ({7:F3}, {8:F3})  {9}",
                        tr.name, Center(tr).x, Center(tr).y, Center(tr).z, sz.x, sz.y, sz.z, p.x, p.z, path));
                }

                sb.AppendLine("# 第一排 → 第二排 对应件审计");
                sb.AppendLine("扫描第一排附近 " + scanned + " 件，找到对应件 " + ok + " 件，缺 " + miss.Count + " 件");
                sb.AppendLine("第一排中点 (" + F(m1.x) + ", " + F(m1.z) + ")  第二排中点 (" + F(m2.x) + ", " + F(m2.z) + ")  夹角 "
                              + Quaternion.Angle(Quaternion.identity, R).ToString("F2", CultureInfo.InvariantCulture) + "°");
                sb.AppendLine();
                for (int i = 0; i < miss.Count; i++) sb.AppendLine(miss[i]);

                File.WriteAllText("对照补全报告.txt", sb.ToString(), new UTF8Encoding(false));
                Debug.Log(sb.ToString());
                EditorApplication.Exit(0);
            }
            catch (Exception e)
            {
                File.WriteAllText("对照补全报告.txt", "异常：" + e, new UTF8Encoding(false));
                EditorApplication.Exit(1);
            }
        }

        /// <summary>
        /// 同一排内的“左右对称件”：以该排台阶面的轴线为镜面，把选中物体镜像到另一侧。
        /// （用户要的是“第一排横向轨道左侧 → 右侧”，不是跨排平移，所以单独一个入口。）
        /// </summary>
//         [MenuItem("工具/穿梭车货架/搭建/8-镜像到同一排的另一侧（以台阶面轴线为镜面）", false, 40)]
        public static void MirrorToOtherSide()
        {
            var sel = Selection.transforms;
            if (sel == null || sel.Length == 0)
            {
                EditorUtility.DisplayDialog("镜像到另一侧", "先选中要镜像的物体（可多选）。", "好");
                return;
            }

            Vector3 m1, ex1, ez1, m2, ex2, ez2;
            if (!RowFrame("横向轨道1.", out m1, out ex1, out ez1) || !RowFrame("横向轨道2.", out m2, out ex2, out ez2))
            {
                EditorUtility.DisplayDialog("镜像到另一侧", "没能算出两排的坐标系（缺少“横向轨道1.x / 2.x”命名台阶面）。", "好");
                return;
            }

            var sb = new StringBuilder();
            var created = new List<GameObject>();
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();

            try
            {
                for (int i = 0; i < sel.Length; i++)
                {
                    Transform one = sel[i];
                    if (one.GetComponent<MeshFilter>() == null) { sb.AppendLine("跳过 " + one.name + "（没有网格）"); continue; }

                    Vector3 c = Center(one);
                    bool inRow1 = Mathf.Abs(Vector3.Dot(c - m1, ez1)) <= Mathf.Abs(Vector3.Dot(c - m2, ez2));
                    Vector3 n = (inRow1 ? ez1 : ez2).normalized;
                    Vector3 rowMid = inRow1 ? m1 : m2;

                    // 首选：看"别的楼层里同一侧的那件，它的对侧件在哪"——这是模型本身的真实装配关系，
                    // 不受台阶面轴线与零件中线不一致的影响；找不到才退回"关于中线做镜面反射"。
                    Vector3 p; Quaternion q; float d;
                    Vector3 pos; Quaternion rot; float so, no; string how;
                    if (TryCrossLevelCounterpart(one, rowMid, n, out pos, out rot, out so, out no, out how))
                    {
                        p = pos; q = rot;
                        d = so;
                        sb.AppendLine("　定位：" + how + "（本件横向偏移 " + so.ToString("F3", CultureInfo.InvariantCulture)
                                      + " m，对应件 " + no.ToString("F3", CultureInfo.InvariantCulture) + " m）");
                    }
                    else
                    {
                        Vector3 mid = RefinedMirrorMid(one, rowMid, n);
                        d = Vector3.Dot(c - mid, n);
                        p = c - n * (2f * d);

                        Vector3 fwd = one.rotation * Vector3.forward; fwd -= n * (2f * Vector3.Dot(fwd, n));
                        Vector3 up = one.rotation * Vector3.up; up -= n * (2f * Vector3.Dot(up, n));
                        if (fwd.sqrMagnitude < 1e-6f) fwd = one.rotation * Vector3.right;
                        if (up.sqrMagnitude < 1e-6f) up = Vector3.up;
                        q = Quaternion.LookRotation(fwd.normalized, up.normalized);
                        sb.AppendLine("　定位：关于中线做镜面反射（没找到别的楼层里的对应件）");
                    }

                    // 用户要求：那一侧已经有同形件也照样生成（只提示、不跳过）。
                    Transform same = FindSameShapeNear(p, one);
                    if (same != null)
                    {
                        sb.AppendLine("　注意：" + one.name + " 的镜面位置附近已有同形件 " + same.name + "，仍按你的要求生成一份");
                    }

                    var parent = one.parent;
                    var clone = UnityEngine.Object.Instantiate(one.gameObject, parent);
                    clone.name = one.name + "_镜像";

                    Vector3 centerOffset = c - one.position;
                    clone.transform.position = p - (q * Quaternion.Inverse(one.rotation)) * centerOffset;
                    clone.transform.rotation = q;

                    Vector3 pl = parent != null ? parent.lossyScale : Vector3.one;
                    Vector3 ol = one.lossyScale;
                    clone.transform.localScale = new Vector3(
                        Mathf.Sign(one.localScale.x == 0f ? 1f : one.localScale.x) * Mathf.Abs(ol.x / Mathf.Max(Mathf.Abs(pl.x), 1e-6f)),
                        Mathf.Sign(one.localScale.y == 0f ? 1f : one.localScale.y) * Mathf.Abs(ol.y / Mathf.Max(Mathf.Abs(pl.y), 1e-6f)),
                        Mathf.Sign(one.localScale.z == 0f ? 1f : one.localScale.z) * Mathf.Abs(ol.z / Mathf.Max(Mathf.Abs(pl.z), 1e-6f)));

                    if (!clone.activeSelf) clone.SetActive(true);
                    Undo.RegisterCreatedObjectUndo(clone, "镜像到另一侧");
                    created.Add(clone);
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "镜像 {0}：({1:F3}, {2:F3}, {3:F3}) → ({4:F3}, {5:F3}, {6:F3})　世界尺寸 {7:F2}x{8:F2}x{9:F2}　偏移 {10:F3} m",
                        one.name, c.x, c.y, c.z, p.x, p.y, p.z,
                        WorldSizeOf(clone.transform).x, WorldSizeOf(clone.transform).y, WorldSizeOf(clone.transform).z,
                        d));
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                sb.AppendLine("出错：" + e.Message);
            }

            Undo.CollapseUndoOperations(group);
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());

            if (created.Count > 0)
            {
                var arr = new UnityEngine.Object[created.Count];
                for (int i = 0; i < created.Count; i++) arr[i] = created[i];
                Selection.objects = arr;
                if (SceneView.lastActiveSceneView != null) SceneView.lastActiveSceneView.FrameSelected();
            }

            string text = "镜面：第一排轴线过 (" + F(m1.x) + ", " + F(m1.z) + ")，第二排过 (" + F(m2.x) + ", " + F(m2.z) + ")\n"
                          + "生成 " + created.Count + " 个：\n" + sb;
            LogToFile("⑨镜像 " + text);
            EditorUtility.DisplayDialog("镜像到另一侧", text + "\n可 Ctrl+Z 撤销。", "好");
        }

//         [MenuItem("工具/穿梭车货架/搭建/9-把选中物体复制到另一排（同一位置平移）", false, 41)]
        public static void GenerateTwinOfSelection()
        {
            var sel = Selection.transforms;
            if (sel == null || sel.Length == 0)
            {
                EditorUtility.DisplayDialog("补齐对应件", "先在场景里选中要复制到另一排的物体（可多选）。", "好");
                return;
            }

            Vector3 m1, ex1, ez1, m2, ex2, ez2;
            if (!RowFrame("横向轨道1.", out m1, out ex1, out ez1) || !RowFrame("横向轨道2.", out m2, out ex2, out ez2))
            {
                EditorUtility.DisplayDialog("补齐对应件",
                    "没能算出两排的坐标系。\n需要场景里有“横向轨道1.1~1.9”和“横向轨道2.1~2.9”这些命名台阶面。", "好");
                return;
            }

            Quaternion R1 = Quaternion.LookRotation(ex1, Vector3.up);
            Quaternion R2 = Quaternion.LookRotation(ex2, Vector3.up);
            Quaternion R = R2 * Quaternion.Inverse(R1);
            Quaternion Rinv = Quaternion.Inverse(R);
            Vector3 t = m2 - R * m1;
            Vector3 tinv = m1 - Rinv * m2;

            var sb = new StringBuilder();
            var created = new List<GameObject>();
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();

            try
            {
                for (int i = 0; i < sel.Length; i++)
                {
                    Transform one = sel[i];
                    if (one.GetComponent<MeshFilter>() == null) { sb.AppendLine("跳过 " + one.name + "（没有网格）"); continue; }

                    bool inRow1 = Mathf.Abs(Vector3.Dot(Center(one) - m1, ez1)) <= Mathf.Abs(Vector3.Dot(Center(one) - m2, ez2));
                    Quaternion Rm = inRow1 ? R : Rinv;
                    Vector3 tm = inRow1 ? t : tinv;

                    Vector3 p = Rm * Center(one) + tm;
                    Quaternion q = BestRotationFor(p, one, inRow1 ? m2 : m1, inRow1 ? ez2 : ez1, Rm * one.rotation);

                    Transform twin = FindSameShapeNear(p, one);
                    if (twin != null)
                    {
                        sb.AppendLine("跳过 " + one.name + "：另一排这个位置已经有 " + twin.name);
                        continue;
                    }

                    var parent = one.parent;
                    var clone = UnityEngine.Object.Instantiate(one.gameObject, parent);
                    clone.name = one.name;

                    Vector3 centerOffset = Center(one) - one.position;
                    clone.transform.position = p - (q * Quaternion.Inverse(one.rotation)) * centerOffset;
                    clone.transform.rotation = q;

                    Vector3 pl = parent != null ? parent.lossyScale : Vector3.one;
                    Vector3 ol = one.lossyScale;
                    clone.transform.localScale = new Vector3(
                        Mathf.Sign(one.localScale.x == 0f ? 1f : one.localScale.x) * Mathf.Abs(ol.x / Mathf.Max(Mathf.Abs(pl.x), 1e-6f)),
                        Mathf.Sign(one.localScale.y == 0f ? 1f : one.localScale.y) * Mathf.Abs(ol.y / Mathf.Max(Mathf.Abs(pl.y), 1e-6f)),
                        Mathf.Sign(one.localScale.z == 0f ? 1f : one.localScale.z) * Mathf.Abs(ol.z / Mathf.Max(Mathf.Abs(pl.z), 1e-6f)));

                    if (!clone.activeSelf) clone.SetActive(true);
                    Undo.RegisterCreatedObjectUndo(clone, "补齐对应件");
                    created.Add(clone);
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "生成 {0} → ({1:F3}, {2:F3})　世界尺寸 {3:F2}x{4:F2}x{5:F2}（原 {6:F2}x{7:F2}x{8:F2}）",
                        clone.name, Center(clone.transform).x, Center(clone.transform).z,
                        WorldSizeOf(clone.transform).x, WorldSizeOf(clone.transform).y, WorldSizeOf(clone.transform).z,
                        one.lossyScale.x * MeshSizeOf(one).x, one.lossyScale.y * MeshSizeOf(one).y, one.lossyScale.z * MeshSizeOf(one).z));
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                sb.AppendLine("出错：" + e.Message);
            }

            Undo.CollapseUndoOperations(group);
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());

            if (created.Count > 0)
            {
                var arr = new UnityEngine.Object[created.Count];
                for (int i = 0; i < created.Count; i++) arr[i] = created[i];
                Selection.objects = arr;
                if (SceneView.lastActiveSceneView != null) SceneView.lastActiveSceneView.FrameSelected();
            }

            string text = "第一排中点 (" + F(m1.x) + ", " + F(m1.z) + ")　第二排中点 (" + F(m2.x) + ", " + F(m2.z) + ")\n"
                          + "两排夹角 " + Quaternion.Angle(Quaternion.identity, R).ToString("F2", CultureInfo.InvariantCulture) + "°\n"
                          + "生成 " + created.Count + " 个：\n" + sb;
            LogToFile("⑨ " + text);
            EditorUtility.DisplayDialog("补齐对应件", text + "\n可 Ctrl+Z 撤销。", "好");
        }

        static string F(float v) { return v.ToString("F3", CultureInfo.InvariantCulture); }

        /// <summary>用某一排里所有“横向轨道P.x”命名台阶面 + 它们对侧台阶面，算出这排的中线与方向。</summary>
        static bool RowFrame(string prefix, out Vector3 mid, out Vector3 ex, out Vector3 ez)
        {
            mid = Vector3.zero; ex = Vector3.right; ez = Vector3.forward;
            var all = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            Vector3 sumMid = Vector3.zero, sumDir = Vector3.zero;
            int n = 0, dn = 0;
            for (int i = 0; i < all.Length; i++)
            {
                var t = all[i];
                if (!t.name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                if (Mathf.Abs(t.position.y + 0.25f) > 0.8f) continue;      // 只要第 1 层的
                Transform partner = PartnerOf(t);
                if (partner == null) continue;
                sumMid += (Center(t) + Center(partner)) * 0.5f;
                Vector3 d = LongAxis(t); d.y = 0f;
                if (d.sqrMagnitude > 1e-6f)
                {
                    d.Normalize();
                    if (Vector3.Dot(d, Vector3.right) < 0f) d = -d;       // 统一朝 +X
                    sumDir += d; dn++;
                }
                n++;
            }
            if (n < 3 || dn == 0) return false;
            mid = sumMid / n;
            ex = sumDir.normalized;
            ez = Vector3.Cross(Vector3.up, ex);
            if (ez.sqrMagnitude < 1e-6f) return false;
            ez.Normalize();
            return true;
        }

        /// <summary>
        /// 取“目标排里同型号现有件的朝向”。两排是平移关系，但第一排和第二排的同一零件在模型里
        /// 常常是各写一份、旋转不同（实测补出来的件方向正好反 180°），所以朝向不能继承源件，
        /// 要找目标排里同形件（哪怕在别的列）抄它的旋转。
        /// </summary>
        static Quaternion BestRotationFor(Vector3 p, Transform like, Vector3 rowMid, Vector3 rowEz, Quaternion fallback)
        {
            Vector3 want = WorldSizeOf(like);
            var all = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            Quaternion best = fallback;
            float bd = float.MaxValue;
            for (int i = 0; i < all.Length; i++)
            {
                var t = all[i];
                if (t == like || t.GetComponent<MeshFilter>() == null) continue;
                if (Mathf.Abs(Vector3.Dot(Center(t) - rowMid, rowEz)) > 1.5f) continue;   // 必须在目标排这条带里
                Vector3 s = WorldSizeOf(t);
                if (Mathf.Abs(s.x - want.x) > 0.03f || Mathf.Abs(s.y - want.y) > 0.03f || Mathf.Abs(s.z - want.z) > 0.03f) continue;
                Vector3 d = Center(t) - p; d.y = 0f;
                float dist = d.sqrMagnitude;
                if (dist > 400f) continue;                                                  // 20 m 内
                if (dist < bd) { bd = dist; best = t.rotation; }
            }
            return best;
        }

        static Vector3 MeshSizeOf(Transform t)
        {
            var mf = t.GetComponent<MeshFilter>();
            if (mf == null || mf.sharedMesh == null) return Vector3.zero;
            return mf.sharedMesh.bounds.size;
        }

        static Vector3 WorldSizeOf(Transform t)
        {
            Vector3 s, c;
            WorldSize(t, out s, out c);
            return s;
        }

        /// <summary>在 p 附近找同形件（世界尺寸各轴差 &lt; 0.03 m），用于判断“另一排已经有对应件了”。</summary>
        static Transform FindSameShapeNear(Vector3 p, Transform like)
        {
            Vector3 want = WorldSizeOf(like);
            var all = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            Transform best = null;
            float bd = float.MaxValue;
            for (int i = 0; i < all.Length; i++)
            {
                var t = all[i];
                if (t == like) continue;
                Vector3 d = Center(t) - p;
                d.y = 0f;
                if (d.sqrMagnitude > 0.36f) continue;                      // 0.6 m 以内
                Vector3 s = WorldSizeOf(t);
                if (Mathf.Abs(s.x - want.x) > 0.03f || Mathf.Abs(s.y - want.y) > 0.03f || Mathf.Abs(s.z - want.z) > 0.03f) continue;
                float dist = d.sqrMagnitude;
                if (dist < bd) { bd = dist; best = t; }
            }
            return best;
        }

        /// <summary>
        /// 找"同一侧、其它楼层"里的同形件，再看它在那一层的对侧件落在哪 —— 用它作为本层要补的位置。
        /// 这是拿模型自身的装配关系作参照，比"关于台阶面轴线镜像"可靠（两者实测能差半米）。
        /// </summary>
        static bool TryCrossLevelCounterpart(Transform one, Vector3 mid, Vector3 n,
                                             out Vector3 pos, out Quaternion rot,
                                             out float selfOff, out float newOff, out string how)
        {
            pos = Vector3.zero; rot = Quaternion.identity; selfOff = 0f; newOff = 0f; how = null;

            Vector3 want = WorldSizeOf(one);
            Vector3 c0 = Center(one);
            selfOff = Vector3.Dot(c0 - mid, n);
            int ownBucket = Mathf.RoundToInt(c0.y * 2f);

            var all = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            var items = new List<Transform>();
            var ys = new List<float>();
            var offs = new List<float>();
            for (int i = 0; i < all.Length; i++)
            {
                var t = all[i];
                if (t.GetComponent<MeshFilter>() == null) continue;
                Vector3 s = WorldSizeOf(t);
                if (Mathf.Abs(s.x - want.x) > 0.03f || Mathf.Abs(s.y - want.y) > 0.03f || Mathf.Abs(s.z - want.z) > 0.03f) continue;
                Vector3 cc = Center(t);
                float o = Vector3.Dot(cc - mid, n);
                if (Mathf.Abs(o) > 2.5f) continue;                   // 只看这一排附近的同形件
                items.Add(t); ys.Add(cc.y); offs.Add(o);
            }

            float bestScore = float.MaxValue;
            for (int i = 0; i < items.Count; i++)
            {
                int bucket = Mathf.RoundToInt(ys[i] * 2f);
                if (bucket == ownBucket) continue;                   // 只看别的楼层

                float near = 0f, far = 0f;
                bool hn = false, hf = false;
                Transform farT = null;
                for (int j = 0; j < items.Count; j++)
                {
                    if (Mathf.RoundToInt(ys[j] * 2f) != bucket) continue;
                    float o = offs[j];
                    if (!hn || Mathf.Abs(o - selfOff) < Mathf.Abs(near - selfOff)) { near = o; hn = true; }
                    if (!hf || Mathf.Abs(o - selfOff) > Mathf.Abs(far - selfOff)) { far = o; farT = items[j]; hf = true; }
                }
                if (!hn || !hf) continue;
                if (Mathf.Abs(far - near) < 0.30f) continue;         // 那一层只有一侧，没得参照

                float score = Mathf.Abs(near - selfOff);
                if (score >= bestScore) continue;
                bestScore = score;
                newOff = far;
                pos = c0 + n * (far - selfOff);
                // 朝向沿用"你选中的这一件"：同形件在模型里各自存了一套旋转（有的沿 X、有的沿 Z），
                // 直接抄对侧件的 rotation 会让新件转 90°、世界尺寸也跟着变成 0.30x0.20x17.29。
                rot = one.rotation;
                how = "按 " + (bucket / 2f).ToString("0.0", CultureInfo.InvariantCulture) + " 米高度那一层的对应件";
            }
            return how != null;
        }

        /// <summary>
        /// 用"同形件在这一排两侧的实际位置"求出装配中线，作为镜像面。
        /// 台阶面轴线只反映轨道本身，而装配（长梁、挡边等）往往是围着零件中线对称的，
        /// 两者实测能差 0.2~0.3 m，所以必须先按同形件求中线，否则新件会偏半米。
        /// </summary>
        static Vector3 RefinedMirrorMid(Transform like, Vector3 mid, Vector3 n)
        {
            Vector3 want = WorldSizeOf(like);
            var all = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            float minS = float.MaxValue, maxS = float.MinValue;
            for (int i = 0; i < all.Length; i++)
            {
                var t = all[i];
                if (t == like) continue;
                if (t.GetComponent<MeshFilter>() == null) continue;
                Vector3 s = WorldSizeOf(t);
                if (Mathf.Abs(s.x - want.x) > 0.03f || Mathf.Abs(s.y - want.y) > 0.03f || Mathf.Abs(s.z - want.z) > 0.03f) continue;
                float d = Vector3.Dot(Center(t) - mid, n);
                if (Mathf.Abs(d) > 3f) continue;          // 只看这一排附近的同形件
                if (d < minS) minS = d;
                if (d > maxS) maxS = d;
            }
            if (minS > maxS - 0.30f) return mid;          // 只有一侧，求不出中线
            return mid + n * ((minS + maxS) * 0.5f);
        }


        public static List<GameObject> PairMap(Transform ra1, Transform rb1, Transform[] src,
                                               Transform ra2, Transform rb2, List<Transform> dst, out string report)
        {
            // 两排各自的局部坐标系：mid = 两条台阶面中点，ex = 沿排方向，ez = 两台阶面之间的跨向
            Vector3 m1, ex1, ez1, m2, ex2, ez2;
            Frame(ra1, rb1, out m1, out ex1, out ez1);
            Frame(ra2, rb2, out m2, out ex2, out ez2);

            Quaternion R1 = Quaternion.LookRotation(ex1, Vector3.up);
            Quaternion R2 = Quaternion.LookRotation(ex2, Vector3.up);
            Quaternion R = R2 * Quaternion.Inverse(R1);      // 第一排方向 → 第二排方向
            Vector3 t = m2 - R * m1;                          // 再把中点对到中点

            // 用“已经存在的那一个模型”校正残余误差（两排的轨距/台阶面本身有几十毫米差异）
            bool haveAnchor = false;
            Vector3 dPos = Vector3.zero;
            Quaternion dRot = Quaternion.identity;
            Transform srcMatched = null;
            Transform dstMatched = null;
            float matchErr = float.MaxValue;

            for (int d = 0; d < dst.Count; d++)
            {
                Vector3 dp = Center(dst[d]);
                for (int s = 0; s < src.Length; s++)
                {
                    Vector3 pred = R * Center(src[s]) + t;
                    float e = (dp - pred).magnitude;
                    if (e < matchErr) { matchErr = e; srcMatched = src[s]; dstMatched = dst[d]; }
                }
            }

            if (srcMatched != null)
            {
                Vector3 predP = R * Center(srcMatched) + t;
                dPos = Center(dstMatched) - predP;
                haveAnchor = true;
                // 只取“位置”残差。旋转不再跟着基准件走：这些预制体件的局部轴各不相同，
                // 用基准件反推 dRot 会把 90° 的轴差带进来（实测生成出来的件轴向偏 90°）。
            }

            var created = new List<GameObject>();
            var where = new StringBuilder();
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();

            for (int s = 0; s < src.Length; s++)
            {
                var one = src[s];
                if (one == srcMatched) continue;            // 这个位置第二排已经有了，不重复生成

                var parent = dstMatched != null ? dstMatched.parent : one.parent;
                var clone = UnityEngine.Object.Instantiate(one.gameObject, parent);
                clone.name = one.name;

                Vector3 p = R * Center(one) + t + (haveAnchor ? dPos : Vector3.zero);
                Quaternion q = BestRotationFor(p, one, m2, ez2, R * one.rotation);

                // 让“网格中心”落在算出来的位置：扣掉中心与 transform.position 的偏移
                Vector3 centerOffset = Center(one) - one.position;
                clone.transform.position = p - (q * Quaternion.Inverse(one.rotation)) * centerOffset;
                clone.transform.rotation = q;

                // ★ localScale 不能直接抄：这些件是预制体子物体，各父节点的 lossyScale 差很多，
                //   直接抄会得到“尺寸很小/很大”的克隆。要按世界缩放换算，并保留负缩放（镜像件）。
                Vector3 pl = parent != null ? parent.lossyScale : Vector3.one;
                Vector3 ol = one.lossyScale;
                clone.transform.localScale = new Vector3(
                    Mathf.Sign(one.localScale.x == 0f ? 1f : one.localScale.x) * Mathf.Abs(ol.x / Mathf.Max(Mathf.Abs(pl.x), 1e-6f)),
                    Mathf.Sign(one.localScale.y == 0f ? 1f : one.localScale.y) * Mathf.Abs(ol.y / Mathf.Max(Mathf.Abs(pl.y), 1e-6f)),
                    Mathf.Sign(one.localScale.z == 0f ? 1f : one.localScale.z) * Mathf.Abs(ol.z / Mathf.Max(Mathf.Abs(pl.z), 1e-6f)));

                // 有的预制体子物体是 inactive 的，克隆出来会“看不见”，这里强制打开
                if (!clone.activeSelf) clone.SetActive(true);

                Undo.RegisterCreatedObjectUndo(clone, "对照补全");
                created.Add(clone);
                where.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  · {0} → ({1:F3}, {2:F3})　层级 {3}　可见 {4}",
                    clone.name, Center(clone.transform).x, Center(clone.transform).z,
                    GetPath(clone.transform), clone.activeInHierarchy ? "是" : "否（父物体被隐藏）"));
            }

            Undo.CollapseUndoOperations(group);
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());

            float rowGap = Vector3.Distance(m1, m2);
            report = string.Format(CultureInfo.InvariantCulture,
                "第一排中点 ({0:F3}, {1:F3})　第二排中点 ({2:F3}, {3:F3})　两排相距 {8:F3} m\n" +
                "两排轨距：{4:F3} → {5:F3} m　夹角 {6:F2}°　平移 ({9:F3}, {10:F3})\n" +
                "已有模型与预测位置的残差：{7:F4} m\n生成 {11} 个：\n{12}",
                m1.x, m1.z, m2.x, m2.z,
                Vector3.Distance(Center(ra1), Center(rb1)),
                Vector3.Distance(Center(ra2), Center(rb2)),
                Quaternion.Angle(Quaternion.identity, R),
                matchErr, rowGap,
                dPos.x, dPos.z,
                created.Count,
                created.Count == 0
                    ? "（一个都没生成：第二排已经有全部对应件。若你觉得不对，多半是②里选的两条台阶面跟①是同一排，请先点③再重来）"
                    : where.ToString());

            if (created.Count == 0 && rowGap < 2f)
                report += "\n⚠ 两次选中的台阶面几乎在同一处（相距 " + rowGap.ToString("F2", CultureInfo.InvariantCulture) + " m），很可能①②选的是同一排。";

            return created;
        }

        // 已从菜单移除（被「搭建/8 镜像到同一排的另一侧」「搭建/9 复制到另一排」取代，代码保留备查）
        // [MenuItem("工具/穿梭车货架/搭建/8-对照补全③清除第一排登记", false, 32)]
        public static void ClearMirrorTemplate()
        {
            _srcRails = null;
            _srcObjs = null;
            EditorPrefs.DeleteKey(RegKeyRails);
            EditorPrefs.DeleteKey(RegKeyObjs);
            Debug.Log("[对照补全] 已清除登记");
            EditorUtility.DisplayDialog("对照补全 ③", "已清除第一排的登记。", "好");
        }

        // 登记写进 EditorPrefs：脚本重编译（域重载）后静态字段会丢，用户重选很烦。
        const string RegKeyRails = "ShuttleRack.Pair.Rails";
        const string RegKeyObjs = "ShuttleRack.Pair.Objs";

        static void SaveReg()
        {
            EditorPrefs.SetString(RegKeyRails, Ids(_srcRails));
            EditorPrefs.SetString(RegKeyObjs, Ids(_srcObjs));
        }

        static void LoadReg()
        {
            var rails = Resolve(EditorPrefs.GetString(RegKeyRails, ""));
            var objs = Resolve(EditorPrefs.GetString(RegKeyObjs, ""));
            if (rails != null && rails.Length == 2 && objs != null && objs.Length > 0)
            {
                _srcRails = rails;
                _srcObjs = objs;
            }
        }

        static string Ids(Transform[] arr)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < arr.Length; i++)
            {
                if (arr[i] == null) continue;
                if (sb.Length > 0) sb.Append('|');
                sb.Append(GlobalObjectId.GetGlobalObjectIdSlow(arr[i].gameObject).ToString());
            }
            return sb.ToString();
        }

        static Transform[] Resolve(string packed)
        {
            if (string.IsNullOrEmpty(packed)) return null;
            var parts = packed.Split('|');
            var list = new List<Transform>();
            for (int i = 0; i < parts.Length; i++)
            {
                GlobalObjectId gid;
                if (!GlobalObjectId.TryParse(parts[i], out gid)) return null;
                var o = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid);
                var go = o as GameObject;
                if (go == null) return null;
                list.Add(go.transform);
            }
            return list.ToArray();
        }

        /// <summary>把一次选中拆成“两条台阶面 + 其余模型”。</summary>
        static bool SplitSelection(Transform[] sel, out Transform ra, out Transform rb, out List<Transform> objs, out string msg)
        {
            ra = null; rb = null; objs = new List<Transform>(); msg = "";
            if (sel == null || sel.Length < 3)
            {
                msg = "至少要选 3 个物体：同一个轨位左右两条台阶面 + 紧邻的模型。\n（现在只选了 " + (sel == null ? 0 : sel.Length) + " 个）";
                return false;
            }

            int a, b;
            if (!FindRailPair(sel, out a, out b))
            {
                msg = "没在选中里认出“左右两条台阶面”。\n\n判定规则：又细又长（最长边 ≥ 0.8 m、另两边 ≤ 0.35 m），" +
                      "两条之间的水平间距在 0.5~2.0 m 之间。";
                return false;
            }

            ra = sel[a]; rb = sel[b];
            for (int i = 0; i < sel.Length; i++) if (i != a && i != b) objs.Add(sel[i]);
            if (objs.Count == 0) { msg = "除了两条台阶面，还要选上紧邻的模型。"; return false; }
            return true;
        }

        /// <summary>由两条台阶面定义一个轨位的局部坐标系。</summary>
        static void Frame(Transform ra, Transform rb, out Vector3 mid, out Vector3 ex, out Vector3 ez)
        {
            Vector3 pa = Center(ra), pb = Center(rb);
            mid = (pa + pb) * 0.5f;

            ez = pb - pa; ez.y = 0f;
            if (ez.sqrMagnitude < 1e-6f) ez = Vector3.forward;
            ez.Normalize();

            Vector3 along = LongAxis(ra) + LongAxis(rb); along.y = 0f;
            if (along.sqrMagnitude < 1e-6f) along = Vector3.Cross(Vector3.up, ez);
            along -= ez * Vector3.Dot(along, ez);
            if (along.sqrMagnitude < 1e-6f) along = Vector3.Cross(Vector3.up, ez);
            ex = along.normalized;

            // 两排都用“朝 +X”的约定，方向才对得上（两排台阶面的长轴朝向可能相反）
            if (Vector3.Dot(ex, Vector3.right) < 0f) ex = -ex;
        }

        /// <summary>
        /// 用与选中台阶面同型号的所有件，按列（沿排方向分箱）求每列两条台阶面的中点，
        /// 再把这些中点拟合成一条直线——这就是整排真正的轴线（这条排不是严格平行 X 轴的）。
        /// </summary>
        static bool FitRowAxis(Transform railA, Vector3 mid, Vector3 dir, Vector3 n, out Vector3 p0, out Vector3 axisDir)
        {
            p0 = mid;
            axisDir = dir;
            Vector3 shape = Vector3.zero, c0;
            if (!WorldSize(railA, out shape, out c0)) return false;

            var ts = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            var along = new List<float>();
            var across = new List<float>();
            var pts = new List<Vector2>();

            for (int i = 0; i < ts.Length; i++)
            {
                Vector3 s, c;
                if (!WorldSize(ts[i], out s, out c)) continue;
                if (!SameShape(s, shape)) continue;
                Vector3 d = c - mid;
                if (Mathf.Abs(Vector3.Dot(d, n)) > 2.0f) continue;   // 只看这一排
                along.Add(Vector3.Dot(d, dir));
                across.Add(Vector3.Dot(d, n));
                pts.Add(new Vector2(Vector3.Dot(d, dir), Vector3.Dot(d, n)));
            }
            if (pts.Count < 6) return false;

            // 沿排方向分箱（0.6 m 一列），每列取跨向的最小/最大，求中点
            var bins = new Dictionary<int, Vector2>();
            for (int i = 0; i < pts.Count; i++)
            {
                int k = Mathf.RoundToInt(pts[i].x / 0.6f);
                Vector2 cur;
                if (!bins.TryGetValue(k, out cur))
                {
                    bins[k] = new Vector2(pts[i].x, 0f);
                    cur = bins[k];
                }
                bins[k] = new Vector2(cur.x, Mathf.Max(cur.y, pts[i].y));   // 先记最大值
            }
            // 再做一遍取最小值，得到每列的 [min,max]
            var lo = new Dictionary<int, float>();
            for (int i = 0; i < pts.Count; i++)
            {
                int k = Mathf.RoundToInt(pts[i].x / 0.6f);
                float v;
                lo[k] = lo.TryGetValue(k, out v) ? Mathf.Min(v, pts[i].y) : pts[i].y;
            }

            var mids = new List<Vector2>();
            foreach (var kv in bins)
            {
                float mn = lo[kv.Key], mx = kv.Value.y;
                if (mx - mn < 0.6f) continue;      // 这一列只有一侧，跳过
                mids.Add(new Vector2((mn + mx) * 0.5f, kv.Key * 0.6f));  // (跨向偏移, 沿排位置)
            }
            if (mids.Count < 3) return false;

            // 拟合 跨向 = a*沿排 + b
            int cnt = mids.Count;
            float sx = 0, sy = 0, sxx = 0, sxy = 0;
            for (int i = 0; i < cnt; i++) { sx += mids[i].y; sy += mids[i].x; sxx += mids[i].y * mids[i].y; sxy += mids[i].y * mids[i].x; }
            float den = cnt * sxx - sx * sx;
            float a = Mathf.Abs(den) < 1e-6f ? 0f : (cnt * sxy - sx * sy) / den;
            float b = (sy - a * sx) / cnt;

            // 轴线每前进 1 米沿 dir，跨向移动 a 米
            axisDir = (dir + n * a).normalized;
            p0 = mid + n * b;
            Debug.Log(string.Format(CultureInfo.InvariantCulture,
                "[镜像] 用 {0} 列台阶面中点数拟合轴线：跨向斜率 {1:F4}，偏移 {2:F4} m", cnt, a, b));
            return true;
        }

        static bool SameShape(Vector3 a, Vector3 b)
        {
            return Mathf.Abs(a.x - b.x) < 0.06f && Mathf.Abs(a.y - b.y) < 0.06f && Mathf.Abs(a.z - b.z) < 0.06f;
        }

        /// <summary>在选中里找“又细又长、间距 0.5~2 m”的一对：优先细长比大、轨距接近 1.05 的。</summary>
        static bool FindRailPair(Transform[] sel, out int a, out int b)
        {
            a = b = -1;
            float best = float.MinValue;
            for (int i = 0; i < sel.Length; i++)
            {
                if (!IsStripLike(sel[i])) continue;
                for (int j = i + 1; j < sel.Length; j++)
                {
                    if (!IsStripLike(sel[j])) continue;
                    Vector3 d = Center(sel[j]) - Center(sel[i]);
                    d.y = 0f;
                    float sep = d.magnitude;
                    if (sep < 0.5f || sep > 2.0f) continue;
                    float score = -Mathf.Abs(sep - 1.05f) * 3f + StripScore(sel[i]) + StripScore(sel[j]);
                    if (score > best) { best = score; a = i; b = j; }
                }
            }
            return a >= 0 && b >= 0;
        }

        static float StripScore(Transform t)
        {
            Vector3 s;
            Vector3 c;
            if (!WorldSize(t, out s, out c)) return 0f;
            float max = Mathf.Max(s.x, Mathf.Max(s.y, s.z));
            float mid = Mathf.Min(s.x, Mathf.Min(s.y, s.z));
            if (max < 1e-4f) return 0f;
            return max / Mathf.Max(mid, 0.01f);
        }

        static bool IsStripLike(Transform t)
        {
            Vector3 s, c;
            if (!WorldSize(t, out s, out c)) return false;
            float max = Mathf.Max(s.x, Mathf.Max(s.y, s.z));
            float mid = s.x + s.y + s.z - max - Mathf.Min(s.x, Mathf.Min(s.y, s.z));
            float min = Mathf.Min(s.x, Mathf.Min(s.y, s.z));
            if (!(max >= 0.8f && mid <= 0.35f && min <= 0.35f && max >= 5f * Mathf.Max(mid, 0.01f))) return false;

            // ★ 台阶面是“水平放着的细长条”；竖直立柱（高 17 米的柱子）也满足上面的长宽比，
            //   以前没排除它，导致 FindRailPair 会把两根立柱当成“左右两条台阶面”，算出来的坐标系完全错。
            if (max > 2.2f) return false;                      // 台阶面长约 1.34 m，17 m 的柱子直接排除
            Vector3 axis = LongAxis(t);
            if (Mathf.Abs(axis.y) > 0.25f) return false;       // 长轴必须基本水平
            return true;
        }

        static Vector3 Center(Transform t)
        {
            Vector3 s, c;
            if (!WorldSize(t, out s, out c)) return t.position;
            return c;
        }

        /// <summary>层级路径，便于在 Console/对话框里定位新生成的物体。</summary>
        static string GetPath(Transform t)
        {
            var sb = new StringBuilder(t.name);
            var p = t.parent;
            int guard = 0;
            while (p != null && guard++ < 32) { sb.Insert(0, p.name + "/"); p = p.parent; }
            return sb.ToString();
        }

        static bool WorldSize(Transform t, out Vector3 size, out Vector3 center)
        {
            size = Vector3.zero;
            center = t.position;
            var mf = t.GetComponent<MeshFilter>();
            if (mf == null || mf.sharedMesh == null) return false;
            Bounds w = WorldBounds(t, mf.sharedMesh.bounds);
            size = w.size;
            center = w.center;
            return true;
        }

        /// <summary>物体的最长边在世界空间里的方向（投影到水平面）。</summary>
        static Vector3 LongAxis(Transform t)
        {
            Vector3 s, c;
            if (!WorldSize(t, out s, out c)) return t.forward;
            Vector3 ax = t.TransformDirection(Vector3.right);
            Vector3 ay = t.TransformDirection(Vector3.up);
            Vector3 az = t.TransformDirection(Vector3.forward);
            float lx = Mathf.Abs(Vector3.Dot(ax, Vector3.right)) * s.x + Mathf.Abs(Vector3.Dot(ax, Vector3.up)) * s.y + Mathf.Abs(Vector3.Dot(ax, Vector3.forward)) * s.z;
            float ly = Mathf.Abs(Vector3.Dot(ay, Vector3.right)) * s.x + Mathf.Abs(Vector3.Dot(ay, Vector3.up)) * s.y + Mathf.Abs(Vector3.Dot(ay, Vector3.forward)) * s.z;
            float lz = Mathf.Abs(Vector3.Dot(az, Vector3.right)) * s.x + Mathf.Abs(Vector3.Dot(az, Vector3.up)) * s.y + Mathf.Abs(Vector3.Dot(az, Vector3.forward)) * s.z;
            Vector3 best = ax;
            float bl = lx;
            if (ly > bl) { best = ay; bl = ly; }
            if (lz > bl) { best = az; }
            return best;
        }

        /// <summary>
        /// 离线自检（不保存场景）：拿 P1 第 4 列 + 第 6 列的两个模型，映射到 P2 第 4 列 + 第 6 列（那里已有一个），
        /// 检查补出来的那一个是不是正好落在 P2 第 6 列真实件上。
        /// </summary>
        public static void BatchTestPair()
        {
            try
            {
                if (EditorSceneManager.GetActiveScene().path != ScenePath)
                    EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);

                Transform p1a = FindByName("横向轨道1.4");
                Transform p2a = FindByName("横向轨道2.4");
                Transform p1objA = FindByName("横向轨道1.6");
                Transform p2objA = FindByName("横向轨道2.6");

                var sb = new StringBuilder();
                if (p1a == null || p2a == null || p1objA == null || p2objA == null)
                {
                    sb.AppendLine("缺对象 p1a/p2a/p1objA/p2objA");
                    File.WriteAllText("mirror-test.txt", sb.ToString(), new UTF8Encoding(false));
                    EditorApplication.Exit(0);
                    return;
                }

                Transform p1b = PartnerOf(p1a);
                Transform p2b = PartnerOf(p2a);
                Transform p1objB = PartnerOf(p1objA);
                Transform expect = PartnerOf(p2objA);

                if (p1b == null || p2b == null || p1objB == null || expect == null)
                {
                    sb.AppendLine("没能按几何找到对侧台阶面 p1b/p2b/p1objB/expect");
                    File.WriteAllText("mirror-test.txt", sb.ToString(), new UTF8Encoding(false));
                    EditorApplication.Exit(0);
                    return;
                }

                string report;
                var created = PairMap(p1a, p1b, new[] { p1objA, p1objB }, p2a, p2b,
                                      new List<Transform> { p2objA }, out report);

                sb.AppendLine(report);
                sb.AppendLine("P1 轨位：(" + Center(p1a).x.ToString("F3", CultureInfo.InvariantCulture) + ", " + Center(p1a).z.ToString("F3", CultureInfo.InvariantCulture) + ") / ("
                              + Center(p1b).x.ToString("F3", CultureInfo.InvariantCulture) + ", " + Center(p1b).z.ToString("F3", CultureInfo.InvariantCulture) + ")");
                sb.AppendLine("P2 轨位：(" + Center(p2a).x.ToString("F3", CultureInfo.InvariantCulture) + ", " + Center(p2a).z.ToString("F3", CultureInfo.InvariantCulture) + ") / ("
                              + Center(p2b).x.ToString("F3", CultureInfo.InvariantCulture) + ", " + Center(p2b).z.ToString("F3", CultureInfo.InvariantCulture) + ")");

                if (created.Count > 0)
                {
                    Vector3 got = Center(created[0].transform);
                    Vector3 exp = Center(expect);
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "补出来的件落在 ({0:F3}, {1:F3})；P2 第 6 列真实件 {2} 在 ({3:F3}, {4:F3})；相差 {5:F4} m",
                        got.x, got.z, expect.name, exp.x, exp.z, Vector3.Distance(got, exp)));
                }
                else sb.AppendLine("没有生成任何件（可能把两个都当成已存在了）");

                File.WriteAllText("mirror-test.txt", sb.ToString(), new UTF8Encoding(false));
                Debug.Log(sb.ToString());
                EditorApplication.Exit(0);
            }
            catch (Exception e)
            {
                File.WriteAllText("mirror-test.txt", "异常：" + e, new UTF8Encoding(false));
                EditorApplication.Exit(1);
            }
        }

        /// <summary>按几何找同列（同一轨位）另一侧的台阶面：同高、x 差 ≤0.35、跨距 0.5~1.4 m。</summary>
        static Transform PartnerOf(Transform rail)
        {
            Vector3 c = Center(rail);
            Transform best = null;
            float bd = float.MaxValue;
            var all = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                var t = all[i];
                if (t == rail || !IsStripLike(t)) continue;
                Vector3 d = Center(t) - c;
                if (Mathf.Abs(d.y) > 1.0f) continue;
                if (Mathf.Abs(d.x) > 0.35f) continue;
                float dist = new Vector2(d.x, d.z).magnitude;
                if (dist < 0.5f || dist > 1.4f) continue;
                if (dist < bd) { bd = dist; best = t; }
            }
            return best;
        }

        static Transform FindByName(string name)
        {
            var all = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            for (int i = 0; i < all.Length; i++) if (all[i].name == name) return all[i];
            return null;
        }

        // ─────────────────────────── 9 抬高第六层层顶 ───────────────────────────


//         [MenuItem("工具/穿梭车货架/搭建/10-抬高第六层层顶（伸长立柱）", false, 42)]
        public static void RaiseTopInteractive()
        {
            if (!EditorUtility.DisplayDialog("抬高第六层层顶",
                    string.Format("会把竖直立柱的顶端往上拉长 {0:F2} 米，并把 {1:F2} 米以上的构件整体上移 {0:F2} 米。\n\n" +
                                  "改完可以 Ctrl+Z 整批撤销。继续？", TopRaiseDelta, TopThreshold), "继续", "取消"))
                return;

            int nPosts, nMoved;
            RaiseTop(out nPosts, out nMoved, true);
            EditorUtility.DisplayDialog("抬高第六层层顶",
                string.Format("已拉长立柱 {0} 个、上移顶部构件 {1} 个。", nPosts, nMoved), "好");
        }

        public static void BatchRaiseTop()
        {
            try
            {
                if (EditorSceneManager.GetActiveScene().path != ScenePath)
                    EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);

                BackupScene("抬高前");
                int nPosts, nMoved;
                RaiseTop(out nPosts, out nMoved, true);
                EditorSceneManager.SaveScene(EditorSceneManager.GetActiveScene());
                Debug.Log(string.Format("[抬高] 立柱 {0} 个、顶部构件 {1} 个，已保存。", nPosts, nMoved));
                EditorApplication.Exit(0);
            }
            catch (Exception e)
            {
                Debug.LogError("[抬高] 失败：" + e);
                EditorApplication.Exit(1);
            }
        }

        static void RaiseTop(out int nPosts, out int nMoved, bool useUndo)
        {
            nPosts = 0;
            nMoved = 0;

            var renderers = UnityEngine.Object.FindObjectsOfType<MeshRenderer>(true);
            var posts = new List<MeshRenderer>();
            var tops = new List<Transform>();
            var seen = new HashSet<int>();

            for (int i = 0; i < renderers.Length; i++)
            {
                var mr = renderers[i];
                var mf = mr.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null) continue;
                Bounds w = WorldBounds(mr.transform, mf.sharedMesh.bounds);
                bool tallThin = w.size.y > 4f && w.size.x < 0.5f && w.size.z < 0.5f;
                if (tallThin)
                {
                    if (seen.Add(mr.transform.GetInstanceID())) posts.Add(mr);
                }
                else if (w.min.y > TopThreshold)
                {
                    if (seen.Add(mr.transform.GetInstanceID())) tops.Add(mr.transform);
                }
            }

            if (useUndo) Undo.IncrementCurrentGroup();
            int group = useUndo ? Undo.GetCurrentGroup() : 0;

            // 立柱：找到“真正朝上”的那根局部轴来伸缩（这些模型的局部 Z 才是竖直方向，直接拉 Y 会变长在水平方向）
            for (int i = 0; i < posts.Count; i++)
            {
                if (useUndo) Undo.RecordObject(posts[i].transform, "拉长立柱");
                if (ExtendUp(posts[i].transform, TopRaiseDelta, true)) nPosts++;
                if (useUndo) EditorUtility.SetDirty(posts[i].transform);
            }

            for (int i = 0; i < tops.Count; i++)
            {
                var t = tops[i];
                if (useUndo) Undo.RecordObject(t, "上移顶部构件");
                t.position += Vector3.up * TopRaiseDelta;
                if (useUndo) EditorUtility.SetDirty(t);
                nMoved++;
            }

            if (useUndo)
            {
                Undo.CollapseUndoOperations(group);
                EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
            }
        }

        /// <summary>
        /// 把一个物体沿“世界向上”方向拉长 delta：自动挑出与世界 up 最接近的局部轴来缩放，
        /// 缩放后把底面推回原位。返回是否成功。
        /// </summary>
        static bool ExtendUp(Transform t, float delta, bool growUp)
        {
            var mf = t.GetComponent<MeshFilter>();
            if (mf == null || mf.sharedMesh == null) return false;
            Bounds local = mf.sharedMesh.bounds;
            Bounds w = WorldBounds(t, local);
            float bottom = w.min.y, top = w.max.y;
            float h = top - bottom;
            if (h < 0.01f) return false;

            int axis = AxisClosestToUp(t);
            float f = growUp ? (h + delta) / h : Mathf.Max(0.05f, (top - bottom + delta) / h);

            var ls = t.localScale;
            if (axis == 0) ls.x *= f; else if (axis == 1) ls.y *= f; else ls.z *= f;
            t.localScale = ls;

            Bounds w2 = WorldBounds(t, local);
            float dy = bottom - w2.min.y;
            if (Mathf.Abs(dy) > 0.0005f) t.position += Vector3.up * dy;
            return true;
        }

        static int AxisClosestToUp(Transform t)
        {
            Vector3 ax = t.TransformDirection(Vector3.right);
            Vector3 ay = t.TransformDirection(Vector3.up);
            Vector3 az = t.TransformDirection(Vector3.forward);
            int axis = 1;
            float best = Mathf.Abs(ay.y);
            if (Mathf.Abs(ax.y) > best) { axis = 0; best = Mathf.Abs(ax.y); }
            if (Mathf.Abs(az.y) > best) { axis = 2; best = Mathf.Abs(az.y); }
            return axis;
        }

        // ─────────────────────── 10 把选中物体顶面拉到指定高度 ───────────────────────

//         [MenuItem("工具/穿梭车货架/搭建/11-把选中物体顶面拉到指定高度", false, 43)]
        public static void StretchSelectionToTop()
        {
            var sel = Selection.transforms;
            if (sel == null || sel.Length == 0)
            {
                EditorUtility.DisplayDialog("拉伸到层顶", "请先在场景里选中要补高的立柱。", "好");
                return;
            }

            string s = EditorInputDialog.Show("拉伸到层顶",
                "目标顶面高度（米）", TargetTopY.ToString("F2", CultureInfo.InvariantCulture));
            if (string.IsNullOrEmpty(s)) return;
            float target;
            if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out target))
            {
                EditorUtility.DisplayDialog("拉伸到层顶", "请输入一个数字，例如 8.15。", "好");
                return;
            }

            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            int ok = 0, skip = 0;

            foreach (var t in sel)
            {
                var r = t.GetComponent<Renderer>();
                var mf = t.GetComponent<MeshFilter>();
                if (r == null || mf == null || mf.sharedMesh == null) { skip++; continue; }

                Bounds w = WorldBounds(t, mf.sharedMesh.bounds);
                float delta = target - w.max.y;
                if (delta <= 0.01f || w.size.y < 0.01f) { skip++; continue; }

                Undo.RecordObject(t, "拉伸到层顶");
                if (ExtendUp(t, delta, true)) ok++; else skip++;
                EditorUtility.SetDirty(t);
            }

            Undo.CollapseUndoOperations(group);
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
            EditorUtility.DisplayDialog("拉伸到层顶",
                string.Format("已把 {0} 个物体拉到顶面 {1:F2} 米，跳过 {2} 个（可 Ctrl+Z 撤销）。", ok, target, skip), "好");
        }

        static Bounds WorldBounds(Transform t, Bounds local)
        {
            Vector3 min = Vector3.one * float.MaxValue;
            Vector3 max = Vector3.one * float.MinValue;
            for (int i = 0; i < 8; i++)
            {
                var p = new Vector3(
                    (i & 1) == 0 ? local.min.x : local.max.x,
                    (i & 2) == 0 ? local.min.y : local.max.y,
                    (i & 4) == 0 ? local.min.z : local.max.z);
                var w = t.TransformPoint(p);
                min = Vector3.Min(min, w);
                max = Vector3.Max(max, w);
            }
            var b = new Bounds();
            b.SetMinMax(min, max);
            return b;
        }

        static void BackupScene(string tag)
        {
            string root = Directory.GetParent(Application.dataPath) != null
                ? Directory.GetParent(Application.dataPath).FullName
                : Application.dataPath;
            string dir = Path.Combine(root, "_改前备份");
            Directory.CreateDirectory(dir);
            string dst = Path.Combine(dir, "场景-" + tag + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".unity");
            File.Copy(Path.Combine(root, ScenePath.Replace('/', Path.DirectorySeparatorChar)), dst, true);
            Debug.Log("[备份] " + dst);
        }
    }

    /// <summary>一个最小的“输入一行文字”的模态小窗（Unity 没有内置的输入框）。</summary>
    public class EditorInputDialog : EditorWindow
    {
        string _value = "";
        string _title = "";
        bool _done;

        public static string Show(string title, string label, string defaultValue)
        {
            var w = CreateInstance<EditorInputDialog>();
            w._title = title;
            w._value = defaultValue ?? "";
            w._label = label;
            w.position = new Rect(Screen.width * 0.5f - 180f, Screen.height * 0.5f - 60f, 360f, 110f);
            w.ShowModalUtility();
            return w._done ? w._value : null;
        }

        string _label = "";

        void OnGUI()
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(_label);
            GUI.SetNextControlName("v");
            _value = EditorGUILayout.TextField(_value);
            EditorGUILayout.Space();
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("确定"))
                {
                    _done = true;
                    Close();
                }
                if (GUILayout.Button("取消"))
                {
                    _done = false;
                    Close();
                }
            }
            if (Event.current.type == EventType.Repaint && GUI.GetNameOfFocusedControl() != "v")
                GUI.FocusControl("v");
        }
    }
}
