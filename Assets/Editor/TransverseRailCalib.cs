using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace ShuttleRack.EditorTools
{
    /// <summary>
    /// 横向轨道位置校准（按层）。
    ///
    /// 思路：只在【同一层】量一次横向轨道轴线 —— 选中某一段横向轨道「两侧」的物体
    /// （跑轮台阶面所在的那两个物体，名字不必叫“横向轨道”，任意带网格的物体都行），
    /// 两者的中间就是这条横向轨道的轴线。两条换轨排各量一组。
    ///
    /// 其余层不用再量：横向轨道和纵向轨道是刚性连接、层间间距一致，
    /// 所以第 C 层的位置 = 第 1 层的位置 + 纵向轨道实测的层间位移（X/Z）。
    ///
    /// 结果写进场景里的 RackGrid：横向节点按当前层套用 dx / dz 修正。
    ///
    /// 用法：
    ///   1. 在一层上，选中「换轨排1 的某一段的两侧」两个物体 → 点该行的「用选中物体指定」
    ///   2. 再选中「换轨排2 的某一段的两侧」两个物体 → 点另一行的「用选中物体指定」
    ///      （也可以一次性选好 4 个物体，用「按前后自动分组」）
    ///   3. 点「重新计算」，表格里会列出每一层的 dx / dz
    ///   4. 点「应用到 RackGrid」，写进场景，重新进 Play 生效
    /// </summary>
    public class TransverseCalibWindow : EditorWindow
    {
        const string MenuRoot = "工具/穿梭车货架/";

        static readonly Regex LongRx = new Regex(
            "^" + Regex.Escape(RackGrid.LongPrefix) + @"\s*(\d+)\s*\.\s*(\d+)\s*\.\s*(\d+)$");
        // 横向轨道物体只用来给「测到的轴线」找一个基准格子（列号 / 基准坐标），不需要用户去选它
        static readonly Regex RailRx = new Regex(
            "^" + Regex.Escape(RackGrid.TransPrefix) + @"\s*(\d+)\s*\.\s*(\d+)(?:\s*\(\d+\))?$");

        class LevelInfo
        {
            public int level;
            public float y;
            public float topY;
        }

        class RailHit
        {
            public Transform tf;
            public int railRow;
            public int col;
            public int level;
            public float pivotX, pivotZ;
            public float geoX, geoZ;
        }

        /// <summary>一组换轨排的「两侧」物体</summary>
        class SideGroup
        {
            public int railRow;
            public readonly List<Transform> objs = new List<Transform>();
            public Vector3 center;
            public bool ok;
            public string note = "未指定";
        }

        class Row
        {
            public int level;
            public int railRow;
            public float dx;
            public float dz;
            public bool useTopY;
            public float topY;
            public bool measured;    // 该层是实测层
        }

        RackGrid _grid;
        Vector2 _scroll;
        readonly List<Row> _rows = new List<Row>();
        readonly List<SideGroup> _groups = new List<SideGroup>();

        string _info = "在一层上选中「同一条横向轨道某一段的两侧」两个物体，再用对应那一行的按钮指定。";
        TransverseAlign _basis = TransverseAlign.GeoCenter;
        bool _useDrift = true;      // 其余层按纵向轨道的层间位移推算
        int _refLevel = -1;
        int _workLevel = 1;

        // ==================================================================
        // 已从菜单移除（当前网格用 transverseZShift 统一校准，逐层标定已不用；代码保留备查）
        // [MenuItem(MenuRoot + "诊断/5-横向轨道位置校准（按层）", false, 61)]
        public static void Open()
        {
            var w = GetWindow<TransverseCalibWindow>("横向轨道校准");
            w.minSize = new Vector2(680f, 480f);
            w.RefreshScene();
        }

        // 已从菜单移除（同上）
        // [MenuItem(MenuRoot + "诊断/6-清除横向轨道校准", false, 62)]
        public static void ClearCalibration()
        {
            var g = FindGrid();
            if (g == null)
            {
                EditorUtility.DisplayDialog("横向轨道校准", "场景里没有 RackGrid 组件。", "好");
                return;
            }

            Undo.RecordObject(g, "清除横向轨道校准");
            g.transverseCalib = new List<TransverseCalib>();
            g.useTransverseCalib = false;
            EditorUtility.SetDirty(g);
            EditorSceneManager.MarkSceneDirty(g.gameObject.scene);

            Debug.Log("[TransverseCalib] 已清除横向轨道按层校准（useTransverseCalib = false）。", g);
        }

        // ==================================================================
        void OnEnable() { RefreshScene(); }

        static RackGrid FindGrid()
        {
            var all = UnityEngine.Object.FindObjectsOfType<RackGrid>(true);
            return (all != null && all.Length > 0) ? all[0] : null;
        }

        void RefreshScene()
        {
            _grid = FindGrid();
            _workLevel = _grid != null ? _grid.workLevel : 1;
            _basis = _grid != null ? _grid.transverseAlign : TransverseAlign.GeoCenter;

            Dictionary<string, float> lz, lx;
            var levels = ScanLongitudinal(out lz, out lx);
            var rails = ScanRails(levels);

            RebuildGroups(rails);
            LoadRowsFromGrid();
        }

        /// <summary>按场景里实际存在的换轨排（横向轨道名字的第一段数字）建立分组</summary>
        void RebuildGroups(List<RailHit> rails)
        {
            var rows = new List<int>();
            for (int i = 0; i < rails.Count; i++)
                if (!rows.Contains(rails[i].railRow)) rows.Add(rails[i].railRow);
            rows.Sort();
            if (rows.Count == 0) { rows.Add(1); rows.Add(2); }

            var old = new List<SideGroup>(_groups);
            _groups.Clear();
            for (int i = 0; i < rows.Count; i++)
            {
                var g = new SideGroup { railRow = rows[i] };
                for (int j = 0; j < old.Count; j++)
                {
                    if (old[j].railRow != g.railRow) continue;
                    g.objs.AddRange(old[j].objs);
                    g.center = old[j].center;
                    g.ok = old[j].ok;
                    g.note = old[j].note;
                    break;
                }
                _groups.Add(g);
            }
        }

        void LoadRowsFromGrid()
        {
            _rows.Clear();
            if (_grid == null) return;

            for (int i = 0; i < _grid.transverseCalib.Count; i++)
            {
                var c = _grid.transverseCalib[i];
                if (c == null) continue;
                _rows.Add(new Row
                {
                    level = c.level,
                    railRow = c.railRow,
                    dx = c.dx,
                    dz = c.dz,
                    useTopY = c.useTopY,
                    topY = c.topY
                });
            }
            SortRows();
        }

        void SortRows()
        {
            _rows.Sort((a, b) =>
                a.level != b.level ? a.level.CompareTo(b.level) : a.railRow.CompareTo(b.railRow));
        }

        // ==================================================================
        // 场景扫描
        // ==================================================================
        static List<LevelInfo> ScanLongitudinal(out Dictionary<string, float> longZ,
                                                out Dictionary<string, float> longX)
        {
            var sumY = new Dictionary<int, float>();
            var sumTop = new Dictionary<int, float>();
            var cnt = new Dictionary<int, int>();
            longZ = new Dictionary<string, float>();
            longX = new Dictionary<string, float>();

            foreach (Transform t in RackGrid.AllTransforms())
            {
                var m = LongRx.Match(t.name);
                if (!m.Success) continue;

                int c = int.Parse(m.Groups[3].Value);
                var rend = t.GetComponent<Renderer>();
                float top = rend != null ? rend.bounds.max.y : t.position.y;

                float s, st;
                int n;
                sumY.TryGetValue(c, out s); sumY[c] = s + t.position.y;
                sumTop.TryGetValue(c, out st); sumTop[c] = st + top;
                cnt.TryGetValue(c, out n); cnt[c] = n + 1;

                string key = m.Groups[1].Value + "_" + m.Groups[2].Value + "_" + c;
                longZ[key] = t.position.z;
                longX[key] = t.position.x;
            }

            var res = new List<LevelInfo>();
            foreach (var kv in sumY)
            {
                int n = Mathf.Max(cnt[kv.Key], 1);
                res.Add(new LevelInfo { level = kv.Key, y = kv.Value / n, topY = sumTop[kv.Key] / n });
            }
            res.Sort((a, b) => a.level.CompareTo(b.level));
            return res;
        }

        static int NearestLevel(List<LevelInfo> levels, float y)
        {
            int best = levels.Count > 0 ? levels[0].level : -1;
            float bestD = float.MaxValue;
            for (int i = 0; i < levels.Count; i++)
            {
                float d = Mathf.Abs(y - levels[i].y);
                if (d < bestD) { bestD = d; best = levels[i].level; }
            }
            return best;
        }

        static List<RailHit> ScanRails(List<LevelInfo> levels)
        {
            var res = new List<RailHit>();
            foreach (Transform t in RackGrid.AllTransforms())
            {
                var m = RailRx.Match(t.name);
                if (!m.Success) continue;

                var rend = t.GetComponent<Renderer>();
                if (rend == null) continue;

                var b = rend.bounds;
                res.Add(new RailHit
                {
                    tf = t,
                    railRow = int.Parse(m.Groups[1].Value),
                    col = int.Parse(m.Groups[2].Value),
                    level = NearestLevel(levels, t.position.y),
                    pivotX = t.position.x,
                    pivotZ = t.position.z,
                    geoX = b.center.x,
                    geoZ = b.center.z
                });
            }
            return res;
        }

        /// <summary>同一换轨排、指定层里，离给定点最近的横向轨道物体（用来确定基准格子）</summary>
        static RailHit NearestRail(List<RailHit> rails, int railRow, int level, Vector3 p)
        {
            return NearestRail(rails, railRow, level, p, false);
        }

        /// <summary>railRow &lt;= 0 或 anyRow=true 时不限换轨排</summary>
        static RailHit NearestRail(List<RailHit> rails, int railRow, int level, Vector3 p, bool anyRow)
        {
            RailHit best = null;
            float bestD = float.MaxValue;
            for (int i = 0; i < rails.Count; i++)
            {
                var r = rails[i];
                if (!anyRow && r.railRow != railRow) continue;
                if (r.level != level) continue;
                float dx = r.geoX - p.x;
                float dz = r.geoZ - p.z;
                float d = dx * dx + dz * dz;
                if (d < bestD) { bestD = d; best = r; }
            }
            return best;
        }

        float BasisX(RailHit r) { return _basis == TransverseAlign.ObjectPivot ? r.pivotX : r.geoX; }
        float BasisZ(RailHit r) { return _basis == TransverseAlign.ObjectPivot ? r.pivotZ : r.geoZ; }

        /// <summary>用同一 (A,B) 的纵向轨道，算第 from 层到第 to 层的位移（货架倾斜/刚性连接）</summary>
        static float Drift(Dictionary<string, float> map, int from, int to)
        {
            if (from == to) return 0f;
            float sum = 0f;
            int n = 0;
            foreach (var kv in map)
            {
                string[] p = kv.Key.Split('_');
                string ka = p[0] + "_" + p[1] + "_" + from;
                string kb = p[0] + "_" + p[1] + "_" + to;
                float za, zb;
                if (!map.TryGetValue(ka, out za) || !map.TryGetValue(kb, out zb)) continue;
                sum += zb - za;
                n++;
            }
            return n > 0 ? sum / n : 0f;
        }

        // ==================================================================
        // 指定「两侧」物体
        // ==================================================================
        /// <summary>选中的物体里，所有带渲染器的（不要求名字）</summary>
        static List<Transform> PickedObjects(out List<Vector3> centers)
        {
            centers = new List<Vector3>();
            var res = new List<Transform>();
            foreach (var t in Selection.transforms)
            {
                if (t == null) continue;

                Bounds b;
                if (!TryGetBounds(t, out b)) continue;

                res.Add(t);
                centers.Add(b.center);
            }
            return res;
        }

        static bool TryGetBounds(Transform t, out Bounds bounds)
        {
            var rends = t.GetComponentsInChildren<Renderer>(true);
            if (rends == null || rends.Length == 0) { bounds = new Bounds(); return false; }

            bounds = rends[0].bounds;
            for (int i = 1; i < rends.Length; i++) bounds.Encapsulate(rends[i].bounds);
            return true;
        }

        void AssignGroup(SideGroup g)
        {
            List<Vector3> centers;
            var objs = PickedObjects(out centers);
            if (objs.Count == 0)
            {
                _info = "选中的物体里没有带渲染器的网格，请在 Hierarchy / Scene 里选中跑轮台阶面所在的物体。";
                return;
            }

            g.objs.Clear();
            g.objs.AddRange(objs);

            Vector3 sum = Vector3.zero;
            for (int i = 0; i < centers.Count; i++) sum += centers[i];
            g.center = sum / centers.Count;
            g.ok = true;
            g.note = string.Format("{0} 个物体，中心 ({1:F3}, {2:F3})", objs.Count, g.center.x, g.center.z);

            Recompute();
        }

        void ClearGroup(SideGroup g)
        {
            g.objs.Clear();
            g.ok = false;
            g.note = "未指定";
            Recompute();
        }

        /// <summary>一次选中 4 个（两条轨道各两侧）时：按 Z 前后自动分成两组</summary>
        void AutoAssign()
        {
            List<Vector3> centers;
            var objs = PickedObjects(out centers);
            if (objs.Count < 2)
            {
                _info = "至少选中 2 个物体（两条轨道各两侧 = 4 个）。";
                return;
            }

            // 按 Z 排序后在最宽的空隙处切成两组
            var order = new List<int>();
            for (int i = 0; i < objs.Count; i++) order.Add(i);
            order.Sort((a, b) => centers[a].z.CompareTo(centers[b].z));

            int cut = objs.Count / 2;
            if (objs.Count >= 3)
            {
                float bestGap = -1f;
                for (int i = 0; i + 1 < order.Count; i++)
                {
                    float gap = centers[order[i + 1]].z - centers[order[i]].z;
                    if (gap > bestGap) { bestGap = gap; cut = i + 1; }
                }
            }

            var groups = new List<List<int>>();
            groups.Add(new List<int>());
            groups.Add(new List<int>());
            for (int i = 0; i < order.Count; i++)
                groups[i < cut ? 0 : 1].Add(order[i]);

            // 两组按中心 Z 排序，分别给 Z 较小的换轨排 / 较大的换轨排
            var gInfo = new List<SideGroup>();
            for (int k = 0; k < 2; k++)
            {
                if (groups[k].Count == 0) continue;
                var g = new SideGroup();
                Vector3 sum = Vector3.zero;
                for (int i = 0; i < groups[k].Count; i++)
                {
                    int idx = groups[k][i];
                    g.objs.Add(objs[idx]);
                    sum += centers[idx];
                }
                g.center = sum / groups[k].Count;
                g.ok = true;
                gInfo.Add(g);
            }
            if (gInfo.Count == 2 && gInfo[0].center.z > gInfo[1].center.z)
            {
                var tmp = gInfo[0]; gInfo[0] = gInfo[1]; gInfo[1] = tmp;
            }

            // 用该层的横向轨道物体判断每组属于哪个换轨排（比"按 Z 大小猜"可靠）
            Dictionary<string, float> lz, lx;
            var levels = ScanLongitudinal(out lz, out lx);
            var rails = ScanRails(levels);

            for (int i = 0; i < gInfo.Count; i++)
            {
                var g = gInfo[i];
                int lv = NearestLevel(levels, g.center.y);
                var near = NearestRail(rails, 0, lv, g.center, true);
                var target = near != null ? _groups.Find(x => x.railRow == near.railRow) : null;
                if (target == null) continue;

                target.objs.Clear();
                target.objs.AddRange(g.objs);
                target.center = g.center;
                target.ok = true;
                target.note = string.Format("自动分组：{0} 个物体，中心 ({1:F3}, {2:F3})",
                    target.objs.Count, target.center.x, target.center.z);
            }

            Recompute();
        }

        // ==================================================================
        // 计算
        // ==================================================================
        void Recompute()
        {
            _grid = FindGrid();
            _workLevel = _grid != null ? _grid.workLevel : 1;
            _basis = _grid != null ? _grid.transverseAlign : TransverseAlign.GeoCenter;

            Dictionary<string, float> longZ, longX;
            var levels = ScanLongitudinal(out longZ, out longX);
            if (levels.Count == 0)
            {
                _info = "场景里找不到「纵向轨道A.B.C」物体，没法推算层间位置。";
                return;
            }

            var rails = ScanRails(levels);
            if (rails.Count == 0)
            {
                _info = "场景里找不到「横向轨道P.A」物体，没法给测到的轴线找基准格子。";
                return;
            }

            // 参考层 = 第一个已指定的分组所在层
            _refLevel = -1;
            for (int i = 0; i < _groups.Count; i++)
            {
                if (!_groups[i].ok) continue;
                _refLevel = NearestLevel(levels, _groups[i].center.y);
                break;
            }
            if (_refLevel < 0)
            {
                _info = "还没有指定任何「两侧」物体。";
                return;
            }

            var measuredRows = new List<int>();
            var newRows = new List<Row>();
            var sb = new StringBuilder();

            sb.AppendFormat("基准：{0}；参考层：C{1}；目标层：C{2}（RackGrid.workLevel）\n",
                _basis == TransverseAlign.ObjectPivot ? "轨道物体原点" : "轨道几何中心", _refLevel, _workLevel);

            int nextLv = -1;
            for (int k = 0; k < levels.Count; k++)
                if (levels[k].level > _workLevel) { nextLv = levels[k].level; break; }
            if (nextLv > 0 && _useDrift)
                sb.AppendFormat("其余层按纵向轨道实测的层间位移推算（C{0}→C{1}：ΔX={2:F3}，ΔZ={3:F3}）\n\n",
                    _workLevel, nextLv,
                    Drift(longX, _workLevel, nextLv), Drift(longZ, _workLevel, nextLv));
            else
                sb.AppendLine();

            for (int i = 0; i < _groups.Count; i++)
            {
                var g = _groups[i];
                if (!g.ok) continue;

                var baseRail = NearestRail(rails, g.railRow, _refLevel, g.center);
                if (baseRail == null)
                {
                    g.note = string.Format("C{0} 没有换轨排 {1} 的横向轨道物体，无法作基准", _refLevel, g.railRow);
                    continue;
                }

                float dxWork = (g.center.x - BasisX(baseRail)) + Drift(longX, _refLevel, _workLevel);
                float dzWork = (g.center.z - BasisZ(baseRail)) + Drift(longZ, _refLevel, _workLevel);

                measuredRows.Add(g.railRow);

                for (int k = 0; k < levels.Count; k++)
                {
                    var lv = levels[k];
                    newRows.Add(new Row
                    {
                        level = lv.level,
                        railRow = g.railRow,
                        dx = dxWork + (_useDrift ? Drift(longX, _workLevel, lv.level) : 0f),
                        dz = dzWork + (_useDrift ? Drift(longZ, _workLevel, lv.level) : 0f),
                        topY = lv.topY,
                        useTopY = false,
                        measured = lv.level == _refLevel
                    });
                }

                sb.AppendFormat("换轨排 {0}：轴线 ({1:F3}, {2:F3})，基准格子 {3}（A{4}），离基准 {5:F3} m\n",
                    g.railRow, g.center.x, g.center.z, baseRail.tf.name, baseRail.col,
                    Mathf.Sqrt((g.center.x - baseRail.geoX) * (g.center.x - baseRail.geoX) +
                               (g.center.z - baseRail.geoZ) * (g.center.z - baseRail.geoZ)));
            }

            // 没重新量的换轨排：保留原有行，避免把另一条轨道的校准清掉
            for (int i = 0; i < _rows.Count; i++)
            {
                if (measuredRows.Contains(_rows[i].railRow)) continue;
                newRows.Add(_rows[i]);
            }

            _rows.Clear();
            _rows.AddRange(newRows);
            SortRows();

            sb.AppendLine();
            for (int i = 0; i < _rows.Count; i++)
            {
                var r = _rows[i];
                sb.AppendFormat("C{0} P{1}：dx = {2:F3}   dz = {3:F3}{4}\n",
                    r.level, r.railRow, r.dx, r.dz,
                    r.measured ? "   ← 实测层" : (_useDrift ? "   （按层间位移推算）" : "   （同实测层）"));
            }

            _info = sb.ToString();
            Debug.Log("[TransverseCalib]\n" + _info);
        }

        // ==================================================================
        void Apply()
        {
            _grid = FindGrid();
            if (_grid == null) { _info = "场景里没有 RackGrid 组件，无法写入。"; return; }
            if (_rows.Count == 0) { _info = "没有可写入的校准数据，先指定「两侧」物体并重新计算。"; return; }

            Undo.RecordObject(_grid, "横向轨道按层校准");

            var list = new List<TransverseCalib>();
            for (int i = 0; i < _rows.Count; i++)
            {
                var r = _rows[i];
                list.Add(new TransverseCalib
                {
                    level = r.level,
                    railRow = r.railRow,
                    dx = r.dx,
                    dz = r.dz,
                    useTopY = r.useTopY,
                    topY = r.topY
                });
            }

            _grid.transverseCalib = list;
            _grid.useTransverseCalib = true;

            EditorUtility.SetDirty(_grid);
            EditorSceneManager.MarkSceneDirty(_grid.gameObject.scene);

            _info = string.Format("已写入 {0} 项校准（RackGrid 在「{1}」上）。重新进 Play 生效。", list.Count, _grid.name);
            Debug.Log("[TransverseCalib] " + _info);
        }

        // ==================================================================
        void OnGUI()
        {
            EditorGUILayout.Space(4);
            EditorGUILayout.HelpBox(
                "1. 在一层上，选中同一条横向轨道「某一段的两侧」两个物体（跑轮台阶面所在的物体，名字不限）\n" +
                "2. 点对应那一行换轨排的「用选中物体指定」；两条换轨排各指定一次\n" +
                "   （也可以一次性选好 4 个物体，点「按前后自动分组」）\n" +
                "3. 「重新计算」后表格里就是每一层的 dx / dz；最后点「应用到 RackGrid」",
                MessageType.None);

            EditorGUILayout.Space(4);
            GUILayout.Label(string.Format("目标 RackGrid：{0}（workLevel = C{1}，基准 = {2}）",
                _grid != null ? _grid.name : "未找到",
                _workLevel,
                _basis == TransverseAlign.ObjectPivot ? "轨道物体原点" : "轨道几何中心"), EditorStyles.miniLabel);

            EditorGUILayout.Space(4);
            GUILayout.Label("横向轨道「两侧」物体", EditorStyles.boldLabel);

            for (int i = 0; i < _groups.Count; i++)
            {
                var g = _groups[i];
                GUILayout.BeginHorizontal();
                GUILayout.Label(string.Format("换轨排 {0}", g.railRow), GUILayout.Width(70));

                if (GUILayout.Button("用选中物体指定", GUILayout.Width(120))) AssignGroup(g);
                GUI.enabled = g.ok;
                if (GUILayout.Button("清除", GUILayout.Width(60))) ClearGroup(g);
                GUI.enabled = true;

                GUILayout.Label(g.ok
                        ? g.note + "：" + NamesOf(g.objs)
                        : "未指定（选中该轨道某一段两侧的两个物体）",
                    EditorStyles.miniLabel);
                GUILayout.EndHorizontal();
            }

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("按前后自动分组（一次选 4 个）")) AutoAssign();
            if (GUILayout.Button("重新计算", GUILayout.Width(100))) Recompute();
            GUILayout.EndHorizontal();

            _useDrift = EditorGUILayout.ToggleLeft(
                "其余层按纵向轨道的层间位移推算（关掉 = 其余层直接用测到的那一层的 X/Z）", _useDrift);

            EditorGUILayout.Space(4);
            GUILayout.BeginHorizontal();
            GUI.enabled = _rows.Count > 0;
            if (GUILayout.Button("应用到 RackGrid", GUILayout.Height(26))) Apply();
            GUI.enabled = true;
            if (GUILayout.Button("从 RackGrid 重新读取", GUILayout.Height(26), GUILayout.Width(160)))
            {
                RefreshScene();
                Recompute();
            }
            GUILayout.EndHorizontal();

            EditorGUILayout.Space(6);

            if (_rows.Count == 0)
            {
                EditorGUILayout.HelpBox("还没有校准数据：先指定「两侧」物体。", MessageType.Info);
            }
            else
            {
                GUILayout.Label("层  换轨排      dx         dz       轨面高度", EditorStyles.boldLabel);
                _scroll = EditorGUILayout.BeginScrollView(_scroll, GUILayout.MinHeight(160));
                for (int i = 0; i < _rows.Count; i++)
                {
                    var r = _rows[i];
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("C" + r.level, GUILayout.Width(34));
                    GUILayout.Label("P" + r.railRow, GUILayout.Width(32));

                    r.dx = EditorGUILayout.FloatField(r.dx, GUILayout.Width(72));
                    r.dz = EditorGUILayout.FloatField(r.dz, GUILayout.Width(72));

                    r.useTopY = EditorGUILayout.ToggleLeft("", r.useTopY, GUILayout.Width(16));
                    GUI.enabled = r.useTopY;
                    r.topY = EditorGUILayout.FloatField(r.topY, GUILayout.Width(72));
                    GUI.enabled = true;

                    GUILayout.Label(r.measured ? "实测层" : "按层间位移推算", EditorStyles.miniLabel, GUILayout.Width(110));
                    GUILayout.EndHorizontal();
                }
                EditorGUILayout.EndScrollView();
            }

            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("说明", EditorStyles.boldLabel);
            EditorGUILayout.TextArea(_info, GUILayout.MinHeight(90));
        }

        static string NamesOf(List<Transform> objs)
        {
            if (objs.Count == 0) return "";
            var sb = new StringBuilder();
            for (int i = 0; i < objs.Count; i++)
            {
                if (i > 0) sb.Append(" + ");
                sb.Append(objs[i].name);
            }
            return sb.ToString();
        }
    }
}
