using System.Collections.Generic;
using UnityEngine;

namespace ShuttleRack
{
    /// <summary>
    /// 第一刀的调度策略层：把真实仓储里的四种做法落到这套小图上。
    ///
    ///   ① 闭塞区间 —— 换轨排按“段”而不是按“整条排”判占用：
    ///      同向的车可以跟车（前后保持 ≥1 格），只有对向才算冲突。
    ///      以前整条排一把大锁，一台车在上面等令牌就把整层换列全锁死。
    ///   ② 待避格 —— 每层留出 2 个永不摆货的格子（端口正上方那两格），
    ///      让路、等令牌、等放行时优先退到待避格，不占干道。
    ///   ③ 单向 —— P1 只准 A 增大方向、P2 只准 A 减小方向：
    ///      两条排一正一反，等于给每层配了一对“单行道”，迎面顶牛从结构上消失。
    ///   ④ 交叉口路权 —— 换轨排与提升机列交叉的那一格（T(P, liftA)）是唯一咽喉，
    ///      谁持有提升机令牌谁优先；没有令牌的车不许停在交叉口上。
    ///
    /// 这一层只回答“能不能走 / 该不该让”，不做位移；位移仍由 CartAgent / CartTraffic 执行。
    /// 关掉 useScheduler 就回到旧逻辑，方便出问题时对比。
    /// </summary>
    public class TrafficScheduler
    {
        readonly ShuttleDirector _dir;
        readonly RackGrid _grid;

        /// <summary>总开关：关掉则完全退回旧逻辑（单向/待避/跟车都不生效）</summary>
        public bool useScheduler = true;

        /// <summary>换轨排单向（P1 向 A 增大，P2 向 A 减小）</summary>
        public bool oneWayRows = true;

        /// <summary>同向跟车最小间隔（格）：1 = 前面那格空着才能进</summary>
        public int followGapCells = 1;

        /// <summary>待避格（与层无关，每层同一批 (A,B)）；永不摆货</summary>
        readonly List<RackNode> _sidings = new List<RackNode>();

        public IList<RackNode> Sidings { get { return _sidings; } }

        public TrafficScheduler(ShuttleDirector dir, RackGrid grid)
        {
            _dir = dir;
            _grid = grid;
        }

        // ==================================================================
        // 构建：待避格 + 可达性体检
        // ==================================================================
        public void Build()
        {
            BuildSidings();
            BuildStepDistances();
            if (useScheduler) AuditReachability();
        }

        // ==================================================================
        // 静态步数表（all-pairs shortest path）
        //   真实仓储的调度器不会每一帧都在图上跑搜索：路网只有几十个节点，
        //   启动时把「任意两格之间最少几步」一次算好（Floyd–Warshall / 每点 Dijkstra），
        //   之后既可以当 A* 的启发式（比直线距离紧得多，展开数少一个数量级），
        //   也能 O(1) 判断"这单到底走不走得通"。
        //   单向换轨排的方向约束也一起算进去，所以表里的距离是"合法行驶步数"。
        // ==================================================================
        readonly Dictionary<RackNode, Dictionary<RackNode, float>> _stepDist =
            new Dictionary<RackNode, Dictionary<RackNode, float>>();

        void BuildStepDistances()
        {
            _stepDist.Clear();
            if (_dir == null || _grid == null) return;

            RackNode start = _dir.LiftNode;
            if (start == null) return;

            // 先把整张图摸出来（含换轨排节点；CellNodes 里没有它们）
            var all = new List<RackNode>();
            var seen = new HashSet<RackNode>();
            var q = new Queue<RackNode>();
            seen.Add(start); all.Add(start); q.Enqueue(start);
            while (q.Count > 0)
            {
                RackNode n = q.Dequeue();
                var nbs = n.Neighbors;
                if (nbs == null) continue;
                for (int i = 0; i < nbs.Count; i++)
                {
                    RackNode nb = nbs[i];
                    if (nb == null || !seen.Add(nb)) continue;
                    all.Add(nb);
                    q.Enqueue(nb);
                }
            }

            // 每个点跑一次 Dijkstra（节点只有几十个，几十次就够，启动时一次）
            var dist = new Dictionary<RackNode, float>();
            for (int s = 0; s < all.Count; s++)
            {
                dist.Clear();
                RackNode src = all[s];
                dist[src] = 0f;
                var openSet = new List<RackNode>();
                openSet.Add(src);
                var done = new HashSet<RackNode>();
                while (openSet.Count > 0)
                {
                    int bi = 0;
                    float bd = float.MaxValue;
                    for (int i = 0; i < openSet.Count; i++)
                    {
                        float d = dist[openSet[i]];
                        if (d < bd) { bd = d; bi = i; }
                    }
                    RackNode cur = openSet[bi];
                    openSet.RemoveAt(bi);
                    if (!done.Add(cur)) continue;

                    var nbs = cur.Neighbors;
                    if (nbs == null) continue;
                    for (int i = 0; i < nbs.Count; i++)
                    {
                        RackNode nb = nbs[i];
                        if (nb == null) continue;
                        if (!EdgeAllowed(cur, nb)) continue;        // 单向换轨排：只算合法方向
                        float nd = bd + 1f;
                        float old;
                        if (dist.TryGetValue(nb, out old) && old <= nd) continue;
                        dist[nb] = nd;
                        openSet.Add(nb);
                    }
                }
                _stepDist[src] = new Dictionary<RackNode, float>(dist);
            }

            SimLog.Write("TrafficScheduler", string.Format(
                "静态步数表：{0} 个节点 × {0} 已算好（含单向约束），用作 A* 启发式与可达性判断。", all.Count));
        }

        /// <summary>静态图上的最少步数（走不通时返回 -1）</summary>
        public float StaticSteps(RackNode from, RackNode to)
        {
            if (from == null || to == null) return -1f;
            if (from == to) return 0f;
            Dictionary<RackNode, float> row;
            float d;
            if (_stepDist.TryGetValue(from, out row) && row.TryGetValue(to, out d)) return d;
            return -1f;
        }

        /// <summary>
        /// 部分路径兜底：整段规划不出来时，先往目标方向挪一格再算。
        /// （整条路被暂时占死时，原地死等不如先挪开，既给别的车让路，也让自己离目标近一点）
        /// </summary>
        public RackNode BestProgressStep(CartAgent a, RackNode from, RackNode to, int level)
        {
            if (from == null || to == null) return null;
            float curD = StaticSteps(from, to);
            if (curD < 0f) return null;
            RackNode best = null;
            float bestD = curD;
            var nbs = from.Neighbors;
            if (nbs == null) return null;
            for (int i = 0; i < nbs.Count; i++)
            {
                RackNode nb = nbs[i];
                if (nb == null || nb == from) continue;
                if (!EdgeAllowed(from, nb)) continue;
                if (CellBusyNow(nb, level, a)) continue;
                float d = StaticSteps(nb, to);
                if (d < 0f || d >= bestD) continue;
                bestD = d;
                best = nb;
            }
            return best;
        }

        /// <summary>
        /// 脱困步：等太久还是算不出路时，随便找一个现在能进的邻格挪开（优先待避格）。
        /// 目的只是「别原地堵着」，不保证朝目标靠近。
        /// </summary>
        public RackNode BestEscapeStep(CartAgent a, RackNode from, int level)
        {
            if (from == null) return null;
            var nbs = from.Neighbors;
            if (nbs == null) return null;
            RackNode best = null;
            int bestScore = int.MinValue;
            for (int i = 0; i < nbs.Count; i++)
            {
                RackNode nb = nbs[i];
                if (nb == null || nb == from) continue;
                if (!EdgeAllowed(from, nb)) continue;
                if (CellBusyNow(nb, level, a)) continue;
                // 端口死胡同（B=1/B=2）不往里头退：退进去就把端口封了，
                // 还不如原地等着（2026-12-02 那次 4 号车就是被"待避格"吸引到 L(A2,B1) 的）。
                if (_grid != null && _grid.IsPortCorridor(nb)) continue;
                int score = 0;
                if (IsSiding(nb)) score += 10;
                if (nb.Kind == RackNodeKind.Longitudinal) score += 2;
                if (nb.B >= 2) score += 1;
                if (score > bestScore) { bestScore = score; best = nb; }
            }
            return best;
        }

        /// <summary>
        /// 待避格：每个端口正上方那一格（B=1）。
        /// 它们紧挨着端口和提升机列 —— 正是最容易堵死的地方，留空当缓冲最划算。
        /// 提升机九宫格本来就不摆货，这里只补端口上面那两格。
        /// </summary>
        void BuildSidings()
        {
            _sidings.Clear();
            if (_dir == null || _grid == null) return;

            // 只给【真正在用的端口】（portConfigs 里那三个）留待避格。
            // 不要遍历 ports —— autoDetectPorts 会把 B=0 的整排都算成端口，
            // 那样每层要被抠掉 6 个货位（39 → 33），货位会紧张到摆不下开局布局。
            if (_dir.portConfigs == null) return;
            for (int i = 0; i < _dir.portConfigs.Count; i++)
            {
                PortConfig pc = _dir.portConfigs[i];
                RackNode n;
                if (!_grid.TryGetCell(pc.cell.x, 1, out n) || n == null) continue;
                if (n == _dir.LiftNode) continue;
                if (IsInLiftZone(n)) continue;
                if (_sidings.Contains(n)) continue;
                _sidings.Add(n);
            }

            // 端口是死胡同：出口只有正上方那一格（B=0 行之间没有横向连接），
            // 所以这一格永远不能摆货，否则停进端口的车就出不来了。
            string names = "";
            for (int i = 0; i < _sidings.Count; i++)
                names += (i > 0 ? "、" : "") + _sidings[i];
            SimLog.Write("TrafficScheduler", string.Format(
                "待避格（每层留空、永不摆货）：{0}。让路/等令牌时优先退到这些格。",
                string.IsNullOrEmpty(names) ? "无" : names));
        }

        bool IsInLiftZone(RackNode n)
        {
            if (n == null || _dir == null) return false;
            return Mathf.Abs(n.A - _dir.liftCell.x) <= 1 && Mathf.Abs(n.B - _dir.liftCell.y) <= 1;
        }

        public bool IsSiding(RackNode n)
        {
            return n != null && _sidings.Contains(n);
        }

        /// <summary>离给定格子最近的待避格（同层），没有就返回 null</summary>
        public RackNode NearestSiding(RackNode from)
        {
            if (from == null || _sidings.Count == 0) return null;
            RackNode best = null;
            float bestD = float.MaxValue;
            for (int i = 0; i < _sidings.Count; i++)
            {
                float d = Vector3.Distance(_sidings[i].Pos, from.Pos);
                if (d < bestD) { bestD = d; best = _sidings[i]; }
            }
            return best;
        }

        // ==================================================================
        // ③ 单向换轨排
        // ==================================================================
        /// <summary>换轨排的法定方向：P1 → A 增大(+1)，P2 → A 减小(-1)</summary>
        public int DirOfRow(int p)
        {
            return (p % 2 == 1) ? 1 : -1;
        }

        /// <summary>
        /// A* 的边约束：换轨排上只准顺着法定方向走；离开换成纵向时不限制。
        /// 只对“横向格 → 横向格”的边设限，进出排不受影响。
        /// </summary>
        public bool EdgeAllowed(RackNode from, RackNode to)
        {
            if (!useScheduler || !oneWayRows) return true;
            if (from == null || to == null) return true;
            if (from.Kind != RackNodeKind.Transverse || to.Kind != RackNodeKind.Transverse) return true;
            if (from.P != to.P) return true;

            int step = to.A - from.A;
            if (step == 0) return true;
            return step > 0 ? DirOfRow(to.P) > 0 : DirOfRow(to.P) < 0;
        }

        // ==================================================================
        // ① 闭塞区间 / ④ 交叉口：能不能进这条换轨排
        // ==================================================================
        /// <summary>
        /// 同一条换轨排（同层）上，我这台车现在能不能再往里走。
        /// 规则：对向有车 → 不行；同向有车且距离 &lt;= followGapCells → 不行（跟车太近）。
        /// 交叉口（T(P,liftA)）上有车 → 不行。
        /// </summary>
        public bool RailAllowsEntry(CartAgent self, RackNode to, List<CartAgent> carts)
        {
            if (!useScheduler) return true;
            if (to == null || carts == null) return true;
            if (to.Kind != RackNodeKind.Transverse) return true;

            RackNode from = self != null && self.Cart != null ? self.Cart.CurrentNode : null;
            if (from != null && from.Kind == RackNodeKind.Transverse && from.P == to.P)
            {
                if (!EdgeAllowed(from, to)) return false;
            }

            int myDir = 0;
            if (from != null && from.Kind == RackNodeKind.Transverse && from.P == to.P)
                myDir = to.A > from.A ? 1 : (to.A < from.A ? -1 : 0);
            if (myDir == 0) myDir = DirOfRow(to.P);

            for (int i = 0; i < carts.Count; i++)
            {
                CartAgent o = carts[i];
                if (o == null || o == self || o.Cart == null) continue;
                if (o.Level != self.Level) continue;

                RackNode on = o.Cart.CurrentNode;
                if (on == null || on.Kind != RackNodeKind.Transverse || on.P != to.P) continue;

                int oDir = 0;
                if (o.NextNode != null && o.NextNode.Kind == RackNodeKind.Transverse && o.NextNode.P == on.P)
                    oDir = o.NextNode.A > on.A ? 1 : (o.NextNode.A < on.A ? -1 : 0);
                if (oDir == 0) oDir = DirOfRow(on.P);

                if (oDir != myDir) return false;                    // 对向 → 迎面顶牛，谁也别进

                int gap = Mathf.Abs(on.A - to.A);
                if (gap <= followGapCells) return false;            // 同向跟太近
            }
            return true;
        }

        /// <summary>交叉口（换轨排正对提升机列那一格）现在是不是空着。</summary>
        public bool JunctionFree(RackNode to, int level, List<CartAgent> carts)
        {
            if (to == null || carts == null) return true;
            for (int i = 0; i < carts.Count; i++)
            {
                CartAgent o = carts[i];
                if (o == null || o.Cart == null || o.Level != level) continue;
                RackNode on = o.Cart.CurrentNode;
                if (on == null) continue;
                if (on == to) return false;
            }
            return true;
        }

        // ==================================================================
        // 干道禁停：等的时候该不该先退出换轨排
        // ==================================================================
        /// <summary>
        /// 站在换轨排（干道）上等，而且已经等了一会儿 → 应该先退到纵向格/待避格。
        /// 换轨排每层只有一条，一台车在上面等一分钟，整层都换不了列。
        /// </summary>
        public bool ShouldClearRail(CartAgent a, float waited)
        {
            if (!useScheduler || a == null || a.Cart == null) return false;
            RackNode from = a.Cart.CurrentNode;
            if (from == null || from.Kind != RackNodeKind.Transverse) return false;
            if (from == _dir.LiftNode) return false;
            return waited > 1.0f;
        }

        // ==================================================================
        // 可达性体检：单向 + 待避不摆货之后，每个货位还得开得进去
        // ==================================================================
        void AuditReachability()
        {
            if (_dir.LiftNode == null || _grid == null) return;

            int bad = 0;
            string sample = "";
            for (int i = 0; i < _grid.CellNodes.Count; i++)
            {
                RackNode c = _grid.CellNodes[i];
                if (c == null || c == _dir.LiftNode) continue;
                if (_dir.IsPortNode(c)) continue;

                List<RackNode> path = _grid.FindPath(_dir.LiftNode, c, false, null, null,
                    (x, y) => EdgeAllowed(x, y));
                if (path.Count == 0)
                {
                    bad++;
                    if (bad <= 3) sample += (bad > 1 ? "、" : "") + c;
                }
            }

            if (bad == 0)
                SimLog.Write("TrafficScheduler", "单向可达性体检：所有货位都能从提升机开进去 ✓（P1 只准 A 增大方向、P2 只准 A 减小方向）");
            else
                SimLog.Warn("TrafficScheduler", string.Format(
                    "单向可达性体检：有 {0} 个货位按单向走法开不进去（例如 {1}）→ 这些格子不许摆货，或在 A* 里放宽单向。",
                    bad, sample));
        }

        // ==================================================================
        // 第二刀：时空预约（time-window reservation）
        //
        //   把「这一格」升级成「这一格 + 这个时间片」：
        //   每台车规划路径时，把前面 lookaheadSteps 格的预计到达时间片先占下来；
        //   别的车要进同一格，只能进**不同的时间片**，同一时间片按优先级排队。
        //   时间片会自动过期（没人续占就释放），所以不会出现某台车把全图锁死；
        //   等太久的车会自动提权（BoostUntil），避免互相饿死。
        // ==================================================================
        public bool useReservations = true;

        /// <summary>一个时间片多长（秒）。走一格大约 0.5 秒，取 0.55 留点余量。</summary>
        public float slotSeconds = 0.55f;

        /// <summary>一次往后预约几格</summary>
        public int lookaheadSteps = 8;

        struct Hold
        {
            public CartAgent cart;
            public float expire;
            public float since;
        }

        readonly Dictionary<long, Hold> _holds = new Dictionary<long, Hold>();
        int _lastPruneSlot = -1;

        static int NodeCode(RackNode n)
        {
            if (n == null) return 0;
            int code = n.A * 1000 + Mathf.Clamp(n.B, 0, 99);
            if (n.Kind == RackNodeKind.Transverse) code += 10000000 + n.P * 100000;
            return code;
        }

        int SlotNow { get { return Mathf.FloorToInt(Time.time / Mathf.Max(0.1f, slotSeconds)); } }

        static long SlotKey(int nodeCode, int slot)
        {
            return ((long)nodeCode << 20) + (long)(slot & 0xFFFFF);
        }

        /// <summary>当前优先级：任务分 + 提权 − 强制让行</summary>
        public int RankOf(CartAgent a)
        {
            if (a == null) return 0;
            int rank = 0;
            if (a.Job != null) rank += 200 + Mathf.RoundToInt(Mathf.Max(0f, a.Job.Priority(Time.time)));
            if (a.HasCargo) rank += 80;
            if (a.BoostUntil > Time.time) rank += 500 + Mathf.Clamp(a.BoostSeq, 0, 300);
            if (a.MustYieldUntil > Time.time) rank -= 900;
            return rank;
        }

        /// <summary>把接下来几格按时间片占下来（先占先得；只让给优先级更高的车）</summary>
        public void ReserveAhead(CartAgent a, List<RackNode> path)
        {
            if (!useReservations || a == null || path == null || path.Count == 0) return;

            PruneHolds();
            int slot0 = SlotNow + 1;
            int n = Mathf.Min(lookaheadSteps, path.Count);
            int myRank = RankOf(a);
            for (int i = 0; i < n; i++)
            {
                RackNode nd = path[i];
                if (nd == null) continue;
                long k = SlotKey(NodeCode(nd), slot0 + i);
                Hold h;
                if (_holds.TryGetValue(k, out h) && h.cart != null && h.cart != a
                    && h.expire >= Time.time && RankOf(h.cart) >= myRank)
                    continue;                                   // 先占先得；只有更高优先级能抢
                _holds[k] = new Hold
                {
                    cart = a,
                    expire = Time.time + slotSeconds * (i + 2f),
                    since = Time.time
                };
            }
        }

        /// <summary>这一格能不能在「现在这个时间片」迈进去</summary>
        public bool MayAdvance(CartAgent a, RackNode from, RackNode to)
        {
            if (!useReservations || a == null || to == null) return true;

            PruneHolds();
            int slot = SlotNow + 1;
            Hold h;
            if (!_holds.TryGetValue(SlotKey(NodeCode(to), slot), out h)) return true;
            if (h.cart == null || h.cart == a) return true;
            if (h.expire < Time.time) return true;

            int other = RankOf(h.cart);
            int mine = RankOf(a);
            if (other >= mine) return false;      // 同级：先占的赢（FCFS，防止两台车来回抢）
            return true;                          // 我优先级更高：这一片归我（ReserveAhead 已经改写过）
        }

        /// <summary>谁占着这一格的下一个时间片（诊断用）</summary>
        public CartAgent HolderOf(RackNode n)
        {
            if (n == null) return null;
            int slot = SlotNow + 1;
            Hold h;
            if (_holds.TryGetValue(SlotKey(NodeCode(n), slot), out h) && h.expire >= Time.time) return h.cart;
            return null;
        }

        void PruneHolds()
        {
            int slot = SlotNow;
            if (slot == _lastPruneSlot) return;
            _lastPruneSlot = slot;

            List<long> dead = null;
            foreach (KeyValuePair<long, Hold> kv in _holds)
            {
                if (kv.Value.expire < Time.time)
                {
                    if (dead == null) dead = new List<long>();
                    dead.Add(kv.Key);
                }
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++) _holds.Remove(dead[i]);
        }

        // ==================================================================
        // 第三刀：协同规划（时空 A* + 时间片预约）
        // ------------------------------------------------------------------
        // 前两刀是「边走边抢」：每台车每走一格才争下一格，抢不到就让行 / 掉头 / 提权。
        // 三台车时这套会互相拉锯 —— 日志里的「让行 → 成环 → 提权 → 放弃任务」就是这么来的。
        // 这一刀把两件事分开：
        //   ① 规划：状态 = （格子, 时间片），一次算出一整段带时间戳的路径；
        //      同一格的同一时间片只许一台车占（这就是 CBS 的低层 / 时空 A*）。
        //   ② 执行：照自己的时间片走，到点才动，不再有让行 / 掉头 / 提权。
        // 两台车不可能在同一时间片出现在同一格 —— 碰撞从规划层面就不存在，
        // 也就不需要运行期再去「补」；剩下的只有「等」（合法的等待动作），不会互相破坏计划。
        // 关掉 useCoopPlanning 就回到第二刀的行为，方便对比。
        // ==================================================================
        public bool useCoopPlanning = true;

        /// <summary>最多往后规划多少时间片（40 × 0.55 ≈ 22 秒够走完整层）</summary>
        public int planHorizon = 40;

        /// <summary>单次规划最多展开多少个状态（防止一帧里算太久）</summary>
        public int planMaxExpansions = 3000;

        /// <summary>原地等一个时间片的代价（略小于走一格，宁可等也别绕远）</summary>
        public float waitCost = 0.45f;

        readonly Dictionary<long, Hold> _planHolds = new Dictionary<long, Hold>();
        int _planPruneSlot = -1;

        /// <summary>上一次规划展开的状态数（诊断用）</summary>
        public int LastPlanExpansions;

        /// <summary>上一次规划耗时（毫秒，诊断用）</summary>
        public float LastPlanMs;

        /// <summary>当前时间片序号（执行层用它判断「到点没有」）</summary>
        public int SlotIndex { get { return SlotNow; } }

        static long PlanKey(RackNode n, int level, int slot)
        {
            long code = (long)NodeCode(n) * 8L + Mathf.Clamp(level, 0, 7);
            return (code << 21) + (long)(slot & 0x1FFFFF);
        }

        bool PlanSlotFree(CartAgent a, RackNode n, int level, int slot)
        {
            if (n == null) return false;
            Hold h;
            if (!_planHolds.TryGetValue(PlanKey(n, level, slot), out h)) return true;
            if (h.cart == null || h.cart == a) return true;
            return h.expire < Time.time;
        }

        void PrunePlanHolds()
        {
            List<long> dead = null;
            foreach (KeyValuePair<long, Hold> kv in _planHolds)
            {
                if (kv.Value.expire < Time.time)
                {
                    if (dead == null) dead = new List<long>();
                    dead.Add(kv.Key);
                }
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++) _planHolds.Remove(dead[i]);
        }

        /// <summary>把一条时空路径整段占下来（别人再规划就会绕开这些「格子+时间片」）</summary>
        public void ReservePlan(CartAgent a, List<RackNode> cells, List<int> slots, int level)
        {
            if (!useCoopPlanning || a == null || cells == null || slots == null) return;
            float expire = Time.time + slotSeconds * (cells.Count + 3f);
            for (int i = 0; i < cells.Count && i < slots.Count; i++)
            {
                if (cells[i] == null) continue;
                long k = PlanKey(cells[i], level, slots[i]);
                Hold h;
                if (_planHolds.TryGetValue(k, out h) && h.cart != null && h.cart != a && h.expire >= Time.time) continue;
                _planHolds[k] = new Hold { cart = a, expire = expire, since = Time.time };
            }
        }

        /// <summary>
        /// 执行中「原地等」的时候，把脚下这一格往后几个时间片续上预约。
        ///
        /// 不续的话：车在这儿停着，它自己的预约很快过期，别的车就会规划出“从这一格穿过去”，
        /// 结果两边顶死（23:56 那次 1 号车在 L(A2,B3) 等着进 L(A2,B2)，3 号车就停在 B2 上不动，
        /// 两边互相以为对方会动）。续租之后别的车在规划阶段就会绕开/等它。
        /// </summary>
        public void RefreshPlan(CartAgent a, RackNode n, int level)
        {
            if (!useCoopPlanning || a == null || n == null) return;
            int s0 = SlotNow;
            for (int k = 0; k <= 2; k++)
            {
                long key = PlanKey(n, level, s0 + k);
                Hold h;
                if (_planHolds.TryGetValue(key, out h) && h.cart != null && h.cart != a && h.expire >= Time.time) continue;
                _planHolds[key] = new Hold { cart = a, expire = Time.time + slotSeconds * 1.3f, since = Time.time };
            }
        }

        /// <summary>这台车占的时间片全部释放（到达、放弃、重新规划时都要调）</summary>
        public void ReleasePlan(CartAgent a)
        {
            if (a == null) return;
            List<long> dead = null;
            foreach (KeyValuePair<long, Hold> kv in _planHolds)
            {
                if (kv.Value.cart == a)
                {
                    if (dead == null) dead = new List<long>();
                    dead.Add(kv.Key);
                }
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++) _planHolds.Remove(dead[i]);
        }

        /// <summary>某格某时间片被谁占着（诊断用）</summary>
        public CartAgent PlanHolderAt(RackNode n, int level, int slot)
        {
            Hold h;
            if (_planHolds.TryGetValue(PlanKey(n, level, slot), out h) && h.expire >= Time.time) return h.cart;
            return null;
        }

        /// <summary>这一格现在是不是被别的车占着（物理占用，不是预约）</summary>
        bool CellBusyNow(RackNode n, int level, CartAgent self)
        {
            if (n == null || _dir == null || _dir.fleet == null) return false;
            for (int i = 0; i < _dir.fleet.Count; i++)
            {
                CartAgent o = _dir.fleet[i];
                if (o == null || o == self || o.Cart == null) continue;
                if (o.Level == level && o.Cart.CurrentNode == n) return true;
            }
            return false;
        }

        /// <summary>
        /// 启发式：优先用静态步数表（精确的合法步数，紧到几乎不漏展开），
        /// 表里没有（理论上不会）才退回直线距离估算。
        /// </summary>
        float StepHeur(RackNode n, RackNode to)
        {
            if (n == null || to == null) return 0f;
            float steps = StaticSteps(n, to);
            if (steps >= 0f) return steps;
            float d = Vector3.Distance(n.Pos, to.Pos);
            return d / 1.9f;                 // 一格约 1.9 m，换成「步」数
        }

        /// <summary>
        /// 时空 A*：算出 from → to 的一条带时间片的路径。
        /// 出参 cells[i] 表示第 slots[i] 个时间片该待的格子；slots[0] 从当前时间片开始。
        /// blocked 是「这格不能进」（已存货位 / 井道之类），目标格豁免。
        /// </summary>
        public bool TryPlanCoop(CartAgent a, RackNode from, RackNode to, int level,
                                System.Func<RackNode, bool> blocked,
                                System.Func<RackNode, float> extraCost,
                                out List<RackNode> cells, out List<int> slots)
        {
            cells = null; slots = null;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            LastPlanExpansions = 0;
            if (from == null || to == null) { LastPlanMs = 0f; return false; }

            if (from == to)
            {
                cells = new List<RackNode>();
                slots = new List<int>();
                LastPlanExpansions = 0;
                LastPlanMs = (float)sw.Elapsed.TotalMilliseconds;
                return true;
            }

            int s0 = SlotNow;
            if (_planPruneSlot != s0) { PrunePlanHolds(); _planPruneSlot = s0; }

            var g = new Dictionary<long, float>();
            var prev = new Dictionary<long, long>();
            var stNode = new Dictionary<long, RackNode>();
            var stSlot = new Dictionary<long, int>();
            var open = new List<long>();

            long start = PlanKey(from, level, s0);
            g[start] = 0f;
            stNode[start] = from;
            stSlot[start] = s0;
            open.Add(start);

            int maxSlot = s0 + Mathf.Max(8, planHorizon);
            long goal = 0L;
            bool found = false;
            int expansions = 0;
            var closed = new HashSet<long>();          // 展开过的状态不再展开（启发式一致，首次弹出即最优）

            while (open.Count > 0)
            {
                if (++expansions > Mathf.Max(100, planMaxExpansions)) break;   // 算不完就放弃，下一帧再来

                int bi = 0;
                float bf = float.MaxValue;
                for (int i = 0; i < open.Count; i++)
                {
                    long k = open[i];
                    float f = g[k] + StepHeur(stNode[k], to);
                    if (f < bf) { bf = f; bi = i; }
                }

                long cur = open[bi];
                open.RemoveAt(bi);
                if (!closed.Add(cur)) continue;
                RackNode cn = stNode[cur];
                int cs = stSlot[cur];

                if (cn == to) { goal = cur; found = true; break; }
                if (cs >= maxSlot) continue;

                // ① 原地等一个时间片（合法的等待动作）
                long waitKey = PlanKey(cn, level, cs + 1);
                if (PlanSlotFree(a, cn, level, cs + 1))
                {
                    float ng = g[cur] + waitCost;
                    if (!g.ContainsKey(waitKey) || ng < g[waitKey])
                    {
                        g[waitKey] = ng;
                        prev[waitKey] = cur;
                        stNode[waitKey] = cn;
                        stSlot[waitKey] = cs + 1;
                        open.Add(waitKey);
                    }
                }

                // ② 走向相邻格
                for (int i = 0; i < cn.Neighbors.Count; i++)
                {
                    RackNode nb = cn.Neighbors[i];
                    if (nb == null || nb == cn) continue;
                    if (!EdgeAllowed(cn, nb)) continue;
                    if (blocked != null && nb != to && blocked(nb)) continue;
                    if (!PlanSlotFree(a, nb, level, cs + 1)) continue;
                    // 注意：这里**不能**阻拦“现在有车停着的格子”。
                    // 那个车可能 2 秒后就走了，而我们是按时间片规划的；硬拦会让
                    // 「唯一通道上有车」变成「永远规划不出来」——12:48 那次
                    // 1 号车/3 号车各失败 800 次就是这么来的。
                    // 真正的安全由运行期 CanEnter 兜底。

                    long k = PlanKey(nb, level, cs + 1);
                    float step = 1f + (extraCost != null ? extraCost(nb) * 0.05f : 0f);
                    float ng = g[cur] + step;
                    if (!g.ContainsKey(k) || ng < g[k])
                    {
                        g[k] = ng;
                        prev[k] = cur;
                        stNode[k] = nb;
                        stSlot[k] = cs + 1;
                        open.Add(k);
                    }
                }
            }

            LastPlanExpansions = expansions;
            LastPlanMs = (float)sw.Elapsed.TotalMilliseconds;
            if (!found) return false;

            // 回溯
            var revCells = new List<RackNode>();
            var revSlots = new List<int>();
            long at = goal;
            while (true)
            {
                revCells.Add(stNode[at]);
                revSlots.Add(stSlot[at]);
                if (at == start) break;
                long p;
                if (!prev.TryGetValue(at, out p)) break;
                at = p;
            }
            revCells.Reverse();
            revSlots.Reverse();

            cells = revCells;
            slots = revSlots;
            LastPlanExpansions = expansions;
            LastPlanMs = (float)sw.Elapsed.TotalMilliseconds;
            return true;
        }

        // ==================================================================
        // 诊断
        // ==================================================================
        public string Describe()
        {
            return string.Format("调度策略：待避格 {0} 个{1}；换轨排单向 {2}；跟车间隔 {3} 格；时空预约 {4}（往后 {5} 格 / 每片 {6:F2} 秒）；协同规划 {7}（一次算整段，往前 {8} 片 / 最多展开 {9} 个状态）",
                _sidings.Count,
                _sidings.Count > 0 ? "（端口上方留空）" : "",
                oneWayRows ? "开" : "关",
                followGapCells,
                useReservations ? "开" : "关",
                lookaheadSteps,
                slotSeconds,
                useCoopPlanning ? "开" : "关",
                planHorizon,
                planMaxExpansions);
        }
    }
}
