using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace ShuttleRack
{
    /// <summary>
    /// 多车交通管制（三台车同时跑，保证不撞）。
    ///
    /// 六条规则：
    ///  ① 空间预约：一个格子同一时刻只允许一台车。“进下一格之前先把这个格子租下来，
    ///     完全到位后才释放上一格”，所以两台车永远不会同时占同一格，
    ///     也不可能对穿同一条轨（对穿要求双方同时租到对方那一格 → 不可能成立）。
    ///  ② 提升机令牌：提升机单元格的轨道是删掉的，只有轿厢顶面能托住车轮，
    ///     所以【进提升机单元格必须先拿令牌】。1 号端口在提升机外侧（唯一通道就是
    ///     提升机单元格），所以进了 1 号端口也要一直拿着令牌，直到原路出来。
    ///  ③ 喉口让空：等令牌的车停在【纵向支线里】排队，不许占着换轨排/提升机列等 ——
    ///     否则它会把这层唯一的横向通道堵死，别人谁也过不去（旧版整库一把锁时更严重）。
    ///  ④ 同层多车：2 层以上每一列都有纵向轨、每一层也都有换轨排（模型里高层没命名而已）。
    ///     不再限制“一层只允许一台车”；同层防撞交给格子预约、换轨排的单向/闭塞/跟车间距、
    ///     交通区按槽位分锁以及让行规则。提升机仍然一次只服务一台车。
    ///  ⑤ 交通区按层分锁：换轨排每层一条、物理上互不相干，一台车在 6 层作业不该让 1 层的车干等。
    ///  ⑥ 让行优先级：载货车 &gt; 空车；出库任务 &gt; 入库任务；等得越久加分越多（防饿死）；
    ///     正在用提升机的车优先级最高。优先级低的空车会主动退到旁边空格让路。
    /// </summary>
    public class CartTraffic
    {
        public const float PollInterval = 0.1f;
        static readonly WaitForSeconds PollWait = new WaitForSeconds(PollInterval);

        readonly ShuttleDirector _dir;
        readonly RackGrid _grid;
        readonly RackLift _lift;

        readonly List<CartAgent> _carts = new List<CartAgent>();
        readonly Dictionary<RackNode, int> _nodeId = new Dictionary<RackNode, int>();
        readonly Dictionary<long, CartAgent> _occupied = new Dictionary<long, CartAgent>();
        readonly Dictionary<long, CartAgent> _reserved = new Dictionary<long, CartAgent>();
        readonly Dictionary<long, float> _claimTime = new Dictionary<long, float>();

        /// <summary>
        /// 「走这一格」的预约有效期。预约在【开始移动之前】就登记，走到位就释放；
        /// 超时说明那台车中途放弃了（异常路径），自动作废，免得别的车被幽灵占位挡住。
        /// </summary>
        public const float ClaimTimeout = 8f;

        /// <summary>让出来的格子多久内不再退回去（防止"退一格又开回来"的踱步）</summary>
        public const float RevisitCooldown = 3f;

        /// <summary>等待图上的环持续这么久还没自己解开，就强制指定一台车让路</summary>
        public const float CycleResolveDelay = 2f;

        /// <summary>被判定为环上让路者之后，强制让行多久</summary>
        public const float CycleYieldTime = 6f;

        CartAgent _liftOwner;
        RackNode _liftExitNode;                   // 给令牌持有者预留的提升机出口
        int _liftExitLevel = 1;

        // 提升机所在列 + 提升机 = 一个整体资源，这里叫【井道】。
        // 单通道、没法会车，所以同一时刻只允许一台车拥有它；拥有者从"进列"到"出列"
        // 一直持有，中途不换手。**只有一把锁**，因此不存在两把锁互相等待的环。
        // 谁在里面谁持令牌，出来才交。这样三台车不会在提升机口互相顶住。
        float _shaftGrantTime;
        public const float ShaftLeaseTime = 150f;      // 兜底：卡太久强行收回（正常不会触发）

        /// <summary>
        /// 井道的**排队车票**。先来先服务，只有队首才有资格被放行。
        /// 对应 Banker 算法的"固定分配顺序"：没有队列时，三台车会各自反复抢同一把锁。
        /// </summary>
        readonly List<CartAgent> _liftQueue = new List<CartAgent>();

        public int GiveWayCount { get; private set; }
        public int LiftWaitCount { get; private set; }
        public int CycleBreakCount { get; private set; }

        public bool HoldsLift(CartAgent a) { return _liftOwner == a; }
        public CartAgent LiftOwner { get { return _liftOwner; } }
        public IList<CartAgent> Carts { get { return _carts; } }

        /// <summary>
        /// 调度策略层（第一刀）：待避格 / 换轨排单向 / 同向跟车 / 交叉口路权。
        /// 为 null 或 useScheduler=false 时退回旧行为。
        /// </summary>
        public TrafficScheduler Scheduler;

        /// <summary>A* 的边约束（单向换轨排）；没有调度器时全放行</summary>
        public bool EdgeAllowed(RackNode from, RackNode to)
        {
            return Scheduler == null || Scheduler.EdgeAllowed(from, to);
        }

        bool SchedOn { get { return Scheduler != null && Scheduler.useScheduler; } }

        /// <summary>
        /// 给协同规划层用的公开闸门：进这一格在物理上是否允许
        /// （井道独占、换轨排、孪生格互斥这些几何约束都还在 CanEnter 里）。
        /// </summary>
        public bool MayEnter(CartAgent a, RackNode to)
        {
            return CanEnter(a, to);
        }

        public CartTraffic(ShuttleDirector dir, RackGrid grid)
        {
            _dir = dir;
            _grid = grid;
            _lift = dir.Lift;

            int i = 0;
            foreach (var n in grid.Nodes)
                _nodeId[n] = i++;

            BuildTwins();
            BuildCrossings();
        }

        // ==================================================================
        // 交叉口预约表
        //
        // 几何事实：换轨排 P1 的节点在 Z≈-8.085，正落在 B2(-9.806) 与 B3(-6.808)
        // 那道 3 米空隙里，离 B3 只有 1.28 米，而车体半长+半宽是 1.22 米。
        // 车沿列从 B2 跨到 B3 时，中间那一步会"擦过"换轨排节点 ——
        // 如果此时换轨排节点上停着一台车，两台车就压在一起（实测每次 5 次穿模，
        // 全都是 L(Ax,B2/B3) 对 T(P1,Ax)）。
        //
        // 解决办法：这种跨步要额外预约中间那个换轨排节点（只占这一格，
        // 不占整条换轨排的区锁 —— 占整条排会把换轨排变成全库瓶颈，实测完成 1、让行 33）。
        // ==================================================================
        readonly Dictionary<string, RackNode> _crossings = new Dictionary<string, RackNode>();

        void BuildCrossings()
        {
            _crossings.Clear();

            var transByA = new Dictionary<int, List<RackNode>>();
            foreach (var n in _grid.Nodes)
            {
                if (n == null || n.Kind != RackNodeKind.Transverse) continue;
                List<RackNode> l;
                if (!transByA.TryGetValue(n.A, out l)) { l = new List<RackNode>(); transByA[n.A] = l; }
                l.Add(n);
            }

            int count = 0;
            foreach (var n in _grid.Nodes)
            {
                if (n == null || n.Kind != RackNodeKind.Longitudinal) continue;
                List<RackNode> tr;
                if (!transByA.TryGetValue(n.A, out tr)) continue;

                foreach (var nb in n.Neighbors)
                {
                    if (nb == null || nb.Kind != RackNodeKind.Longitudinal || nb.A != n.A) continue;
                    float lo = Mathf.Min(n.Pos.z, nb.Pos.z) + 0.01f;
                    float hi = Mathf.Max(n.Pos.z, nb.Pos.z) - 0.01f;
                    for (int j = 0; j < tr.Count; j++)
                    {
                        float z = tr[j].Pos.z;
                        if (z > lo && z < hi)
                        {
                            _crossings[n.Id + ">" + nb.Id] = tr[j];
                            count++;
                            break;
                        }
                    }
                }
            }

            SimLog.Write("CartTraffic", string.Format(
                "  交叉口预约：{0} 条跨步要从换轨排节点身上过（跨步时会先占住那一格）", count));
        }

        /// <summary>这一步（沿列从 from 走到 to）中间跨过哪个换轨排节点；没有就返回 null。</summary>
        RackNode CrossingOf(RackNode from, RackNode to)
        {
            if (from == null || to == null) return null;
            RackNode x;
            return _crossings.TryGetValue(from.Id + ">" + to.Id, out x) ? x : null;
        }

        /// <summary>为"跨过交叉口"这一下额外预约中间那格（和普通格预约同表，过期会自动作废）。</summary>
        public void ClaimCrossing(CartAgent a, RackNode x)
        {
            if (a == null || x == null) return;
            long k = Key(x, a.Level);
            if (k == long.MinValue) return;

            long old = a.CrossReserveKey;
            if (old != 0L && old != k)
            {
                CartAgent o;
                if (_reserved.TryGetValue(old, out o) && o == a)
                {
                    _reserved.Remove(old);
                    _claimTime.Remove(old);
                }
            }

            _reserved[k] = a;
            _claimTime[k] = Time.time;
            a.CrossReserveKey = k;
        }

        void ReleaseCrossing(CartAgent a)
        {
            if (a == null) return;
            long old = a.CrossReserveKey;
            if (old == 0L) return;
            CartAgent o;
            if (_reserved.TryGetValue(old, out o) && o == a)
            {
                _reserved.Remove(old);
                _claimTime.Remove(old);
            }
            a.CrossReserveKey = 0L;
        }

        // ==================================================================
        // "孪生格"：换轨排的节点 T(P*,A) 与同一列某一行的纵向节点 L(A,B) 在物理上
        // 是同一个位置（实测两者只差 0.07~0.10 米）。网格把它们当两个格子，
        // 于是两台车可以"一格一台"地并排站上去 —— 车体直接压在一起（实测穿透 0.98 m）。
        // 这里把距离太近的一对登记成孪生，占一个等于占两个。
        // ==================================================================
        readonly Dictionary<RackNode, RackNode> _twins = new Dictionary<RackNode, RackNode>();

        void BuildTwins()
        {
            _twins.Clear();

            var longs = new List<RackNode>();
            var trans = new List<RackNode>();
            foreach (var n in _grid.Nodes)
            {
                if (n == null) continue;
                if (n.Kind == RackNodeKind.Transverse) trans.Add(n);
                else longs.Add(n);
            }

            int pairs = 0;
            for (int i = 0; i < trans.Count; i++)
            {
                RackNode t = trans[i];
                RackNode best = null;
                float bd = 0.35f;              // 换轨排节点已挪到空隙正中，不再需要互斥，只认几乎重合的

                for (int j = 0; j < longs.Count; j++)
                {
                    RackNode l = longs[j];
                    if (l.A != t.A) continue;
                    float d = Vector2.Distance(new Vector2(l.Pos.x, l.Pos.z), new Vector2(t.Pos.x, t.Pos.z));
                    if (d < bd) { bd = d; best = l; }
                }

                if (best != null && !_twins.ContainsKey(t))
                {
                    _twins[t] = best;
                    _twins[best] = t;
                    pairs++;
                    SimLog.Write("CartTraffic", string.Format(
                        "  ★ 孪生格：{0} 与 {1} 实际是同一位置（相差 {2:F2} 米），占一个等于占两个", t, best, bd));
                }
            }

            SimLog.Write("CartTraffic", string.Format("孪生格：{0} 对（换轨排节点与同列纵向节点重合）", pairs));
        }

        RackNode TwinOf(RackNode n)
        {
            RackNode t;
            return n != null && _twins.TryGetValue(n, out t) ? t : null;
        }

        // ==================================================================
        // 井道（提升机列 + 提升机）独占
        // ==================================================================
        /// <summary>
        /// 这个节点是不是井道的一部分。
        /// 井道 = 提升机那一列的 B≥1 部分（车要开进去就得拿令牌）。
        /// **B=0 不算**：那一排是库前区/站台通道（现实里的输送线），车在站台边上停靠、错车是常事，
        /// 如果把它也算进井道，出货口正好开在井道前面时，每台车去出货都要先抢井道令牌 ——
        /// 实测（2026-11-27 00:19）那里一堵就是三车互锁。
        /// </summary>
        public bool InLiftColumn(RackNode n)
        {
            return n != null && n.Kind == RackNodeKind.Longitudinal
                   && n.A == _dir.liftCell.x && n.B >= 1;
        }

        /// <summary>
        /// 井道资源 = 提升机列内的格子（含提升机单元格）。
        /// 注意**不含**换轨排上那个"交叉口"格：那一格的两条横向出路都是换轨排本身，
        /// 而换轨排已经是单车道独占（同一时刻只有一台车在排上），
        /// 所以停在交叉口的车一定能沿排走掉，不需要再抢井道锁。
        /// （审慎说明：早先版本把交叉口也算作井道，结果"只是路过"的车永远排不上队，
        ///   三台车在提升机旁边永久卡死。）
        /// </summary>
        public bool NeedsShaft(RackNode n)
        {
            return InLiftColumn(n) || (n != null && n == _dir.LiftNode);
        }

        public void ReleaseColumn(CartAgent a)
        {
            // 兼容旧调用点：井道只有一把锁
            if (_liftOwner == a) ReleaseLift(a);
        }

        // ==================================================================
        // 规则⑥（2026-12-02 用户新增）：提升机咽喉格禁止「避障/等待/停放」占用
        //
        //   (A=3,B=2) 与 (A=8,B=2) 就是场景里 纵向轨道3.2.1 / 纵向轨道8.2.1 那两格，
        //   它们是两台提升机（(3,1) / (8,1)）唯一的纵向进出口：来换层的车必须先开过它。
        //   2026-12-02 现场问题：开局一台空车先跑到梯口停住，带货的车挤不进梯、
        //   货送不上去。
        //   处理：这两格【不许】当避让落点 / 规则⑤等待点 / 空闲停车位；
        //   正常行驶（包括开到提升机上下层）仍然允许经过，规则其余部分不变。
        // ==================================================================

        /// <summary>是不是两台提升机的咽喉格（(3,2) / (8,2)）—— 不许停、只许过。</summary>
        public static bool IsLiftThroat(RackNode n)
        {
            return n != null && n.Kind == RackNodeKind.Longitudinal
                   && n.B == 2 && (n.A == 3 || n.A == 8);
        }

        // ==================================================================
        // 【交通区】独占 —— 方案 A：把"换轨排 + 提升机列 + 提升机单元格"整体当作一个资源，
        // 同一时刻（**同一层**）只允许一台车在里面。其余车停在纵向支线里排队。
        //
        // 为什么这样就一定不死锁：
        //   · 每一层只有**一把**锁，不存在"我等你、你等我"的环形等待；
        //   · 交通区里每个格子都能沿换轨排走到 A≠提升机列的列头，再拐进纵向支线出区，
        //     所以持有者永远出得去（Banker 的安全条件由拓扑本身保证）；
        //   · 加锁顺序固定：进交通区（可能排队）→ 再用提升机，不会反过来。
        //
        // ★ 改版说明（V6，2026-11-04）：
        //   旧版是【全库一把】交通区锁。放开高层换列之后它的代价变得无法接受：
        //   6 层作业的车要用自己那层的换轨排，却必须等 1 层持锁的车放锁 →
        //   跨层环形等待，实测 180 秒一单都完不成（全靠 75 秒兜底传送）。
        //
        //   现在改成【一层一把】：换轨排本来就是每层独立的一条单车道，
        //   不同层的车物理上碰不到，没有理由互相等。
        //   之前曾把【目的地楼层独占】和【令牌】绑定发放，保证一层只有一台车作业；
        //   现已按用户要求取消楼层独占，允许多台车同层作业。同层防撞改由
        //   格子预约、换轨排单向/闭塞/跟车间距、交通区按槽位分锁和让行规则负责。
        //
        //   另一条必须同时满足的规则（见 CartAgent.LiftTo）：
        //   **先拿令牌、再进交通区**。旧顺序是先进区开到喉口再等令牌，
        //   等待期间一直占着整层的单车道，别人谁也过不去。
        readonly Dictionary<int, CartAgent> _zoneByLevel = new Dictionary<int, CartAgent>();
        readonly Dictionary<int, float> _zoneSinceByLevel = new Dictionary<int, float>();
        public const float ZoneLeaseTime = 150f;     // 兜底：占着交通区不动太久就强行收回

        // ★ V7：【一层三把锁】—— P1 排一把、P2 排一把、提升机列一把。
        //   以前是"一层一把锁"，三台车都在 1 层时，一台车进了换轨排，另外两台只能在支线里干等，
        //   肉眼看到的就是"只有一台车在动，另外两台动一下停半天"。
        //   两条换轨排本来就是各自独立的单车道（用户也确认过可以分别使用），没有理由共用一把锁。
        //   字典键 = 层 * 10 + 槽位。
        const int SlotRow1 = 1, SlotRow2 = 2, SlotLift = 9;

        static int SlotOf(RackNode n)
        {
            if (n == null) return SlotLift;
            if (n.Kind == RackNodeKind.Transverse) return n.P >= 2 ? SlotRow2 : SlotRow1;
            return SlotLift;      // 提升机列 / 提升机单元格
        }

        static int ZoneKey(int level, int slot) { return Mathf.Clamp(level, 0, 99) * 10 + slot; }
        static int ZoneLevelOf(int key) { return key / 10; }
        static int ZoneSlotOf(int key) { return key % 10; }
        static string ZoneSlotName(int slot)
        {
            if (slot == SlotRow1) return "P1 换轨排";
            if (slot == SlotRow2) return "P2 换轨排";
            return "提升机列";
        }

        /// <summary>这个格子属不属于交通区（换轨排 / 提升机列 / 提升机单元格）</summary>
        public bool InTrafficZone(RackNode n)
        {
            if (n == null) return false;
            if (n.Kind == RackNodeKind.Transverse) return true;    // 换轨排（单车道）
            if (InLiftColumn(n)) return true;                      // 提升机列（含提升机单元格）
            if (n == _dir.LiftNode) return true;
            return false;
        }

        /// <summary>某一层任意槽位的占用者（诊断用；真正判占用请用带 to 的重载）</summary>
        public CartAgent ZoneOwnerAt(int level)
        {
            for (int s = SlotRow1; s <= SlotLift; s++)
            {
                CartAgent o;
                if (_zoneByLevel.TryGetValue(ZoneKey(level, s), out o) && o != null) return o;
            }
            return null;
        }

        /// <summary>按字典键直接取占用者</summary>
        public CartAgent ZoneOwnerByKey(int key)
        {
            CartAgent o;
            return _zoneByLevel.TryGetValue(key, out o) ? o : null;
        }

        /// <summary>这一格所在槽位（P1/P2/提升机列）的占用者</summary>
        public CartAgent ZoneOwnerAt(int level, RackNode n)
        {
            CartAgent o;
            return _zoneByLevel.TryGetValue(ZoneKey(level, SlotOf(n)), out o) ? o : null;
        }

        /// <summary>我要进的这一格是否被别的车占着（按槽位判断，同层不同排互不影响）</summary>
        public bool ZoneHeldByOther(CartAgent a, RackNode to)
        {
            if (a == null || to == null) return false;
            CartAgent o = ZoneOwnerAt(a.Level, to);
            return o != null && o != a;
        }

        /// <summary>诊断用：随便找一台正在占交通区的车</summary>
        public CartAgent ZoneOwner
        {
            get
            {
                foreach (var kv in _zoneByLevel)
                    if (kv.Value != null) return kv.Value;
                return null;
            }
        }

        public bool ZoneHeldBy(CartAgent a)
        {
            if (a == null) return false;
            foreach (var kv in _zoneByLevel)
                if (kv.Value == a) return true;
            return false;
        }

        /// <summary>
        /// 这台车此刻**有没有资格开进提升机列**：持令牌，或者手上正好是【本层提升机列】那把锁。
        ///
        /// 旧代码这里用的是 ZoneHeldBy（手上任意一把区锁就算），于是"排在换轨排上、
        /// 手上拿着 P1 那把锁"的车也算有资格 —— 它一退就直接退进提升机列，
        /// 把列里那台持令牌的车要去的格子占掉（00:05 那次的 L(A2,B2) 就是这么来的）。
        /// </summary>
        public bool CanEnterLiftColumn(CartAgent a)
        {
            if (a == null) return false;
            if (_liftOwner == a || _lift2Owner == a) return true;
            // 已经在列里的车必须能沿列开出来（交出令牌的瞬间就是这种状态）
            if (InLiftColumn(a.Cart != null ? a.Cart.CurrentNode : null)) return true;
            return ZoneOwnerAt(ZoneKey(a.Level, SlotLift)) == a;
        }

        public bool ZoneHeldByOtherAt(CartAgent a, int level)
        {
            CartAgent o = ZoneOwnerAt(level);
            return o != null && o != a;
        }

        /// <summary>某一层某个槽位（P1 / P2 / 提升机列）是否被别的车占着</summary>
        public bool ZoneHeldByOtherAt(CartAgent a, int level, int slot)
        {
            CartAgent o = ZoneOwnerAt(ZoneKey(level, slot));
            return o != null && o != a;
        }

        public bool ZoneHeldByOther(CartAgent a)
        {
            return ZoneHeldByOtherAt(a, a != null ? a.Level : 1);
        }

        /// <summary>申请进交通区（重复申请无副作用）。按【申请者当前层 + 目标格槽位】登记。</summary>
        public bool TryEnterZone(CartAgent a, RackNode to)
        {
            if (a == null || to == null) return false;
            int lv = a.Level;
            int slot = SlotOf(to);
            int k = ZoneKey(lv, slot);
            CartAgent o;
            if (_zoneByLevel.TryGetValue(k, out o) && o != null)
            {
                if (o == a) { _zoneSinceByLevel[k] = Time.time; return true; }

                // ★ V9【持令牌者优先】拿令牌的车必须能落进提升机列：
                //   它要从别的层降下来、落到本层、再从列里开出去，出口全在这一列里。
                //   如果列被一台"等令牌的车"占着，就变成「拿令牌的车等区、占区的车等令牌」，
                //   教科书级的循环等待（实测卡死 30 秒以上，两台车互相等）。
                if (slot == SlotLift && _liftOwner == a && o != a)
                {
                    SimLog.Write("CartTraffic", string.Format(
                        "【抢占交通区】{0} 号车持令牌，接管第 {1} 层的提升机列（原属 {2} 号车）",
                        a.Index, lv, o.Index));
                    _zoneByLevel[k] = a;
                    _zoneSinceByLevel[k] = Time.time;
                    return true;
                }

                return false;
            }

            _zoneByLevel[k] = a;
            _zoneSinceByLevel[k] = Time.time;
            SimLog.Write("CartTraffic", string.Format(
                "【交通区放行】{0} 号车进入第 {1} 层的{2}", a.Index, lv, ZoneSlotName(slot)));
            return true;
        }

        /// <summary>
        /// 拿提升机令牌时顺手把【本层】交通区预留下来。
        /// 目的：令牌和单车道一起到手，车不会再出现"拿着令牌却挤不进换轨排"的僵局。
        /// </summary>
        public bool ReserveZone(CartAgent a, int level)
        {
            if (a == null) return false;
            int k = ZoneKey(level, SlotLift);
            CartAgent o;
            if (_zoneByLevel.TryGetValue(k, out o) && o != null)
            {
                if (o == a) { _zoneSinceByLevel[k] = Time.time; return true; }
                return false;
            }
            _zoneByLevel[k] = a;
            _zoneSinceByLevel[k] = Time.time;
            return true;
        }

        public void ReleaseZone(CartAgent a)
        {
            if (a == null || _zoneByLevel.Count == 0) return;
            var keys = new List<int>(_zoneByLevel.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                if (_zoneByLevel[keys[i]] != a) continue;
                _zoneByLevel.Remove(keys[i]);
                _zoneSinceByLevel.Remove(keys[i]);
            }
        }

        // ==================================================================
        // 提升机 / 提升机列的车票队列
        // ==================================================================
        /// <summary>排队（同一台车只排一次，不会重复占位）</summary>
        void EnqueueLift(CartAgent a)
        {
            if (a == null) return;
            if (!_liftQueue.Contains(a)) _liftQueue.Add(a);
        }

        void DequeueLift(CartAgent a)
        {
            _liftQueue.Remove(a);
        }

        bool IsLiftQueueHead(CartAgent a)
        {
            return a != null && _liftQueue.Count > 0 && _liftQueue[0] == a;
        }
        int LiftQueuePosition(CartAgent a)
        {
            int i = _liftQueue.IndexOf(a);
            return i < 0 ? _liftQueue.Count : i;
        }

        /// <summary>排在 a 前面的车（诊断用）</summary>
        string LiftQueueAhead(CartAgent a)
        {
            int pos = LiftQueuePosition(a);
            if (pos <= 0) return null;
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < pos; i++)
            {
                if (i > 0) sb.Append('、');
                sb.Append(_liftQueue[i].Index).Append(" 号车");
            }
            return sb.ToString();
        }

        // ==================================================================
        // 格子键 / 占用查询
        // ==================================================================
        long Key(RackNode n, int level)
        {
            if (n == null) return long.MinValue;
            int id;
            if (!_nodeId.TryGetValue(n, out id)) return long.MinValue;
            return (long)id * 100L + Mathf.Clamp(level, 0, 99);
        }

        /// <summary>
        /// 把某一个格子预约给自己。**必须在开始移动之前调用**：
        /// 之前的做法是把普通格子的预约关掉、只在“到位后”才登记占用，
        /// 于是两台车可以同时判定目标格是空的、一起开进去 —— 实测会整个车身叠在一起。
        /// </summary>
        public void ClaimCell(CartAgent a, RackNode to)
        {
            if (a == null || to == null) return;
            long k = Key(to, a.Level);
            if (k == long.MinValue) return;

            // 一台车同一时刻只保留一个预约（换目标时把旧的那个退掉，免得挡住别的车）
            long old = a.StepReserveKey;
            if (old != 0L && old != k)
            {
                CartAgent o;
                if (_reserved.TryGetValue(old, out o) && o == a)
                {
                    _reserved.Remove(old);
                    _claimTime.Remove(old);
                }
            }

            _reserved[k] = a;
            _claimTime[k] = Time.time;
            a.StepReserveKey = k;
        }

        /// <summary>预约的持有者（过期的预约自动作废）</summary>
        CartAgent ClaimOwner(long k)
        {
            CartAgent o;
            if (!_reserved.TryGetValue(k, out o) || o == null) return null;

            float when;
            if (_claimTime.TryGetValue(k, out when) && Time.time - when > ClaimTimeout)
            {
                _reserved.Remove(k);
                _claimTime.Remove(k);
                return null;
            }
            return o;
        }

        void PurgeStaleClaims()
        {
            if (_reserved.Count == 0) return;

            var keys = new List<long>(_reserved.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                long k = keys[i];
                CartAgent o;
                if (!_reserved.TryGetValue(k, out o) || o == null) { _reserved.Remove(k); _claimTime.Remove(k); continue; }

                float when;
                if (!_claimTime.TryGetValue(k, out when)) { _claimTime[k] = Time.time; continue; }
                if (Time.time - when > ClaimTimeout) { _reserved.Remove(k); _claimTime.Remove(k); }
            }
        }

        /// <summary>为什么进不去（诊断用；比 CanEnter 多返回一句人话）</summary>
        public string WhyBlocked(CartAgent a, RackNode to)
        {
            if (to == null) return "目标为空";
            if (to == _dir.LiftNode && _liftOwner != a) return "提升机令牌在 " + Name(_liftOwner) + "手上";

            CartAgent o;
            long k = Key(to, a.Level);
            o = Occupant(to, a.Level);
            if (o != null && o != a) return "被 " + o.Index + " 号车占着";
            CartAgent cl = ClaimOwner(k);
            if (cl != null && cl != a) return cl.Index + " 号车正在开进这一格";
            if (to == _liftExitNode && _liftExitLevel == a.Level && _liftOwner != null && _liftOwner != a)
                return "是 " + _liftOwner.Index + " 号车的提升机出口";

            // 换行要跨过中间的换轨排节点：那一格被占，比什么锁都硬（以前这里漏判 → 日志里只剩“未知名目”）
            RackNode cr = CrossingOf(a.Cart != null ? a.Cart.CurrentNode : null, to);
            if (cr != null)
            {
                CartAgent oc = Occupant(cr, a.Level);
                if (oc != null && oc != a)
                    return "要跨过的交叉口 " + cr + " 被 " + oc.Index + " 号车占着";
            }


            if (InLiftColumn(to) && !CanEnterLiftColumn(a))
                return ZoneHeldByOther(a)
                    ? "提升机列在交通区里，正被 " + ZoneOwnerAt(a.Level).Index + " 号车使用"
                    : "还没轮到这台车进提升机列（排队中）";

            if (to.Kind == RackNodeKind.Transverse)
            {
                if (SchedOn)
                {
                    if (!Scheduler.RailAllowsEntry(a, to, _carts))
                        return "换轨排 P" + to.P + "（" + (Scheduler.oneWayRows ? "单向" : "单车道") + "）此刻不让进：对向有车 / 同向跟太近 / 交叉口被占";
                }
                else if (RowBusyFor(a, to.P))
                    return "换轨排 P" + to.P + "（单车道）正被 " + RowOccupant(to.P, a.Level).Index + " 号车占着";
            }

            if (InTrafficZone(to) && ZoneHeldByOther(a, to))
                return "交通区（" + ZoneSlotName(SlotOf(to)) + "）被 " + ZoneOwnerAt(a.Level, to).Index + " 号车占着";

            // 孪生格：换轨排节点和同列纵向节点其实是同一个物理位置，占一个等于占两个。
            // IsSpotFree 里有这一条、这里以前漏了 → 日志里只剩“原因未知”。
            RackNode tw = TwinOf(to);
            if (tw != null && tw != to)
            {
                CartAgent ot = Occupant(tw, a.Level);
                if (ot != null && ot != a)
                    return "同位置的道岔格 " + tw + " 上有 " + ot.Index + " 号车（孪生格互斥）";
                CartAgent ct = ClaimOwner(Key(tw, a.Level));
                if (ct != null && ct != a)
                    return ct.Index + " 号车正在开进同位置的道岔格 " + tw;
            }

            // 车身近距保护（道岔处放宽到 1.6 m，只在对方真的在动时）
            if (TooCloseToOtherCart(a, to))
                return "目标格离别的车太近（车身间距不足：道岔处要 1.6 m、普通格 1.45 m）";

            if (SealsOccupiedPort(a, to)) return "会堵住端口里那台车的唯一出口";
            if (!ColumnHeadOnOk(a, a.Cart.CurrentNode, to)) return "同列有车正往相反方向走";
            if (!RowDirectionOk(a, a.Cart.CurrentNode, to)) return "换轨排当前是单行道";

            // 兜底：把检查表摊开，别再出现“原因未知”
            string spot = "空";
            CartAgent oo;
            if (_occupied.TryGetValue(k, out oo) && oo != null) spot = oo.Index + " 号车占着";
            CartAgent cc2 = ClaimOwner(k);
            if (cc2 != null) spot += "，" + cc2.Index + " 号车预约着";
            return "未命中任何已知条件（目标 " + to + " 第 " + a.Level + " 层；占位表：" + spot
                 + "；孪生格：" + (tw != null ? tw.ToString() : "无") + "）车况：" + DescribeFleet();
        }

        static string Name(CartAgent a) { return a == null ? "（空闲）" : a.Index + " 号车"; }

        public bool IsSpotFree(RackNode n, int level, CartAgent self)
        {
            long k = Key(n, level);
            if (k == long.MinValue) return false;

            CartAgent o = Occupant(n, level);
            if (o != null && o != self) return false;
            CartAgent cl = ClaimOwner(k);
            if (cl != null && cl != self) return false;
            if (n == _liftExitNode && _liftExitLevel == level && _liftOwner != null && _liftOwner != self) return false;

            // 孪生格：换轨排节点和同列纵向节点其实是同一个位置，占一个等于占两个
            RackNode twin = TwinOf(n);
            if (twin != null)
            {
                long kt = Key(twin, level);
                CartAgent ot = Occupant(twin, level);
                if (ot != null && ot != self) return false;
                CartAgent ct = ClaimOwner(kt);
                if (ct != null && ct != self) return false;
            }
            return true;
        }

        /// <summary>
        /// 查这一格（这一层）现在登记在谁名下 —— 顺带自愈"幽灵占位"。
        ///
        /// 占位表是"车到了才登记、走了就删"的，但换层、75 秒兜底传送、抢格失败回滚
        /// 这些异常路径都改过 OccNode/OccLevel，只要有一处漏删，就会出现
        /// "这一格登记着某台车，而那台车其实早就走远了"的幽灵。
        /// 幽灵不会被任何流程清掉，于是别的车被一个根本不存在的障碍永久挡住 ——
        /// 2026-12-02 21:10 那次 4 号车在 L(A2,B2) 死活进不了 L(A2,B3)
        /// （日志："被 2 号车占着"，而 2 号车那会儿明明停在 T(P1,A2)）就是这种形状。
        /// 这里凡是查占用都走这个入口：登记和真实位置对不上就当场作废并记一笔日志。
        /// </summary>
        CartAgent Occupant(RackNode n, int level)
        {
            if (n == null) return null;
            long k = Key(n, level);
            CartAgent o;
            if (!_occupied.TryGetValue(k, out o) || o == null) return null;

            RackNode real = o.Cart != null && o.Cart.CurrentNode != null ? o.Cart.CurrentNode : o.OccNode;
            bool moved = real != null && real != n;
            bool otherLevel = o.OccLevel != level && o.Level != level;
            if (!moved && !otherLevel) return o;

            _occupied.Remove(k);
            if (StaleOccupancyPurged < 5)
            {
                StaleOccupancyPurged++;
                SimLog.Warn("CartTraffic", string.Format(
                    "【幽灵占位】{0} 号车的登记挂在 {1} 第 {2} 层，但它实际在 {3}（第 {4} 层）→ 已作废这条登记。",
                    o.Index, n, level,
                    real != null ? real.ToString() : "?",
                    o.OccLevel));
            }
            return null;
        }

        /// <summary>幽灵占位已清理几次（日志只打前几次，免得刷屏）</summary>
        public int StaleOccupancyPurged { get; private set; }

        /// <summary>75 秒兜底传送触发次数（诊断用：这个数应该一直是 0）</summary>
        public int RelocateCount { get; private set; }
        /// <summary>
        /// 我脚下这一格是不是别人“跨过换轨排”时必须经过的中间格。
        /// 纵向车要换到相邻行时得先跨过中间的换轨排节点（CrossingOf），
        /// 那个节点上停一台车，它整列都动不了 —— 2026-11-27 00:00 那次卡死就是这形状。
        /// </summary>
        bool BlocksSomeCrossing(CartAgent me)
        {
            if (me == null || me.Cart == null) return false;
            RackNode mine = me.Cart.CurrentNode;
            if (mine == null) return false;

            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent o = _carts[i];
                if (o == null || o == me || o.Cart == null || o.NextNode == null) continue;
                if (o.Level != me.Level) continue;
                if (CrossingOf(o.Cart.CurrentNode, o.NextNode) == mine) return true;
            }
            return false;
        }

        /// <summary>这台车现在站着的格子（用来避免孪生格把"我自己"判成占用）</summary>
        RackNode self_Node(RackNode n, CartAgent self)
        {
            return self != null && self.Cart != null ? self.Cart.CurrentNode : null;
        }

        /// <summary>
        /// 先登记预约、再移动 —— 这是两台车不撞在一起的关键一步（见 ClaimCell）。
        /// </summary>
        void ReserveStep(CartAgent a, RackNode n)
        {
            ClaimCell(a, n);
        }

        CartAgent BlockerOf(RackNode n, int level, CartAgent self)
        {
            long k = Key(n, level);
            CartAgent o = Occupant(n, level);
            if (o != null && o != self) return o;
            CartAgent cl = ClaimOwner(k);
            if (cl != null && cl != self) return cl;
            if (n == _liftExitNode && _liftExitLevel == level && _liftOwner != null && _liftOwner != self) return _liftOwner;
            return null;
        }

        /// <summary>
        /// 沿列行驶的车"穿过"换轨排交叉口时的判定（暂未启用）。
        /// 试过：直行不占换轨排区锁 → 让行 122、成环 28、完成 0；
        /// 不放开（照旧占区锁）→ 完成 1、让行 33。两种都不可用，故当前不使用。
        /// </summary>
        bool JunctionPassThru(RackNode from, RackNode to)
        {
            return from != null && to != null
                && to.Kind == RackNodeKind.Transverse
                && from.Kind == RackNodeKind.Longitudinal
                && from.A == to.A;
        }

        bool CanEnter(CartAgent a, RackNode to)
        {
            if (to == null) return false;
            if (!IsSpotFree(to, a.Level, a)) return false;
            // 车身物理间距：换轨点（道岔）是整张图里最窄的地方 ——
            // 相邻两个换轨节点只有 1.16 m，交叉口到相邻纵向车道只有 0.53 m，
            // 都小于车长 1.38。所以进道岔前一定要按“车身实际位置”再判一次，
            // 不能只看格子有没有被登记（2026-11-27 13:00 那次两车在 P2 上相交 0.107 m 就是这个）。
            if (TooCloseToOtherCart(a, to)) return false;
            // 沿列跨过换轨排：中间那一格也必须空着，否则两台车会压在一起
            RackNode cross = CrossingOf(a.Cart.CurrentNode, to);
            if (cross != null && !IsSpotFree(cross, a.Level, a)) return false;
            if (to == _dir.LiftNode && _liftOwner != a) return false;   // 提升机单元格必须持令牌
            // 提升机列同层独占：必须是【本层提升机列】那把锁（或持令牌）。
            // 只看"手上有没有任意一把区锁"会把换轨排上的车放进来，
            // 它一退就正好堵住列里持令牌那台车要去的格子（00:05 的 L(A2,B2) 死锁）。
            if (InLiftColumn(to) && !CanEnterLiftColumn(a)) return false;
            // ★ 换轨排（干道）：
            //   旧规则（Scheduler 关闭）＝ 整条排一把大锁，排上有车就不许进；
            //   新规则（SchedOn）＝ 闭塞区间 + 单向 + 跟车间距：同向可以跟车，只有对向/跟太近/交叉口冲突才拦。
            //   以前整条排一把锁，一台车在排上等令牌，整层所有换列全停（日志里“等 T(P1,A4) 20 秒”就是这么来的）。
            if (to.Kind == RackNodeKind.Transverse)
            {
                if (SchedOn)
                {
                    if (!Scheduler.RailAllowsEntry(a, to, _carts))
                    {
                        // ★ 逃生阀：车已经被困在换轨排上超过 6 秒（上次真移动是很久以前），
                        //   就允许它逆着单向挪出去 —— 宁可绕远，也不能永久钉死在排上。
                        //   （实测 3 号车在 T(P2,A4) 上整整 20 秒一格都换不了）
                        bool stuckOnRow = a.Cart.CurrentNode != null
                            && a.Cart.CurrentNode.Kind == RackNodeKind.Transverse
                            && Time.time - a.LastMoveTime > 6f;
                        if (!stuckOnRow) return false;
                    }
                }
                else
                {
                    if (InTrafficZone(to) && ZoneHeldByOther(a, to)) return false;
                    if (RowBusyFor(a, to.P)) return false;
                }
            }
            else if (InTrafficZone(to) && ZoneHeldByOther(a, to)) return false; // 提升机列：仍按整列独占
            if (SealsOccupiedPort(a, to)) return false;                // 别把端口里的车关在里面
            if (!ColumnHeadOnOk(a, a.Cart.CurrentNode, to)) return false;
            if (!RowDirectionOk(a, a.Cart.CurrentNode, to)) return false;
            return true;
        }

        // ------------------------------------------------------------------
        // 物理近距保护（已停用，保留说明）
        //
        // 试过"目标格离别的车小于 1.45 米就不许进"，实测把提升机列那一片全锁死：
        // 完成 0、等待成环 13、兜底 4。因为井道口附近 T(P*,A2) 与 L(A2,B1) 本来就挨得近，
        // 一条规则把必经之路也堵了。真要防撞，得按"谁在动"来判，而不是按静态距离。
        // ------------------------------------------------------------------

        const float MinCartGap = 1.45f;
        /// <summary>
        /// 近距保护开关（默认开）。
        /// 只拦"那台车正卡在两格之间"的情况：静止的车一定停在自己的格心，相邻格间距 1.72/1.88 m，
        /// 车身（1.29×1.06）根本压不上来；只有正在换格、正在切换轨道的车，身体会伸进相邻格，
        /// 这时再往里挤就必然体积重合。等它 0.3~0.6 秒落位即可，不会把通道锁死。
        /// </summary>
        public bool useProximityGuard = true;

        /// <summary>
        /// 道岔（换轨排节点）周围要求的车身净距。
        /// 实测：相邻两个换轨节点 1.16 m、换轨节点到相邻纵向车道 0.53 m，
        /// 车长 1.38 → 必须留到 1.6 m 才不会压上。
        /// </summary>
        public float switchGap = 1.6f;

        bool TooCloseToOtherCart(CartAgent a, RackNode to)
        {
            if (to == null || a == null || a.Cart == null) return false;
            if (!useProximityGuard) return false;

            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent o = _carts[i];
                if (o == null || o == a || o.Cart == null || o.Cart.transform == null) continue;
                if (o.Level != a.Level) continue;

                // 目标格是道岔、或对方正停在道岔上 → 按更宽的道岔净距判；
                // 只有「普通格 + 对方静止」才可以按格距（1.72/1.88 > 车长 1.29）放行。
                //
                // ★ 2026-11-27 15:42：道岔净距只在【对方真的在动】时才放宽到 1.6 m。
                //   之前只要对方“停在换轨排上”就按 1.6 m 判，而换轨排节点离相邻纵向车道只有
                //   0.53 m、相邻节点 1.16 m —— 一台车停在排上，整条排两端的格子全进不去，
                //   三台车同时被闸门挡下 100+ 次（那次日志就是这样冻住的）。
                //   它停着的时候车身不会伸进邻格，按普通格距 1.45 m 判就够了。
                bool onSwitch = to.Kind == RackNodeKind.Transverse
                    || (o.Cart.CurrentNode != null && o.Cart.CurrentNode.Kind == RackNodeKind.Transverse);
                // ★ 2026-11-27 23:55：两台车都在同一条换轨排上时，别再按 1.6 m 判 ——
                //   换轨排上相邻节点只有 1.16 m，按 1.6 m 判会互相锁死（那次 180 秒 0 单、
                //   两台车在 P2 上互顶 200+ 次）。排上的跟车间隔交给 RailAllowsEntry 的格数判断。
                if (to.Kind == RackNodeKind.Transverse && o.Cart.CurrentNode != null
                    && o.Cart.CurrentNode.Kind == RackNodeKind.Transverse && o.Cart.CurrentNode.P == to.P)
                {
                    continue;
                }
                bool otherMoving = o.Cart.IsBusy || (Time.time - o.LastMoveTime) < 0.6f;
                float need = (onSwitch && otherMoving) ? Mathf.Max(MinCartGap, switchGap) : MinCartGap;

                // ★ 2026-11-27 16:28：库前区（B=0）的格子间距只有 1.0 m（车长 1.38），
                //   两台车同时停在 B=0 那一排一定擦车（那次日志：A4,B0 与 A6,B0 相交 0.245 m）。
                //   所以只要「我这一格」或「对方脚下」是 B=0，就不许走下面那条“对方静止就不查”的快速通道。
                bool onPortRow = to.B == 0
                    || (o.Cart.CurrentNode != null && o.Cart.CurrentNode.B == 0);

                // ★ 2026-11-27 16:30 曾经把库前区改成「整排只许进一台车」来防擦车，
                //   结果前车在站台等提升机时把整排锁死，后车永远进不来（23:56 那次
                //   1 号车在 L(A2,B3) 排了 70 多秒就是因为前车卡在 B0 进不去）。
                //   现在改回按实际车身间距判（下面的 newD < need），B0 只是不再走
                //   “对方静止就跳过”的快速通道（由 onPortRow 保证）。
                if (!o.Cart.IsBusy && !onSwitch && !onPortRow) continue;

                Vector3 q = o.Cart.transform.position;
                float newD = Vector2.Distance(new Vector2(to.Pos.x - q.x, to.Pos.z - q.z), Vector2.zero);
                if (newD < need)
                {
                    // 已经叠在一起的两台车总得能散开：只要这一步是「离它更远」，就放行。
                    // 否则道岔上互相贴着的两台车会发现所有方向都被挡，永远解不开。
                    Vector3 p = a.Cart.transform.position;
                    float curD = Vector2.Distance(new Vector2(p.x - q.x, p.z - q.z), Vector2.zero);
                    if (newD > curD + 0.02f) continue;
                    return true;
                }

                // 对方也在往我这一格开：两车目标点重合，谁先都行，但不能都进
                if (o.NextNode != null && o.NextNode == to) return true;
            }
            return false;
        }

        /// <summary>
        /// 执行层迈步前的原子操作：判能不能进 + 立刻把这格占下来。
        /// CanEnter 只回答“此刻能不能进”，两台车可以在同一帧里都通过；
        /// 只有 ClaimCell 能把这一格锁给一台车（旧的 WaitForStep 就是这么做的，
        /// 协同规划的执行层直接 StepTo 少了这一步 —— 13:00 那次 P2 上的车身相交就是这么来的）。
        /// </summary>
        public bool TryClaimStep(CartAgent a, RackNode to)
        {
            if (a == null || a.Cart == null || to == null) return false;
            if (!CanEnter(a, to)) return false;
            RackNode from = a.Cart.CurrentNode;
            ClaimCell(a, to);                              // 开始移动前就把这一格锁下来
            ClaimCrossing(a, CrossingOf(from, to));        // 跨交叉口时把中间那格也占住
            return true;
        }

        /// <summary>
        /// 行驶途中的车距检查：我正沿 dest 方向走，前方 MinCartGap 内有另一台"也在走"的车，
        /// 就让编号小的那台先过（两台车同时刹车、同时放行、再同时踩到同一块地方，就是实测那两次重合）。
        /// 只对"在我前进方向前方"的车让 —— 跟车、侧后方的车都不管，否则会互相让个没完。
        /// </summary>
        public bool CanAdvanceMidStep(CartAgent a, Vector3 dest)
        {
            if (a == null || a.Cart == null || a.Cart.transform == null) return true;

            Vector3 p = a.Cart.transform.position;
            Vector3 dir = dest - p; dir.y = 0f;
            if (dir.sqrMagnitude < 1e-6f) return true;
            dir.Normalize();

            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent o = _carts[i];
                if (o == null || o == a || o.Cart == null || o.Cart.transform == null) continue;
                if (o.Level != a.Level) continue;
                if (!o.Cart.IsBusy) continue;       // 停着的车一定在自己的格心，挤不过来
                if (o.Index >= a.Index) continue;   // 编号大的让编号小的先走，保证不会互等

                Vector3 to = o.Cart.transform.position - p; to.y = 0f;
                float d = to.magnitude;
                if (d < 1e-4f || d >= MinCartGap) continue;
                if (Vector3.Dot(to / d, dir) < 0.15f) continue;   // 在我后面或侧后，不用理

                return false;
            }
            return true;
        }

        // ------------------------------------------------------------------
        // 换轨排（横向轨道）= 单车道，没有会车空间。
        //
        // 关键：这里的"占用"直接看【谁真的站在排上】，不做租约/预约。
        //   · 空着 → 可以进
        //   · 有一台车 → 只有它自己可以继续走，别人在纵向支线里等
        //   · 万一同一条排上出现两台（历史遗留 / 兜底传送造成）→ 路权低的那台被赶下去
        // 用真实占位判断，就不存在"租约过期导致两车同时在排上"这种泄漏。
        // ------------------------------------------------------------------
        /// <summary>这条换轨排【某一层】上现在站着谁（null = 空）</summary>
        public CartAgent RowOccupant(int p, int level)
        {
            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent c = _carts[i];
                if (c == null || c.Cart == null) continue;
                if (c.Level != level) continue;          // ★ 换轨排每层一条，别的层的车不算同一条排
                RackNode n = c.Cart.CurrentNode;
                if (n == null || n.Kind != RackNodeKind.Transverse) continue;
                if (n.P == p) return c;
            }
            return null;
        }

        public bool RowBusyFor(CartAgent a, int p)
        {
            CartAgent o = RowOccupant(p, a.Level);
            return o != null && o != a;
        }

        /// <summary>
        /// 换轨排上正对着提升机列的那一格（交叉口）。
        /// 它只有两条出路：沿换轨排（单车道）或进提升机列 —— 两条都要抢别人的锁。
        /// 所以**站上去之前必须已经拿到提升机列独占权**（Banker 式安全条件：
        /// 先保证出来有地方去），否则它就是插在单车道中间的死结，
        /// 谁路过都被它堵住，只能靠兜底挪车（就是我修之前那版"围着提升机打转"）。
        /// </summary>
        bool IsJunctionCell(RackNode n)
        {
            return n != null && n.Kind == RackNodeKind.Transverse && n.A == _dir.liftCell.x;
        }

        /// <summary>
        /// 只有【真的要走提升机那一列】才需要整列独占。
        /// 换轨排上跨过 A=提升机列 的那一格（门）只是横向轨道，不需要 ——
        /// 以前把门也算作"要用列"，于是所有横穿换轨排的车都来抢同一把锁，
        /// 三台车每 2 秒一轮"获批 → 被收回 → 再获批"，谁都进不去（实测）。
        /// </summary>
        public bool WantsColumn(RackNode n)
        {
            return InLiftColumn(n);
        }

        /// <summary>
        /// 同列对向互斥：如果这一列里已经有一台车正往【相反方向】走，就不许再从换轨排拐进来，
        /// 免得两台车在窄巷里迎头顶住（谁也没法超车）。
        /// </summary>
        bool ColumnHeadOnOk(CartAgent a, RackNode from, RackNode to)
        {
            if (from == null || to == null) return true;
            if (from.Kind != RackNodeKind.Longitudinal || to.Kind != RackNodeKind.Longitudinal) return true;
            if (from.A != to.A) return true;

            // ★ 从端口（B=0 死胡同）往外爬的车永远优先：它没有第二条路，
            //   而对面那台车让一格就能解决。以前这里一视同仁，端口车会被
            //   "同列有车正往相反方向走"一直挡着，直到 75 秒兜底把它传送出去。
            if (from.B == 0) return true;

            int want = to.B > from.B ? 1 : -1;

            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent c = _carts[i];
                if (c == null || c == a || c.Level != a.Level) continue;
                if (c.Cart == null || c.Cart.CurrentNode == null) continue;
                if (c.Cart.CurrentNode.A != to.A) continue;
                if (c.NextNode == null || c.NextNode.Kind != RackNodeKind.Longitudinal) continue;
                if (c.NextNode.A != to.A) continue;

                int dir = c.NextNode.B > c.Cart.CurrentNode.B ? 1 : -1;
                if (dir == -want)
                {
                    // 两台车抢的是【同一格】时不算迎面对穿，只是先后问题：
                    // 按车号定先后（小号先走），另一台原地等它通过。
                    // 不这样定，两个都会判"对面有车"而互相干等 60 秒以上。
                    if (c.NextNode == to) return a.Index < c.Index;
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// 同一列里、端口（B=0）那台车正要往外爬 → 我该退开让它先走。
        /// 端口是死胡同，它只有一条出路；我在列中间还能沿列往上退一格。
        /// 只在自己离端口很近（B≤3）时才退，免得一直往上退到列尽头。
        /// </summary>
        bool YieldingToPortCart(CartAgent a, RackNode from, RackNode to)
        {
            if (from == null || to == null) return false;
            if (from.Kind != RackNodeKind.Longitudinal || to.Kind != RackNodeKind.Longitudinal) return false;
            if (from.A != to.A) return false;
            if (Time.time < a.PortYieldUntil) return false;  // 刚让过，别来回蹬
            if (from.B == 0 || from.B > 3) return false;     // 我自己在端口里 / 离得太远，都不必退

            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent c = _carts[i];
                if (c == null || c == a || c.Level != a.Level) continue;
                if (c.Cart == null || c.Cart.CurrentNode == null) continue;
                if (c.Cart.CurrentNode.A != from.A) continue;
                if (c.Cart.CurrentNode.B != 0) continue;     // 只认端口里的那台车
                return true;
            }
            return false;
        }

        // ------------------------------------------------------------------
        // 换轨排单行（默认关闭）：整条换轨排同一时刻只允许一个通行方向。
        // 实测这条规则在“两台车正好在排两端”时会自己把路锁死，
        // 所以默认不用，改用下面的“卡死兜底”（TickLiveness）。
        // ------------------------------------------------------------------
        public bool oneWayTransverseRow = false;

        readonly Dictionary<int, CartAgent> _rowOwner = new Dictionary<int, CartAgent>();  // P -> 方向拥有者
        readonly Dictionary<int, int> _rowDir = new Dictionary<int, int>();                // P -> +1(向 A 增大) / -1

        bool RowDirectionOk(CartAgent a, RackNode from, RackNode to)
        {
            if (!oneWayTransverseRow) return true;
            if (from == null || to == null) return true;
            if (from.Kind != RackNodeKind.Transverse || to.Kind != RackNodeKind.Transverse) return true;
            if (from.P != to.P) return true;

            CartAgent owner;
            if (!_rowOwner.TryGetValue(from.P, out owner) || owner == null || owner == a) return true;

            int cur;
            if (!_rowDir.TryGetValue(from.P, out cur) || cur == 0) return true;

            int want = to.A > from.A ? 1 : -1;
            return want == cur;
        }

        void NoteRowMove(CartAgent a, RackNode from, RackNode to)
        {
            if (to == null) return;

            bool fromT = from != null && from.Kind == RackNodeKind.Transverse;
            bool toT = to.Kind == RackNodeKind.Transverse;

            if (fromT && toT && from.P == to.P)
            {
                CartAgent owner;
                bool hasOwner = _rowOwner.TryGetValue(from.P, out owner) && owner != null;
                if (!hasOwner)
                {
                    _rowOwner[from.P] = a;
                    _rowDir[from.P] = to.A > from.A ? 1 : -1;
                }
            }
            else if (fromT)
            {
                CartAgent owner;
                if (_rowOwner.TryGetValue(from.P, out owner) && owner == a)
                {
                    _rowOwner.Remove(from.P);
                    _rowDir[from.P] = 0;
                }
            }
        }

        /// <summary>
        /// 端口格是死胡同（只有一个邻格）。如果某个端口里正停着一台车，
        /// 那台车唯一的出口就是它旁边的格子 —— 谁也不许占住那个格子，否则两台车互锁。
        /// </summary>
        bool SealsOccupiedPort(CartAgent self, RackNode node)
        {
            if (node == null) return false;

            for (int i = 0; i < node.Neighbors.Count; i++)
            {
                RackNode nb = node.Neighbors[i];
                if (!_dir.IsPortNode(nb)) continue;
                if (nb.Neighbors.Count != 1) continue;
                if (BlockerOf(nb, self.Level, self) != null) return true;
            }
            return false;
        }

        public bool IsLiftNeighbor(RackNode n)
        {
            return n != null && _dir.LiftNode != null && n != _dir.LiftNode
                   && _dir.LiftNode.Neighbors.Contains(n);
        }

        // ==================================================================
        // 登记 / 位置
        // ==================================================================
        public void Register(CartAgent a)
        {
            if (a == null) return;
            if (!_carts.Contains(a)) _carts.Add(a);

            a.Level = Mathf.Clamp(a.Level, 1, _dir.MaxLevel);
            a.OccLevel = a.Level;
            a.OccNode = a.Cart != null ? a.Cart.CurrentNode : null;
            a.LastMoveTime = Time.time;
            if (a.OccNode != null) _occupied[Key(a.OccNode, a.OccLevel)] = a;

            // 行驶途中也保持车距：给车体装上"中途让行"检查（见 CanAdvanceMidStep）。
            // 起步前的 TooCloseToOtherCart 只能挡住"一台车已经在路上"的情况；
            // 两台车同一帧起步时双方都会放行，最后在中间撞上（实测 0.42~0.43 m 重合）。
            if (a.Cart != null)
            {
                CartAgent owner = a;
                a.Cart.advanceGuard = dest => CanAdvanceMidStep(owner, dest);
            }

            // 开局就有车停在提升机列里 → 让它先当持有者，否则谁都进不去
            if (InLiftColumn(a.OccNode) && _liftOwner == null) _liftOwner = a;
        }

        public void Unregister(CartAgent a)
        {
            if (a == null) return;
            if (a.OccNode != null)
            {
                long k = Key(a.OccNode, a.OccLevel);
                CartAgent o;
                if (_occupied.TryGetValue(k, out o) && o == a) _occupied.Remove(k);
            }
            _carts.Remove(a);
            if (_liftOwner == a) ForceReleaseLift(a);
            ReleaseZone(a);
        }

        /// <summary>走完一格：释放旧格、占用新格、清掉该格的预约</summary>
        public void OnArrived(CartAgent a, RackNode from, RackNode to)
        {
            if (a == null || to == null) return;

            ReleaseCrossing(a);      // 跨过交叉口了，中间那格立刻还给别人

            if (from != null)
            {
                long fk = Key(from, a.OccLevel);
                CartAgent o;
                if (_occupied.TryGetValue(fk, out o) && o == a) _occupied.Remove(fk);
            }

            long tk = Key(to, a.Level);
            CartAgent r;
            if (_reserved.TryGetValue(tk, out r) && r == a) { _reserved.Remove(tk); _claimTime.Remove(tk); }
            if (a.StepReserveKey == tk) a.StepReserveKey = 0L;

            // 到位后才登记占用；万一这里已经有别的车（说明预约机制被绕过了），报警方便定位
            CartAgent prev;
            if (_occupied.TryGetValue(tk, out prev) && prev != a)
                SimLog.Warn("CartTraffic", string.Format(
                    "【重叠】{0} 号车到位 {1} 时，这一格原本登记在 {2} 号车名下（两只车可能已经叠在一起）。",
                    a.Index, to, prev.Index));

            a.OccNode = to;
            a.OccLevel = a.Level;
            _occupied[tk] = a;

            a.LastMoveTime = Time.time;
            a.BoostUntil = 0f;
            a.NextNode = null;      // 位置变了 → 旧的“下一步”作废

            // 进入提升机列时标记"已进过井道"；彻底离开井道时自动交回锁。
            // ShaftVisited 是必须的：车刚拿到锁时还在井道外面（正在开过去），
            // 这时候不能因为"它不在井道里"就把锁收回去（那正是之前来回抢锁的根源）。
            if (NeedsShaft(to) || to == _dir.LiftNode) a.ShaftVisited = true;
            else if (_liftOwner == a && a.ShaftVisited) ForceReleaseLift(a);

            // 交通区：只保留"当前这一格所在槽位"，其它槽位（另一条换轨排、提升机列、旧层）全部交回，
            // 这样另一台车立刻就能用 P1/P2 里的另一条排。
            if (InTrafficZone(to))
            {
                int need = ZoneKey(a.Level, SlotOf(to));
                var ks = new List<int>(_zoneByLevel.Keys);
                for (int i = 0; i < ks.Count; i++)
                {
                    if (_zoneByLevel[ks[i]] != a || ks[i] == need) continue;
                    _zoneByLevel.Remove(ks[i]);
                    _zoneSinceByLevel.Remove(ks[i]);
                }
                _zoneByLevel[need] = a;
                _zoneSinceByLevel[need] = Time.time;
            }
            else
            {
                ReleaseZone(a);
            }

            NoteRowMove(a, from, to);
        }

        /// <summary>换层后重新登记占用（同一格、不同层）</summary>
        public void NotifyLevel(CartAgent a, int level)
        {
            if (a == null) return;

            // ★ 换层**不要**交回交通区锁：
            //   全局单锁的语义是"这台车正在占用换轨排/提升机列这一整套设施"，
            //   它乘提升机上去作业期间仍然要独占（否则别的车会跟着上同一层）。
            int oldLv = a.OccLevel;

            if (a.OccNode != null)
            {
                long ok = Key(a.OccNode, a.OccLevel);
                CartAgent o;
                if (_occupied.TryGetValue(ok, out o) && o == a) _occupied.Remove(ok);
            }

            a.Level = Mathf.Clamp(level, 1, _dir.MaxLevel);
            a.OccLevel = a.Level;

            if (a.OccNode != null) _occupied[Key(a.OccNode, a.OccLevel)] = a;

            // 楼层不再独占：允许同一层有多台车；同层防撞由格子预约、交通区锁和让行规则负责。

            // 交通区锁跟着车走：乘提升机换层时，它仍然占着"自己刚落地那一层"的换轨排/提升机列。
            // 旧层的那把一定要交出去，否则上一层的人永远等不到。
            if (ZoneHeldBy(a))
            {
                ReleaseZone(a);
                RackNode cur = a.Cart != null ? a.Cart.CurrentNode : a.OccNode;
                if (InTrafficZone(cur))
                {
                    int k2 = ZoneKey(a.Level, SlotOf(cur));
                    CartAgent other;
                    if (_zoneByLevel.TryGetValue(k2, out other) && other != null && other != a)
                        SimLog.Warn("CartTraffic", string.Format(
                            "【交通区冲突】{0} 号车换到第 {1} 层时，这层{2}登记在 {3} 号车名下（已按本车覆盖）。",
                            a.Index, a.Level, ZoneSlotName(SlotOf(cur)), other.Index));
                    _zoneByLevel[k2] = a;
                    _zoneSinceByLevel[k2] = Time.time;
                }
            }
        }

        // ==================================================================
        // 优先级与让行
        // ==================================================================
        public int Priority(CartAgent a)
        {
            if (a == null) return 0;

            float p = 20f - (a.Index - 1) * 10f;                 // 1 号车基准最高
            if (a.HasCargo) p += 25f;                            // 载货车优先
            if (a.Job != null) p += a.Job.kind == JobKind.RetrieveOut ? 15f : 5f;
            p += Mathf.Min(a.Waiting * 2f, 40f);                 // 等得越久越优先
            if (a.WaitingForLift) p += 60f;                      // 正排队等提升机的车优先通过喉口
            if (a.BoostUntil > Time.time) p += 500f;             // 卡死兜底：临时绝对优先
            if (_liftOwner == a) p += 200f;                      // 正在用提升机的车不让
            return Mathf.RoundToInt(p);
        }

        bool ShouldGiveWay(CartAgent self, CartAgent blocker)
        {
            if (_liftOwner == self) return false;                                    // 持令牌的车不让
            if (self.Cart == null || self.Cart.CurrentNode == _dir.LiftNode) return false;

            // 等待图判出来的"环上最该让路的那台"：强制让行一段时间，别人不给它让路。
            // 这样一次全局判决就能拆掉环，不用两台车互相试探着退来退去。
            bool selfMust = self.MustYieldUntil > Time.time;
            bool blockMust = blocker != null && blocker.MustYieldUntil > Time.time;
            if (selfMust && !blockMust) return true;
            if (blockMust && !selfMust) return false;

            return RightOfWay(self) < RightOfWay(blocker);
        }

        /// <summary>
        /// 路权：先看“载不载货”，同档再按车号 —— 这是一个【严格全序】，
        /// 所以永远不会出现 A&gt;B、B&gt;C、C&gt;A 的环形互让（实测那样三台车会一直原地拉锯）。
        /// 持提升机令牌的车直接排最前（令牌唯一，同样不会成环）。
        /// </summary>
        public int RightOfWay(CartAgent a)
        {
            if (a == null) return 0;
            if (ZoneHeldBy(a)) return 100000;        // 已经在交通区里的车绝对优先（它出来别人才进得去）
            if (_liftOwner == a) return 100000;
            return (a.HasCargo ? 1000 : 0) + (100 - (a.Index - 1) * 10);
        }

        /// <summary>
        /// 对方是否正想进【我脚下这一格】。
        /// 只看“对方下一步就是这里”，不看预约表 —— 预约可能是它退开前留下的旧账，
        /// 用旧账判断会让人白退一步又回来，形成拉锯。
        /// </summary>
        public bool WantsMySpot(CartAgent me, CartAgent other)
        {
            if (me == null || me.Cart == null || me.Cart.CurrentNode == null || other == null) return false;
            return other.NextNode != null && other.NextNode == me.Cart.CurrentNode;
        }

        // ==================================================================
        // 走一格：等待 / 让行 / 后退
        // ==================================================================
        public IEnumerator WaitForStep(CartAgent a, RackNode to)
        {
            float waited = 0f;
            float warnAt = 20f;

            try
            {
                while (true)
                {
                    RackNode from = a.Cart.CurrentNode;
                    if (from == null || to == null) yield break;
                    if (from == to) { a.PathDirty = true; yield break; }
                    if (!from.Neighbors.Contains(to)) { a.PathDirty = true; yield break; }

                    // NextNode 只在“正在等这一格”期间有效，退出时（finally）清掉。
                    // 留着过期值会被别的车当成“它要抢我脚下这格”，引发幽灵互锁。
                    a.NextNode = to;

                    // 说明（试过、已回退）：想禁止"等令牌的车把车头伸进提升机列"，
                    // 让它在纵向支线里待命。实测反而把三台车锁死 —— 排队车必须能开进
                    // 交叉口才能排队，堵在支线上会挡住纵向单车道，180 秒 0 单。

                    if (CanEnter(a, to))
                    {
                        // 交通区（换轨排/提升机列）整套独占：进之前先把整区锁下来
                        // ★ SchedOn 时换轨排不再“整排独占”（改成闭塞区间 + 单向 + 跟车间距），
                        //   否则新规则会被这把旧大锁完全架空；提升机列仍按整列上锁。
                        bool needZone = InTrafficZone(to) && !(SchedOn && to.Kind == RackNodeKind.Transverse);
                        if (needZone && !TryEnterZone(a, to))
                        {
                            // 该槽位被别人占着 → 在纵向支线里原地等
                            CartAgent zo = ZoneOwnerAt(a.Level, to);
                            a.Status = "等交通区（" + ZoneSlotName(SlotOf(to)) + "：" + (zo != null ? zo.Index + " 号车在用" : "空闲") + "）";
                        }
                        else
                        {
                            if (a.YieldNode == to) { a.YieldNode = null; a.YieldBlocker = null; }
                            ClaimCell(a, to);          // 开始移动前就把这一格锁下来
                            ClaimCrossing(a, CrossingOf(from, to));   // 跨交叉口时把中间那格也占住
                            a.NextNode = null;
                            yield break;
                        }
                    }

                    CartAgent blocker = BlockerOf(to, a.Level, a);

                    // 我要跨过换轨排节点，但那一格停着别的车 → 把它当成"挡住我的车"，
                    // 这样下面的让行/互顶逻辑会去请它挪开，而不是我原地干等（实测干等会拉长到 20 秒超时）
                    if (blocker == null)
                    {
                        RackNode cr = CrossingOf(from, to);
                        if (cr != null) blocker = BlockerOf(cr, a.Level, a);
                    }

                    // 刚让出来的格子（冷却中）→ 先停一下，别立刻又开回去（那就是来回踱步）
                    if (to == a.NoRevisitNode && Time.time < a.NoRevisitUntil && blocker == null)
                    {
                        a.Status = "稍等，让对面的车先过去";
                        a.Waiting += PollInterval;
                        waited += PollInterval;
                        yield return PollWait;
                        continue;
                    }

                    // ★ 我停在交叉口上，正好压着别人要“跨过去”的中间格 → 退到同排另一格。
                    //   纵向车要换到相邻行时必须跨过中间的换轨排节点（CrossingOf），
                    //   只要那个节点上停着一台车，它整列都动不了；而停在上面的车又因为
                    //   “提升机列锁在别人手上”进不去 —— 两边互等到超时（2026-11-27 00:00 那次：
                    //   1 号车在 L(A2,B3) 等 L(A2,B2)，2 号车在 T(P1,A2) 等 L(A2,B2)，卡 32 秒）。
                    if (from.Kind == RackNodeKind.Transverse && waited > 1.0f
                        && Time.time >= a.YieldCooldownUntil && BlocksSomeCrossing(a))
                    {
                        RackNode beforeX = from;
                        SimLog.Write("CartTraffic", string.Format(
                            "【让交叉口】{0} 号车从 {1} 退开，把交叉口让给要跨过去的车。", a.Index, from));

                        yield return Retreat(a, from, null, "让交叉口", true);
                        a.YieldCooldownUntil = Time.time + 3f;

                        // ★ 让完给“正等着跨过去的那台车”一个短期高优先级：
                        //   否则我退开、它还没动、我下一帧又开回来，来回让、谁也过不去
                        //   （用户看到的就是“一辆一直在避让，另一辆纹丝不动”）。
                        for (int i = 0; i < _carts.Count; i++)
                        {
                            CartAgent o = _carts[i];
                            if (o == null || o == a || o.Level != a.Level) continue;
                            if (CrossingOf(o.Cart.CurrentNode, o.NextNode) != beforeX) continue;
                            o.BoostUntil = Mathf.Max(o.BoostUntil, Time.time + 4f);
                            SimLog.Write("CartTraffic", string.Format(
                                "【交叉口放行】{0} 号车暂时获得优先权，可以从 {1} 跨过 {2}。", o.Index, o.Cart.CurrentNode, beforeX));
                            break;
                        }

                        if (a.Cart.CurrentNode != beforeX) { a.PathDirty = true; yield break; }
                    }

                    // 我已经站在“端口唯一出口”上 → 退开，否则端口里的车出不来
                    // 我这一步会堵死端口里那台车的唯一出口 → 退到旁边给它让路。
                    // ★ 以前这里判断的是"我脚下这格"是否堵出口（几乎永远 false），
                    //   所以死胡同端口里外两台车会互相顶 75 秒，最后靠兜底传送解决。
                    if (blocker == null && SealsOccupiedPort(a, to))
                    {
                        RackNode beforeP = from;
                        SimLog.Write("CartTraffic", string.Format(
                            "【让出口】{0} 号车从 {1} 挪开，把端口里那台车的唯一出口腾出来。", a.Index, from));

                        yield return Retreat(a, from, null, "让出口");
                        a.PortYieldUntil = Time.time + 6f;
                        if (a.Cart.CurrentNode != beforeP) { a.PathDirty = true; yield break; }
                    }

                    // 说明（试过、已回退）：想在这里用"车号大的先退一格"解对向交换死锁，
                    // 实测 完成 14 → 5、成环 12 → 14、穿模 0 → 1，比不处理更差，故删除。

                    if (blocker != null)
                    {
                        if (WantsMySpot(a, blocker))
                        {
                            // 对方正要进我脚下这格
                            if (ShouldGiveWay(a, blocker))
                            {
                                // ① 我优先级低 → 立刻让开，否则就是互等
                                a.YieldNode = null;
                                a.YieldBlocker = null;
                                a.MutualSince = 0f;

                                RackNode before0 = from;
                                yield return Retreat(a, from, to, "①互锁");
                                if (a.Cart.CurrentNode != before0)
                                {
                                    SimLog.Write("CartTraffic", string.Format(
                                        "【互锁解除】{0} 号车让开 {1}，给要进来的 {2} 号车腾位置。",
                                        a.Index, from, blocker.Index));
                                    a.PathDirty = true;
                                    yield break;
                                }
                            }
                            else
                            {
                                // ② 我优先级高：先等 1.5 秒；对方还卡着说明它退不了，那就我退
                                if (a.MutualSince <= 0f) a.MutualSince = Time.time;
                                if (Time.time - a.MutualSince > 1.5f)
                                {
                                    a.MutualSince = 0f;
                                    a.YieldNode = null;
                                    a.YieldBlocker = null;

                                    RackNode before1 = from;
                                    yield return Retreat(a, from, to, "②互顶");
                                    if (a.Cart.CurrentNode != before1)
                                    {
                                        SimLog.Write("CartTraffic", string.Format(
                                            "【互相顶住】{0} 号车先退开 {1}，让 {2} 号车挤过去。",
                                            a.Index, from, blocker.Index));
                                        a.PathDirty = true;
                                        yield break;
                                    }
                                }
                            }
                        }
                        else if (ShouldGiveWay(a, blocker))
                        {
                            // ③ 我优先级低：让一次就够，之后原地排队（避免“退一步走一步”的拉锯）
                            bool queued = (a.YieldNode == to && a.YieldBlocker == blocker && blocker.OccNode == to);
                            if (queued)
                            {
                                a.Status = "排队等 " + blocker.Index + " 号车通过";
                            }
                            else
                            {
                                a.YieldNode = to;
                                a.YieldBlocker = blocker;

                                RackNode before = from;
                                yield return Retreat(a, from, to, "③让行");
                                a.YieldCooldownUntil = Time.time + 5f;
                                if (a.Cart.CurrentNode != before) { a.PathDirty = true; yield break; }
                            }
                        }
                        else
                        {
                            // ④ 我优先级不低：示意挡路的空闲车挪开，自己原地等
                            a.MutualSince = 0f;
                            if (!blocker.IsWorking) blocker.YieldRequested = true;
                        }
                    }

                    a.Waiting += PollInterval;
                    waited += PollInterval;

                    // 单行通道上不许"停车等"：只在**确实挡着别人**时才退到支线。
                    // 以前是无条件后退，于是在窄通道上出现"退一格 → 又开回去 → 再退一格"
                    // 的来回踱步（肉眼看到的循环动作），而且永远等不到障碍消失。
                    // ★ 第一刀：换轨排是干道，除了「挡着别人」以外，出现**对向车**也要赶紧退出排，
                    //   否则两台车会在单行道上僵持（以前要靠 75 秒兜底传送才解开）。
                    bool railHold = from.Kind == RackNodeKind.Transverse
                        && (BlockingSomeone(a) || (SchedOn && RailOpposedBy(a, from.P)));
                    if (railHold && Time.time >= a.YieldCooldownUntil)
                    {
                        yield return Retreat(a, from, to, "让通道");
                        a.YieldCooldownUntil = Time.time + 6f;      // 退一次就安静几秒，别退一步走一步
                        if (a.Cart.CurrentNode != from) { a.PathDirty = true; yield break; }
                    }

                    // 同列对向互斥挡住了我，而对面那台车正在【从端口里往外爬】→ 必须我让。
                    // 端口（B=0）是死胡同，它没有第二条路可走；我在列中间还能往上退一格。
                    if (YieldingToPortCart(a, from, to))
                    {
                        a.YieldNode = null;
                        a.YieldBlocker = null;
                        RackNode beforeP2 = from;
                        yield return Retreat(a, from, null, "让端口车");
                        a.PortYieldUntil = Time.time + 8f;
                        if (a.Cart.CurrentNode != beforeP2) { a.PathDirty = true; yield break; }
                    }

                    if (waited >= warnAt)
                    {
                        warnAt = waited + 20f;
                        SimLog.Warn("CartTraffic", string.Format(
                            "{0} 号车在 {1} 等 {2} 已 {3:F0} 秒：{4}",
                            a.Index, from, to, waited, WhyBlocked(a, to) ?? "未知名目"));
                    }
                    yield return PollWait;
                }
            }
            finally
            {
                a.NextNode = null;
            }
        }

        /// <summary>
        /// 我在换轨排 P{p} 上，且同排有车正朝相反方向开（对向冲突）。
        /// 换轨排是单行道：对向僵持必须有一方先退出排（退到纵向支线/待避格）。
        /// </summary>
        bool RailOpposedBy(CartAgent a, int p)
        {
            if (a == null || a.Cart == null) return false;
            RackNode mine = a.Cart.CurrentNode;
            if (mine == null) return false;

            int myDir = 0;
            if (a.NextNode != null && a.NextNode.Kind == RackNodeKind.Transverse && a.NextNode.P == p)
                myDir = a.NextNode.A > mine.A ? 1 : (a.NextNode.A < mine.A ? -1 : 0);
            if (myDir == 0) myDir = Scheduler != null ? Scheduler.DirOfRow(p) : 1;

            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent o = _carts[i];
                if (o == null || o == a || o.Cart == null) continue;
                if (o.Level != a.Level) continue;
                RackNode on = o.Cart.CurrentNode;
                if (on == null || on.Kind != RackNodeKind.Transverse || on.P != p) continue;

                int oDir = 0;
                if (o.NextNode != null && o.NextNode.Kind == RackNodeKind.Transverse && o.NextNode.P == p)
                    oDir = o.NextNode.A > on.A ? 1 : (o.NextNode.A < on.A ? -1 : 0);
                if (oDir == 0) oDir = Scheduler != null ? Scheduler.DirOfRow(p) : 1;
                if (oDir != myDir) return true;
            }
            return false;
        }

        /// <summary>
        /// 让行：退到相邻空格。优先退到【垂直方向的支线】（横穿换轨排的车退进列里，
        /// 列里走着的车退到换轨排上），这样不会沿着通道一路后退把刚才的路又白走一遍；
        /// 没有支线可退时，沿通道退一格也比堵在原地好。
        /// </summary>
        /// 列里走着的车退到换轨排上），这样不会沿着通道一路后退把刚才的路又白走一遍。
        /// </summary>
        /// <summary>
        /// 对外接口：请这台车就地侧移让开（时空预约冲突 / 反复被让行时用）。
        /// 退到相邻空格；没有可退的就把冷却时间往后推，原地等着。
        /// </summary>
        public IEnumerator YieldSideways(CartAgent a, string why)
        {
            if (a == null || a.Cart == null) yield break;
            RackNode from = a.Cart.CurrentNode;
            if (from == null || from == _dir.LiftNode) yield break;
            if (Time.time < a.YieldCooldownUntil) yield break;

            yield return Retreat(a, from, null, why);
            a.YieldCooldownUntil = Time.time + 4f;
            if (a.Cart.CurrentNode != from) a.PathDirty = true;
        }

        /// <summary>有没有别的车正想进我脚下这一格（有才需要让开）</summary>
        bool BlockingSomeone(CartAgent a)
        {
            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent o = _carts[i];
                if (o == null || o == a) continue;
                if (WantsMySpot(a, o)) return true;
            }
            return false;
        }

        IEnumerator Retreat(CartAgent a, RackNode from, RackNode avoid, string why, bool allowReverse = false)
        {
            if (from == _dir.LiftNode || _liftOwner == a) yield break;

            RackNode best = null;
            float bestScore = float.MinValue;

            // 如果有车正要从 avoid 开进我脚下这格，退的方向不能和它的进向同向 ——
            // 否则两台车就是"擦身对穿"，中途车体会直接叠在一起（实测 0.3 m 重合）。
            Vector3 inDir = Vector3.zero;
            bool hasIncoming = false;
            if (avoid != null && (avoid.Pos - from.Pos).sqrMagnitude > 1e-6f)
            {
                inDir = (from.Pos - avoid.Pos).normalized;
                hasIncoming = true;
            }

            for (int i = 0; i < from.Neighbors.Count; i++)
            {
                RackNode nb = from.Neighbors[i];
                if (nb == avoid || nb == _dir.LiftNode) continue;
                // 高层同样有换轨排（模型里只是没命名），横向邻居一样可以走
                // ★ 退让时【绝不退进提升机列】：列是井道，没令牌的车退进去就会正好
                //   压住持令牌那台车要去的格子（00:05 那次 2 号车退到 L(A2,B2) 就是这么来的）。
                //   注意这里不能只看 CanEnterLiftColumn：排队等令牌的车手上可能拿着列锁，
                //   物理上却绝对不能停在列里。
                if (InLiftColumn(nb) && _liftOwner != a) continue;

                // ★ 规则⑥（2026-12-02 用户新增）：提升机咽喉格 (3,2)/(8,2) 不许当退路 ——
                //   空车退到梯口就把来换层的车堵死（现场问题：空的先占梯口，带货的挤不进去）。
                if (IsLiftThroat(nb)) continue;

                // 刚让出来的那一格，冷却期内不再退回去 —— 否则就是"退一格又开回来"的循环
                if (nb == a.NoRevisitNode && Time.time < a.NoRevisitUntil) continue;

                // 换轨排（单车道）被别人占着时不往里挤 —— 挤进去就是迎头顶死
                if (nb.Kind == RackNodeKind.Transverse)
                {
                    // ★ 单向：不许逆着开。唯一例外＝“让交叉口”：交叉口被压住时，
                    //   纵向车整列都过不来，这时允许往后退一格把路口腾空（否则它只能
                    //   顺单向开到下一列，再绕一大圈回来，实际就是回不来）。
                    if (!EdgeAllowed(from, nb) && !allowReverse) continue;
                    if (SchedOn)
                    {
                        if (!Scheduler.RailAllowsEntry(a, nb, _carts)) continue;
                    }
                    else if (RowBusyFor(a, nb.P)) continue;
                }

                if (!IsSpotFree(nb, a.Level, a)) continue;

                // ★ 避让绝不退进已存货的格子（用户 11/27 的决定）：
                //   空车钻到托盘底下只剩 1 cm 余量，而且一停进去就把这一格锁成了
                //   "取货要进、避让也要进"的死结（15:11 那次 1 号车在 (2,5) 托盘下面来回蹭）。
                if (_dir.Logistics != null && _dir.Logistics.IsBlockedByStoredCargo(nb, a.Level)) continue;

                // 退这一步若要从换轨排节点身上跨过去，那个节点必须此刻是空的：
                // 否则正沿排行驶的车会和我迎面错身，车身在半路上叠在一起（实测 0.43 m 重合）。
                RackNode crossNb = CrossingOf(from, nb);
                if (crossNb != null && !IsSpotFree(crossNb, a.Level, a)) continue;

                // 退到的地方离"正在走的车"太近也不退（退让反而撞上）
                if (TooCloseToOtherCart(a, nb)) continue;

                if (hasIncoming && (nb.Pos - from.Pos).sqrMagnitude > 1e-6f)
                {
                    float dot = Vector3.Dot((nb.Pos - from.Pos).normalized, inDir);
                    if (dot > 0.5f) continue;      // 顺来车方向退 = 对穿，跳过
                }

                // ★ 避让选点规则（用户 11/27 定）：
                //   ① 所有合法退路里，选**移动距离最短**的；
                //   ② 距离相同（差 < 0.15 m 视为同距）时，**优先选在横向轨道上移动** ——
                //      横轨是"过道"，退进去不占用别人要用的货位；退进空货位会把货架深处堵住。
                //   注：空货位里已经存货的格子在前面就被排除了（IsBlockedByStoredCargo）。
                float d = Vector3.Distance(from.Pos, nb.Pos);
                bool toRail = nb.Kind == RackNodeKind.Transverse;
                float score = -d + (toRail ? 0.15f : 0f);
                // 死胡同（端口那种只有一条边的格子）给强惩罚，但不当硬过滤，免得无路可退时卡死
                if (nb.Neighbors.Count <= 1) score -= 3f;

                if (score > bestScore) { bestScore = score; best = nb; }
            }
            if (best == null) yield break;                       // 无路可退 → 原地等
            ReserveStep(a, best);
            ClaimCrossing(a, CrossingOf(from, best));
            GiveWayCount++;

            // 记下"我刚离开 from"，冷却期内不再退回来
            a.NoRevisitNode = from;
            a.NoRevisitUntil = Time.time + RevisitCooldown;

            SimLog.Write("CartTraffic", string.Format(
                "【避让/{4}】{0} 号车（优先级 {1}）从 {2} 退到 {3}",
                a.Index, Priority(a), from, best, why));

            yield return a.Cart.StepTo(best);
            if (a.Cart.CurrentNode == best) OnArrived(a, from, best);
        }

        // ==================================================================
        // 提升机令牌（不再含楼层独占）
        // ==================================================================
        /// <summary>
        /// 申请提升机。只锁井道/提升机本身；目的地楼层不再独占，允许多台车同层作业。
        /// 排队登记只在进入时做一次（车票），没拿到就退出时会把车票退回，不会把队列堵死。
        /// </summary>
        public IEnumerator WaitForLift(CartAgent a, int destLevel)
        {
            int want = Mathf.Clamp(destLevel, 1, _dir.MaxLevel);
            if (_liftOwner == a) yield break;

            EnqueueLift(a);
            a.WaitingForLift = true;
            try
            {
                yield return WaitForLiftCore(a, want);
            }
            finally
            {
                a.WaitingForLift = false;
                if (_liftOwner != a) DequeueLift(a);
            }
        }

        IEnumerator WaitForLiftCore(CartAgent a, int want)
        {
            float waited = 0f;
            bool logged = false;
            bool diag = false;
            string why = null;

            while (true)
            {
                if (_liftOwner == a) yield break;

                // ★ V9【锁序：令牌 → 提升机列 → 换轨排】等令牌的车不许占着这几样东西。
                //   早先的假设是"等令牌的车已经拿到交通区、区里只有它一台，所以原地等不挡人"，
                //   这个假设是错的：令牌持有者要从别的层降下来、落到本层、再开出去，
                //   它的落点和出口全在提升机列里，而列正被等待者占着 →
                //   「占列者等令牌 ↔ 持令牌者等列」互相等死（实测 30 秒以上零推进）。
                //   所以只要令牌在别人手上，等待者就退出提升机列并交回交通区锁。
                if (_liftOwner != null && _liftOwner != a)
                {
                    yield return VacateLiftColumnIfWaiting(a);
                    yield return VacateZoneIfWaiting(a);
                }

                why = null;

                if (!IsLiftQueueHead(a))
                {
                    // 先来先服务：不是队首就老实排队，不去抢
                    why = "排队中（前面还有 " + LiftQueueAhead(a) + "）";
                }
                else if (_liftOwner != null)
                {
                    why = _liftOwner.Index + " 号车正在使用提升机";
                }
                else if (!HasSafeExit(a, want))
                {
                    // Banker 式安全检查：进去之前先确认出来有地方去
                    why = "第 " + want + " 层暂时没有可用出口（现在进去会出不来）";
                }
                // 令牌和换轨排尽量一起到手：否则车会"拿着令牌却在换轨排外面干等"。
                // （试过完全放开这条，1 层 3 台车时让行暴增到 34 次、成环 14 次，已回退）
                // ★ V7：只查【提升机列】这一把锁。换轨排 P1/P2 是各自独立的单车道，
                //   别人正在 P1 上换列并不妨碍我开进提升机列；按"整层任意槽位"拦，
                //   等于又退回一层一把锁（实测三车全卡在 1 层 180 秒 0 单）。
                else if (ZoneHeldByOtherAt(a, a.Level, SlotLift))
                {
                    CartAgent zo = ZoneOwnerAt(ZoneKey(a.Level, SlotLift));
                    why = "第 " + a.Level + " 层提升机列被 " + (zo != null ? zo.Index + " 号车" : "别人") + "占着";
                }

                if (why == null)
                {
                    _liftOwner = a;
                    _shaftGrantTime = Time.time;
                    a.ShaftVisited = false;
                    // ★ 不在这里预留交通区：预留会把整层唯一的那条换轨排锁在自己名下，
                    //   而"拿到令牌"到"真正开进换轨排"之间可能还要开十几秒，
                    //   这段空窗里同层别的车连换列都做不了（实测 111 秒零推进）。
                    //   进区时 TryEnterZone 会再抢一次，抢不到就在支线里等 —— 见下面的 VacateZoneIfWaiting。
                    DequeueLift(a);

                    a.Waiting = 0f;
                    SimLog.Write("CartTraffic", string.Format(
                        "【提升机放行】{0} 号车：{1} 层 → {2} 层{3}",
                        a.Index, a.Level, want,
                        waited > 0.2f ? "（排队 " + waited.ToString("F1") + " 秒）" : ""));
                    yield break;
                }

                if (!logged)
                {
                    logged = true;
                    LiftWaitCount++;
                    a.Status = "等提升机：" + why;
                    SimLog.Write("CartTraffic", string.Format(
                        "【提升机排队】{0} 号车（{1} 层 → {2} 层）等待：{3}", a.Index, a.Level, want, why));
                }

                // 别把喉口堵死（但井道持有者自己可以停在提升机邻格上办事）
                if (_liftOwner != a && IsLiftNeighbor(a.Cart.CurrentNode)) yield return VacateLiftThroat(a);

                // ★ V8【换轨排待命】：排队等提升机却站在换轨排上（最典型是 T(P1,A2) 交叉口）
                //   时，应该沿排走到最近的纵向出口再下到支线。只退一格不够（交叉口四个邻居
                //   全在交通区里），必须沿排走。**实测这条会和"互锁让行"互相蹬**：车被逼退到
                //   T(P1,A1) 又立刻开回 T(P1,A2)，让行 35 次、成环 26 次、完成 1 单 —— 已停用，
                //   保留 LeaveRowToSideline 供以后配合"路口方向锁"再用。
                // if (_liftOwner != a && a.Cart.CurrentNode != null &&
                //     a.Cart.CurrentNode.Kind == RackNodeKind.Transverse)
                //     yield return LeaveRowToSideline(a);

                // ★ 等令牌的车不许占着换轨排：单车道只有一条，它一占就是几十秒，
                //   同层别的车连简单的换列都做不了。把它退回纵向支线再等。
                if (_liftOwner != null && _liftOwner != a) yield return VacateZoneIfWaiting(a);

                // ★ V9【诊断】等太久就打印对方卡在哪，方便定位下一次死锁
                if (!diag && waited > 10f && _liftOwner != null)
                {
                    diag = true;
                    CartAgent lo2 = _liftOwner;
                    RackNode lon = lo2.Cart != null ? lo2.Cart.CurrentNode : null;
                    SimLog.Warn("CartTraffic", string.Format(
                        "【提升机等待诊断】{0} 号车（{1} 层）已等 {2:F0} 秒：持令牌的 {3} 号车在 {4} 层、{5}{6}",
                        a.Index, a.Level, waited, lo2.Index, lo2.Level,
                        lon != null ? lon.ToString() : "?",
                        lon != null && lon == _dir.LiftNode ? "（正占着提升机单元格，出不来）" : ""));
                }

                waited += PollInterval;
                a.Waiting += PollInterval;
                yield return PollWait;
            }
        }

        /// <summary>
        /// Banker 式的安全检查：进瓶颈之前先确认【出来的时候有地方去】。
        /// 提升机单元格只有两个邻格（1 号端口 / 列内 B2），两个都被占住时
        /// 一旦进去就再也出不来 —— 这种请求必须拒绝，否则就是自己造死锁。
        /// </summary>
        bool HasSafeExit(CartAgent a, int level)
        {
            RackNode lift = _dir.LiftNode;
            if (lift == null) return true;
            if (a.Cart != null && a.Cart.CurrentNode == lift) return true;   // 已经在里面了

            for (int i = 0; i < lift.Neighbors.Count; i++)
            {
                RackNode nb = lift.Neighbors[i];
                if (level > 1 && nb.Kind != RackNodeKind.Longitudinal) continue;
                if (IsFreeForExit(nb, level, a)) return true;
            }
            return false;
        }

        /// <summary>
        /// 把停在换轨排上的车挪到纵向支线（等令牌时用）。
        /// 如果脚下这一格没有可用的纵向出口（典型是交叉口 T(P1,A2)：两边都是提升机列），
        /// 就**沿着排走到最近的出口再下去** —— 否则这台车会把整条单车道永久占住，
        /// 造成"井道锁 ↔ 单车道"互锁（实测三车全卡死）。
        /// </summary>
        IEnumerator LeaveRowToSideline(CartAgent a)
        {
            RackNode from = a.Cart.CurrentNode;
            if (from == null || from.Kind != RackNodeKind.Transverse) yield break;

            // 1) 沿排 BFS 找最近的、有可用纵向出口的格子
            RackNode target = null;
            RackNode exit = null;

            var visited = new HashSet<RackNode>();
            var frontier = new List<RackNode> { from };
            visited.Add(from);

            for (int depth = 0; depth < 12 && frontier.Count > 0 && target == null; depth++)
            {
                var next = new List<RackNode>();
                for (int i = 0; i < frontier.Count; i++)
                {
                    RackNode n = frontier[i];

                    RackNode ex = FreeSidelineFrom(a, n);
                    if (ex != null) { target = n; exit = ex; break; }

                    for (int j = 0; j < n.Neighbors.Count; j++)
                    {
                        RackNode nb = n.Neighbors[j];
                        if (nb.Kind != RackNodeKind.Transverse || nb.P != from.P) continue;
                        if (visited.Add(nb)) next.Add(nb);
                    }
                }
                frontier = next;
            }

            if (target == null) yield break;      // 真的没有出口 → 交给兜底

            // 2) 沿排走到出口格（逐格，走一格登记一次占用）
            while (a.Cart.CurrentNode != target)
            {
                RackNode cur = a.Cart.CurrentNode;
                List<RackNode> path = _grid.FindPath(cur, target, false, null, null, EdgeAllowed);
                if (path.Count == 0) break;

                RackNode step = path[0];
                if (step.Kind != RackNodeKind.Transverse || step.P != from.P) break;
                if (!IsSpotFree(step, a.Level, a)) break;

                ClaimCell(a, step);
                yield return a.Cart.StepTo(step);
                if (a.Cart.CurrentNode == step) OnArrived(a, cur, step); else break;
            }

            // 3) 下到支线
            RackNode here = a.Cart.CurrentNode;
            if (here == null || here != target) yield break;
            exit = FreeSidelineFrom(a, here);
            if (exit == null) yield break;

            a.Status = "先离开单车道，让开通道";
            ClaimCell(a, exit);
            yield return a.Cart.StepTo(exit);
            if (a.Cart.CurrentNode == exit) OnArrived(a, here, exit); else yield break;

            a.NoRevisitNode = here;
            a.NoRevisitUntil = Time.time + RevisitCooldown;
            a.PathDirty = true;
        }

        /// <summary>这一格能不能下到纵向支线（返回可用支线格）</summary>
        RackNode FreeSidelineFrom(CartAgent a, RackNode n)
        {
            RackNode best = null;
            float bestScore = float.MinValue;
            for (int i = 0; i < n.Neighbors.Count; i++)
            {
                RackNode nb = n.Neighbors[i];
                if (nb.Kind != RackNodeKind.Longitudinal) continue;
                if (nb == _dir.LiftNode) continue;
                if (InLiftColumn(nb) && !CanEnterLiftColumn(a)) continue;
                if (!IsSpotFree(nb, a.Level, a)) continue;

                float score = -Vector3.Distance(nb.Pos, _dir.LiftNode.Pos);
                if (score > bestScore) { bestScore = score; best = nb; }
            }
            return best;
        }

        /// <summary>等令牌时退到两格以外（离开提升机单元格的邻格）</summary>
        IEnumerator VacateLiftThroat(CartAgent a)
        {
            RackNode from = a.Cart.CurrentNode;
            if (from == null || from == _dir.LiftNode) yield break;

            RackNode best = null;
            float bestScore = float.MinValue;
            for (int i = 0; i < from.Neighbors.Count; i++)
            {
                RackNode nb = from.Neighbors[i];
                if (nb == _dir.LiftNode) continue;
                if (IsLiftNeighbor(nb)) continue;
                // 高层同样有换轨排（模型里只是没命名），横向邻居一样可以走
                if (!IsSpotFree(nb, a.Level, a)) continue;

                float score = -Vector3.Distance(nb.Pos, _dir.LiftNode.Pos);   // 离提升机越远越好
                if (nb.Kind == RackNodeKind.Transverse) score += 0.6f;
                if (score > bestScore) { bestScore = score; best = nb; }
            }
            if (best == null) yield break;

            ReserveStep(a, best);
            yield return a.Cart.StepTo(best);
            OnArrived(a, from, best);
            a.PathDirty = true;
        }

        /// <summary>
        /// 等令牌时如果正站在换轨排/提升机列里，先退回纵向支线再等。
        /// 换轨排每层只有一条、还是单车道，一台车在上面等一分钟，
        /// 整层别的车连换列都做不了（实测就是这样卡住的）。
        /// 只退一格：退到最近的、不在交通区里的纵向格。
        /// </summary>
        /// <summary>
        /// ★ V9【锁序：令牌 → 提升机列】等令牌的车不许把提升机列当成停车场。
        /// 令牌持有者下降/上升的落点和出口都在这一列里：列被等待者占住，它就开不出来；
        /// 它开不出来，令牌就永远不释放 —— 「占列者等令牌 ↔ 持令牌者等列」互相等死。
        /// 所以等待者必须退出整列（退一格都不够，列内相邻格同样挡路），
        /// 并把手里的交通区锁交回去，让持令牌的车先落地、先出列。
        /// </summary>
        IEnumerator VacateLiftColumnIfWaiting(CartAgent a)
        {
            if (a == null || a.Cart == null) yield break;
            RackNode from = a.Cart.CurrentNode;
            if (from == null || from == _dir.LiftNode) yield break;   // 已经在轿厢格里，别乱动
            if (!InLiftColumn(from)) yield break;

            RackNode best = null;
            float bestScore = float.MinValue;
            for (int i = 0; i < from.Neighbors.Count; i++)
            {
                RackNode nb = from.Neighbors[i];
                if (nb == null || nb == _dir.LiftNode) continue;
                if (InLiftColumn(nb)) continue;                        // 必须整列退出
                if (!IsSpotFree(nb, a.Level, a)) continue;
                float score = Vector3.Distance(nb.Pos, _dir.LiftNode.Pos);   // 离井道越远越好
                if (score > bestScore) { bestScore = score; best = nb; }
            }
            if (best == null) yield break;

            ReleaseZone(a);                                            // 先交锁，持令牌者才进得来
            ReserveStep(a, best);
            yield return a.Cart.StepTo(best);
            if (a.Cart.CurrentNode == best) OnArrived(a, from, best);
            a.PathDirty = true;
            SimLog.Write("CartTraffic", string.Format(
                "【让出井道】{0} 号车从 {1} 退到 {2}（等令牌时不占提升机列，交回交通区锁）",
                a.Index, from, best));
        }

        IEnumerator VacateZoneIfWaiting(CartAgent a)
        {
            RackNode from = a.Cart.CurrentNode;
            if (from == null || from == _dir.LiftNode || !InTrafficZone(from)) yield break;
            // 只有【持令牌】的车才允许占着交通区原地等；等令牌的车必须退出去（V9 锁序）
            if (ZoneHeldBy(a) && _liftOwner == a) yield break;

            RackNode best = null;
            float bestScore = float.MinValue;
            for (int i = 0; i < from.Neighbors.Count; i++)
            {
                RackNode nb = from.Neighbors[i];
                if (nb == _dir.LiftNode) continue;
                if (InTrafficZone(nb)) continue;                 // 目标是"出区"
                if (nb.Kind != RackNodeKind.Longitudinal) continue;
                if (!IsSpotFree(nb, a.Level, a)) continue;

                // 优先往"离提升机远"的方向退，把喉口让干净
                float score = Vector3.Distance(nb.Pos, _dir.LiftNode.Pos);
                if (score > bestScore) { bestScore = score; best = nb; }
            }
            if (best == null) yield break;

            ReserveStep(a, best);
            yield return a.Cart.StepTo(best);
            if (a.Cart.CurrentNode == best) OnArrived(a, from, best);
            a.PathDirty = true;
        }

        /// <summary>
        /// 离开提升机单元格时用的落点（顺手预约，保证只有自己能进）。
        /// avoid = 刚刚离开的那一格（例如 1 号端口），有别的选择时不会又退回去；
        /// prefer = 优先落点（例如任务目的地正好就在提升机旁边）。
        /// 选择顺序：prefer → 非死路的普通货位 → 其他 → 刚离开的那一格。
        /// </summary>
        public RackNode PickExitNode(CartAgent a, RackNode avoid = null, RackNode prefer = null)
        {
            RackNode lift = _dir.LiftNode;
            if (lift == null) return null;

            if (prefer != null && prefer != avoid && lift.Neighbors.Contains(prefer)
                && IsFreeForExit(prefer, a.Level, a))
                return TakeExit(a, prefer);

            RackNode best = null;
            int bestScore = int.MinValue;

            for (int i = 0; i < lift.Neighbors.Count; i++)
            {
                RackNode nb = lift.Neighbors[i];
                if (nb == avoid) continue;
                if (!IsFreeForExit(nb, a.Level, a)) continue;

                int score = 0;
                if (nb.Neighbors.Count > 1) score += 2;      // 非死路优先
                if (!_dir.IsPortNode(nb)) score += 1;        // 端口格不作落点
                if (nb == a.Cart.CurrentNode) score -= 1;

                if (score > bestScore) { bestScore = score; best = nb; }
            }

            return best == null ? null : TakeExit(a, best);
        }

        /// <summary>
        /// 出口判“有没有车真的占着”，也判“有没有车正要开进去”（预约）。
        /// 只判占用的话，持令牌的车出轿厢时可能和另一台正好开向同一格的车撞在一起；
        /// 预约有 8 秒有效期，过期自动作废，不会把轿厢永久困住。
        /// </summary>
        bool IsFreeForExit(RackNode n, int level, CartAgent self)
        {
            long k = Key(n, level);
            if (k == long.MinValue) return false;

            // 出轿厢的落点不能是已经放着货的格子：驮着货出去会撞上托盘。
            // 空车可以从托盘下方钻过去，所以只有驮货时才判。
            if (self != null && self.Cargo != null && _dir != null && _dir.Logistics != null
                && _dir.Logistics.IsBlockedByStoredCargo(n, level))
                return false;

            CartAgent o = Occupant(n, level);
            if (o != null && o != self) return false;

            CartAgent cl = ClaimOwner(k);
            if (cl != null && cl != self) return false;
            return true;
        }

        /// <summary>
        /// 诊断用：提升机单元格的每个邻格为什么不能当出口（写进"等出口"告警里）。
        /// </summary>
        /// <summary>
        /// 一台车卡住时把全队状态打出来（排查用）：谁在哪、要去哪、有没有驮货、占着哪格。
        /// 15:42 那次三台车同时被闸门挡下 100+ 次，日志里只有“被挡下 N 次”，
        /// 看不出是谁挡住了谁 —— 这条会把三台车的状态一起写进日志。
        /// </summary>
        public string DescribeFleet()
        {
            if (_carts == null || _carts.Count == 0) return "无车";
            var sb = new StringBuilder();
            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent c = _carts[i];
                if (c == null || c.Cart == null) continue;
                if (sb.Length > 0) sb.Append("　｜　");
                sb.Append(c.Index).Append(" 号车 @ 第 ").Append(c.Level).Append(" 层 ")
                  .Append(c.Cart.CurrentNode);
                if (c.NextNode != null) sb.Append(" → ").Append(c.NextNode);
                sb.Append(c.HasCargo ? " 驮货" : " 空车");
                if (c.Job != null) sb.Append(" 任务#").Append(c.Job.id);
            }
            return sb.ToString();
        }

        public string DescribeExitBlock(CartAgent a)
        {
            RackNode lift = _dir.LiftNode;
            if (lift == null) return "没有提升机";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < lift.Neighbors.Count; i++)
            {
                RackNode nb = lift.Neighbors[i];
                if (sb.Length > 0) sb.Append("；");
                sb.Append(nb.ToString());
                if (IsFreeForExit(nb, a.Level, a)) { sb.Append(" 空闲"); continue; }

                long k = Key(nb, a.Level);
                CartAgent o;
                if (_occupied.TryGetValue(k, out o) && o != a) { sb.Append(" 被 " + o.Index + " 号车占着"); continue; }
                CartAgent cl = ClaimOwner(k);
                if (cl != null && cl != a) { sb.Append(" 被 " + cl.Index + " 号车预约着"); continue; }
                if (a.Cargo != null && _dir.Logistics != null
                    && _dir.Logistics.IsBlockedByStoredCargo(nb, a.Level))
                    sb.Append(" 已经放着货（驮着货出不去）");
                else sb.Append(" 不可用");
            }
            return sb.ToString();
        }

        RackNode TakeExit(CartAgent a, RackNode n)
        {
            _liftExitNode = n;
            _liftExitLevel = a.Level;
            ClaimCell(a, n);            // 出口也要先锁住，免得别的车抢先占上
            return n;
        }

        public void ReleaseLift(CartAgent a)
        {
            if (_liftOwner != a) return;

            // 还在井道里（列内 / 交叉口 / 提升机单元格）就不交回 ——
            // 否则下一台车拿到锁开进来会和它撞在一起。
            RackNode n = a.Cart != null ? a.Cart.CurrentNode : null;
            if (NeedsShaft(n)) return;
            if (n != null && n == _dir.LiftNode) return;

            ForceReleaseLift(a);
        }

        /// <summary>无条件交回井道锁（兜底/任务放弃/注销时用）</summary>
        public void ForceReleaseLift(CartAgent a)
        {
            if (_liftOwner != a) return;
            _liftOwner = null;
            _liftExitNode = null;
            _shaftGrantTime = 0f;
            a.ShaftVisited = false;
            DequeueLift(a);
        }

        /// <summary>
        /// 持有者确实办完事、离开瓶颈区之后才交回独占权。
        /// 以前只要"当前不在列里"就立刻收回 —— 车刚获批还在开过去的路上就被收回，
        /// 于是三台车每 2 秒轮流"获批 → 收回 → 再获批"，谁都进不去。
        /// </summary>
        void ReleaseColumnIfLeft(CartAgent a)
        {
            if (_liftOwner != a || a.Cart == null) return;

            // 还在动 → 续租
            if (Time.time - a.LastMoveTime < 20f) { _shaftGrantTime = Time.time; return; }

            if (Time.time - _shaftGrantTime < ShaftLeaseTime) return;

            SimLog.Warn("CartTraffic", string.Format(
                "【井道锁兜底】{0} 号车拿着井道锁 {1:F0} 秒没动，强行收回（它停在 {2}）。",
                a.Index, Time.time - _shaftGrantTime, a.Cart.CurrentNode));
            ForceReleaseLift(a);
        }

        /// <summary>清掉这台车名下所有“下一步”预约（行驶中断时用，防止占着格子不放）</summary>
        public void ReleaseStepReservations(CartAgent a)
        {
            if (a == null) return;
            a.StepReserveKey = 0L;
            if (_reserved.Count == 0) return;

            var keys = new List<long>(_reserved.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                CartAgent o;
                if (_reserved.TryGetValue(keys[i], out o) && o == a)
                {
                    _reserved.Remove(keys[i]);
                    _claimTime.Remove(keys[i]);
                }
            }
        }

        /// <summary>把轿厢叫到指定层（只有持令牌时才会走这里）</summary>
        /// <summary>
        /// 轿厢从 fromLevel 升/降到 toLevel 时，路径上（两层的中间）如果还有别的车停在提升机单元格里，
        /// 轿厢会直接从车身里穿过去。这种情况必须先等那台车开走。
        /// </summary>
        bool CarriagePathBlocked(RackNode liftNode, int fromLevel, int toLevel)
        {
            if (liftNode == null) return false;
            int lo = Mathf.Min(fromLevel, toLevel);
            int hi = Mathf.Max(fromLevel, toLevel);
            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent o = _carts[i];
                if (o == null || o.Cart == null) continue;
                if (o.Cart.CurrentNode != liftNode) continue;
                if (o.Level > lo && o.Level < hi) return true;
            }
            return false;
        }

        public IEnumerator BringCarriageTo(int level)
        {
            if (_lift == null || _lift.Carriage == null) yield break;
            // 空闲回 1 层的协程还在跑：等它跑完再决定，别两台协程同时驱动轿厢。
            while (_liftHome1) yield return PollWait;
            if (_lift.CurrentLevel == level && !_lift.IsMoving) yield break;

            float waited = 0f;
            while (CarriagePathBlocked(_dir.LiftNode, _lift.CurrentLevel, level))
            {
                waited += PollInterval;
                if (waited > 8f)
                {
                    SimLog.Warn("CartTraffic", "轿厢路径上（第 " + _lift.CurrentLevel + " → " + level
                        + " 层之间）有车停在提升机单元格里超过 8 秒，仍强行升降。");
                    break;
                }
                yield return PollWait;
            }

            yield return _lift.MoveToLevel(level);
        }

        // ==================================================================
        // 第二台提升机 —— 独立令牌 + 独立排队，和第一台互不影响。
        //
        // 为什么单独写一套而不复用上面那套：第一台的令牌逻辑里曾经绑了"目的地楼层独占"
        // 和"本层交通区"两件事（A=2 列同时是端口通道），第二台只占 (8,4) 一个普通格子，
        // 走的是普通格子预约，不需要那些约束。两套并存 = 三台车有两个井道可用。
        // ==================================================================
        CartAgent _lift2Owner;
        float _lift2GrantTime;
        readonly List<CartAgent> _lift2Queue = new List<CartAgent>();

        // ==================================================================
        // 提升机锁定（2026-11-27 23:50 用户定下的系统运行规则，功能不再更改）
        //
        //   ① 小车要用哪台提升机，就把那台锁住；被锁住的提升机别的车不能锁。
        //   ② 锁定在「提升机把小车送到目标楼层」后结束
        //      （1 层→5 层，目标就是 5 层；3 层→1 层，目标就是 1 层）。
        //   ③ 提升机把车送上高楼层后不在高层等，默认直接回 1 层；
        //      若被别的（非 1 层作业的）小车锁住，就去那台车所在楼层 —— 优先于默认回 1 层。
        //   ④ 车在 1 层选梯时，若两台都在 1 层且都空闲，选较近的那台。
        //   ⑤（2026-12-02 用户新增）要用提升机但两台都被别的车锁着时，先开到
        //      「时间上先被锁定」的那台提升机旁边等；哪台先空出来就上哪台。
        //      其它规则一律不变。
        //   ⑥（2026-12-02 用户新增）(3,2) 与 (8,2) 两格是两台的提升机的咽喉
        //      （即 纵向轨道3.2.1 / 纵向轨道8.2.1 所在格）：禁止小车避障、等待、
        //      空闲停放时进入或停在上面 —— 只能由「要来这台梯上下层」的车正常开过去。
        //      否则空车往梯口一停，来取货的车就挤不进梯了。
        //   ⑦（2026-12-02）分区绑定优先：任务已经绑了「哪台梯负责的那片库区」
        //      （CargoJob.liftIndex → CartAgent.PreferLift），锁梯时只认那一台，
        //      不许「谁近用谁」——否则 1 号梯送上楼的货会被搬到 2 号梯那边去。
        //      那台等满 25 秒仍轮不上，才放开绑定临时用另一台。
        // ==================================================================
        CartAgent _liftLock1;
        CartAgent _liftLock2;
        bool _liftHome1;   // 正在执行「空闲回一层」，避免重复开协程
        bool _liftHome2;
        float _liftLock1Since = -1f;   // ①号梯被锁的时间点（Time.time）；-1 = 没人锁
        float _liftLock2Since = -1f;   // ②号梯同上
        public int Lift1TargetLevel { get; private set; }
        public int Lift2TargetLevel { get; private set; }

        public CartAgent Lift1Owner { get { return _liftLock1; } }
        public bool Lift1Free { get { return _liftLock1 == null; } }
        public bool Lift2Free { get { return _liftLock2 == null; } }

        /// <summary>小车尝试锁一台提升机。锁到返回 true，which=1/2 表示锁到哪台。</summary>
        public bool TryAcquireLiftLock(CartAgent a, int targetLevel, out int which)
        {
            return TryAcquireLiftLock(a, targetLevel, true, out which);
        }

        /// <summary>allowSecond=false 时只考虑 1 号梯（二号梯进不去时用它重试）。</summary>
        public bool TryAcquireLiftLock(CartAgent a, int targetLevel, bool allowSecond, out int which)
        {
            return TryAcquireLiftLock(a, targetLevel, allowSecond, out which, -1);
        }

        /// <summary>
        /// allowSecond=false 时只考虑 1 号梯；preferWhich = 0/1 时**只考虑那一台**
        /// （0 = 1 号梯、1 = 2 号梯，与 CargoJob.liftIndex 同义），-1 = 两台里挑近的。
        ///
        /// 2026-12-02 用户报「1 号提升机运上去的货物被小车运到 2 号提升机附近」：
        /// 入库单早就按库区绑好了提升机（CargoJob.liftIndex / CartAgent.PreferLift），
        /// 但选梯时没看这个绑定，谁近就用谁 —— 于是半边的货经常被另一台梯送上去，
        /// 车上到目标层之后还得横穿大半个库区把货送到对面。
        /// </summary>
        public bool TryAcquireLiftLock(CartAgent a, int targetLevel, bool allowSecond, out int which, int preferWhich)
        {
            which = 0;
            if (a == null || a.Cart == null || _dir == null) return false;
            if (_liftLock1 == a) { which = 1; return true; }      // 已经锁着就别重复抢
            if (_liftLock2 == a) { which = 2; return true; }

            int best = 0;
            float bestScore = float.MaxValue;
            bool needSecond = allowSecond || preferWhich == 1;
            int count = (HasSecondLift && needSecond) ? 2 : 1;
            for (int i = 1; i <= count; i++)
            {
                if (preferWhich >= 0 && i != preferWhich + 1) continue;            // 只认指定的那台
                if (i == 1 ? _liftLock1 != null : _liftLock2 != null) continue;   // 被别的车锁着
                RackLift lift = i == 1 ? _dir.Lift : _dir.Lift2;
                RackNode node = i == 1 ? _dir.LiftNode : _dir.LiftNode2;
                if (lift == null || lift.Carriage == null || node == null) continue;

                // 规则④（2026-12-01 用户改）：只在【没被别的车锁定】的提升机里选，
                // 哪台离小车近就选哪台；不再因为“不在本层”而给它加罚分排后面。
                float score = Vector3.Distance(a.Cart.transform.position, node.Pos);
                if (score < bestScore) { bestScore = score; best = i; }
            }
            if (best == 0) return false;   // 没有可用的空提升机（都被锁，或二号梯暂不可达）

            which = best;
            if (best == 1) { _liftLock1 = a; Lift1TargetLevel = targetLevel; _liftLock1Since = Time.time; }
            else { _liftLock2 = a; Lift2TargetLevel = targetLevel; _liftLock2Since = Time.time; }
            SimLog.Write("CartTraffic", string.Format(
                "【锁定提升机】{0} 号车锁定 {1} 号提升机：{2} 层 → 目标 {3} 层（{4}）{5}",
                a.Index, best, a.Level, targetLevel, DescribeLiftState(best),
                preferWhich >= 0 ? "〔按分区绑定〕" : ""));
            return true;
        }

        /// <summary>小车到达目标楼层后解锁（规则②）。</summary>
        public void ReleaseLiftLock(CartAgent a)
        {
            if (a == null) return;
            if (_liftLock1 == a)
            {
                _liftLock1 = null;
                _liftLock1Since = -1f;
                SimLog.Write("CartTraffic", "【解除锁定】" + a.Index + " 号车已到第 " + a.Level + " 层，1 号提升机解锁（默认回 1 层）。");
            }
            if (_liftLock2 == a)
            {
                _liftLock2 = null;
                _liftLock2Since = -1f;
                SimLog.Write("CartTraffic", "【解除锁定】" + a.Index + " 号车已到第 " + a.Level + " 层，2 号提升机解锁（默认回 1 层）。");
            }
        }

        // ==================================================================
        // 规则⑤（2026-12-02 用户新增）：两台都被锁 → 去「先被锁」的那台旁边等
        // ==================================================================

        /// <summary>这台提升机是不是被别的车锁着（自己锁的不算）。</summary>
        public bool LiftLockedByOther(int which, CartAgent a)
        {
            CartAgent owner = which == 1 ? _liftLock1 : _liftLock2;
            return owner != null && owner != a;
        }

        /// <summary>两台提升机都被别的车锁着 —— 规则⑤的触发条件。</summary>
        public bool BothLiftsLockedByOthers(CartAgent a)
        {
            if (!HasSecondLift || _dir == null) return false;
            if (_dir.Lift == null || _dir.Lift.Carriage == null) return false;
            if (_dir.Lift2 == null || _dir.Lift2.Carriage == null) return false;
            return LiftLockedByOther(1, a) && LiftLockedByOther(2, a);
        }

        /// <summary>锁已经保持了多久（秒）；没被锁返回 -1。</summary>
        public float LiftLockHeldFor(int which)
        {
            float t = which == 1 ? _liftLock1Since : _liftLock2Since;
            return t < 0f ? -1f : (Time.time - t);
        }

        /// <summary>两台都被锁时，返回「时间上先被锁定」的那台（1 或 2）。</summary>
        public int EarlierLockedLift(CartAgent a)
        {
            bool one = LiftLockedByOther(1, a);
            bool two = LiftLockedByOther(2, a);
            if (one && two)
            {
                float t1 = _liftLock1Since < 0f ? float.MaxValue : _liftLock1Since;
                float t2 = _liftLock2Since < 0f ? float.MaxValue : _liftLock2Since;
                return t1 <= t2 ? 1 : 2;
            }
            if (one) return 1;
            if (two) return 2;
            return 1;
        }

        /// <summary>
        /// 给「去提升机旁边等」挑一个落点：从该提升机出发按格距做广度优先，
        /// 取第一个「本车现在就能合法开进去、又不在交通区/端口上占道」的格子。
        /// （1 号梯的列内格要令牌才进得去，所以它旁边最近的可停格通常是相邻列的同一排。）
        /// </summary>
        public RackNode PickLiftWaitCell(int which, CartAgent a, System.Func<RackNode, bool> allow = null)
        {
            if (_dir == null || a == null || a.Cart == null) return null;
            RackNode lift = which == 1 ? _dir.LiftNode : _dir.LiftNode2;
            if (lift == null) return null;

            var seen = new HashSet<RackNode>();
            var queue = new Queue<RackNode>();
            seen.Add(lift);
            queue.Enqueue(lift);
            int guard = 0;
            while (queue.Count > 0 && guard++ < 600)
            {
                RackNode n = queue.Dequeue();
                if (n != lift
                    && !InTrafficZone(n)                  // 别停在换轨排 / 井道里占死通道
                    && !IsLiftThroat(n)                   // 规则⑥：梯口 (3,2)/(8,2) 不许当等待点
                    && !_dir.IsPortNode(n)                // 别堵进出货口
                    && IsSpotFree(n, a.Level, a)          // 格子上没有别的车
                    && CanEnter(a, n)                     // 几何/单向/井道令牌都合规
                    && (allow == null || allow(n)))
                    return n;

                for (int i = 0; i < n.Neighbors.Count; i++)
                {
                    RackNode m = n.Neighbors[i];
                    if (m != null && !seen.Contains(m)) { seen.Add(m); queue.Enqueue(m); }
                }
            }
            return null;
        }

        public string DescribeLiftState(int which)
        {
            if (_dir == null) return which + " 号梯：无";
            RackLift lift = which == 1 ? _dir.Lift : _dir.Lift2;
            CartAgent owner = which == 1 ? _liftLock1 : _liftLock2;
            if (lift == null || lift.Carriage == null) return which + " 号梯未建";
            return string.Format("{0} 号梯在 {1} 层{2}{3}", which, lift.CurrentLevel,
                lift.IsMoving ? "（升降中）" : "",
                owner != null ? "，被 " + owner.Index + " 号车锁定" : "，空闲");
        }

        /// <summary>规则③：空闲（没被任何车锁着）就回 1 层。由 ShuttleDirector.Update 每帧调用。</summary>
        public void TickLiftIdleReturn()
        {
            if (_dir == null) return;
            if (_liftLock1 == null && !_liftHome1 && _dir.Lift != null
                && !_dir.Lift.IsMoving && _dir.Lift.CurrentLevel != 1)
            {
                _liftHome1 = true;
                _dir.StartCoroutine(ReturnLiftHome(1));
            }
            if (_liftLock2 == null && !_liftHome2 && _dir.Lift2 != null
                && !_dir.Lift2.IsMoving && _dir.Lift2.CurrentLevel != 1)
            {
                _liftHome2 = true;
                _dir.StartCoroutine(ReturnLiftHome(2));
            }
        }

        IEnumerator ReturnLiftHome(int which)
        {
            RackLift lift = which == 1 ? _dir.Lift : _dir.Lift2;
            try
            {
                if (lift != null && !lift.IsMoving && lift.CurrentLevel != 1)
                {
                    SimLog.Write("CartTraffic", "【提升机回一层】" + which + " 号梯（" + lift.CurrentLevel + " 层）空闲，按规则回 1 层。");
                    yield return lift.MoveToLevel(1);
                }
            }
            finally
            {
                if (which == 1) _liftHome1 = false; else _liftHome2 = false;
            }
        }

        public bool HasSecondLift { get { return _dir != null && _dir.Lift2 != null && _dir.LiftNode2 != null; } }
        public CartAgent Lift2Owner { get { return _lift2Owner; } }
        public bool HoldsLift2(CartAgent a) { return a != null && _lift2Owner == a; }

        public int Lift2QueueAhead(CartAgent a)
        {
            int i = _lift2Queue.IndexOf(a);
            return i < 0 ? _lift2Queue.Count : i;
        }

        public void DequeueLift2(CartAgent a) { _lift2Queue.Remove(a); }

        /// <summary>这台车习惯走哪条换轨排（1 号 / 3 号车走 P1，2 号车走 P2，把两条排分开用）</summary>
        public int PreferredRow(CartAgent a)
        {
            return (a != null && a.Index % 2 == 0) ? SlotRow2 : SlotRow1;
        }

        /// <summary>
        /// 路径代价里的"拥堵附加项"：换轨排被别人占着就加一大笔，让寻路自己绕到另一条排去。
        /// 两台车都空时按单双号分排，避免三台车全挤在离端口更近的 P1 上排队。
        /// </summary>
        public float RowPenalty(CartAgent a, RackNode n)
        {
            if (a == null || n == null || n.Kind != RackNodeKind.Transverse) return 0f;

            int slot = SlotOf(n);
            float penalty = 0f;

            CartAgent owner = ZoneOwnerByKey(ZoneKey(a.Level, slot));
            if (owner != null && owner != a) penalty += 30f;      // 这条排正被别人用着

            if (slot != PreferredRow(a)) penalty += 8f;           // 轻微偏向自己那条排
            return penalty;
        }

        /// <summary>
        /// 挑一台提升机：按"到井道的距离 + 排队长度折算的时间 + 是否正被占用"估耗时，取小的。
        /// 两台都空时就是就近原则；一台前面排着两三台车时，哪怕绕远也会选另一台。
        /// </summary>
        public bool ShouldUseSecondLift(CartAgent a, int destLevel)
        {
            if (!HasSecondLift || a == null || a.Cart == null || a.Cart.CurrentNode == null) return false;

            float d1 = Vector3.Distance(a.Cart.CurrentNode.Pos, _dir.LiftNode.Pos)
                       + LiftQueuePosition(a) * 6f + (_liftOwner != null ? 8f : 0f);
            float d2 = Vector3.Distance(a.Cart.CurrentNode.Pos, _dir.LiftNode2.Pos)
                       + Lift2QueueAhead(a) * 6f + (_lift2Owner != null ? 8f : 0f);
            return d2 < d1;
        }

        /// <summary>第二台提升机的排队（先来先服务）</summary>
        public IEnumerator WaitForLift2(CartAgent a, int destLevel)
        {
            if (!HasSecondLift) yield break;
            if (_lift2Owner == a) yield break;

            if (!_lift2Queue.Contains(a)) _lift2Queue.Add(a);
            bool logged = false;
            float waited = 0f;

            while (true)
            {
                a.WaitingForLift = true;
                a.LastMoveTime = Time.time;        // 排队不算卡死，别被 75 秒兜底传送走

                bool head = _lift2Queue.Count > 0 && _lift2Queue[0] == a;
                if (_lift2Owner == null && head)
                {
                    _lift2Owner = a;
                    _lift2GrantTime = Time.time;
                    _lift2Queue.Remove(a);
                    a.WaitingForLift = false;
                    a.Waiting = 0f;
                    SimLog.Write("CartTraffic", string.Format(
                        "【提升机放行】{0} 号车走二号提升机：{1} 层 → {2} 层{3}",
                        a.Index, a.Level, destLevel,
                        waited > 0.2f ? "（排队 " + waited.ToString("F1") + " 秒）" : ""));
                    yield break;
                }

                if (!logged)
                {
                    logged = true;
                    LiftWaitCount++;
                    a.Status = "等二号提升机：" + (_lift2Owner != null ? _lift2Owner.Index + " 号车正在使用" : "排队中");
                    SimLog.Write("CartTraffic", string.Format(
                        "【提升机排队】{0} 号车（{1} 层 → {2} 层）等二号提升机：{3}",
                        a.Index, a.Level, destLevel,
                        _lift2Owner != null ? _lift2Owner.Index + " 号车正在使用" : "前面还有 " + Lift2QueueAhead(a) + " 台"));
                }

                waited += PollInterval;
                a.Waiting += PollInterval;
                yield return PollWait;
            }
        }

        public void ReleaseLift2(CartAgent a)
        {
            if (_lift2Owner != a) return;
            RackNode n = a.Cart != null ? a.Cart.CurrentNode : null;
            if (n != null && n == _dir.LiftNode2) return;     // 还在轿厢里
            _lift2Owner = null;
            _lift2GrantTime = 0f;
            DequeueLift2(a);
        }

        public void ForceReleaseLift2(CartAgent a)
        {
            if (_lift2Owner != a) return;
            _lift2Owner = null;
            _lift2GrantTime = 0f;
            DequeueLift2(a);
        }

        public IEnumerator BringCarriageTo2(int level)
        {
            RackLift l = _dir != null ? _dir.Lift2 : null;
            if (l == null || l.Carriage == null) yield break;
            while (_liftHome2) yield return PollWait;
            if (l.CurrentLevel == level && !l.IsMoving) yield break;

            RackNode liftNode2 = _dir != null ? _dir.LiftNode2 : null;
            float waited = 0f;
            while (CarriagePathBlocked(liftNode2, l.CurrentLevel, level))
            {
                waited += PollInterval;
                if (waited > 8f)
                {
                    SimLog.Warn("CartTraffic", "二号提升机轿厢路径上有车停在它的单元格里超过 8 秒，仍强行升降。");
                    break;
                }
                yield return PollWait;
            }

            yield return l.MoveToLevel(level);
        }

        /// <summary>离开二号提升机时挑一个可用的邻格（顺手锁住）</summary>
        public RackNode PickExitNear(RackNode lift, CartAgent a, RackNode avoid)
        {
            if (lift == null) return null;
            RackNode best = null;
            int bestScore = int.MinValue;
            for (int i = 0; i < lift.Neighbors.Count; i++)
            {
                RackNode nb = lift.Neighbors[i];
                if (nb == avoid) continue;
                if (!IsFreeForExit(nb, a.Level, a)) continue;

                int score = 0;
                if (nb.Neighbors.Count > 1) score += 2;
                if (!_dir.IsPortNode(nb)) score += 1;
                if (score > bestScore) { bestScore = score; best = nb; }
            }
            if (best == null) return null;

            ClaimCell(a, best);
            return best;
        }

        // ==================================================================
        // 空闲停放
        // ==================================================================
        /// <summary>找最近的“好停车位”：不在端口、不在提升机列、不在 B=0/B=1 通道上</summary>
        public RackNode FindParkingSpot(CartAgent a)
        {
            RackNode start = a.Cart != null ? a.Cart.CurrentNode : null;
            if (start == null) return null;

            var visited = new HashSet<RackNode>();
            var frontier = new List<RackNode>();
            visited.Add(start);
            frontier.Add(start);

            RackNode fallback = null;

            for (int depth = 0; depth < 6 && frontier.Count > 0; depth++)
            {
                var next = new List<RackNode>();
                for (int i = 0; i < frontier.Count; i++)
                {
                    RackNode n = frontier[i];
                    if (depth > 0 && IsGoodParking(n, a.Level)) return n;

                    for (int j = 0; j < n.Neighbors.Count; j++)
                    {
                        RackNode nb = n.Neighbors[j];
                        if (visited.Contains(nb)) continue;
                        // 提升机单元格可以【路过】（它是列的进出通道），但不能当停车位
                        if (!IsSpotFree(nb, a.Level, a)) continue;

                        visited.Add(nb);
                        next.Add(nb);
                        if (fallback == null && !InLiftColumn(nb) && !IsLiftThroat(nb)) fallback = nb;
                    }
                }
                frontier = next;
            }
            return fallback;
        }

        bool IsGoodParking(RackNode n, int level)
        {
            if (n.Kind != RackNodeKind.Longitudinal) return false;
            if (n.A == _dir.liftCell.x) return false;      // 提升机列留给作业
            if (n.B <= 1) return false;                    // 端口 / 换轨通道不占
            if (_grid != null && _grid.IsPortCorridor(n)) return false;   // 端口死胡同的唯一通道
            if (IsLiftThroat(n)) return false;             // 规则⑥：梯口不许停车堵着
            if (_dir.IsPortNode(n)) return false;
            // 不要停在已存货位下面：托盘底面 0.160、车壳顶面 0.130、放货台收起 0.150，
            // 只有 1 cm 余量；而且停进去以后，取货/避让都会被这格卡住。
            if (_dir.Logistics != null && _dir.Logistics.IsBlockedByStoredCargo(n, level)) return false;
            return true;
        }

        // ==================================================================
        // 卡死兜底：任何车“20 秒没能换格”就先给它绝对优先权；
        // 45 秒还动不了（说明真的互锁了）就把它挪到最近的空位继续干活。
        // 正常情况不会触发，只是保证演示永远不会彻底卡死。
        // ==================================================================
        public const float StuckGivePriority = 20f;
        public const float StuckRelocate = 75f;

        /// <summary>
        /// 同一条换轨排上只允许一台车。万一出现两台（兜底传送 / 历史遗留），
        /// 把路权低的那台标记成"必须离开排"，由它自己开到纵向支线去。
        /// </summary>
        /// <summary>
        /// 同一条排上的两台车是不是“真冲突”。调度器模式下同向跟车是允许的，
        /// 只有方向相反（逆行/对向）或者两台都已经 1.5 秒没动（互相顶住）才算冲突。
        /// </summary>
        bool RowConflict(List<CartAgent> row)
        {
            if (row == null || row.Count < 2) return false;

            int dir0 = 0;
            for (int i = 0; i < row.Count; i++)
            {
                int d = RowHeading(row[i]);
                if (d == 0) continue;
                if (dir0 == 0) { dir0 = d; continue; }
                if (d != dir0) return true;          // 有车在逆行
            }

            float newest = 0f;
            for (int i = 0; i < row.Count; i++)
                if (row[i] != null) newest = Mathf.Max(newest, row[i].LastMoveTime);
            return Time.time - newest > 1.5f;        // 都停着不动 = 顶住了
        }

        /// <summary>车在换轨排上当前的行进方向：+1 = A 增大，−1 = A 减小，0 = 未知/不在排上。</summary>
        int RowHeading(CartAgent c)
        {
            if (c == null || c.Cart == null) return 0;
            RackNode from = c.Cart.CurrentNode;
            RackNode to = c.NextNode;
            if (from == null || to == null) return 0;
            if (from.Kind != RackNodeKind.Transverse || to.Kind != RackNodeKind.Transverse) return 0;
            int step = to.A - from.A;
            if (step > 0) return 1;
            if (step < 0) return -1;
            return 0;
        }

        void ResolveRowConflicts()
        {
            // ★ 按【层】分组：换轨排每层一条，6 层的一台车和 1 层的一台车不算在同一条排上
            var byRow = new Dictionary<int, List<CartAgent>>();
            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent c = _carts[i];
                if (c == null || c.Cart == null) continue;
                RackNode n = c.Cart.CurrentNode;
                if (n == null || n.Kind != RackNodeKind.Transverse) continue;

                int key = n.P * 100 + Mathf.Clamp(c.Level, 0, 99);
                List<CartAgent> l;
                if (!byRow.TryGetValue(key, out l)) { l = new List<CartAgent>(); byRow[key] = l; }
                l.Add(c);
            }

            foreach (var kv in byRow)
            {
                if (kv.Value.Count < 2) continue;

                // ★ 调度器开着时，同一条排上允许“同向跟车”（以前 RowBusyFor 整排独占才禁止）。
                //   所以这里不能一看到两台车就判冲突，否则每 tick 都会挑一台当受害者：
                //   1 号车在旧版就因为这条被判“必须让路”而退无可退，9 秒空转 80 次后放弃任务，
                //   同一件货连撤 3 次（2026-11-26 23:48 那次的现场）。
                if (SchedOn && !RowConflict(kv.Value)) continue;

                CartAgent victim = null;
                for (int i = 0; i < kv.Value.Count; i++)
                {
                    CartAgent c = kv.Value[i];
                    if (c == null || _liftOwner == c) continue;
                    if (victim == null || RightOfWay(c) < RightOfWay(victim)) victim = c;
                }
                if (victim == null) continue;

                // ★ 同一次判决不要每个 tick 续期：续期会让被判让行的车永远处于“该我让”的状态。
                if (victim.MustYieldUntil > Time.time) continue;

                victim.MustYieldUntil = Mathf.Max(victim.MustYieldUntil, Time.time + 2f);
                victim.PathDirty = true;

                // 站在交叉口上又没列独占权的话，先把列独占权补给它，否则它出不去
                if (InLiftColumn(victim.OccNode) && _liftOwner == null)
                {
                    _liftOwner = victim;
                    _shaftGrantTime = Time.time;
                }
            }
        }

        public void TickLiveness()
        {
            float now = Time.time;

            PurgeStaleClaims();

            // 交通区锁兜底：某一层被占着太久又不动就强行收回（正常不会触发）
            if (_zoneByLevel.Count > 0)
            {
                var zoneKeys = new List<int>(_zoneByLevel.Keys);
                for (int zi = 0; zi < zoneKeys.Count; zi++)
                {
                    int zk = zoneKeys[zi];
                    int lv0 = ZoneLevelOf(zk);
                    CartAgent zo;
                    if (!_zoneByLevel.TryGetValue(zk, out zo) || zo == null)
                    { _zoneByLevel.Remove(zk); _zoneSinceByLevel.Remove(zk); continue; }

                    bool moving = zo.Cart != null && (now - zo.LastMoveTime) < 25f;
                    if (moving) { _zoneSinceByLevel[zk] = now; continue; }

                    float since;
                    if (_zoneSinceByLevel.TryGetValue(zk, out since) && since > 0f && now - since > ZoneLeaseTime)
                    {
                        SimLog.Warn("CartTraffic", string.Format(
                            "【交通区兜底】{0} 号车占着第 {1} 层的{2} {3:F0} 秒没动，强行收回。",
                            zo.Index, lv0, ZoneSlotName(ZoneSlotOf(zk)), now - since));
                        _zoneByLevel.Remove(zk);
                        _zoneSinceByLevel.Remove(zk);
                    }
                }
            }

            ResolveRowConflicts();

            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent c = _carts[i];
                if (c == null || c.Cart == null || c.Cart.CurrentNode == null) continue;
                if (c.Cart.CurrentNode == _dir.LiftNode) continue;      // 轿厢里不动它

                // 锁泄漏兜底（长时间拿着不动才收回）
                ReleaseColumnIfLeft(c);

                // 反过来：人已经在井道里但锁不在它手上 → 补给它（否则它开不出去，整条通道锁死）
                if (InLiftColumn(c.OccNode) && _liftOwner == null)
                {
                    _liftOwner = c;
                    _shaftGrantTime = now;
                    c.ShaftVisited = true;
                }

                // 说明（留给后续）：曾尝试"把在等和卡住分开"来处理这里的误报，实测**无效** ——
                //   等待中的车 Status 是 "入库：去端口X取货"（由 CartAgent 设置），
                //   不是 "等交通区"，所以按 Status 前缀过滤抓不到。
                //   要真正区分，需要在 WaitForStep 里维护一个"正在等"的显式标志。
                // 详见 09-待办事项.md 的 P1。
                float idle = now - c.LastMoveTime;
                // 卡在"这一步怎么都走不完"→ 让这一步收尾（不杀协程，否则父协程永远不恢复）
                if (c.Cart.IsBusy && Time.time - c.Cart.busySince > 15f)
                {
                    c.Cart.AbortMove();
                    SimLog.Warn("CartTraffic", string.Format(
                        "{0} 号车在 {1} 处移动了 {2:F0} 秒还没走完（{3}）→ 强制收尾这一步。",
                        c.Index, c.Cart.CurrentNode, Time.time - c.Cart.busySince, c.Cart.busyBy));
                    c.LastMoveTime = now;
                    continue;
                }

                // ★ 正在排队等提升机 = 合理等待，不是卡死。
                //   以前这里把它当"75 秒没动"直接传送走，结果把排队中的车从端口挪到别的列，
                //   任务直接废掉、还得重新排队（实测每台车白丢 60~110 秒）。
                if (c.WaitingForLift)
                {
                    // ★ 停在换轨排节点上等提升机的车，把整条换轨排的锁交回去。
                    //   它并没有在沿排行驶，只是借交叉口站着；抓着锁会让同层另一台车
                    //   想换列时被"一台停着的车"挡到 20 秒超时（实测超时 20 次、完成只剩 5）。
                    //   真正防撞靠的是格子预约（含交叉口预约），不是这条排锁。
                    RackNode curW = c.Cart != null ? c.Cart.CurrentNode : null;
                    if (curW != null && curW.Kind == RackNodeKind.Transverse && ZoneHeldBy(c))
                        ReleaseZone(c);

                    c.LastMoveTime = now;
                    continue;
                }

                if (idle < StuckGivePriority) continue;

                if (idle < StuckRelocate)
                {
                    if (c.BoostUntil < now)
                    {
                        c.BoostUntil = now + 12f;
                        SimLog.Warn("CartTraffic", string.Format(
                            "{0} 号车在 {1} 已 {2:F0} 秒没能换格 → 临时提权，让其它车先退开。\n车况：{3}",
                            c.Index, c.Cart.CurrentNode, idle, DescribeFleet()));
                    }
                    continue;
                }

                RackNode spot = FindFreeSpotNear(c);
                if (spot == null) { c.LastMoveTime = now; continue; }

                RackNode from = c.Cart.CurrentNode;
                RelocateCount++;
                SimLog.Warn("CartTraffic", string.Format(
                    "【交通兜底】{0} 号车已 {1:F0} 秒无法移动，从 {2} 挪到 {3} 继续作业。",
                    c.Index, idle, from, spot));

                if (c.OccNode != null)
                {
                    long ok = Key(c.OccNode, c.OccLevel);
                    CartAgent o;
                    if (_occupied.TryGetValue(ok, out o) && o == c) _occupied.Remove(ok);
                }
                ReleaseStepReservations(c);
                ForceReleaseLift(c);

                c.Cart.TeleportTo(spot);
                c.OccNode = spot;
                c.OccLevel = c.Level;
                _occupied[Key(spot, c.Level)] = c;
                if (InLiftColumn(spot))
                {
                    _liftOwner = c;
                    _shaftGrantTime = now;
                }

                c.PathDirty = true;
                c.YieldNode = null;
                c.YieldBlocker = null;
                c.NextNode = null;
                c.MutualSince = 0f;
                c.BoostUntil = 0f;
                c.LastMoveTime = now;
            }

            // 全局判决（每帧都做，成本极低：只有几台车）
            ResolveWaitForCycles(now);
            CheckBodyOverlaps(now);
        }

        // ==================================================================
        // 等待图（Wait-For Graph）：谁在等谁
        //
        // 之前的做法是两两比较优先级、互相退让 —— 这是**局部**判断，会来回拉锯。
        // 这里改成全局判断：把"我在等谁"连成有向图，顺着走一定能撞到环；
        // 环持续 2 秒没解开，就按路权挑一台车强制让路（一次判决，不再反复试探）。
        // ==================================================================
        readonly Dictionary<CartAgent, CartAgent> _waitEdge = new Dictionary<CartAgent, CartAgent>();
        readonly Dictionary<string, float> _cycleSince = new Dictionary<string, float>();

        /// <summary>这台车的"下一步"被谁挡住了（含提升机 / 提升机列两把锁、以及排队顺序）</summary>
        CartAgent WaiterBlocker(CartAgent a)
        {
            if (a == null || a.Cart == null) return null;

            RackNode next = a.NextNode;
            if (next != null)
            {
                CartAgent b = BlockerOf(next, a.Level, a);
                if (b != null && b != a) return b;
                if (WantsColumn(next) && _liftOwner != null && _liftOwner != a) return _liftOwner;
                if (next == _dir.LiftNode && _liftOwner != null && _liftOwner != a) return _liftOwner;
                if (next.Kind == RackNodeKind.Transverse && RowBusyFor(a, next.P)) return RowOccupant(next.P, a.Level);
                if (InTrafficZone(next) && ZoneHeldByOther(a, next)) return ZoneOwnerAt(a.Level, next);
            }
            if (a.WaitingForLift && _liftOwner != null && _liftOwner != a) return _liftOwner;
            // 注意：**不能**把"排在车队里等"当成等待边。
            // 队列是 FIFO、且一次只放行一台，"我排在 X 后面"不会被 X 反过来等，
            // 把它算进等待图只会制造假环（实测每 6 秒误判一次、白白强制让路）。
            return null;
        }

        void ResolveWaitForCycles(float now)
        {
            _waitEdge.Clear();
            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent c = _carts[i];
                if (c == null || c.Cart == null) continue;
                CartAgent b = WaiterBlocker(c);
                if (b != null) _waitEdge[c] = b;
            }

            var seen = new HashSet<CartAgent>();
            foreach (var start in new List<CartAgent>(_waitEdge.Keys))
            {
                if (seen.Contains(start)) continue;

                var path = new List<CartAgent>();
                var indexInPath = new Dictionary<CartAgent, int>();
                CartAgent cur = start;

                while (cur != null && !seen.Contains(cur))
                {
                    int dup;
                    if (indexInPath.TryGetValue(cur, out dup))
                    {
                        var cycle = path.GetRange(dup, path.Count - dup);
                        HandleWaitCycle(cycle, now);
                        break;
                    }
                    indexInPath[cur] = path.Count;
                    path.Add(cur);

                    CartAgent nxt;
                    cur = _waitEdge.TryGetValue(cur, out nxt) ? nxt : null;
                }

                for (int i = 0; i < path.Count; i++) seen.Add(path[i]);
            }

            var stale = new List<string>();
            foreach (var kv in _cycleSince)
                if (now - kv.Value > 30f) stale.Add(kv.Key);
            for (int i = 0; i < stale.Count; i++) _cycleSince.Remove(stale[i]);
        }

        void HandleWaitCycle(List<CartAgent> cycle, float now)
        {
            if (cycle == null || cycle.Count < 2) return;

            var ids = new List<int>();
            for (int i = 0; i < cycle.Count; i++) ids.Add(cycle[i].Index);
            ids.Sort();
            var sig = new System.Text.StringBuilder("cycle");
            for (int i = 0; i < ids.Count; i++) sig.Append('_').Append(ids[i]);
            string key = sig.ToString();

            float since;
            if (!_cycleSince.TryGetValue(key, out since))
            {
                _cycleSince[key] = now;
                return;                     // 刚出现，先给它自己解开的机会
            }
            if (now - since < CycleResolveDelay) return;

            // 已经在瓶颈里办事的车不能当让路者（半途放弃会造成数据/位置异常）
            CartAgent victim = null;
            for (int i = 0; i < cycle.Count; i++)
            {
                CartAgent c = cycle[i];
                if (c == null) continue;
                if (_liftOwner == c) continue;
                if (victim == null || RightOfWay(c) < RightOfWay(victim)) victim = c;
            }
            if (victim == null) return;
            if (victim.MustYieldUntil > now) return;       // 已经在让了，别刷屏

            victim.MustYieldUntil = now + CycleYieldTime;
            victim.PathDirty = true;
            victim.YieldNode = null;
            victim.YieldBlocker = null;
            victim.MutualSince = 0f;
            victim.NoRevisitNode = null;
            victim.NoRevisitUntil = 0f;

            // 它如果拿着井道锁却还没真进去，就把锁放掉，让真正要用的人走
            if (_liftOwner == victim && !NeedsShaft(victim.OccNode))
                ForceReleaseLift(victim);

            CycleBreakCount++;
            _cycleSince[key] = now;

            var names = new System.Text.StringBuilder();
            for (int i = 0; i < cycle.Count; i++)
            {
                if (i > 0) names.Append(" → ");
                names.Append(cycle[i].Index).Append(" 号车");
            }
            SimLog.Warn("CartTraffic", string.Format(
                "【等待图成环】{0} →（回到起点）。环上持续 {1:F0} 秒，按路权判 {2} 号车强制让路 {3:F0} 秒。",
                names, now - since, victim.Index, CycleYieldTime));
        }

        // ==================================================================
        // 体积重合自检（OBB，俯视投影的分离轴判定）
        //
        // 用有向矩形而不是世界 AABB：车体有 ~0.7° 倾角、还会随货架朝向变化，
        // AABB 会虚胖，既可能误报也可能漏报。这里按每台车自己的局部轴做 SAT，
        // 发现真的相交就报警（只报警，不改行为，避免诊断本身影响调度）。
        // ==================================================================
        float _nextOverlapCheck;
        readonly HashSet<string> _overlapReported = new HashSet<string>();

        void CheckBodyOverlaps(float now)
        {
            if (now < _nextOverlapCheck) return;
            _nextOverlapCheck = now + 0.4f;

            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent a = _carts[i];
                if (a == null || a.Cart == null) continue;

                for (int j = i + 1; j < _carts.Count; j++)
                {
                    CartAgent b = _carts[j];
                    if (b == null || b.Cart == null) continue;
                    if (a.Cart.Level != b.Cart.Level) continue;

                    float depth;
                    if (!BodyOverlap(a.Cart.transform, b.Cart.transform, out depth)) continue;

                    string pairKey = a.Index + "<" + b.Index;
                    if (!_overlapReported.Add(pairKey)) continue;

                    SimLog.Warn("CartTraffic", string.Format(
                        "【体积重合】{0} 号车({1}) 与 {2} 号车({3}) 第 {4} 层车身相交 {5:F3} m —— 请把这句话发给开发者。 诊断：A 世界坐标 {6} 忙碌={7}；B 世界坐标 {8} 忙碌={9}；两车中心距 {10:F2}",
                        a.Index, a.Cart.CurrentNode, b.Index, b.Cart.CurrentNode, a.Level, depth,
                        a.Cart.transform.position.ToString("F3"), a.Cart.IsBusy,
                        b.Cart.transform.position.ToString("F3"), b.Cart.IsBusy,
                        Vector2.Distance(new Vector2(a.Cart.transform.position.x - b.Cart.transform.position.x,
                                                     a.Cart.transform.position.z - b.Cart.transform.position.z),
                                         Vector2.zero)));
                }
            }

            // 车分开了就允许以后再报一次
            var clear = new List<string>();
            foreach (var pair in _overlapReported)
            {
                string[] parts = pair.Split('<');
                CartAgent a = FindByIndex(parts[0]);
                CartAgent b = FindByIndex(parts[1]);
                float depth;
                if (a == null || b == null || a.Cart == null || b.Cart == null
                    || !BodyOverlap(a.Cart.transform, b.Cart.transform, out depth))
                    clear.Add(pair);
            }
            for (int i = 0; i < clear.Count; i++) _overlapReported.Remove(clear[i]);
        }

        CartAgent FindByIndex(string s)
        {
            int idx;
            if (!int.TryParse(s, out idx)) return null;
            for (int i = 0; i < _carts.Count; i++)
                if (_carts[i] != null && _carts[i].Index == idx) return _carts[i];
            return null;
        }

        /// <summary>两台车的车体朝向矩形在俯视图上是否相交（SAT），并给出最小穿透深度</summary>
        static bool BodyOverlap(Transform ta, Transform tb, out float depth)
        {
            depth = 0f;

            Vector2 ca, axA, azA; float hax, haz;
            Vector2 cb, axB, azB; float hbx, hbz;

            if (!Footprint(ta, out ca, out axA, out azA, out hax, out haz)) return false;
            if (!Footprint(tb, out cb, out axB, out azB, out hbx, out hbz)) return false;

            Vector2[] axes = { axA, azA, axB, azB };
            float minDepth = float.MaxValue;

            for (int i = 0; i < axes.Length; i++)
            {
                Vector2 ax = axes[i];
                float dist = Mathf.Abs(Vector2.Dot(cb - ca, ax));
                float ra = hax * Mathf.Abs(Vector2.Dot(axA, ax)) + haz * Mathf.Abs(Vector2.Dot(azA, ax));
                float rb = hbx * Mathf.Abs(Vector2.Dot(axB, ax)) + hbz * Mathf.Abs(Vector2.Dot(azB, ax));
                float overlap = ra + rb - dist;
                if (overlap <= 0f) return false;          // 找到分离轴
                if (overlap < minDepth) minDepth = overlap;
            }

            depth = minDepth;
            return true;
        }

        /// <summary>
        /// 取一台车在俯视图上的朝向矩形。
        /// 尺寸直接取 CartRig 的设计值（车壳 + 两侧车轮），**不要**用渲染器世界 AABB 反算 ——
        /// 车体有 1° 左右的倾角时，世界 AABB 的角点变换回局部会把盒子放大 1~2 cm，
        /// 相邻两格看起来就"相交"了（实测出现过 0.013 m 的假报警）。
        /// </summary>
        static bool Footprint(Transform t, out Vector2 center, out Vector2 axX, out Vector2 axZ,
                              out float halfX, out float halfZ)
        {
            center = Vector2.zero;
            axX = Vector2.right;
            axZ = Vector2.up;
            halfX = halfZ = 0f;

            if (t == null) return false;

            CartRig rig = t.GetComponent<CartRig>();
            if (rig == null) return false;

            halfX = 0.5f * (rig.bodyWidth + 2f * rig.WheelWidthLong);
            halfZ = 0.5f * rig.bodyDepth;
            if (halfX <= 1e-4f || halfZ <= 1e-4f) return false;

            center = new Vector2(t.position.x, t.position.z);

            // 只取偏航：车体不会有横滚/俯仰到影响俯视投影的程度
            float yaw = t.eulerAngles.y * Mathf.Deg2Rad;
            axX = new Vector2(Mathf.Cos(yaw), -Mathf.Sin(yaw));
            axZ = new Vector2(Mathf.Sin(yaw), Mathf.Cos(yaw));
            return true;
        }

        /// <summary>这条纵向窄道里是否已经有别的车（窄道不能会车）</summary>
        bool ColumnHasOther(CartAgent self, int a)
        {
            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent c = _carts[i];
                if (c == null || c == self || c.Cart == null) continue;
                if (c.Level != self.Level) continue;
                RackNode n = c.Cart.CurrentNode;
                if (n == null || n.Kind != RackNodeKind.Longitudinal) continue;
                if (n.A == a) return true;
            }
            return false;
        }

        RackNode FindFreeSpotNear(CartAgent c)
        {
            // 先按"不挡别人路"的标准找；实在没有（比如整条道就这几格）再放宽。
            RackNode strict = FindFreeSpotNear(c, true);
            return strict != null ? strict : FindFreeSpotNear(c, false);
        }

        /// <summary>这一格是不是别的车正要走 / 正要去干活的地方（兜底传送别把车扔那儿）</summary>
        bool IsOnSomeoneElsesMind(CartAgent me, RackNode n)
        {
            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent o = _carts[i];
                if (o == null || o == me || o.Cart == null) continue;
                if (o.Level != me.Level) continue;
                if (o.NextNode == n) return true;                       // 它下一步就要进这一格
                if (o.Job != null && o.Job.cell == n) return true;      // 或者这一格就是它的作业格
            }
            return false;
        }

        RackNode FindFreeSpotNear(CartAgent c, bool avoidOthersPath)
        {
            RackNode start = c.Cart != null ? c.Cart.CurrentNode : null;
            if (start == null) return null;

            var visited = new HashSet<RackNode>();
            var frontier = new List<RackNode>();
            visited.Add(start);
            frontier.Add(start);

            for (int depth = 0; depth < 6 && frontier.Count > 0; depth++)
            {
                var next = new List<RackNode>();

                for (int i = 0; i < frontier.Count; i++)
                {
                    RackNode n = frontier[i];
                    for (int j = 0; j < n.Neighbors.Count; j++)
                    {
                        RackNode nb = n.Neighbors[j];
                        if (!visited.Add(nb)) continue;
                        next.Add(nb);

                        if (nb == _dir.LiftNode) continue;                 // 可以路过，但不能停
                        if (IsLiftThroat(nb)) continue;                     // 规则⑥：梯口不住车
                        if (c.Level > 1 && nb.Kind != RackNodeKind.Longitudinal) continue;
                        if (InTrafficZone(nb)) continue;                    // 交通区不当停车位
                        if (InLiftColumn(nb) && !CanEnterLiftColumn(c)) continue;
                        if (!IsSpotFree(nb, c.Level, c)) continue;

                        // 别被丢进"已经有车的纵向窄道"：那条道没法会车，
                        // 两台车一照面就是同列对向顶牛（兜底传送最容易制造这种局面）
                        if (nb.Kind == RackNodeKind.Longitudinal && ColumnHasOther(c, nb.A)) continue;

                        // 也别挪到别人正要走的那一格：2026-12-02 那次 4 号车被兜底传送
                        // 从 L(A2,B2) 挪到 L(A2,B1)，正好堵在 2 号车进端口的唯一通道上，
                        // 死结换了个位置继续存在。
                        if (avoidOthersPath && IsOnSomeoneElsesMind(c, nb)) continue;

                        // 端口死胡同（B=1/B=2）别进：挪进去等于把端口封了，救不了火还帮倒忙。
                        if (_grid != null && _grid.IsPortCorridor(nb)) continue;

                        return nb;
                    }
                }

                frontier = next;
            }
            return null;
        }

        // ==================================================================
        // ==================================================================
        // 状态面板用的几个小查询
        // ==================================================================
        /// <summary>一行说清"哪一层、哪条排、被几号车占着"。</summary>
        public string ZoneBrief()
        {
            if (_zoneByLevel.Count == 0) return "空闲";

            var sb = new System.Text.StringBuilder();
            bool first = true;
            foreach (var kv in _zoneByLevel)
            {
                if (!first) sb.Append("　");
                first = false;
                sb.AppendFormat("{0}层{1}={2}",
                    ZoneLevelOf(kv.Key), ZoneSlotName(ZoneSlotOf(kv.Key)),
                    kv.Value != null ? kv.Value.Index + "号" : "空");
            }
            return sb.ToString();
        }

        public int LiftQueueCount { get { return _liftQueue.Count; } }
        public int Lift2QueueCount { get { return _lift2Queue.Count; } }

        public string Dump()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("车位占用：");
            for (int i = 0; i < _carts.Count; i++)
            {
                CartAgent c = _carts[i];
                if (c == null) continue;
                sb.AppendFormat("\n  {0} 号车  {1} 第{2}层  优先级 {3}  下一步 {4}  {5}",
                    c.Index,
                    c.Cart != null && c.Cart.CurrentNode != null ? c.Cart.CurrentNode.ToString() : "?",
                    c.Level, Priority(c),
                    c.NextNode != null ? c.NextNode.ToString() : "-",
                    c.Status);
            }
            sb.Append("\n  提升机令牌：").Append(_liftOwner != null ? _liftOwner.Index + " 号车" : "空闲");
            sb.Append("　轿厢：第 ").Append(_lift != null ? _lift.CurrentLevel : 0).Append(" 层")
              .Append(_lift != null && _lift.IsMoving ? "（升降中）" : "");
            sb.Append("\n  井道（列+提升机）锁：").Append(_liftOwner != null ? _liftOwner.Index + " 号车" : "空闲");
            sb.Append("\n  交通区（换轨排/提升机列，按层）：");
            if (_zoneByLevel.Count == 0) sb.Append("空闲");
            else
            {
                bool first = true;
                foreach (var kv in _zoneByLevel)
                {
                    if (!first) sb.Append("　");
                    first = false;
                    sb.Append("第").Append(ZoneLevelOf(kv.Key)).Append("层").Append(ZoneSlotName(ZoneSlotOf(kv.Key)))
                      .Append("=").Append(kv.Value != null ? kv.Value.Index + " 号车" : "空闲");
                }
            }
            sb.Append("\n  排队车票：");
            if (_liftQueue.Count == 0) sb.Append("（空）");
            else for (int i = 0; i < _liftQueue.Count; i++)
                sb.Append(_liftQueue[i] != null ? _liftQueue[i].Index + "号" : "?").Append(' ');
            return sb.ToString();
        }
    }
}
