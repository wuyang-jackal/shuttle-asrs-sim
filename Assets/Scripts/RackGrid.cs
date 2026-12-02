using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ShuttleRack
{
    public enum RackNodeKind
    {
        /// <summary>纵向节点：位于某列(A)某行(B)的纵向轨道上，小车沿 Z 向行驶</summary>
        Longitudinal,
        /// <summary>横向节点：位于某换轨排(P)某列(A)的横向轨道上，小车沿 X 向行驶</summary>
        Transverse
    }

    /// <summary>轨道网格里的一个可停靠点</summary>
    public class RackNode
    {
        public string Id;
        public RackNodeKind Kind;

        /// <summary>列号 1..9 —— 对应物体的第一个数字</summary>
        public int A;
        /// <summary>行号 0..5 —— 对应物体的第二个数字（仅纵向节点有效）</summary>
        public int B;
        /// <summary>换轨排 1..2 —— 对应物体的第一个数字（仅横向节点有效）</summary>
        public int P;
        /// <summary>层号 —— 对应物体的第三个数字（仅纵向节点有效）</summary>
        public int C;

        /// <summary>世界坐标（直接取自场景里轨道物体的真实位置，因此天然包含货架的微小倾角）</summary>
        public Vector3 Pos;

        /// <summary>是否属于进货口/出货口单元格</summary>
        public bool IsPort;

        public readonly List<RackNode> Neighbors = new List<RackNode>();

        public override string ToString()
        {
            return Kind == RackNodeKind.Longitudinal
                ? string.Format("L(A{0},B{1},C{2})", A, B, C)
                : string.Format("T(P{0},A{1})", P, A);
        }
    }

    /// <summary>
    /// 某一层、某一组换轨排（横向轨道）在虚拟坐标系里的位置修正。
    /// 基础位置取自第 workLevel 层轨道物体的原点（pivot），这里存的是【相对基础位置】的偏移。
    /// 由菜单「工具/穿梭车货架/13-横向轨道位置校准（按层）」实测生成，也可以在 Inspector 里手改。
    /// </summary>
    [System.Serializable]
    public class TransverseCalib
    {
        /// <summary>层号 C（纵向轨道名字的第三段数字）</summary>
        public int level = 1;
        /// <summary>换轨排编号 P（横向轨道名字的第一段数字）</summary>
        public int railRow = 1;
        /// <summary>X 方向修正（沿轨道方向，一般 0）</summary>
        public float dx = 0f;
        /// <summary>Z 方向修正（横向轴线方向，用来纠正各层之间的错位）</summary>
        public float dz = 0f;
        /// <summary>勾选后，该层横向轨面高度用 topY，而不是按层间高差推算</summary>
        public bool useTopY;
        /// <summary>该层横向轨面（托托盘的高处平面）世界高度</summary>
        public float topY;
    }

    /// <summary>横向节点轴线用哪个参照点来定</summary>
    public enum TransverseAlign
    {
        /// <summary>轨道渲染器包围盒中心 —— 两条跑轮台阶面（一对轨）的中间，通常就是单元格中心</summary>
        GeoCenter = 0,
        /// <summary>轨道物体原点（CAD pivot）—— 与导出模型的原始坐标系一致</summary>
        ObjectPivot = 1
    }

    /// <summary>
    /// 运行时扫描场景里的「纵向轨道A.B.C」「横向轨道P.Q」物体，自动建立可行驶的轨道网格。
    /// 全部使用物体的真实世界坐标，不硬编码理想值，所以能容忍货架本身约 0.7° 的倾斜。
    /// </summary>
    [DisallowMultipleComponent]
    public class RackGrid : MonoBehaviour
    {
        // 名字前缀用 \u 转义，避免脚本文件编码影响匹配
        public const string LongPrefix = "\u7EB5\u5411\u8F68\u9053";   // 纵向轨道
        public const string TransPrefix = "\u6A2A\u5411\u8F68\u9053";  // 横向轨道

        [Header("扫描参数")]
        [Tooltip("只在这个层(C)上工作，1 = 最底层")]
        public int workLevel = 1;

        [Tooltip("节点世界坐标的微调偏移（用来让小车视觉上对准单元格中心）")]
        public Vector3 nodeOffset = Vector3.zero;

        [Tooltip("横向轨道轴线 Z 微调（米）。默认 0：以轨道物体原点为轴线；若仍偏移可在这里补偿")]
        public float transverseZShift = 0f;

        [Header("横向轨道按层校准（菜单 13 生成，可手动微调）")]
        [Tooltip("横向节点轴线用哪个参照点：几何中心（一对跑轮台阶面的中间）/ 轨道物体原点")]
        public TransverseAlign transverseAlign = TransverseAlign.GeoCenter;
        [Tooltip("勾选后，横向节点会叠加下面每一层的 dx / dz / 轨面高度修正")]
        public bool useTransverseCalib = true;
        [Tooltip("每一层、每一组换轨排 P 的横向轴线修正。层号取自纵向轨道名字的第三段数字")]
        public List<TransverseCalib> transverseCalib = new List<TransverseCalib>();

        [Header("进货口 / 出货口单元格 (A,B)")]
        public List<Vector2Int> portCells = new List<Vector2Int>
        {
            new Vector2Int(2, 0),
            new Vector2Int(4, 0),
            new Vector2Int(6, 0)
        };

        // ---- 运行时数据 ----
        readonly Dictionary<string, RackNode> _nodes = new Dictionary<string, RackNode>();
        readonly Dictionary<Vector2Int, RackNode> _cells = new Dictionary<Vector2Int, RackNode>();
        readonly Dictionary<int, float> _levelY = new Dictionary<int, float>();
        readonly Dictionary<int, float> _levelRailTop = new Dictionary<int, float>();
        readonly Dictionary<string, Vector3> _railPos = new Dictionary<string, Vector3>();

        // 轨道物体的 Transform（用于截面分析、量取真实轨面高度）
        readonly Dictionary<string, Transform> _railTf = new Dictionary<string, Transform>();
        readonly Dictionary<string, Transform> _transTf = new Dictionary<string, Transform>();
        // 横向节点：未叠加校准的基础位置 / 基础轨面高度（键 = "P_A"）
        readonly Dictionary<string, Vector3> _transBase = new Dictionary<string, Vector3>();
        readonly Dictionary<string, float> _transTop = new Dictionary<string, float>();
        // 每一层分别有哪些横向轨道物体（键 = "P_A_C"）
        readonly Dictionary<string, Transform> _transTfByLevel = new Dictionary<string, Transform>();
        readonly Dictionary<Transform, Vector3[]> _vertCache = new Dictionary<Transform, Vector3[]>();

        public ICollection<RackNode> Nodes { get { return _nodes.Values; } }
        public bool IsBuilt { get; private set; }

        /// <summary>所有出现过的层号（1..6）</summary>
        public List<int> Levels
        {
            get
            {
                var l = new List<int>(_levelY.Keys);
                l.Sort();
                return l;
            }
        }

        /// <summary>某一层的平均 Y（轨道物体的世界坐标）</summary>
        public float LevelY(int c)
        {
            float y;
            return _levelY.TryGetValue(c, out y) ? y : float.NaN;
        }

        /// <summary>某一层【轨面】（轨道顶面）的平均 Y —— 托盘就坐在这个高度上</summary>
        public float LevelRailTopY(int c)
        {
            float v;
            return _levelRailTop.TryGetValue(c, out v) ? v : float.NaN;
        }

        /// <summary>
        /// 货架整体的偏航角（度）。用【同一行】两端货位的连线算，不依赖模型的局部轴。
        /// 这样提升机可以跟着货架一起偏转，立柱的局部 X/Z 就与横向/纵向轨道轴线平行。
        /// </summary>
        public float RackYawDeg()
        {
            // 找货位最多的那一行（同一个 B）
            var groups = new Dictionary<int, List<RackNode>>();
            foreach (var kv in _cells)
            {
                var m = kv.Value;
                List<RackNode> l;
                if (!groups.TryGetValue(m.B, out l)) { l = new List<RackNode>(); groups[m.B] = l; }
                l.Add(m);
            }

            List<RackNode> best = null;
            foreach (var kv in groups)
                if (best == null || kv.Value.Count > best.Count) best = kv.Value;
            if (best == null || best.Count < 2) return 0f;

            RackNode left = best[0], right = best[0];
            for (int i = 1; i < best.Count; i++)
            {
                if (best[i].Pos.x < left.Pos.x) left = best[i];
                if (best[i].Pos.x > right.Pos.x) right = best[i];
            }

            Vector3 d = right.Pos - left.Pos;
            d.y = 0f;
            if (d.sqrMagnitude < 1e-6f) return 0f;

            // 货架的 +X 方向 → 绕 Y 的偏航（Unity: 正 Y 旋转把 +X 转向 −Z）
            return -Mathf.Atan2(d.z, d.x) * Mathf.Rad2Deg;
        }

        /// <summary>某个「纵向轨道A.B.C」的真实世界坐标</summary>
        public bool TryGetRailPos(int a, int b, int c, out Vector3 p)
        {
            return _railPos.TryGetValue(a + "_" + b + "_" + c, out p);
        }

        public List<RackNode> CellNodes
        {
            get
            {
                var list = new List<RackNode>(_cells.Values);
                list.Sort((x, y) => x.A != y.A ? x.A.CompareTo(y.A) : x.B.CompareTo(y.B));
                return list;
            }
        }

        public bool TryGetCell(int a, int b, out RackNode node)
        {
            return _cells.TryGetValue(new Vector2Int(a, b), out node);
        }

        HashSet<int> _portCols;

        /// <summary>
        /// 端口通道格：有端口（B=0）的那几列里 B=1、B=2 这两格。
        /// 端口都在列尾、只有一条进出的死胡同 —— 本列 B=0 是站台，B=1/B=2 是唯一的通道。
        /// 任何车停进这两格，那个端口就彻底用不了了
        /// （2026-12-02 实测：4 号车停在 L(A2,B2)，2 号车一百多秒都进不了端口 1，
        ///  兜底传送还把它挪到 L(A2,B1)，等于在死胡同里往里挪了一格）。
        /// </summary>
        public bool IsPortCorridor(RackNode n)
        {
            if (n == null || n.Kind != RackNodeKind.Longitudinal) return false;
            if (n.B < 1 || n.B > 2) return false;

            if (_portCols == null)
            {
                _portCols = new HashSet<int>();
                foreach (var kv in _cells)
                    if (kv.Key.y == 0) _portCols.Add(kv.Key.x);
            }
            return _portCols.Contains(n.A);
        }

        /// <summary>
        /// 诊断用：打印某个货位是怎么算出来的 —— 该格各层实测的轨道位置、最终节点位置。
        /// 用来排查"运行时节点和场景里轨道位置对不上"的问题。
        /// </summary>
        public string ExplainCell(int a, int b)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("workLevel=").Append(workLevel).Append(" 节点总数=").Append(_cells.Count);
            for (int c = 1; c <= 12; c++)
            {
                Vector3 p;
                if (_railPos.TryGetValue(a + "_" + b + "_" + c, out p))
                    sb.Append("\n  实测段 ").Append(a).Append('.').Append(b).Append('.').Append(c)
                      .Append(" = ").Append(p.ToString("F3"));
            }
            RackNode n;
            sb.Append("\n  节点 = ").Append(TryGetCell(a, b, out n) ? n.Pos.ToString("F3") : "不存在（插值生成）");
            return sb.ToString();
        }

        // ==================================================================
        // 货位节点补全（轨道物体被人为删掉时的自愈）
        // ==================================================================
        /// <summary>
        /// 取某个货位的节点；如果该货位的轨道物体已经被删掉（例如为了避开提升机穿模），
        /// 就按同列相邻货位插值出位置，生成一个「空节点」并接进路径链里。
        /// 这样提升机、交接闸门、寻路都能照常工作。
        /// </summary>
        public RackNode EnsureCell(int a, int b)
        {
            RackNode n;
            if (_cells.TryGetValue(new Vector2Int(a, b), out n)) return n;

            Vector3 pos;
            if (!EstimateCellPos(a, b, out pos))
            {
                Debug.LogError("[RackGrid] 无法估计货位 (A=" + a + ",B=" + b + ") 的位置（同列一个节点都没有）。");
                return null;
            }

            n = new RackNode
            {
                Id = "L_" + a + "_" + b,
                Kind = RackNodeKind.Longitudinal,
                A = a,
                B = b,
                C = workLevel,
                Pos = pos,
                IsPort = IsPortCell(a, b)
            };
            _nodes[n.Id] = n;
            _cells[new Vector2Int(a, b)] = n;

            // 接进同列的链：找到前后相邻的节点，断开它们的直连，改成 前 → 新 → 后
            RackNode below = null, above = null;
            foreach (var kv in _cells)
            {
                var m = kv.Value;
                if (m == n || kv.Key.x != a) continue;
                if (m.Pos.z <= pos.z && (below == null || m.Pos.z > below.Pos.z)) below = m;
                if (m.Pos.z >= pos.z && (above == null || m.Pos.z < above.Pos.z)) above = m;
            }
            if (below != null && above != null)
            {
                below.Neighbors.Remove(above);
                above.Neighbors.Remove(below);
            }
            if (below != null) Connect(below, n);
            if (above != null) Connect(above, n);

            SimLog.Write("RackGrid", string.Format(
                "货位 (A={0},B={1}) 的轨道物体不存在 → 已按相邻货位插值出交接节点：{2}\n" +
                "  参考：{3}  与  {4}（X 与 Z 一起插值，所以落在轨道中轴线上）",
                a, b, pos.ToString("F3"),
                below != null ? below + " " + below.Pos.ToString("F3") : "无",
                above != null ? above + " " + above.Pos.ToString("F3") : "无"));
            return n;
        }

        /// <summary>估计某个货位的世界坐标（同列有节点就插值/外推）</summary>
        public bool EstimateCellPos(int a, int b, out Vector3 pos)
        {
            pos = Vector3.zero;
            RackNode below = null, above = null;

            foreach (var kv in _cells)
            {
                var m = kv.Value;
                if (m.A != a) continue;
                if (m.B < b && (below == null || m.B > below.B)) below = m;
                if (m.B > b && (above == null || m.B < above.B)) above = m;
            }
            if (below == null && above == null) return false;

            // 关键：X 和 Z 一起插值。
            // 货架整体有约 0.7° 偏航，同一列的 X 会随 Z 缓慢变化（整列可差 0.19 左右），
            // 用「整列 X 的平均值」会让插值出来的点偏离轨道中轴线。
            if (below != null && above != null)
            {
                float t = Mathf.InverseLerp(below.B, above.B, b);
                pos = Vector3.Lerp(below.Pos, above.Pos, t);
            }
            else if (below != null)
            {
                pos = new Vector3(below.Pos.x, below.Pos.y,
                                  below.Pos.z - (b - below.B) * RowSpacing(below.B));
            }
            else
            {
                pos = new Vector3(above.Pos.x, above.Pos.y,
                                  above.Pos.z + (above.B - b) * RowSpacing(above.B));
            }
            return true;
        }

        /// <summary>
        /// 某个纵向货位处的实测轨面高度。该货位的轨道物体不存在时，
        /// 用同列前后两个货位的实测值按 Z 插值（货架有倾斜，不能用全层平均值）。
        /// </summary>
        public float RailTopForCell(int a, int b, int level, Vector3 cellPos)
        {
            Transform rail = GetLongRail(a, b, level);
            if (rail != null)
            {
                float y = RailTopNear(rail, cellPos.x, cellPos.z);
                if (!float.IsNaN(y)) return y;
            }

            float yBelow = float.NaN, yAbove = float.NaN;
            float zBelow = 0f, zAbove = 0f;
            foreach (var kv in _cells)
            {
                if (kv.Key.x != a) continue;
                var m = kv.Value;
                if (Mathf.Approximately(m.Pos.z, cellPos.z)) continue;

                Transform r2 = GetLongRail(m.A, m.B, level);
                if (r2 == null) continue;
                float y = RailTopNear(r2, m.Pos.x, m.Pos.z);
                if (float.IsNaN(y)) continue;

                if (m.Pos.z < cellPos.z && (float.IsNaN(yBelow) || m.Pos.z > zBelow)) { yBelow = y; zBelow = m.Pos.z; }
                if (m.Pos.z > cellPos.z && (float.IsNaN(yAbove) || m.Pos.z < zAbove)) { yAbove = y; zAbove = m.Pos.z; }
            }

            if (!float.IsNaN(yBelow) && !float.IsNaN(yAbove))
                return Mathf.Lerp(yBelow, yAbove, Mathf.InverseLerp(zBelow, zAbove, cellPos.z));
            if (!float.IsNaN(yBelow)) return yBelow;
            if (!float.IsNaN(yAbove)) return yAbove;
            return float.NaN;
        }

        public bool IsPortCell(int a, int b)
        {
            return portCells.Contains(new Vector2Int(a, b));
        }

        // ==================================================================
        // 构建
        // ==================================================================
        public void Build()
        {
            _nodes.Clear();
            _cells.Clear();
            _levelY.Clear();
            _levelRailTop.Clear();
            _railPos.Clear();
            _railTf.Clear();
            _transTf.Clear();
            _transBase.Clear();
            _transTop.Clear();
            _transTfByLevel.Clear();
            _vertCache.Clear();
            IsBuilt = false;

            var longRx = new Regex("^" + Regex.Escape(LongPrefix) + @"(\d+)\.(\d+)\.(\d+)$");
            // 每层都有横向轨道时，场景里的物体重名，Unity 会自动加 " (1)" 这样的后缀 —— 层号按世界高度判断
            var transRx = new Regex("^" + Regex.Escape(TransPrefix) + @"\s*(\d+)\s*\.\s*(\d+)(?:\s*\(\d+\))?$");

            // ---------- 1. 扫描轨道物体 ----------
            // longHits：仅工作层(C=workLevel)，用于建可行驶节点，重复的 (A,B) 只取第一个
            // railHits：所有层，用于推算每层的 Y
            var longHits = new Dictionary<string, Vector3>();
            var longOrder = new List<string>();
            // 同一个 (A,B) 可能被多个物体认领（重名、误命名、台阶面被改名成轨道…）。
            // 以前是"先扫到谁用谁"，扫到顺序一变节点就跳到别的格子中间 —— 这正是
            // "提升机2 一进 Play 就跑出单元格"的根因。这里先把候选都收起来，
            // 等算完每层的轨面高度，再挑【高度最贴近本层】的那个。
            var longCands = new Dictionary<string, List<Vector3>>();
            var transCands = new Dictionary<string, List<Transform>>();
            var transHits = new Dictionary<string, Vector3>();
            var transOrder = new List<string>();
            var levelSum = new Dictionary<int, float>();
            var levelCount = new Dictionary<int, int>();
            var topSum = new Dictionary<int, float>();
            var topCount = new Dictionary<int, int>();

            foreach (Transform t in AllTransforms())
            {
                string n = t.name;
                Match m = longRx.Match(n);
                if (m.Success)
                {
                    int a = int.Parse(m.Groups[1].Value);
                    int b = int.Parse(m.Groups[2].Value);
                    int c = int.Parse(m.Groups[3].Value);

                    string rk = a + "_" + b + "_" + c;
                    if (!_railPos.ContainsKey(rk)) _railPos[rk] = t.position;
                    if (!_railTf.ContainsKey(rk)) _railTf[rk] = t;

                    float s;
                    int cnt;
                    levelSum.TryGetValue(c, out s);
                    levelCount.TryGetValue(c, out cnt);
                    levelSum[c] = s + t.position.y;
                    levelCount[c] = cnt + 1;

                    // 轨道顶面：用渲染器世界包围盒的 max.y（已含旋转，所以是真实世界高度）
                    var rend = t.GetComponent<Renderer>();
                    float top = rend != null ? rend.bounds.max.y : t.position.y;
                    float ts; int tc;
                    topSum.TryGetValue(c, out ts);
                    topCount.TryGetValue(c, out tc);
                    topSum[c] = ts + top;
                    topCount[c] = tc + 1;

                    // 所有层都收：某格的第 1 层轨道若被删掉，还能借它其它层的 X/Z 定格子位置
                    {
                        string key = a + "_" + b;
                        List<Vector3> cands;
                        if (!longCands.TryGetValue(key, out cands))
                        {
                            cands = new List<Vector3>();
                            longCands[key] = cands;
                            longOrder.Add(key);
                        }
                        cands.Add(t.position);
                    }
                    continue;
                }
                m = transRx.Match(n);
                if (m.Success)
                {
                    string key = m.Groups[1].Value + "_" + m.Groups[2].Value;
                    List<Transform> list;
                    if (!transCands.TryGetValue(key, out list))
                    {
                        list = new List<Transform>();
                        transCands[key] = list;
                    }
                    list.Add(t);
                }
            }

            foreach (var kv in levelSum)
                _levelY[kv.Key] = kv.Value / Mathf.Max(levelCount[kv.Key], 1);

            // 同一格有多个候选人时，取"高度最接近本层轨面均值"的那个。
            // 若这一层根本没有候选（轨道被删/被改名），就借同格其它层的 X/Z，
            // Y 用本层轨面高度 —— 以前这种情况会掉到 EnsureCell 的插值里，
            // 插出来正好落在换轨排那条空隙上（提升机2 跑出单元格就是这么来的）。
            float workY;
            bool hasWorkY = _levelY.TryGetValue(workLevel, out workY);
            int dupCells = 0, missingCells = 0;
            var missingList = new System.Text.StringBuilder();

            System.Func<float, int> LevelOfY = delegate(float y)
            {
                int bestC = workLevel;
                float bestErr = float.MaxValue;
                foreach (var kv in _levelY)
                {
                    float e = Mathf.Abs(kv.Value - y);
                    if (e < bestErr) { bestErr = e; bestC = kv.Key; }
                }
                return bestC;
            };

            foreach (var kv in longCands)
            {
                Vector3 best = Vector3.zero;
                bool found = false;
                int sameLevel = 0;
                foreach (var p in kv.Value)
                {
                    if (LevelOfY(p.y) != workLevel) continue;
                    sameLevel++;
                    if (!found) { best = p; found = true; }
                }
                if (sameLevel > 1) dupCells++;

                if (!found)
                {
                    float bestErr = float.MaxValue;
                    foreach (var p in kv.Value)
                    {
                        float e = Mathf.Abs(LevelOfY(p.y) - workLevel);
                        if (e < bestErr) { bestErr = e; best = p; found = true; }
                    }
                    if (found)
                    {
                        missingCells++;
                        if (missingCells <= 8) missingList.Append(" ").Append(kv.Key.Replace('_', '/'));
                    }
                }
                if (!found) continue;

                Vector3 nodePos = best;
                if (hasWorkY) nodePos.y = workY;
                longHits[kv.Key] = nodePos + nodeOffset;
            }

            if (dupCells > 0)
                Debug.Log("[RackGrid] 有 " + dupCells + " 个货位在工作层存在多个同名轨道物体，已取第一个。");
            if (missingCells > 0)
                Debug.LogWarning("[RackGrid] 有 " + missingCells + " 个货位没有第 " + workLevel
                    + " 层的轨道物体（多半是被删掉了），已借同格其它层的位置：" + missingList
                    + " —— 想彻底干净就把这些轨道补回来，或给它们重新命名。");

            foreach (var kv in topSum)
                _levelRailTop[kv.Key] = kv.Value / Mathf.Max(topCount[kv.Key], 1);

            // ---------- 1.5 横向轨道：取工作层那一份，按【物体原点】定轴线 ----------
            // 每层都有一整套横向轨道（重名带 " (1)" 后缀），层号只能按世界高度判断。
            // 横向轮的 Z 偏移是相对轨道物体原点量的，所以节点 Z 必须用原点，
            // 而不是渲染器包围盒中心（两者在 CAD 导入的模型里可能差半米）。
            foreach (var kv in transCands)
            {
                // 每一层的横向轨道物件都登记一下（按层的轨面高度要逐列实测）
                for (int i = 0; i < kv.Value.Count; i++)
                {
                    Transform t = kv.Value[i];
                    int lvm = LevelOfRail(t);
                    if (lvm > 0) _transTfByLevel[kv.Key + "_" + lvm] = t;
                }

                Transform rail = PickTransformAtLevel(kv.Value, workLevel);
                if (rail == null) continue;

                string[] parts = kv.Key.Split('_');
                int p = int.Parse(parts[0]);

                Vector3 p0 = rail.position;
                var rend = rail.GetComponent<Renderer>();
                if (transverseAlign == TransverseAlign.GeoCenter && rend != null)
                {
                    // 包围盒中心 = 一对跑轮台阶面的中间，通常就是单元格中心
                    p0.x = rend.bounds.center.x;
                    p0.z = rend.bounds.center.z;
                }
                p0.z += transverseZShift;                        // 手动微调（仍然偏时用）
                p0 += nodeOffset;                                // 全局微调，和纵向节点一致
                _transBase[kv.Key] = p0;

                // 叠加工作层的校准（各层之间的错位由 transverseCalib 逐层修正）
                var cal = FindTransCalib(p, workLevel);
                Vector3 np = cal == null ? p0 : new Vector3(p0.x + cal.dx, p0.y, p0.z + cal.dz);

                transHits[kv.Key] = np;
                transOrder.Add(kv.Key);
                _transTf[kv.Key] = rail;

                float top = RailTopNear(rail, np.x, np.z);
                if (float.IsNaN(top) && rend != null) top = rend.bounds.max.y;
                _transTop[kv.Key] = top;
            }

            // ---------- 2. 建立节点 ----------
            foreach (var kv in longHits)
            {
                string[] parts = kv.Key.Split('_');
                int a = int.Parse(parts[0]);
                int b = int.Parse(parts[1]);

                var node = new RackNode
                {
                    Id = "L_" + a + "_" + b,
                    Kind = RackNodeKind.Longitudinal,
                    A = a,
                    B = b,
                    C = workLevel,
                    Pos = kv.Value,
                    IsPort = IsPortCell(a, b)
                };
                _nodes[node.Id] = node;
                _cells[new Vector2Int(a, b)] = node;
            }

            foreach (var kv in transHits)
            {
                string[] parts = kv.Key.Split('_');
                int p = int.Parse(parts[0]);
                int a = int.Parse(parts[1]);

                var node = new RackNode
                {
                    Id = "T_" + p + "_" + a,
                    Kind = RackNodeKind.Transverse,
                    A = a,
                    P = p,
                    Pos = kv.Value
                };
                _nodes[node.Id] = node;
            }

            // ---------- 3. 连边 ----------
            // 3.1 同列内相邻的纵向节点互连（沿 Z 行驶）
            var byColumn = new Dictionary<int, List<RackNode>>();
            foreach (var n in _nodes.Values)
            {
                if (n.Kind != RackNodeKind.Longitudinal) continue;
                List<RackNode> l;
                if (!byColumn.TryGetValue(n.A, out l)) { l = new List<RackNode>(); byColumn[n.A] = l; }
                l.Add(n);
            }
            // 说明（试过、已回退）：把换轨排节点夹进纵向链路（B2→换轨排→B3）确实能消掉穿模，
            // 但每台沿列爬的车都得先抢换轨排的区锁，换轨排立刻变成全库瓶颈：
            // 实测 完成 1、让行 33、等待成环 12；再放开"直行不占区锁"又变成 让行 122、成环 28。
            // 所以这里仍然直连，穿模留给"换轨排 Z 位置"或"交叉口占用"层面解决。
            foreach (var kv in byColumn)
            {
                kv.Value.Sort((x, y) => x.Pos.z.CompareTo(y.Pos.z));
                for (int i = 0; i + 1 < kv.Value.Count; i++)
                    Connect(kv.Value[i], kv.Value[i + 1]);
            }

            // 3.2 同一换轨排内相邻的横向节点互连（沿 X 行驶）
            var byRow = new Dictionary<int, List<RackNode>>();
            foreach (var n in _nodes.Values)
            {
                if (n.Kind != RackNodeKind.Transverse) continue;
                List<RackNode> l;
                if (!byRow.TryGetValue(n.P, out l)) { l = new List<RackNode>(); byRow[n.P] = l; }
                l.Add(n);
            }
            foreach (var kv in byRow)
            {
                kv.Value.Sort((x, y) => x.Pos.x.CompareTo(y.Pos.x));
                for (int i = 0; i + 1 < kv.Value.Count; i++)
                    Connect(kv.Value[i], kv.Value[i + 1]);
            }

            // 3.3 换轨排与相邻两行的纵向节点互连（纯几何判断：横向轨道的 Z 落在哪两行之间）
            foreach (var t in _nodes.Values)
            {
                if (t.Kind != RackNodeKind.Transverse) continue;

                List<RackNode> col;
                if (!byColumn.TryGetValue(t.A, out col)) continue;

                RackNode below = null, above = null;
                foreach (var l in col)
                {
                    if (l.Pos.z <= t.Pos.z && (below == null || l.Pos.z > below.Pos.z)) below = l;
                    if (l.Pos.z >= t.Pos.z && (above == null || l.Pos.z < above.Pos.z)) above = l;
                }
                if (below != null) Connect(below, t);
                if (above != null && above != below) Connect(above, t);
            }

            // 3.4 【已撤掉】库前区（B=0）横向连通
            // 之前为了让出入库口之间「直接开过去」，把 B=0 那排格子横向连了起来。
            // 但场景里 B=0 这一排**没有横向轨道物体**（这些格子是 EnsureCell 插值出来的），
            // 车只能在同一列的纵向轨上沿 Z 走，横向位移必须借 P1/P2 换轨排。
            // 结果就是看到车「不在横向轨道上，直接在两条纵向轨之间平移」——物理上不存在这条道。
            // 现在撤掉：换列一律走 P1/P2（与真实穿层车一致）。
            // 站台仍可到达：每个端口所在列都有 B=1 → B=0 的纵向连边，车从换轨排拐进该列再下到 B=0 即可。

            IsBuilt = true;
            var lv = new System.Text.StringBuilder();
            foreach (var c in Levels) lv.AppendFormat("C{0}={1:F3}(轨面{2:F3}) ", c, LevelY(c), LevelRailTopY(c));
            Debug.Log(string.Format(
                "[RackGrid] 网格构建完成：{0} 个节点（纵向 {1}，横向 {2}），{3} 个货位单元格，工作层 C={4}\n" +
                "  各层 Y：{5}",
                _nodes.Count, longHits.Count, transHits.Count, _cells.Count, workLevel, lv.ToString()), this);

            LogTransverseAxis();
            LogRailCensus();
        }

        /// <summary>
        /// 轨道普查：按网格顶点数认轨道（纵向轨 5368 个顶点，横向轨 2684 个），
        /// 统计每一层「已命名 / 未命名 / 被隐藏」各有多少个。
        /// 目的：确认 2 层以上的换轨排是否真的存在（模型里只是漏了命名），
        /// 以及有没有被连带隐藏 —— 车要在高层换列，这些轨道必须看得见。
        /// </summary>
        void LogRailCensus()
        {
            const int LongVerts = 5368;
            const int TransVerts = 2684;

            // 每层 6 个计数：纵-命名、纵-未命名、纵-隐藏、横-命名、横-未命名、横-隐藏
            var stat = new Dictionary<int, int[]>();
            foreach (var c in _levelY.Keys) stat[c] = new int[6];

            foreach (Transform t in AllTransforms())
            {
                var mf = t.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null) continue;
                int vc = mf.sharedMesh.vertexCount;
                if (vc != LongVerts && vc != TransVerts) continue;

                int c = NearestLevel(t.position.y);
                if (c <= 0 || !stat.ContainsKey(c)) continue;

                bool named = t.name.StartsWith(LongPrefix, System.StringComparison.Ordinal)
                          || t.name.StartsWith(TransPrefix, System.StringComparison.Ordinal);
                bool hidden = !t.gameObject.activeSelf;

                int slot = (vc == LongVerts ? 0 : 3) + (hidden ? 2 : (named ? 0 : 1));
                stat[c][slot]++;
            }

            var sb = new StringBuilder();
            sb.Append("[RackGrid] 轨道普查（按网格顶点数识别，含隐藏物体）：");
            var keys = new List<int>(stat.Keys);
            keys.Sort();
            for (int i = 0; i < keys.Count; i++)
            {
                int c = keys[i];
                int[] s = stat[c];
                sb.AppendFormat("\n  C{0}: 纵向 命名{1}/未命名{2}/隐藏{3}    横向 命名{4}/未命名{5}/隐藏{6}",
                                c, s[0], s[1], s[2], s[3], s[4], s[5]);
            }
            Debug.Log(sb.ToString(), this);
        }

        /// <summary>世界高度 Y 落在哪一层（取最近的一层，容差 0.8 m）</summary>
        public int NearestLevel(float y)
        {
            int best = 0;
            float bestD = 0.8f;
            foreach (var kv in _levelY)
            {
                float d = Mathf.Abs(kv.Value - y);
                if (d < bestD) { bestD = d; best = kv.Key; }
            }
            return best;
        }

        /// <summary>
        /// 横向轨道轴线诊断：把「节点 Z」「轨道物体原点 Z」「几何中心 Z」列出来，
        /// 方便判断小车是否真的走在横向轨道上。
        /// </summary>
        void LogTransverseAxis()
        {
            if (_transTf.Count == 0) return;

            var sb = new StringBuilder();
            sb.AppendFormat("横向轨道轴线（nodeOffset={0}, transverseZShift={1:F3}, 按层校准={2}）：",
                            nodeOffset.ToString("F3"), transverseZShift,
                            useTransverseCalib ? "开" : "关");

            var keys = new List<string>(_transTf.Keys);
            keys.Sort();
            int shown = 0;
            for (int i = 0; i < keys.Count && shown < 6; i++)
            {
                string key = keys[i];
                Transform t = _transTf[key];
                if (t == null) continue;

                RackNode tn;
                _nodes.TryGetValue("T_" + key, out tn);
                if (tn == null) continue;

                var rend = t.GetComponent<Renderer>();
                float gz = rend != null ? rend.bounds.center.z : t.position.z;

                sb.AppendFormat("\n    T({0})  节点 Z={1:F3}   物体原点 Z={2:F3}   几何中心 Z={3:F3}   → 与原点差 {4:F3}",
                    key.Replace("_", ","), tn.Pos.z, t.position.z, gz, tn.Pos.z - t.position.z);
                shown++;
            }

            if (useTransverseCalib && transverseCalib != null && transverseCalib.Count > 0)
            {
                sb.Append("\n  按层校准：");
                for (int i = 0; i < transverseCalib.Count; i++)
                {
                    var c = transverseCalib[i];
                    if (c == null) continue;
                    sb.AppendFormat("\n    C{0} P{1}  dx={2:F3}  dz={3:F3}  轨面={4}",
                        c.level, c.railRow, c.dx, c.dz,
                        c.useTopY ? c.topY.ToString("F3") : "按层推算");
                }
            }
            SimLog.Write("RackGrid", sb.ToString());
        }

        static void Connect(RackNode a, RackNode b)
        {
            if (!a.Neighbors.Contains(b)) a.Neighbors.Add(b);
            if (!b.Neighbors.Contains(a)) b.Neighbors.Add(a);
        }

        // ==================================================================
        // 路径搜索（A*，按实际距离 + 到目标的直线距离做启发）
        // ==================================================================
        /// <summary>
        /// A* 路径搜索。longitudinalOnly = true 时禁止走横向换轨排。
        /// 注意：每一层都有整套换轨排（2 层以上只是没有命名，物体是存在的），
        /// 所以正常行驶时不要传 true，否则车在高楼层就只能守着提升机那一列。
        ///
        /// blocked：货位封锁。返回 true 的格子直接跳过（车不会开进去撞到已经放着的货）。
        ///          起点和终点永远例外 —— 终点正是小车要去取货的那一格。
        /// extraCost：拥堵附加代价（换轨排被别人占着就绕开）。
        /// </summary>
        public List<RackNode> FindPath(RackNode from, RackNode to, bool longitudinalOnly = false,
                                       System.Func<RackNode, float> extraCost = null,
                                       System.Func<RackNode, bool> blocked = null,
                                       System.Func<RackNode, RackNode, bool> allowEdge = null)
        {
            if (from == null || to == null) return new List<RackNode>();
            if (from == to) return new List<RackNode>();

            var g = new Dictionary<RackNode, float>();
            var prev = new Dictionary<RackNode, RackNode>();
            var open = new List<RackNode>();
            var closed = new HashSet<RackNode>();

            g[from] = 0f;
            open.Add(from);

            while (open.Count > 0)
            {
                // A*：取 f = g + h 最小的点（h = 到终点的直线距离；图很小，线性扫描足够）
                int best = 0;
                float bestF = g[open[0]] + Vector3.Distance(open[0].Pos, to.Pos);
                for (int i = 1; i < open.Count; i++)
                {
                    float f = g[open[i]] + Vector3.Distance(open[i].Pos, to.Pos);
                    if (f < bestF - 1e-5f) { bestF = f; best = i; }
                }

                RackNode cur = open[best];
                open.RemoveAt(best);
                if (!closed.Add(cur)) continue;      // 同一个点可能被多次改进过，只处理一次
                if (cur == to) break;

                float dcur = g[cur];
                for (int i = 0; i < cur.Neighbors.Count; i++)
                {
                    RackNode nb = cur.Neighbors[i];
                    if (longitudinalOnly && nb.Kind != RackNodeKind.Longitudinal) continue;

                    // ★ 单向约束（换轨排单行道）：只对“方向不对”的边设限，进出排不受影响
                    if (allowEdge != null && !allowEdge(cur, nb)) continue;

                    // ★ 货位封锁：不能开进已经存着货的格子；终点格例外（那就是要去取货的格子）
                    if (blocked != null && nb != to && blocked(nb)) continue;

                    float ng = dcur + Vector3.Distance(cur.Pos, nb.Pos);
                    if (extraCost != null) ng += extraCost(nb);      // 拥堵附加代价（换轨排被别人占着就绕开）
                    float old;
                    if (!g.TryGetValue(nb, out old) || ng < old - 1e-6f)
                    {
                        g[nb] = ng;
                        prev[nb] = cur;
                        if (closed.Contains(nb)) closed.Remove(nb);  // 找到了更短的走法 → 重新打开
                        if (!open.Contains(nb)) open.Add(nb);
                    }
                }
            }

            if (!prev.ContainsKey(to)) return new List<RackNode>();

            var path = new List<RackNode>();
            RackNode n = to;
            while (n != from)
            {
                path.Add(n);
                n = prev[n];
            }
            path.Reverse();
            return path;
        }

        /// <summary>离给定世界坐标最近的纵向节点</summary>
        public RackNode NearestCell(Vector3 worldPos)
        {
            RackNode best = null;
            float bestD = float.MaxValue;
            foreach (var n in _cells.Values)
            {
                float d = Vector3.Distance(n.Pos, worldPos);
                if (d < bestD) { bestD = d; best = n; }
            }
            return best;
        }

        /// <summary>指定单元格到最近端口的行驶距离（用作"优先靠近取货口"的排序依据）</summary>
        public float DistanceToNearestPort(RackNode cell)
        {
            float best = float.MaxValue;
            foreach (var p in portCells)
            {
                RackNode pn;
                if (!TryGetCell(p.x, p.y, out pn)) continue;
                var path = FindPath(cell, pn);
                float d = 0f;
                Vector3 cur = cell.Pos;
                for (int i = 0; i < path.Count; i++) { d += Vector3.Distance(cur, path[i].Pos); cur = path[i].Pos; }
                if (d < best) best = d;
            }
            return best;
        }

        // ==================================================================
        // 轨道截面实测（给小车定量：轮距 / 轮宽 / 车体宽度上限 / 托盘宽度下限）
        // ==================================================================
        /// <summary>某个「纵向轨道A.B.C」物体的 Transform</summary>
        public Transform GetLongRail(int a, int b, int c)
        {
            Transform t;
            return _railTf.TryGetValue(a + "_" + b + "_" + c, out t) ? t : null;
        }

        /// <summary>某个「横向轨道P.Q」物体的 Transform（取工作层那一份）</summary>
        public Transform GetTransRail(int p, int a)
        {
            Transform t;
            return _transTf.TryGetValue(TransKey(p, a), out t) ? t : null;
        }

        static string TransKey(int p, int a) { return p + "_" + a; }

        /// <summary>
        /// 同一组横向轨道在每一层都有一份（重名带 " (1)" 后缀），
        /// 按世界高度挑出离指定层最近的那一份。
        /// </summary>
        Transform PickTransformAtLevel(List<Transform> cands, int level)
        {
            Transform best = null;
            float bestD = float.MaxValue;
            float target;
            bool hasTarget = _levelY.TryGetValue(level, out target);

            for (int i = 0; i < cands.Count; i++)
            {
                Transform t = cands[i];
                if (t == null) continue;
                float d = hasTarget ? Mathf.Abs(t.position.y - target) : t.position.y;
                if (d < bestD) { bestD = d; best = t; }
            }
            return best;
        }

        /// <summary>某个轨道物体属于哪一层（按世界高度归到最近的层；判断不出来返回 -1）</summary>
        int LevelOfRail(Transform t)
        {
            if (t == null || _levelY.Count == 0) return -1;
            int best = -1;
            float bestD = float.MaxValue;
            foreach (var kv in _levelY)
            {
                float d = Mathf.Abs(t.position.y - kv.Value);
                if (d < bestD) { bestD = d; best = kv.Key; }
            }
            return best;
        }

        /// <summary>找某一层、某一组换轨排的校准项（没有就返回 null）</summary>
        public TransverseCalib FindTransCalib(int railRow, int level)
        {
            if (!useTransverseCalib || transverseCalib == null) return null;
            for (int i = 0; i < transverseCalib.Count; i++)
            {
                var c = transverseCalib[i];
                if (c != null && c.railRow == railRow && c.level == level) return c;
            }
            return null;
        }

        /// <summary>
        /// 节点在指定层时的世界坐标。纵向节点与层无关；横向节点会叠加该层的校准偏移，
        /// 所以货架倾斜导致的层间错位也能对上。
        /// </summary>
        public Vector3 NodePosAtLevel(RackNode node, int level)
        {
            if (node == null) return Vector3.zero;
            if (node.Kind != RackNodeKind.Transverse) return node.Pos;

            Vector3 basePos;
            if (!_transBase.TryGetValue(TransKey(node.P, node.A), out basePos)) basePos = node.Pos;

            var c = FindTransCalib(node.P, level);
            return c == null
                ? basePos
                : new Vector3(basePos.x + c.dx, basePos.y, basePos.z + c.dz);
        }

        /// <summary>
        /// 某一层、某一列处横向轨面（托托盘的高处平面）的世界高度。
        /// 该层有实体横向轨道就逐列实测；没有就按层间纵向轨面高差平移。
        /// </summary>
        public float TransRailTopY(int railRow, int a, int level)
        {
            var cal = FindTransCalib(railRow, level);

            // 手填的高度优先（在窗口里勾了「轨面」就用它）
            if (cal != null && cal.useTopY) return cal.topY;

            Vector3 basePos;
            if (!_transBase.TryGetValue(TransKey(railRow, a), out basePos)) return float.NaN;
            Vector3 np = cal == null
                ? basePos
                : new Vector3(basePos.x + cal.dx, basePos.y, basePos.z + cal.dz);

            Transform rail;
            if (_transTfByLevel.TryGetValue(railRow + "_" + a + "_" + level, out rail) && rail != null)
            {
                float y = RailTopNear(rail, np.x, np.z);
                if (!float.IsNaN(y)) return y;
            }

            float top0;
            if (!_transTop.TryGetValue(TransKey(railRow, a), out top0)) return float.NaN;

            float lv0 = LevelRailTopY(workLevel);
            float lv = LevelRailTopY(level);
            if (float.IsNaN(lv0) || float.IsNaN(lv)) return top0;
            return top0 + (lv - lv0);
        }

        /// <summary>轨道截面分析结果</summary>
        public struct RailProfile
        {
            public bool Ok;
            /// <summary>两侧「跑轮台阶面」中心间距（= 轮距）</summary>
            public float Gauge;
            /// <summary>台阶面宽度（车轮轴向宽度不能超过它，否则会啃到轨道的竖向挡板）</summary>
            public float LedgeWidth;
            /// <summary>台阶面靠内的边界（|横坐标|）—— 车体半宽的上限</summary>
            public float LedgeInner;
            /// <summary>台阶面中心（相对轨道组中心，带符号）</summary>
            public float LedgeCenter;
            /// <summary>托托盘顶面靠内的边界 —— 托盘半宽必须大于它，否则架不到轨上</summary>
            public float TopInner;
            /// <summary>托托盘顶面靠外的边界</summary>
            public float TopOuter;
            /// <summary>台阶面的局部高度相对顶面下降了多少（应 ≈ 轨道台阶高）</summary>
            public float Step;
            /// <summary>顶面 / 跑轮台阶面的世界高度（诊断用）</summary>
            public float TopY, LedgeY;
            /// <summary>该轨道物体里只有一条台阶面（单轨）—— 车轮全排在这一条线上；false = 两侧各一条（横向轨道）/ 两条轨（纵向轨道）</summary>
            public bool SingleRail;
            public int LedgeCount;
            public string Note;
            /// <summary>诊断：实测到的各水平面高度表</summary>
            public string Dump;

            public override string ToString()
            {
                if (!Ok) return "截面分析失败：" + Note;
                if (SingleRail)
                    return string.Format(
                        "单轨（只有一条跑轮台阶面）  台阶面宽 {0:F3}  台阶面中心偏移 {1:F3}  台阶高 {2:F3}（顶面 {3:F3} / 台阶面 {4:F3}）",
                        LedgeWidth, LedgeCenter, Step, TopY, LedgeY);
                if (TopOuter <= 0.001f)
                    return string.Format(
                        "一对跑轮台阶面  间距 {0:F3}  台阶面宽 {1:F3}  中心偏移 {2:F3}  台阶高 {3:F3}（顶面 {4:F3} / 台阶面 {5:F3}）",
                        Gauge, LedgeWidth, LedgeCenter, Step, TopY, LedgeY);
                return string.Format(
                    "轮距 {0:F3}  台阶面宽 {1:F3}（靠内 {2:F3}，中心 {3:F3}）  顶面 内 {4:F3} / 外 {5:F3}  台阶高 {6:F3}",
                    Gauge, LedgeWidth, LedgeInner, LedgeCenter, TopInner, TopOuter, Step);
            }
        }

        /// <summary>
        /// 量取一条轨道的截面：轨道是"台阶形"的 ——
        ///   高处平面（顶面）托托盘，低处平面（台阶面）跑车轮，两者相差一个台阶高。
        ///
        /// 做法：水平面上的顶点会大量堆在同一个高度，竖直面则不会。
        /// 所以先按高度分层，挑出「横向跨度够大的层」＝水平面，再取最高的当顶面、
        /// 取它下方足够低的那层当跑轮台阶面（不依赖 Inspector 里的台阶高猜值）。
        ///
        /// centerWorld —— 这条轨道对应的货位中心（车体会停在这里）
        /// lateralIsX  —— true：两根轨沿 X 分开（纵向轨道）；false：沿 Z 分开（横向轨道）
        ///
        /// 返回的 LedgeCenter / LedgeInner / TopInner / TopOuter 都是相对 centerWorld 的横向偏移。
        /// </summary>
        public RailProfile ProbeProfile(Transform rail, Transform frame, Vector3 centerWorld,
                                        bool lateralIsX, float stepHeight)
        {
            var p = new RailProfile();
            if (rail == null) { p.Note = "找不到轨道物体"; return p; }

            Vector3[] wv = GetWorldVerts(rail);
            if (wv == null || wv.Length < 8) { p.Note = "轨道网格为空"; return p; }

            // 用【只保留偏航】的坐标系去量：这样货架整体倾斜（约 0.7° 的偏航）不会把
            // 截面横向糊开，同时 Y 仍然是世界竖直方向（轨道的局部轴不一定是竖直的！）
            Quaternion yawOnly = Quaternion.Euler(0f, rail.eulerAngles.y, 0f);
            Matrix4x4 inv = Matrix4x4.TRS(rail.position, yawOnly, Vector3.one).inverse;

            Vector3 c0 = inv.MultiplyPoint3x4(centerWorld);
            float zero = lateralIsX ? c0.x : c0.z;

            int n = wv.Length;
            var lat = new float[n];
            var ver = new float[n];
            for (int i = 0; i < n; i++)
            {
                Vector3 v = inv.MultiplyPoint3x4(wv[i]);
                lat[i] = (lateralIsX ? v.x : v.z) - zero;
                ver[i] = v.y;
            }

            // ---------- 1. 按高度分层 ----------
            const float yBin = 0.008f;
            var map = new Dictionary<int, List<int>>();
            for (int i = 0; i < n; i++)
            {
                int k = Mathf.RoundToInt(ver[i] / yBin);
                List<int> l;
                if (!map.TryGetValue(k, out l)) { l = new List<int>(); map[k] = l; }
                l.Add(i);
            }

            var levels = new List<YLevel>();
            foreach (var kv in map)
            {
                var idxs = kv.Value;
                if (idxs.Count < 6) continue;
                float sum = 0f, mn = float.MaxValue, mx = float.MinValue;
                for (int i = 0; i < idxs.Count; i++)
                {
                    int j = idxs[i];
                    sum += ver[j];
                    if (lat[j] < mn) mn = lat[j];
                    if (lat[j] > mx) mx = lat[j];
                }
                levels.Add(new YLevel
                {
                    Y = sum / idxs.Count,
                    Count = idxs.Count,
                    LatMin = mn,
                    LatMax = mx,
                    Idx = idxs
                });
            }
            levels.Sort((a, b) => b.Y.CompareTo(a.Y));

            // 诊断：把最高的 14 个水平面写进日志，方便核对
            var dbg = new StringBuilder();
            dbg.Append("  水平面层（世界高度 / 顶点数 / 横向跨度 / 区间）：");
            int shown = 0;
            for (int i = 0; i < levels.Count && shown < 14; i++)
            {
                if (levels[i].LatMax - levels[i].LatMin < 0.02f) continue;
                dbg.AppendFormat("\n    y={0:F3}  n={1,-5} 跨度 {2:F3}  [{3:F3} ~ {4:F3}]",
                    levels[i].Y, levels[i].Count,
                    levels[i].LatMax - levels[i].LatMin, levels[i].LatMin, levels[i].LatMax);
                shown++;
            }
            p.Dump = dbg.ToString();

            // ---------- 2. 顶面 = 最高的、横向跨度够大的水平面 ----------
            bool hasTop = false;
            YLevel top = default(YLevel);
            for (int i = 0; i < levels.Count; i++)
            {
                if (levels[i].LatMax - levels[i].LatMin < 0.030f) continue;
                top = levels[i]; hasTop = true; break;
            }
            if (!hasTop) { p.Note = "没有找到水平面（顶点数太少？顶点数 " + n + "）"; return p; }

            // ---------- 3. 跑轮台阶面 = 顶面下方、能让车轮钻进去的水平面 ----------
            float R = Mathf.Clamp(stepHeight * 0.28f, 0.02f, 0.10f);
            float minDrop = R * 2f + 0.02f;             // 车轮直径 + 一点余量
            float wantY = top.Y - stepHeight;           // Inspector 猜的台阶面高度
            float bestErr = 0.06f;                      // 允许偏 6cm
            bool hasLedge = false;
            YLevel ledge = default(YLevel);

            for (int i = 0; i < levels.Count; i++)
            {
                var L = levels[i];
                if (L.LatMax - L.LatMin < 0.020f) continue;
                if (L.Y > top.Y - minDrop) continue;
                float err = Mathf.Abs(L.Y - wantY);
                if (err <= bestErr) { bestErr = err; ledge = L; hasLedge = true; }
            }
            if (!hasLedge)
            {
                // 兜底：顶面下方第一个够低的水平面
                for (int i = 0; i < levels.Count; i++)
                {
                    var L = levels[i];
                    if (L.LatMax - L.LatMin < 0.020f) continue;
                    if (L.Y > top.Y - minDrop) continue;
                    ledge = L; hasLedge = true; break;
                }
            }
            if (!hasLedge)
            {
                p.Note = "顶面 " + top.Y.ToString("F3") + " 下方没有跑轮台阶面（minDrop " + minDrop.ToString("F3") + "）";
                return p;
            }

            p.TopY = top.Y;
            p.LedgeY = ledge.Y;
            p.Step = top.Y - ledge.Y;

            // ---------- 4. 两个高度层各自的横向分段 ----------
            // 台阶面有时会被拆成左右两个高度略有差别的水平面（横向轨道两侧的跑轮台阶面就是这样），
            // 所以先把台阶面附近一圈的水平面合起来再分段，否则只会量到其中一侧。
            float ledgeYTol = Mathf.Max(R * 0.5f, 0.015f);
            var ledgeIdx = new List<int>();
            for (int i = 0; i < levels.Count; i++)
            {
                var L = levels[i];
                if (L.Y > top.Y - minDrop) continue;
                if (Mathf.Abs(L.Y - ledge.Y) > ledgeYTol) continue;
                if (L.LatMax - L.LatMin < 0.012f) continue;
                ledgeIdx.AddRange(L.Idx);
            }

            var lSpans = Pick(ClusterIdx(lat, ledgeIdx, 0.12f), 0.012f, 0.30f);
            var tSpans = Pick(ClusterIdx(lat, top.Idx, 0.16f), 0.015f, 0.60f);

            if (lSpans.Count < 1) { p.Note = "台阶面那一层没有横向分段"; return p; }

            float widest = 0f;
            for (int i = 0; i < lSpans.Count; i++) widest = Mathf.Max(widest, lSpans[i].max - lSpans[i].min);
            p.LedgeWidth = widest;
            p.LedgeCount = lSpans.Count;
            if (widest < 0.012f || widest > 0.30f) { p.Note = "台阶面宽度不合理 " + widest.ToString("F3"); return p; }

            if (lSpans.Count < 2)
            {
                // 单轨轨道：轮子全排在这一条台阶面上
                var l0 = lSpans[0];
                p.LedgeCenter = (l0.min + l0.max) * 0.5f;
                p.Gauge = 0f;
                p.SingleRail = true;
                p.Ok = true;
                p.Note = "单轨：只有一条跑轮台阶面";
                return p;
            }

            var lL = lSpans[0]; var lR = lSpans[lSpans.Count - 1];

            float cL = (lL.min + lL.max) * 0.5f;
            float cR = (lR.min + lR.max) * 0.5f;
            float mid = (cL + cR) * 0.5f;

            p.Gauge = cR - cL;
            p.LedgeWidth = Mathf.Min(lL.max - lL.min, lR.max - lR.min);
            p.LedgeCenter = mid;                                              // 车轮组相对货位中心要偏移多少
            p.LedgeInner = Mathf.Min(Mathf.Abs(lL.max), Mathf.Abs(lR.min));    // 台阶面靠内边界
            p.SingleRail = false;

            // 台阶面离中轴很近（或者顶面本来就是整片）→ 横向轨道那种「槽里两侧各一条台阶面」，
            // 不按纵向轨道那套轮距/托盘边界来卡
            if (tSpans.Count < 2 || p.LedgeInner < 0.20f)
            {
                if (p.Gauge < 0.12f || p.Gauge > 2.6f) { p.Note = "两条台阶面间距不合理 " + p.Gauge.ToString("F3"); return p; }
                if (p.LedgeWidth < 0.012f || p.LedgeWidth > 0.25f) { p.Note = "台阶面宽度不合理 " + p.LedgeWidth.ToString("F3"); return p; }
                if (Mathf.Abs(p.LedgeCenter) > 0.60f) { p.Note = "两条台阶面偏离中轴太多 " + p.LedgeCenter.ToString("F3"); return p; }

                p.TopInner = 0f;
                p.TopOuter = 0f;
                p.Ok = true;
                p.Note = "一对跑轮台阶面（间距 " + p.Gauge.ToString("F3") + "）";
                return p;
            }

            var tL = tSpans[0]; var tR = tSpans[tSpans.Count - 1];

            p.TopInner = Mathf.Max(Mathf.Abs(tL.max), Mathf.Abs(tR.min));      // 托盘半宽的下限
            p.TopOuter = Mathf.Max(Mathf.Abs(tL.min), Mathf.Abs(tR.max));      // 顶面的外边界

            // 合理性检查（不通过就当分析失败，让调用方用 Inspector 里的手填值）
            if (p.Gauge < 0.5f || p.Gauge > 2.6f) { p.Note = "轮距不合理 " + p.Gauge.ToString("F3"); return p; }
            if (p.LedgeWidth < 0.012f || p.LedgeWidth > 0.25f) { p.Note = "台阶面宽度不合理 " + p.LedgeWidth.ToString("F3"); return p; }
            if (p.LedgeInner < 0.20f || p.LedgeInner > 1.30f) { p.Note = "台阶面内边界不合理 " + p.LedgeInner.ToString("F3"); return p; }
            if (p.TopInner < 0.20f || p.TopInner > 1.30f) { p.Note = "顶面内边界不合理 " + p.TopInner.ToString("F3"); return p; }
            if (p.TopOuter <= p.TopInner) { p.Note = "顶面外边界 <= 内边界"; return p; }
            if (Mathf.Abs(p.LedgeCenter) > 0.25f) { p.Note = "车轮组偏离货位中心太多 " + p.LedgeCenter.ToString("F3"); return p; }

            p.Ok = true;
            p.Note = "OK";
            return p;
        }

        struct Span { public float min, max; }
        struct YLevel
        {
            public float Y;
            public int Count;
            public float LatMin, LatMax;
            public List<int> Idx;
        }

        static List<Span> ClusterIdx(float[] lat, List<int> idxs, float gap)
        {
            var idx = new List<int>(idxs);
            idx.Sort((x, y) => lat[x].CompareTo(lat[y]));

            var res = new List<Span>();
            if (idx.Count == 0) return res;

            Span cur;
            cur.min = lat[idx[0]];
            cur.max = lat[idx[0]];
            for (int i = 1; i < idx.Count; i++)
            {
                float v = lat[idx[i]];
                if (v - cur.max > gap) { res.Add(cur); cur.min = v; }
                cur.max = v;
            }
            res.Add(cur);
            return res;
        }

        static List<Span> Pick(List<Span> src, float minW, float maxW)
        {
            var res = new List<Span>();
            for (int i = 0; i < src.Count; i++)
            {
                float w = src[i].max - src[i].min;
                if (w >= minW && w <= maxW) res.Add(src[i]);
            }
            return res;
        }

        /// <summary>轨道物体的所有网格顶点（世界坐标，带缓存）</summary>
        Vector3[] GetWorldVerts(Transform t)
        {
            Vector3[] cached;
            if (_vertCache.TryGetValue(t, out cached)) return cached;

            var list = new List<Vector3>();
            var filters = t.GetComponentsInChildren<MeshFilter>(true);
            for (int i = 0; i < filters.Length; i++)
            {
                Mesh m = filters[i].sharedMesh;
                if (m == null) continue;
                Vector3[] vs = m.vertices;
                Transform mf = filters[i].transform;
                for (int j = 0; j < vs.Length; j++) list.Add(mf.TransformPoint(vs[j]));
            }
            cached = list.ToArray();
            _vertCache[t] = cached;
            return cached;
        }

        /// <summary>
        /// 轨道顶面在 (wx,wz) 附近的真实世界高度 —— 托盘就坐在这个高度上。
        /// 不能用「整层的平均值」：货架整体有约 0.7° 的倾斜，远端与平均值的差可能超过 0.1，
        /// 托盘就会明显地悬空。这里直接取该处轨道网格顶点的最高点。
        /// 沿轨道长度方向只取一小段（避免把邻排轨道算进来），横向不限制（要把整条轨道覆盖到）。
        /// </summary>
        public float RailTopNear(Transform rail, float wx, float wz, float alongTol = 0.40f)
        {
            if (rail == null) return float.NaN;
            Vector3[] wv = GetWorldVerts(rail);
            if (wv == null || wv.Length == 0) return float.NaN;

            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            for (int i = 0; i < wv.Length; i++)
            {
                if (wv[i].x < minX) minX = wv[i].x;
                if (wv[i].x > maxX) maxX = wv[i].x;
                if (wv[i].z < minZ) minZ = wv[i].z;
                if (wv[i].z > maxZ) maxZ = wv[i].z;
            }
            bool longIsX = (maxX - minX) > (maxZ - minZ);

            float[] tols = { alongTol, alongTol * 2.5f, -1f };
            for (int t = 0; t < tols.Length; t++)
            {
                float tol = tols[t];
                float rx = (t == tols.Length - 1) ? 1e9f : (longIsX ? tol : 1e9f);
                float rz = (t == tols.Length - 1) ? 1e9f : (longIsX ? 1e9f : tol);
                float best = float.MinValue;
                for (int i = 0; i < wv.Length; i++)
                {
                    Vector3 v = wv[i];
                    if (Mathf.Abs(v.x - wx) > rx || Mathf.Abs(v.z - wz) > rz) continue;
                    if (v.y > best) best = v.y;
                }
                if (best != float.MinValue) return best;
            }
            return float.NaN;
        }

        // ==================================================================
        // 间距估算（给提升机等需要"单元格尺寸"的地方用）
        // ==================================================================
        void AvgByIndex(bool byColumn, out List<int> keys, out Dictionary<int, float> avg)
        {
            var sum = new Dictionary<int, float>();
            var cnt = new Dictionary<int, int>();
            foreach (var kv in _cells)
            {
                int k = byColumn ? kv.Key.x : kv.Key.y;
                float s; int c;
                sum.TryGetValue(k, out s); cnt.TryGetValue(k, out c);
                sum[k] = s + (byColumn ? kv.Value.Pos.x : kv.Value.Pos.z);
                cnt[k] = c + 1;
            }
            avg = new Dictionary<int, float>();
            foreach (var kv in sum) avg[kv.Key] = kv.Value / Mathf.Max(cnt[kv.Key], 1);
            keys = new List<int>(avg.Keys);
            keys.Sort();
        }

        /// <summary>相邻列的 X 间距（平均）</summary>
        public float ColumnSpacing()
        {
            List<int> keys; Dictionary<int, float> avg;
            AvgByIndex(true, out keys, out avg);
            if (keys.Count < 2) return 1.875f;
            float total = 0f;
            for (int i = 0; i + 1 < keys.Count; i++) total += Mathf.Abs(avg[keys[i + 1]] - avg[keys[i]]);
            return total / (keys.Count - 1);
        }

        /// <summary>第 b 行到最近邻行的 Z 间距</summary>
        public float RowSpacing(int b)
        {
            List<int> keys; Dictionary<int, float> avg;
            AvgByIndex(false, out keys, out avg);
            if (keys.Count < 2 || !avg.ContainsKey(b)) return 1.7f;
            float best = float.MaxValue;
            for (int i = 0; i < keys.Count; i++)
            {
                if (keys[i] == b) continue;
                float d = Mathf.Abs(avg[keys[i]] - avg[b]);
                if (d < best) best = d;
            }
            return best == float.MaxValue ? 1.7f : best;
        }

        public static IEnumerable<Transform> AllTransforms()
        {
            Scene scene = SceneManager.GetActiveScene();
            GameObject[] roots = scene.GetRootGameObjects();
            for (int i = 0; i < roots.Length; i++)
            {
                Transform[] all = roots[i].GetComponentsInChildren<Transform>(true);
                for (int j = 0; j < all.Length; j++) yield return all[j];
            }
        }

        public static Transform FindByName(string name)
        {
            foreach (Transform t in AllTransforms())
                if (t.name == name) return t;
            return null;
        }

        public static Transform FindByNameContains(params string[] keywords)
        {
            foreach (Transform t in AllTransforms())
            {
                bool all = true;
                for (int i = 0; i < keywords.Length; i++)
                    if (t.name.IndexOf(keywords[i], System.StringComparison.Ordinal) < 0) { all = false; break; }
                if (all) return t;
            }
            return null;
        }

        public string Dump()
        {
            var sb = new StringBuilder();
            sb.AppendLine("[RackGrid] 节点列表：");
            var ids = new List<string>(_nodes.Keys);
            ids.Sort();
            foreach (var id in ids)
            {
                var n = _nodes[id];
                sb.AppendFormat("  {0,-14} pos={1}  邻居={2}\n", n.ToString(), n.Pos.ToString("F3"), n.Neighbors.Count);
            }
            return sb.ToString();
        }
    }
}
