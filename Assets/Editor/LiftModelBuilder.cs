using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using ShuttleRack;

namespace ShuttleRack.EditorTools
{
    /// <summary>
    /// 把提升机（底座 / 立柱 / 顶梁 / 轿厢）直接建进场景。
    /// 这样它和货架一样是【常驻场景物体】，不按 Play 也能看到、能选中、能改。
    /// </summary>
    public static class LiftModelBuilder
    {
        private const string MenuRoot = "工具/穿梭车货架/";
        private const string LiftRootName = "\u63D0\u5347\u673A";   // 提升机
        private const string CartName     = "\u5C0F\u8F66";         // 小车

        // ==================================================================
//         [MenuItem(MenuRoot + "搭建/6-生成提升机到场景", false, 32)]
        public static void BuildLiftModel()
        {
            BuildIntoScene(LiftRootName, -1, -1);
        }

//         [MenuItem(MenuRoot + "搭建/6b-生成第二台提升机到场景", false, 33)]
        public static void BuildSecondLiftModel()
        {
            BuildIntoScene(LiftRootName + "2", -1, -1);
        }

        /// <summary>
        /// 把一台提升机建进场景（编辑期常驻）。rootName 决定是第一台还是第二台；
        /// cellA/cellB 传 -1 表示按 ShuttleDirector 里的 liftCell / liftCell2 取。
        /// </summary>
        public static void BuildIntoScene(string rootName, int cellA, int cellB)
        {
            if (Application.isPlaying)
            {
                EditorUtility.DisplayDialog("\u63D0\u5347\u673A",
                    "运行模式下不能生成场景模型，请先停止 Play。", "\u597D");
                return;
            }

            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();

            // ---------- 1. 找到 RackGrid / ShuttleDirector ----------
            RackGrid grid = null;
            ShuttleDirector dir = null;
            foreach (var r in scene.GetRootGameObjects())
            {
                if (grid == null) grid = r.GetComponentInChildren<RackGrid>(true);
                if (dir == null) dir = r.GetComponentInChildren<ShuttleDirector>(true);
            }
            if (grid == null)
            {
                EditorUtility.DisplayDialog("\u63D0\u5347\u673A",
                    "场景里找不到 RackGrid。\n请先执行菜单「工具/穿梭车货架/4-一键搭建运动系统」。", "\u597D");
                return;
            }

            // ---------- 2. 扫描轨道网格 ----------
            grid.Build();
            if (!grid.IsBuilt || grid.Nodes.Count == 0)
            {
                EditorUtility.DisplayDialog("\u63D0\u5347\u673A",
                    "没扫描到任何轨道物体，无法确定提升机的位置和层高。", "\u597D");
                return;
            }

            List<int> levels = grid.Levels;
            int maxLevel = levels.Count > 0 ? levels[levels.Count - 1] : 6;

            // ---------- 3. 提升机单元格（轨道被删掉也能插值出来） ----------
            Vector2Int cell = cellA >= 0 && cellB >= 0
                ? new Vector2Int(cellA, cellB)
                : (dir != null
                    ? (rootName == LiftRootName + "2" ? dir.liftCell2 : dir.liftCell)
                    : new Vector2Int(2, 1));
            RackNode liftNode = grid.EnsureCell(cell.x, cell.y);
            if (liftNode == null)
            {
                EditorUtility.DisplayDialog("\u63D0\u5347\u673A",
                    "无法确定提升机单元格 (A=" + cell.x + ",B=" + cell.y + ") 的位置。\n" +
                    "请确认这一列还有别的轨道物体。", "\u597D");
                return;
            }

            // ---------- 4. 各层行驶平面（= 该层轨面 − 台阶高） ----------
            float step = dir != null ? dir.railStepHeight : 0.16f;
            float[] levelTopY = new float[maxLevel + 2];
            for (int c = 0; c < levelTopY.Length; c++)
            {
                int lv = Mathf.Clamp(c, 1, maxLevel);
                float top = grid.RailTopForCell(cell.x, cell.y, lv, liftNode.Pos);
                if (float.IsNaN(top)) top = grid.LevelRailTopY(lv);
                if (float.IsNaN(top)) top = liftNode.Pos.y;
                levelTopY[c] = top - step;
            }

            // ---------- 5. 轿厢 / 立柱尺寸（必须和 ShuttleDirector 用同一套算法） ----------
            // 运行时的调用是：
            //   lift.Build(grid, _levelTopY, _maxLevel,
            //              max(CartRig.bodyWidth, 托盘宽度), CartRig.bodyDepth)
            // 所以这里也要算出同样的两个值，否则编辑期模型和 Play 后的模型会差一圈。
            float gauge = dir != null ? dir.gaugeLongitudinal : 1.44f;
            float factor = dir != null ? Mathf.Max(dir.palletWidthFactor, 0.1f) : 1.05f;

            // 托盘宽度：autoFitPalletToGauge 打开时，托盘会被缩放到 = 纵向轮距 × 倍率
            float palletW = 0f;
            string palletName = dir != null ? dir.palletObjectName : "\u6258\u76D8";
            Transform srcPallet = RackGrid.FindByName(palletName);
            if (srcPallet == null) srcPallet = RackGrid.FindByNameContains(palletName);
            if (srcPallet != null)
            {
                var rs = srcPallet.GetComponentsInChildren<Renderer>();
                if (rs != null && rs.Length > 0)
                {
                    Bounds b = rs[0].bounds;
                    for (int i = 1; i < rs.Length; i++) b.Encapsulate(rs[i].bounds);

                    bool autoFit = dir == null || dir.autoFitPalletToGauge;
                    palletW = autoFit
                        ? gauge * factor
                        : b.size.x * Mathf.Max(dir != null ? dir.palletScale : 1f, 0.01f);
                }
            }

            // 车体尺寸：场景里已经有当前版本的「穿梭车」模型，就直接用它的实测值（与 Play 后一致）；
            // 否则按 CartRig 的公式推（宽度 ×bodyWidthFactor，长度 ×bodyLengthFactor）
            Transform srcCart = RackGrid.FindByName(CartName);
            if (srcCart == null) srcCart = RackGrid.FindByNameContains(CartName);

            Bounds cartBounds = new Bounds();
            bool hasCartBounds = false;
            if (srcCart != null)
            {
                var rr = srcCart.GetComponentInChildren<Renderer>();
                if (rr != null) { cartBounds = rr.bounds; hasCartBounds = true; }
            }

            float bodyW = (hasCartBounds ? cartBounds.size.x : 1.35f) *
                          (dir != null ? Mathf.Max(dir.bodyWidthFactor, 0.2f) : 0.95f);
            float bodyD = (hasCartBounds ? cartBounds.size.z : 1.39f) *
                          (dir != null ? Mathf.Clamp(dir.bodyLengthFactor, 0.2f, 1.5f) : 0.75f);

            Transform rigTf = RackGrid.FindByName(ShuttleDirector.RigRootName);
            if (rigTf == null) rigTf = RackGrid.FindByNameContains(ShuttleDirector.RigRootName);
            if (rigTf != null)
            {
                var rig = rigTf.GetComponent<CartRig>();
                if (rig != null && rig.modelVersion == CartRig.ModelVersion)
                {
                    if (rig.bodyWidth > 0.01f) bodyW = rig.bodyWidth;
                    if (rig.bodyDepth > 0.01f) bodyD = rig.bodyDepth;
                }
            }

            float cartW = Mathf.Max(bodyW, palletW > 0.01f ? palletW : bodyW);
            float cartD = bodyD;

            // ---------- 6. 已有就重建 ----------
            GameObject exist = null;
            foreach (var r in scene.GetRootGameObjects())
                if (r.name == rootName) { exist = r; break; }

            if (exist != null)
            {
                bool again = EditorUtility.DisplayDialog("\u63D0\u5347\u673A",
                    "场景里已经有「" + rootName + "」了。\n重新生成会用新参数覆盖旧的模型层级。",
                    "\u91CD\u65B0\u751F\u6210", "\u53D6\u6D88");
                if (!again) { Selection.activeGameObject = exist; return; }
                Undo.DestroyObjectImmediate(exist);
            }

            // ---------- 7. 生成 ----------
            var root = new GameObject(rootName);
            var lift = root.AddComponent<RackLift>();
            lift.cell = cell;
            if (dir != null)
            {
                lift.moveSpeed = dir.liftSpeed;
                lift.lengthScale = Mathf.Max(dir.liftLengthScale, 0.05f);
                lift.widthScale = Mathf.Max(dir.liftWidthScale, 0.05f);
            }

            // 顶梁高度 = 货架第 6 层顶部（层顶横梁的世界 Y），两台提升机用同一个值
            float rackTop = float.MinValue;
            foreach (var mr in Object.FindObjectsOfType<MeshRenderer>())
            {
                if (mr == null) continue;
                Bounds b = mr.bounds;
                if (b.max.y < 0.5f || b.max.y > 40f) continue;
                if (b.size.x > 60f || b.size.z > 60f) continue;
                if (b.max.y > rackTop) rackTop = b.max.y;
            }
            if (rackTop > 0f) lift.topYTarget = rackTop;

            lift.Build(grid, levelTopY, maxLevel, cartW, cartD);

            // 层级全部建完之后再注册撤销，Ctrl+Z 才能一次删干净
            Undo.RegisterCreatedObjectUndo(root, "生成提升机模型");

            EditorSceneManager.MarkSceneDirty(scene);
            Selection.activeGameObject = root;
            EditorGUIUtility.PingObject(root);

            string report = string.Format(
                "提升机已生成到场景（编辑期常驻显示，不用 Play 也能看到）。\n\n" +
                "根节点：{0}\n" +
                "单元格：(A={1}, B={2})　位置 {6}\n" +
                "服务层数：1 ~ {3}（轿厢初始停在第 1 层）\n" +
                "轿厢 / 立柱尺寸：宽 {4:F3} × 深 {5:F3}\n" +
                "  （车体 {7:F3} × {8:F3}，托盘宽 {9:F3} —— 与 Play 时同一套算法）\n\n" +
                "★ 记得 Ctrl+S 保存场景。",
                rootName, cell.x, cell.y, maxLevel, cartW, cartD,                liftNode.Pos.ToString("F3"), bodyW, bodyD, palletW);

            Debug.Log("[LiftModelBuilder]\n" + report);
            EditorUtility.DisplayDialog("\u63D0\u5347\u673A\u6A21\u578B", report, "\u597D");
        }

        // ==================================================================
//         [MenuItem(MenuRoot + "搭建/6c-用选中物体的顶面作为提升机顶高", false, 34)]
        public static void AlignTopToSelection()
        {
            if (Application.isPlaying)
            {
                EditorUtility.DisplayDialog("\u63D0\u5347\u673A", "请先停止 Play。", "\u597D");
                return;
            }

            var sel = Selection.transforms;
            if (sel == null || sel.Length == 0)
            {
                EditorUtility.DisplayDialog("\u63D0\u5347\u673A",
                    "请先在场景里选中「第六层顶端的横梁」（任意一根都行），再点这个菜单。", "\u597D");
                return;
            }

            float topY = float.MinValue;
            string who = "";
            foreach (var t in sel)
            {
                var rs = t.GetComponentsInChildren<Renderer>(true);
                foreach (var r in rs)
                {
                    if (r == null) continue;
                    if (r.bounds.max.y > topY) { topY = r.bounds.max.y; who = t.name; }
                }
            }
            if (topY <= 0f || topY == float.MinValue)
            {
                EditorUtility.DisplayDialog("\u63D0\u5347\u673A", "选中的物体没有可测量的网格。", "\u597D");
                return;
            }

            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            var msg = new System.Text.StringBuilder();
            msg.AppendLine("顶高取自：" + who + " 的顶面  y = " + topY.ToString("F3") + "\n");
            int n = 0;
            foreach (var r in scene.GetRootGameObjects())
            {
                if (r.name != LiftRootName && r.name != LiftRootName + "2") continue;
                var lift = r.GetComponent<RackLift>();
                if (lift == null) continue;
                Undo.RegisterFullObjectHierarchyUndo(r, "提升机顶高对齐");
                lift.RebuildTop(topY);
                n++;
                msg.AppendLine("  " + r.name + "：顶梁 y = " + lift.builtTopY.ToString("F3"));
            }

            if (n == 0)
            {
                EditorUtility.DisplayDialog("\u63D0\u5347\u673A",
                    "场景里没有生成过的提升机，请先用 6 / 6b 生成。", "\u597D");
                return;
            }

            EditorSceneManager.MarkSceneDirty(scene);
            msg.AppendLine("\n★ 满意的话 Ctrl+S 保存场景；不满意 Ctrl+Z 撤回。");
            Debug.Log("[LiftModelBuilder]\n" + msg);
            EditorUtility.DisplayDialog("\u63D0\u5347\u673A\u9876\u9AD8", msg.ToString(), "\u597D");
        }

        // ==================================================================
//         [MenuItem(MenuRoot + "搭建/7-删除提升机模型", false, 35)]
        public static void DeleteLiftModel()
        {
            if (Application.isPlaying)
            {
                EditorUtility.DisplayDialog("\u63D0\u5347\u673A", "请先停止 Play。", "\u597D");
                return;
            }

            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            var found = new List<GameObject>();
            foreach (var r in scene.GetRootGameObjects())
                if (r.name == LiftRootName || r.name == LiftRootName + "2") found.Add(r);

            if (found.Count == 0)
            {
                EditorUtility.DisplayDialog("\u63D0\u5347\u673A", "场景里没有生成的提升机模型。", "\u597D");
                return;
            }

            foreach (var go in found) Undo.DestroyObjectImmediate(go);
            EditorSceneManager.MarkSceneDirty(scene);
            Debug.Log("[LiftModelBuilder] 已删除 " + found.Count + " 个提升机模型。");
        }
    }
}
