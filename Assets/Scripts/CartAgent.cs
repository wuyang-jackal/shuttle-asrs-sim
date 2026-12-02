using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace ShuttleRack
{
    /// <summary>
    /// 一台穿梭车的司机。
    ///
    /// 职责：
    ///   · 空闲时领任务（优先级由 CargoLogistics 决定），没任务就停到不挡路的地方；
    ///   · 领到任务后按 [取货口 → 提升机 → 货位] 或 [货位 → 提升机 → 出货口] 执行；
    ///   · 每走一格都先问 CartTraffic 要许可（空间预约），被挡住时按优先级让行或后退；
    ///   · 进提升机前先申请【井道锁】（提升机列 + 提升机 = 一个整体资源），
    ///     1 号端口在提升机外侧，所以"进 1 号口"会被当成一次完整的会话（进去 → 取/放货 → 再出来），
    ///     中途别的车插不进来。
    ///
    /// 两个"必须先申报再移动"的地方（对应 RMF 的设施协商思路）：
    ///   · 等井道锁要在换轨排【外面】等 —— 单车道上一停就把整条排占住；
    ///   · 拿到井道锁以后才穿过换轨排开进列里。
    /// </summary>
    [DisallowMultipleComponent]
    public class CartAgent : MonoBehaviour
    {
        [Header("编号与状态（只读）")]
        public int Index = 1;
        public ShuttleCart Cart;
        public int Level = 1;
        public CargoUnit Cargo;
        public CargoJob Job;
        public string Status = "初始化";
        public bool PathDirty;
        public bool YieldRequested;
        public bool Parked;
        public float Waiting;

        /// <summary>已经为哪台车让过哪一格（让过一次之后就排队，不再来回退）</summary>
        public RackNode YieldNode;
        public CartAgent YieldBlocker;
        /// <summary>最后一次“预定前方格子”的时间（超时会自动撤销）</summary>
        public float ReservedSince;
        /// <summary>正在排队等提升机（喉口优先权）</summary>
        public bool WaitingForLift;

        /// <summary>最后一次成功换格的时间（卡死兜底用）</summary>
        public float LastMoveTime;
        /// <summary>临时提高优先级的截止时间（卡死兜底用）</summary>
        public float BoostUntil;
        /// <summary>
        /// 提权序号：每次提权 +1。优先级里带上它，保证“最近刚提过权的车”排在最前面，
        /// 否则两台车同时提权时优先级打平，又互相等回去（第二刀的预约仲裁要靠这个破环）。
        /// </summary>
        public int BoostSeq;

        /// <summary>下一步想进的格子（交通管制用来判断“互相顶住”）</summary>
        public RackNode NextNode;
        /// <summary>和别人互相顶住的起始时间（用于超时后主动退开）</summary>
        public float MutualSince;
        /// <summary>当前“下一步”预约的格子键（换目标时用于释放旧预约）</summary>
        public long StepReserveKey;

        /// <summary>
        /// 沿列跨过换轨排节点时，额外预约中间那一格的键。
        /// 换轨排节点离 B3 只有 1.28 米，车体半长+半宽 1.22 米，
        /// 不预约的话两台车会"一格一台"地压在一起（实测每次 5 次穿模）。
        /// </summary>
        public long CrossReserveKey;

        /// <summary>
        /// 刚刚让出来的格子 + 冷却截止时间。冷却期内不再退回到那一格，
        /// 否则会出现"退一格 → 又开回去 → 再退一格"的来回踱步（就是肉眼看到的循环动作）。
        /// </summary>
        public RackNode NoRevisitNode;
        public float NoRevisitUntil;

        /// <summary>
        /// 给端口里那台车让过路的冷却截止时间。
        /// 实测不加冷却会出现两条规则互相蹬：刚为端口退上去，下一帧又被"别堵出口"退下来，
        /// 在 B1/B2/B3 之间反复跳（一次运行 20 次来回）。
        /// </summary>
        public float PortYieldUntil;

        /// <summary>
        /// 刚退让过的冷却截止时间。退让一次之后几秒内不再退让，只原地等 ——
        /// 否则会出现"退一格 → 又想走 → 再退一格"的两格来回踱步（实测一次运行让行 42 次）。
        /// </summary>
        public float YieldCooldownUntil;

        /// <summary>
        /// 等待图里被判定成"环上最该让路的那台"之后的强制让行截止时间。
        /// 期间它给所有人让路，别人不给它让路 —— 用一次全局判决替代局部反复拉锯。
        /// </summary>
        public float MustYieldUntil;

        /// <summary>本轮已经真的进过井道（拿到锁后还没进去时的保护判断）</summary>
        public bool ShaftVisited;

        [Header("交通管制位置记录（只读）")]
        public RackNode OccNode;
        public int OccLevel = 1;

        /// <summary>进 1 号端口时，井道锁要连目的地楼层一起申请（0 = 不换层）</summary>
        public int ThroatDestLevel;

        /// <summary>出提升机时优先落在哪个相邻格（任务目的地正好在提升机旁边时用）</summary>
        public RackNode ExitPrefer;

        /// <summary>
        /// 当前这一单必须走哪台提升机：0 = 1 号，1 = 2 号，-1 = 由调度自己挑。
        /// 来自 CargoJob.liftIndex（双提升机分区绑定：那半库区的货只从那台梯上下）。
        /// </summary>
        public int PreferLift = -1;
        /// <summary>最近一次换层实际用的是哪台提升机（1/2，0 = 还没用过）。用于核对分区绑定。</summary>
        public int LastLiftUsed;
        /// <summary>绑定的那台梯一时开不进去时，已经重试了几次（任务开始时清零）。</summary>
        int _bindRetry;
        /// <summary>在这之前不选二号提升机（进不去二号梯时用它退回一号梯，避免反复撞同一段死路）。</summary>
        float _skipLift2Until;

        ShuttleDirector _dir;
        RackGrid _grid;
        CartTraffic _traffic;
        CargoLogistics _logistics;
        bool _started;

        /// <summary>抢不到时间片时的轮询间隔（固定对象，避免每帧 new）</summary>
        static readonly WaitForSeconds ReservePollWait = new WaitForSeconds(0.12f);

        // ------------------------------------------------------------------
        // 掉头抑制：刚走过来的那一格，短时间内给一点额外代价。
        //
        // 每走一格都会重新 A*（拥堵代价每帧在变），当两条路线代价接近时，
        // 第一格会"这一帧选 A、下一帧选 B"，车就原地来回摆头（用户看到的
        // “没走到横向轨道又折返、走到一半又折返”就是这个）。
        // 只加代价、不禁止：真没别的路时 A* 照样会掉头。
        // ------------------------------------------------------------------
        RackNode _noUturnNode;
        float _noUturnUntil;
        const float NoUturnWindow = 2.5f;
        const float NoUturnBias = 6f;   // ≈ 5 格的距离代价

        public bool HasCargo { get { return Cargo != null; } }
        public bool IsWorking { get { return Job != null; } }

        // ==================================================================
        public void Init(ShuttleDirector dir, CartTraffic traffic, CargoLogistics logistics,
                         int index, ShuttleCart cart)
        {
            _dir = dir;
            _traffic = traffic;
            _logistics = logistics;
            _grid = dir.grid;
            Index = index;
            Cart = cart;
            Level = 1;
            OccLevel = 1;
        }

        void Start()
        {
            if (_started || _dir == null) return;
            _started = true;
            StartCoroutine(RunLoop());
        }

        // ==================================================================
        // 主循环
        // ==================================================================
        IEnumerator RunLoop()
        {
            yield return new WaitForSeconds(_dir.startDelay + (Index - 1) * 0.4f);

            while (true)
            {
                if (Job == null)
                {
                    Job = _logistics.ClaimBest(this);
                    if (Job == null)
                    {
                        yield return StartCoroutine(IdleRoutine());
                        continue;
                    }
                    Parked = false;
                }

                yield return StartCoroutine(ExecuteJob(Job));

                _logistics.Complete(Job, this);
                Job = null;
                PreferLift = -1;
                yield return new WaitForSeconds(_dir.pauseBetweenJobs);
            }
        }

        IEnumerator IdleRoutine()
        {
            // 提升机列是单通道、1 号端口是死胡同：闲下来必须先开出去，否则会把整条通道锁死
            if (_traffic.InLiftColumn(Cart.CurrentNode))
                yield return StartCoroutine(LeaveLiftColumn());

            if (YieldRequested || !Parked)
            {
                YieldRequested = false;
                RackNode spot = _traffic.FindParkingSpot(this);
                if (spot != null && spot != Cart.CurrentNode)
                {
                    Status = "空闲 → 停放到 " + spot;
                    yield return StartCoroutine(DriveTo(spot));
                }
                Parked = true;
            }

            Status = "空闲，等任务";

            float t = 0f;
            while (t < 1.0f)
            {
                t += Time.deltaTime;

                Job = _logistics.ClaimBest(this);
                if (Job != null) { Parked = false; yield break; }
                if (YieldRequested) { Parked = false; yield break; }

                yield return null;
            }
        }

        // ==================================================================
        // 执行任务
        // ==================================================================
        IEnumerator ExecuteJob(CargoJob job)
        {
            if (job == null) yield break;

            // 双提升机分区绑定：这一单在哪片库区，就只从那台提升机上下
            PreferLift = job.liftIndex;
            _bindRetry = 0;

            if (job.kind == JobKind.StoreIn)
            {
                Status = "入库：去" + job.port.Label + "取货";

                // ★ 取货口全在第 1 层（B=0 那几个端口）。车如果入库完停在高层的货位上，
                //   必须先下到 1 层再去端口。否则它会在 6 层的高度上"取 1 层的货"：
                //   货物挂上车时仍留在 1 层（世界坐标不变），看起来就是"货物在下面飘、
                //   车身模型不见了"，还会和端口上的新货穿模。
                if (Level != 1)
                {
                    Status = "入库：先回 1 层取货";
                    yield return StartCoroutine(LiftTo(1));
                    if (Level != 1)
                    {
                        yield return StartCoroutine(AbortJob(job, "回不到 1 层取货"));
                        yield break;
                    }
                }

                // 1 号端口在提升机外侧：一次井道会话里把目的地楼层一起带上（用于换层排队）
                ThroatDestLevel = _dir.NeedsLiftPass(job.port.node) ? job.level : 0;
                yield return StartCoroutine(DriveTo(job.port.node));
                ThroatDestLevel = 0;

                if (Cart.CurrentNode != job.port.node)
                {
                    yield return StartCoroutine(AbortJob(job, "到不了" + job.port.Label));
                    yield break;
                }

                yield return StartCoroutine(PickupFrom(job.port.node, 1, job.unit));
                _logistics.PickedFromPort(job.port, job.unit);

                yield return StartCoroutine(LiftTo(job.level, PreferLift));
                if (Level != job.level)
                {
                    yield return StartCoroutine(AbortJob(job, "换层失败（第 " + job.level + " 层）"));
                    yield break;
                }

                Status = "入库：送到 " + job.cell + " 第 " + job.level + " 层";
                if (InShaftLane(job.cell))
                {
                    yield return StartCoroutine(AbortJob(job, ShaftLaneWhy(job.cell)));
                    yield break;
                }
                yield return StartCoroutine(DriveTo(job.cell));
                if (Cart.CurrentNode != job.cell)
                {
                    yield return StartCoroutine(AbortJob(job, "到不了货位 " + job.cell));
                    yield break;
                }

                yield return StartCoroutine(DropTo(job.cell, job.level, job.unit));
                if (job.level > 1)
                    SimLog.Write("CartAgent", Index + " 号车入库落位 " + job.Describe()
                        + "，这次用的是 " + LastLiftUsed + " 号提升机。");

                // ★ 不再立刻回 1 层：全库只有一台提升机，每单多跑一趟空车回程，
                //   等于把提升机让给空车。留在这层等下一单，同层的活就不用再乘梯了。
                //   （需要下楼时 IdleRoutine 拿到别的层的单会自然再乘一次。）
            }
            else
            {
                yield return StartCoroutine(LiftTo(job.level, PreferLift));
                if (Level != job.level)
                {
                    yield return StartCoroutine(AbortJob(job, "换层失败（第 " + job.level + " 层）"));
                    yield break;
                }

                Status = "出库：去 " + job.cell + " 第 " + job.level + " 层取货";
                if (InShaftLane(job.cell))
                {
                    yield return StartCoroutine(AbortJob(job, ShaftLaneWhy(job.cell)));
                    yield break;
                }
                yield return StartCoroutine(DriveTo(job.cell));
                if (Cart.CurrentNode != job.cell)
                {
                    yield return StartCoroutine(AbortJob(job, "到不了货位 " + job.cell));
                    yield break;
                }

                yield return StartCoroutine(PickupFrom(job.cell, job.level, job.unit));
                if (job.level > 1)
                    SimLog.Write("CartAgent", Index + " 号车出库取货 " + job.Describe()
                        + "（上来用的是 " + LastLiftUsed + " 号提升机）");

                // 目的端口就在提升机旁边时，下到 1 层直接落在那个端口上，少跑一趟
                // 下行同样守分区绑定：右半边的货从 2 号梯下来，别横穿整个库区
                ExitPrefer = job.port.node;
                yield return StartCoroutine(LiftTo(1, PreferLift));
                ExitPrefer = null;

                Status = "出库：送到" + job.port.Label;
                yield return StartCoroutine(DriveTo(job.port.node));
                if (Cart.CurrentNode != job.port.node)
                {
                    yield return StartCoroutine(AbortJob(job, "到不了" + job.port.Label));
                    yield break;
                }

                yield return StartCoroutine(DropTo(job.port.node, 1, job.unit));
                _logistics.DeliveredToPort(job.port, job.unit);
            }

            // 任务结束必须离开提升机列（1 号端口在提升机外侧，是死胡同，
            // 停在里面会把整条通道锁死；闲下来的车也不该占着单通道）
            yield return StartCoroutine(LeaveLiftColumn());
        }

        /// <summary>如果在提升机列里，就先退到换轨排上再收工</summary>
        IEnumerator LeaveLiftColumn()
        {
            if (_traffic == null || Cart == null) yield break;
            if (!_traffic.InLiftColumn(Cart.CurrentNode)) yield break;

            Status = "收工：先退出提升机列";
            yield return StartCoroutine(TransitLiftZone(false));
        }

        IEnumerator AbortJob(CargoJob job, string why)
        {
            SimLog.Warn("CartAgent", Index + " 号车放弃任务：" + why + "（" + job.Describe() + "）");
            Status = "任务放弃：" + why;

            if (Cart.Rig != null && Cart.Rig.platformLift > 0.001f)
                yield return StartCoroutine(Cart.MovePlatformTo(0f));

            _traffic.ReleaseLift(this);
            _traffic.ForceReleaseLift2(this);
            _logistics.Abort(job, this);
            yield return null;
        }

        // ==================================================================
        // 行驶（逐格预约）
        // ==================================================================
        /// <summary>
        /// 走一格并登记占用。**必须确认真的到位了才登记** ——
        /// 否则占用表会记到没去过的格子上、还会刷新 LastMoveTime，
        /// 结果卡死兜底永远不触发（实测整支队永久卡住就是这么来的）。
        /// </summary>
        /// <summary>当前格除了「刚走过的那格」以外，还有没有别的能走的邻居（判断掉头是不是被逼的）。</summary>
        bool HasAlternativeStep(RackNode cur, RackNode back)
        {
            if (cur == null || _traffic == null) return false;
            int free = 0;
            for (int i = 0; i < cur.Neighbors.Count; i++)
            {
                RackNode nb = cur.Neighbors[i];
                if (nb == back || nb == _dir.LiftNode) continue;
                if (!_traffic.IsSpotFree(nb, Level, this)) continue;
                free++;
            }
            return free > 0;
        }

        /// <summary>记住刚离开的格子：短时间内回退要付额外代价（掉头抑制）。</summary>
        void NoteStep(RackNode from)
        {
            if (from == null) return;
            _noUturnNode = from;
            _noUturnUntil = Time.time + NoUturnWindow;
        }

        IEnumerator StepAndArrive(RackNode to)
        {
            RackNode from = Cart.CurrentNode;
            yield return StartCoroutine(Cart.StepTo(to));
            if (Cart.CurrentNode == to)
            {
                _traffic.OnArrived(this, from, to);
                NoteStep(from);
            }
        }

        /// <summary>寻路时的拥堵代价（换轨排被别人占着就绕开，见 CartTraffic.RowPenalty）</summary>
        float RowCost(RackNode n)
        {
            return _traffic != null ? _traffic.RowPenalty(this, n) : 0f;
        }

        /// <summary>
        /// 货位封锁：这一层里这个格子是不是已经放着货，且本车正驮着货（驮货时开进去会撞）。
        ///
        /// 注意「空车不算封锁」：这套仿真里托盘是坐在轨道上平面上的（轨道顶面 0.160），
        /// 而空车的车壳顶面只有 0.130、放货台收起后顶面 0.150 —— 空车是从托盘底下方
        /// 钻过去的，物理上不接触。只有驮着货时（放货台举升，托盘底面抬到 0.28 以上）
        /// 才会和货位上那摞托盘撞上。
        ///
        /// 早先把空车也一起封锁，等于把整条纵向通道当成墙：三台车全被挤到只有一条道的
        /// 换轨排上互相让路，最后死锁（日志里那串「等待图成环 / 等 T(P1,A4) 20 秒」）。
        /// </summary>
        bool CargoBlocked(RackNode n)
        {
            if (_logistics == null) return false;
            // ★ 只有「驮着货」的车才把存货格当墙。
            //   实测数据：空车车壳顶面 0.130、放货台收起顶面 0.150，托盘底面 0.160 ——
            //   空车确实能从托盘下方钻过去（差 1~3 cm），现实里也是这么过的。
            //   11/27 曾把空车也一起封掉，结果整列有货的巷道全不能走，
            //   120 仿真秒只完成 4 单（改动前的 1/3），还出现“车停在自己被判定受阻的格子上”的自锁。
            //   现在：行驶可以钻、停放不允许（IsGoodParking 已排除存货格）、避让不允许（Retreat 已排除）。
            if (Cargo == null) return false;
            if (_logistics.IsBlockedByStoredCargo(n, Level)) return true;
            // 驮着货时车身比格子宽（托盘 1.589 宽，格子间距 1.88，换轨点只有 0.53~1.16），
            // 光算"目标格有没有货"不够 —— 离旁边货位上的托盘太近也会蹭上，一起封掉。
            if (_logistics.TooCloseToStoredCargo(n, Level, 1.35f)) return true;
            return false;
        }

        /// <summary>
        /// 没令牌的车不许把提升机巷道当成普通通路。
        /// 以前 A* 不知道这条巷道要令牌，会规划一条"从换轨排拐进 L(A2,B5)"的路线，
        /// 车开到 T(P1,A2) 就再也进不去，于是被别的车一轮轮让行、在 A 区轨道上来回蹭
        /// （2026-11-27 00:19 那次 1 号车绕圈就是这么来的）。
        /// 例外：目标本身在巷道里，或者目标必须借道井道（1 号端口）——那两种情况由
        /// TransitLiftZone / 井道占用流程负责先拿令牌。
        /// </summary>
        bool ShaftLaneBlocked(RackNode n, bool laneNeeded)
        {
            if (laneNeeded) return false;
            if (!InShaftLane(n)) return false;
            return _traffic == null || !_traffic.CanEnterLiftColumn(this);
        }

        /// <summary>换轨排单向约束（交给调度器判；没有调度器时全放行）</summary>
        bool EdgeAllowed(RackNode from, RackNode to)
        {
            return _traffic == null || _traffic.EdgeAllowed(from, to);
        }

        /// <summary>
        /// 这个货位是不是落在提升机那条纵向巷道里。那条巷道必须持令牌才能进，
        /// 货摆进去就等于"取货＝占井道"，车会一直开不进去、在换轨排上来回让行。
        /// </summary>
        bool InShaftLane(RackNode n)
        {
            // B=0 不算巷道：那是库前区/站台排（现实里的输送线），谁都能开过去停靠。
            return n != null && _dir != null && n.Kind == RackNodeKind.Longitudinal
                   && n.A == _dir.liftCell.x && n.B >= 1;
        }

        string ShaftLaneWhy(RackNode cell)
        {
            return "货位 " + cell + " 落在提升机巷道里（该列不允许存货）。"
                 + "把工程根目录的 cargo-layout.txt 删掉再运行，会按新规则重新排布。";
        }

        /// <summary>这一格是不是被别的车停着（判断停车位冲突用）</summary>
        bool CartParkedByOther(RackNode n)
        {
            if (n == null || _dir == null || _dir.fleet == null) return false;
            for (int i = 0; i < _dir.fleet.Count; i++)
            {
                CartAgent o = _dir.fleet[i];
                if (o == null || o == this || o.Cart == null) continue;
                if (o.Level == Level && o.Cart.CurrentNode == n) return true;
            }
            return false;
        }

        /// <summary>
        /// ★ 第三刀：协同规划行驶。
        /// 一次规划出「格子 + 时间片」的整段路径，把这些时间片整段占下来，然后照着走。
        /// 因为同一格的同一时间片在规划层就被独占，运行期不需要让行 / 掉头 / 提权 ——
        /// 以前那些「让行 → 成环 → 提权 → 放弃任务」的拉锯在这条路上不会再出现。
        ///
        /// 只保留 CanEnter 作为最后一道物理闸门：井道独占、换轨排、孪生格这些
        /// 是真实车体的几何约束，规划层不知道（规划层只知道格子被谁占了）。
        /// 真被闸门挡下就整段重规划，等下一个时间片再来，不会卡死也不会放弃任务。
        /// </summary>
        IEnumerator DriveCoop(RackNode target, TrafficScheduler sched)
        {
            float startTime = Time.time;
            int replans = 0;
            int gateFails = 0;        // 连续被物理闸门挡下的次数（成功走一步就清零）
            string gateWhy = null;    // 第一次被挡下的原因，写进日志

            NextNode = null;     // 这一段重新起算，别留着上一次的目标格

            while (Cart.CurrentNode != target)
            {
                RackNode cur = Cart.CurrentNode;
                if (cur == null) yield break;

                // 停车位被别人先占了：直接收手，让空闲流程重新找位置。
                // 否则会一直朝同一个格重规划（两台空车抢一个车位时会来回打转）。
                if (Job == null && CartParkedByOther(target)) yield break;

                bool laneNeeded = InShaftLane(target) || (_dir != null && _dir.NeedsLiftPass(target));
                System.Func<RackNode, bool> stopBlocked = n => CargoBlocked(n) || ShaftLaneBlocked(n, laneNeeded);

                List<RackNode> cells;
                List<int> slots;
                if (!sched.TryPlanCoop(this, cur, target, Level, stopBlocked, RowCost, out cells, out slots)
                    || cells == null || cells.Count == 0)
                {
                    replans++;
                    // 兜底一：先往目标方向挪一格（部分路径），别原地死等。
                    RackNode step = sched.BestProgressStep(this, cur, target, Level);
                    // 兜底二：卡太久就随便挪开一格（优先待避格），把路让出来再重算。
                    // 卡住超过 3 秒就提前进入"让路"模式（原来一律 6 秒）。
                    if (step == null && (Time.time - startTime > 6f || Time.time - LastMoveTime > 3f))
                        step = sched.BestEscapeStep(this, cur, Level);

                    if (step != null && step != cur && _traffic.MayEnter(this, step))
                    {
                        yield return StartCoroutine(Cart.StepTo(step));
                        if (Cart.CurrentNode == step)
                        {
                            _traffic.OnArrived(this, cur, step);
                            NoteStep(cur);
                        }
                    }

                    if (replans == 1 || replans % 25 == 0)
                    {
                        // 顺带做一次「不含时间」的静态可达性判断：区分
                        // 「路被货物/单向堵死」（静态也不可达）和「只是这一会儿排不上时间片」。
                        bool staticOk = true;
                        if (replans % 25 == 0 && _grid != null)
                        {
                            List<RackNode> probe = _grid.FindPath(cur, target, false, RowCost, stopBlocked, EdgeAllowed);
                            staticOk = probe != null && probe.Count > 0;
                        }
                        SimLog.Write("CartAgent", string.Format(
                            "{0} 号车在 {1} 等协同规划：{2}（第 {3} 次尝试，展开 {4} 格 / {5:F1} ms，静态{6}{7}）",
                            Index, cur, target, replans, sched.LastPlanExpansions, sched.LastPlanMs,
                            staticOk ? "可达" : "不可达",
                            step != null ? "，先挪到 " + step : ""));
                    }
                    // 退避：0.12 → 0.24 → 0.48 秒，避免以帧率空转把 CPU 吃满；
                    // 车已经卡了 5 秒以上就一律用最短退避（频率提到每 0.12 秒一次）。
                    bool stuckHere = Time.time - LastMoveTime > 5f;
                    int backoff = stuckHere ? 1 : (replans < 4 ? 1 : (replans < 16 ? 2 : 4));
                    for (int b = 0; b < backoff; b++) yield return ReservePollWait;
                    if (Time.time - startTime > 120f)
                    {
                        SimLog.Warn("CartAgent", Index + " 号车等协同规划超过 120 秒，放弃本段。");
                        NextNode = null;
                        yield break;
                    }
                    continue;
                }

                sched.ReservePlan(this, cells, slots, Level);

                bool aborted = false;
                string abortWhy = null;   // 到底是哪一步把这一段打断了（日志里必须说清楚，不能只写“原因未知”）
                for (int i = 0; i < cells.Count; i++)
                {
                    RackNode next = cells[i];
                    // 到点才动；等的时候把脚下这格续租，别让别的车把这里规划进它的路。
                    while (sched.SlotIndex < slots[i])
                    {
                        sched.RefreshPlan(this, cur, Level);
                        yield return ReservePollWait;
                    }
                    if (Cart.CurrentNode != cur)
                    {
                        abortWhy = "走之前车已经不在计划起点（现在在 " + Cart.CurrentNode + "）";
                        aborted = true;
                        break;
                    }

                    // ★ 原地等的一步（规划里用重复格表示“等这一片时间”）：不占格、不判闸门。
                    //   以前这里会拿自己的脚下格子去 TryClaimStep，闸门一拒就整段作废，
                    //   于是“等”变成了“无限重算”（23:55 那次 3 号车被自己的格子挡了 190+ 次）。
                    if (next == cur) continue;

                    // 这段路必须借道提升机单元格（1 号端口在井道外侧才会这样）：
                    // 交给提升机流程拿令牌过去，回来再重新规划。
                    if (next == _dir.LiftNode)
                    {
                        sched.ReleasePlan(this);
                        bool intoThroat = i + 1 < cells.Count && _dir.IsPortNode(cells[i + 1]);
                        abortWhy = "计划里的下一步就是提升机格（要借道井道）";
                        yield return StartCoroutine(TransitLiftZone(intoThroat));
                        aborted = true;
                        break;
                    }

                    // 计划是几秒前算的，期间可能有车把货放到了这条路上 → 走之前按“现在的货位”再验一次。
                    // 目标格例外：取货就是要把车开到那件货的正下方（托盘架在轨道上，车从下面钻进去）。
                    if (next != target && next != Cart.CurrentNode && CargoBlocked(next))
                    {
                        abortWhy = "计划要走的 " + next + " 现在有货（或离货太近）";
                        aborted = true;
                        break;
                    }

                    // 物理闸门 + 原子占格：CanEnter 只回答“此刻能不能进”，两台车可能同时通过；
                    // TryClaimStep 会当场把这一格锁给我，后面的车就进不来（道岔上尤其关键）。
                    //
                    // ★ 2026-12-02：这里把 NextNode 挂上。
                    //   NextNode 是"我下一步要进哪一格"的唯一公开信号，等待图（CartTraffic
                    //   .ResolveWaitForCycles）、让行判断（WantsMySpot）、对向判断
                    //   （ColumnHeadOnOk/RowDirectionOk）全靠它。但它以前只在老路径的
                    //   WaitForStep 里写，而协同规划（DriveCoop）这条路径一次都没写过 ——
                    //   于是等待图永远是空的，"成环"检测一次都没触发过（日志里成环数恒为 0），
                    //   两台车只能靠 20 秒临时提权和 75 秒兜底传送硬解，一卡就是一分多钟。
                    NextNode = next;
                    if (!_traffic.TryClaimStep(this, next))
                    {
                        gateFails++;
                        if (gateWhy == null) gateWhy = _traffic.WhyBlocked(this, next);
                        abortWhy = "闸门拒绝进 " + next + "：" + (gateWhy ?? "（无说明）");
                        aborted = true;
                        break;
                    }
                    yield return StartCoroutine(Cart.StepTo(next));
                    if (Cart.CurrentNode != next)
                    {
                        abortWhy = "StepTo 没走到位：" + cur + " → " + next + "（实际停在 "
                                   + (Cart.CurrentNode != null ? Cart.CurrentNode.ToString() : "?") + "，"
                                   + (string.IsNullOrEmpty(Cart.busyBy) ? "无忙碌标记" : Cart.busyBy) + "）";
                        aborted = true;
                        break;
                    }
                    NextNode = null;
                    gateFails = 0;
                    gateWhy = null;
                    _traffic.OnArrived(this, cur, next);
                    NoteStep(cur);
                    cur = next;
                }

                sched.ReleasePlan(this);

                if (aborted)
                {
                    replans++;
                    // ★ 这里**故意不清** NextNode：我确实还想进这一格。
                    //   等待图（CartTraffic.ResolveWaitForCycles）就是靠"我想进 X、X 被你占着"
                    //   连边的；以前这条路一次都不写 NextNode，图恒为空，"成环"永远检测不到，
                    //   两台车只能靠 20 秒提权和 75 秒兜底传送硬解（2026-12-02 那次卡了一分半）。
                    //   清空点改在：走成功一格后、整段放弃时、下一段重开时。

                    // 卡了多久（车身真的没换过格）。卡得越久重规划越勤：
                    // 以前不管卡多久都是 0.15~0.6 秒算一次，而且算出来还是同一条被堵死的路，
                    // 于是就变成"车原地干等一分多钟，只有提权和兜底传送能动它"。
                    bool badlyStuck = Time.time - LastMoveTime > 5f;

                    // 被物理闸门挡下（多半是对向车占着单车道换轨排）：退避一会儿再重规划，
                    // 退避时间随次数拉长，避免两台车以帧率互相抢同一格。
                    if (replans % 8 == 0)
                    {
                        SimLog.Write("CartAgent", string.Format(
                            "{0} 号车在 {1} 去 {2} 途中被打断 {3} 次，继续等（{4}）。",
                            Index, cur, target, replans, abortWhy ?? gateWhy ?? "原因未知"));
                    }

                    // ★ 连续被同一道闸门挡住 → 先侧移一格把路让开，再重新规划。
                    //   以前的写法是“整段重算 → 又算到同一格 → 又被挡”，1 号车就这样原地
                    //   被挡了 184 次（15:42 那次三台车全冻住）。侧移至少能把死结解开一半。
                    //   卡过 5 秒后门槛从 5 次降到 3 次：僵持时让行要快，不能等它数到第 5 次。
                    if (gateFails >= (badlyStuck ? 3 : 5))
                    {
                        RackNode side = sched.BestEscapeStep(this, cur, Level);
                        if (side != null && side != cur && !CargoBlocked(side) && _traffic.TryClaimStep(this, side))
                        {
                            yield return StartCoroutine(Cart.StepTo(side));
                            if (Cart.CurrentNode == side)
                            {
                                _traffic.OnArrived(this, cur, side);
                                NoteStep(cur);
                                SimLog.Write("CartAgent", string.Format(
                                    "{0} 号车在 {1} 被闸门连挡 {2} 次（{3}）→ 先侧移到 {4} 让开。",
                                    Index, cur, gateFails, gateWhy ?? "原因未知", side));
                            }
                            gateFails = 0;
                            gateWhy = null;
                        }
                    }

                    // 卡死时用最短退避（0.12 秒一算，等于每帧都在重规划），不再叠加倍数。
                    int backoff = badlyStuck ? 1 : (replans < 4 ? 1 : (replans < 16 ? 2 : 4));
                    for (int b = 0; b < backoff; b++) yield return ReservePollWait;
                }

                if (Time.time - startTime > 240f)
                {
                    SimLog.Warn("CartAgent", Index + " 号车 240 秒仍未到达 " + target + "，放弃本段。");
                    NextNode = null;
                    yield break;
                }
            }

            NextNode = null;
        }

        public IEnumerator DriveTo(RackNode target)
        {
            if (target == null) yield break;
            if (target == _dir.LiftNode)
            {
                SimLog.Warn("CartAgent", Index + " 号车想直接把提升机单元格当终点（应走 LiftTo），已忽略。");
                yield break;
            }

            // ★ 第三刀：协同规划（时空 A*）默认接管行驶。关掉 useCoopPlanning 就回到第二刀的老路。
            TrafficScheduler coop = _dir != null ? _dir.Scheduler : null;
            if (coop != null && coop.useCoopPlanning)
            {
                yield return StartCoroutine(DriveCoop(target, coop));
                yield break;
            }

            float startTime = Time.time;
            int guard = 0;
            float deniedSince = 0f;   // 第二刀：抢不到时间片的起始时间
            bool loggedUturn = false; // 本次行驶只报一次掉头

            try
            {
                while (Cart.CurrentNode != target)
                {
                    RackNode cur = Cart.CurrentNode;
                    if (cur == null) yield break;

                    // 每层都有整套换轨排（高层只是没命名），所以每一层都允许走横向轨道换列。
                    // 刚走过来的那格先别回去（掉头抑制，见字段注释）
                    RackNode back = (Time.time < _noUturnUntil) ? _noUturnNode : null;
                    bool laneNeeded = InShaftLane(target) || (_dir != null && _dir.NeedsLiftPass(target));
                    System.Func<RackNode, bool> stopBlocked = n => CargoBlocked(n) || ShaftLaneBlocked(n, laneNeeded);
                    List<RackNode> path = back == null
                        ? _grid.FindPath(cur, target, false, RowCost, stopBlocked, EdgeAllowed)
                        : _grid.FindPath(cur, target, false,
                            n => RowCost(n) + (n == back ? NoUturnBias : 0f), stopBlocked, EdgeAllowed);
                    if (path.Count == 0)
                    {
                        SimLog.Warn("CartAgent", Index + " 号车找不到 " + cur + " → " + target + " 的路径。");
                        yield break;
                    }

                    RackNode next = path[0];

                    if (back != null && next == back && !loggedUturn && HasAlternativeStep(cur, back))
                    {
                        loggedUturn = true;
                        SimLog.Write("CartAgent", Index + " 号车掉头：从 " + cur + " 回 " + next
                            + "（目标 " + target + "）—— 只在「明明有别的路却还是掉头」时才会打这条。");
                    }

                    // 这段路必须借道提升机单元格（只有 1 号端口在提升机外侧会这样）
                    if (next == _dir.LiftNode)
                    {
                        bool intoThroat = path.Count >= 2 && _dir.IsPortNode(path[1]);
                        yield return StartCoroutine(TransitLiftZone(intoThroat));
                        if (Time.time - startTime > 180f)
                        {
                            SimLog.Warn("CartAgent", Index + " 号车行驶超时，放弃本段。");
                            yield break;
                        }
                        continue;
                    }

                    // ★ 第二刀：时空预约 —— 同一格同时间片只放一台车进去。
                    //   抢不到就原地等；等 6 秒还没轮到就提权（优先级压过对方）；
                    //   等 3 秒且对方也不动就侧移让位，避免两台车面对面干耗。
                    TrafficScheduler sched = _dir != null ? _dir.Scheduler : null;
                    if (sched != null && sched.useReservations)
                    {
                        sched.ReserveAhead(this, path);
                        if (!sched.MayAdvance(this, cur, next))
                        {
                            if (deniedSince <= 0f) deniedSince = Time.time;
                            float denied = Time.time - deniedSince;

                            if (denied > 6f)
                            {
                                BoostUntil = Time.time + 10f;
                                BoostSeq++;
                                deniedSince = 0f;
                                SimLog.Write("CartAgent", string.Format(
                                    "{0} 号车一直抢不到 {1} 的时间片（持格：{2}）→ 提权 10 秒。",
                                    Index, next, sched.HolderOf(next) != null ? sched.HolderOf(next).Index + " 号车" : "无"));
                            }
                            else if (denied > 3f)
                            {
                                yield return StartCoroutine(_traffic.YieldSideways(this, "预约冲突"));
                                deniedSince = 0f;
                                PathDirty = true;
                                continue;
                            }

                            yield return ReservePollWait;
                            continue;
                        }
                        deniedSince = 0f;
                    }

                    PathDirty = false;
                    yield return StartCoroutine(_traffic.WaitForStep(this, next));

                    if (PathDirty || Cart.CurrentNode != cur)
                    {
                        // 反复被让行 = 现场在拉锯。以前这里直接放弃任务，结果同一件货
                        // 被反复撤回重派（日志里 6 秒内连撤 3 次）。现在改成提权对抗。
                        // 同时加一个短等待：仲裁层（ArbitrateRows）每 tick 都会把 PathDirty 置 true，
                        // 不在这里减速的话 DriveTo 会以帧率空转（实测 9 秒内空转 80 次）。
                        if (++guard > 60)
                        {
                            guard = 0;
                            BoostUntil = Time.time + 8f;
                            BoostSeq++;
                            SimLog.Write("CartAgent", string.Format(
                                "{0} 号车反复被让行 → 临时提权 8 秒，逼其它车退开。", Index));
                        }
                        yield return ReservePollWait;
                        continue;
                    }
                    guard = 0;

                    yield return StartCoroutine(Cart.StepTo(next));
                    if (Cart.CurrentNode != next) { PathDirty = true; continue; }   // 没真动就别登记占用
                    _traffic.OnArrived(this, cur, next);
                    NoteStep(cur);

                    if (Time.time - startTime > 180f)
                    {
                        SimLog.Warn("CartAgent", Index + " 号车 180 秒仍未到达 " + target + "，放弃本段。");
                        yield break;
                    }
                }
            }
            finally
            {
                _traffic.ReleaseStepReservations(this);
            }
        }

        // ======================================================================
        // 规则⑤（2026-12-02 用户新增）：
        //   要用提升机、但两台都被别的车锁着时，先开车去「时间上先被锁定」的那台
        //   提升机旁边等，而不是站在原地。等锁的循环里每 12 秒重判一次，
        //   先被锁的那台换了位置就会自己挪过去；一旦有梯空出来，这里立刻返回去抢锁。
        // ======================================================================

        /// <summary>按规则⑤挪到「先被锁的那台提升机」旁边。不满足条件时什么都不做。</summary>
        IEnumerator GoWaitNearEarlierLift(int targetLevel)
        {
            if (_traffic == null || !_traffic.BothLiftsLockedByOthers(this)) yield break;

            int which = _traffic.EarlierLockedLift(this);
            // 落点：该提升机旁边最近的可停格；驮着货时还要排除会和托盘蹭上的格子
            RackNode cell = _traffic.PickLiftWaitCell(which, this, n => !CargoBlocked(n));
            if (cell == null || Cart.CurrentNode == cell) yield break;

            Status = "去 " + which + " 号提升机旁等空位 → 第 " + targetLevel + " 层";
            SimLog.Write("CartAgent", string.Format(
                "{0} 号车：两台提升机都被锁着（1 号已锁 {1:0} 秒、2 号已锁 {2:0} 秒）→ 按规则先去「先被锁的 {3} 号提升机」旁边等（{4}）。",
                Index, _traffic.LiftLockHeldFor(1), _traffic.LiftLockHeldFor(2), which, cell));

            yield return StartCoroutine(DriveToWaitCell(cell, 25f));
        }

        /// <summary>
        /// 开向等待格：和 DriveTo 同一套「先等时间片、再走一格」的步进，
        /// 但每一格之间都重新检查规则⑤是否还成立（有梯空出来就马上收工去排队）。
        /// </summary>
        IEnumerator DriveToWaitCell(RackNode target, float maxSeconds)
        {
            if (target == null) yield break;
            float startTime = Time.time;
            try
            {
                while (Cart.CurrentNode != target)
                {
                    if (Time.time - startTime > maxSeconds) yield break;
                    if (!_traffic.BothLiftsLockedByOthers(this)) yield break;   // 有梯空出来了，赶紧去抢
                    RackNode cur = Cart.CurrentNode;
                    if (cur == null) yield break;

                    bool laneNeeded = InShaftLane(target) || (_dir != null && _dir.NeedsLiftPass(target));
                    List<RackNode> path = _grid.FindPath(cur, target, false, RowCost,
                        n => CargoBlocked(n) || ShaftLaneBlocked(n, laneNeeded), EdgeAllowed);
                    if (path.Count == 0) yield break;

                    RackNode next = path[0];
                    if (_dir != null && (next == _dir.LiftNode || next == _dir.LiftNode2)) yield break;

                    yield return StartCoroutine(_traffic.WaitForStep(this, next));
                    if (PathDirty || Cart.CurrentNode != cur) { yield return ReservePollWait; continue; }

                    yield return StartCoroutine(Cart.StepTo(next));
                    if (Cart.CurrentNode != next) { PathDirty = true; continue; }
                    _traffic.OnArrived(this, cur, next);
                    NoteStep(cur);
                }
            }
            finally
            {
                _traffic.ReleaseStepReservations(this);
            }
        }

        /// <summary>
        /// 开到提升机单元格的邻格（列内最后一格）。只剩一格时后面 StepTo 是直线，
        /// 不会出现"斜跨好几格从别人车身上穿过去"。
        ///
        /// 交通区（换轨排/提升机列）现在是一把大锁：这一路如果经过换轨排，
        /// WaitForStep 会自动把整区锁下来；区里有别的车时它会停在纵向支线里等，
        /// 所以这里不需要再分两段（以前分两段反而制造了"锁住排却进不去列"的死结）。
        /// </summary>
        IEnumerator ApproachLift()
        {
            RackNode lift = _dir.LiftNode;
            RackNode cur = Cart.CurrentNode;
            if (lift == null || cur == null || cur == lift) yield break;

            List<RackNode> path = _grid.FindPath(cur, lift, false, RowCost, CargoBlocked, EdgeAllowed);
            if (path == null || path.Count < 2)
            {
                SimLog.Warn("CartAgent", Index + " 号车从 " + cur + " 找不到去提升机 " + lift + " 的路，等下一轮再试。");
                yield break;
            }

            RackNode stop = path[path.Count - 2];
            if (stop != null && stop != cur && stop != lift)
                yield return StartCoroutine(DriveTo(stop));
        }

        /// <summary>
        /// 借道提升机单元格。
        /// keepToken = true：只是路过进 1 号端口，锁留着，办完事再出来；
        /// keepToken = false：穿过去就还锁。
        /// </summary>
        IEnumerator TransitLiftZone(bool keepToken)
        {
            RackNode lift = _dir.LiftNode;
            if (lift == null) yield break;

            if (!_traffic.HoldsLift(this))
            {
                // ★ 顺序很重要（V6）：先排队拿令牌（车还停在纵向支线里，不占换轨排），
                //   拿到令牌 + 本层交通区之后才开进去。旧顺序是先进区开到喉口再等令牌，
                //   等待的几十秒里整层单车道都被这台车占着，别的车全动不了。
                int dest = ThroatDestLevel > 0 ? ThroatDestLevel : Level;
                yield return _traffic.WaitForLift(this, dest);

                // 再开到提升机前一格（这一路会经过换轨排，此时交通区已经在自己手上）
                yield return StartCoroutine(ApproachLift());
            }
            else if (Cart.CurrentNode != null && lift != null
                     && !Cart.CurrentNode.Neighbors.Contains(lift))
            {
                // ★ BUGFIX（2026-12-02）：握着令牌但人不在提升机旁边时，同样必须先沿轨道开过来，
                //   否则下面的 StepTo(lift) 会从货架深处直线穿过去。
                yield return StartCoroutine(ApproachLift());
            }

            // 无论锁是刚拿的还是本来就有，都要保证轿厢停在【本车所在层】，
            // 否则交接闸门会一直不放行（车会卡在列里出不来）。
            yield return _traffic.BringCarriageTo(Level);

            RackNode cameFrom = Cart.CurrentNode;

            if (Cart.CurrentNode != lift)
            {
                Status = "进入提升机单元格";
                _traffic.ClaimCell(this, lift);
                yield return StartCoroutine(Cart.StepTo(lift));
                if (Cart.CurrentNode == lift) { _traffic.OnArrived(this, cameFrom, lift); NoteStep(cameFrom); }
            }

            if (keepToken) yield break;

            RackNode exit = null;
            float t = 0f;
            bool diagExit = false;
            while (exit == null)
            {
                exit = _traffic.PickExitNode(this, cameFrom);
                if (exit != null) break;

                t += Time.deltaTime;
                if (!diagExit && t > 5f)
                {
                    diagExit = true;
                    SimLog.Warn("CartAgent", Index + " 号车在提升机单元格里等出口："
                        + _traffic.DescribeExitBlock(this));
                }
                if (t > 20f)
                {
                    t = 0f;
                    SimLog.Warn("CartAgent", Index + " 号车在提升机单元格里等出口（持有锁，别的车必须让开）。"
                        + _traffic.DescribeExitBlock(this));
                }
                yield return null;
            }

            if (exit != lift)
            {
                yield return StartCoroutine(Cart.StepTo(exit));
                if (Cart.CurrentNode == exit) { _traffic.OnArrived(this, lift, exit); NoteStep(lift); }
            }
            if (Cart.CurrentNode != lift) _traffic.ReleaseLift(this);
        }

        /// <summary>
        /// 直接开到某个格子（换层专用：这时已经拿着井道令牌了，路上只等空格子和交通区）。
        /// 和 DriveTo 的区别：不处理任务、不借道提升机单元格，纯粹按格走。
        /// </summary>
        IEnumerator DriveToNode(RackNode target, int maxSteps)
        {
            if (target == null) yield break;

            int guard = 0;
            while (Cart.CurrentNode != target && guard++ < maxSteps)
            {
                RackNode cur = Cart.CurrentNode;
                if (cur == null) yield break;

                List<RackNode> path = _grid.FindPath(cur, target, false, null, CargoBlocked, EdgeAllowed);
                if (path.Count == 0)
                {
                    SimLog.Warn("CartAgent", Index + " 号车换层路上找不到 " + cur + " → " + target + " 的路径。");
                    yield break;
                }

                RackNode next = path[0];
                PathDirty = false;
                yield return StartCoroutine(_traffic.WaitForStep(this, next));
                if (PathDirty || Cart.CurrentNode != cur) continue;

                yield return StartCoroutine(Cart.StepTo(next));
                if (Cart.CurrentNode != next) { PathDirty = true; continue; }
                _traffic.OnArrived(this, cur, next);
            }
        }

        /// <summary>换层：排队拿井道锁 → 叫轿厢 → 进轿厢 → 升降 → 出轿厢。
        /// preferWhich = 0/1（= 1 号/2 号梯）时只认那一台 —— 库区分区绑定用；
        /// 一直轮不上会在 25 秒后放开绑定，避免死等。-1 = 两台里挑近的。</summary>
        public IEnumerator LiftTo(int targetLevel, int preferWhich = -1)
        {
            targetLevel = Mathf.Clamp(targetLevel, 1, _dir.MaxLevel);
            if (Level == targetLevel) yield break;

            if (_dir.Lift == null || _dir.Lift.Carriage == null)
            {
                SimLog.Warn("CartAgent", Index + " 号车想换层，但提升机没有建好（检查 buildLift / 提升机模型）。");
                yield break;
            }

            // ------------------------------------------------------------------
            // ★ 2026-11-27 提升机锁定规则（用户定的系统运行规则，功能不再更改）：
            //   要用哪台提升机，就把那台锁住；锁到之后只走那台，别的车不能用。
            //   两台都被别的车锁着 → 按规则⑤先开到「时间上先被锁的那台」旁边等（占用者到达
            //   目标楼层后会解锁，空出来的提升机默认回 1 层），哪台先空出来就上哪台。
            // ------------------------------------------------------------------
            int which = 0;
            int prefer = preferWhich;   // 0 = 1 号梯、1 = 2 号梯（库区分区绑定），-1 = 不绑
            bool allowSecond = Time.time >= _skipLift2Until || prefer == 1;
            if (!_traffic.TryAcquireLiftLock(this, targetLevel, allowSecond, out which, prefer))
            {
                Status = "等空提升机 → 第 " + targetLevel + " 层";
                float waitedLock = 0f;
                float preferWait = 0f;
                SimLog.Write("CartAgent", Index + " 号车要换层（" + Level + " → " + targetLevel
                    + "）" + (prefer >= 0 ? "，这单绑的是 " + (prefer + 1) + " 号提升机" : "")
                    + "，现在没抢到锁，排队等（" + _traffic.DescribeLiftState(1) + "；" + _traffic.DescribeLiftState(2) + "）。");
                // ★ 规则⑤（2026-12-02 用户新增）：两台都被锁时不站在原地干等，
                //   先开到「时间上先被锁定」的那台提升机旁边等着（哪台先空出来就上哪台）。
                yield return StartCoroutine(GoWaitNearEarlierLift(targetLevel));
                float sinceReposition = 0f;
                while (!_traffic.TryAcquireLiftLock(this, targetLevel, Time.time >= _skipLift2Until || prefer == 1, out which, prefer))
                {
                    waitedLock += Time.deltaTime;
                    sinceReposition += Time.deltaTime;
                    preferWait += Time.deltaTime;
                    // ★ 2026-12-02：绑定的那台一直轮不上就先放开绑定，两台哪台空就用哪台，
                    //   否则分区绑定的单可能永远等下去。
                    if (prefer >= 0 && preferWait > 25f)
                    {
                        SimLog.Write("CartAgent", Index + " 号车要用的 " + (prefer + 1)
                            + " 号提升机已等 25 秒还没轮到，暂时不再绑分区，两台哪台空就用哪台。");
                        prefer = -1;
                        preferWait = 0f;
                    }
                    if (sinceReposition > 12f)
                    {
                        sinceReposition = 0f;
                        yield return StartCoroutine(GoWaitNearEarlierLift(targetLevel));
                    }
                    if (waitedLock > 15f)
                    {
                        waitedLock = 0f;
                        SimLog.Write("CartAgent", Index + " 号车等锁定提升机…（"
                            + _traffic.DescribeLiftState(1) + "；" + _traffic.DescribeLiftState(2) + "）");
                    }
                    yield return null;
                }
            }

            bool wantSecond = which == 2;
            LastLiftUsed = which;

            if (wantSecond)
            {
                RackNode lift2 = _dir.LiftNode2;
                RackLift model2 = _dir.Lift2;
                if (lift2 == null || model2 == null || model2.Carriage == null)
                {
                    SimLog.Warn("CartAgent", Index + " 号车想走二号提升机，但它没有建好（检查 buildSecondLift）→ 改走一号提升机。");
                    wantSecond = false;
                }
                if (wantSecond)
                {
                Status = "去二号提升机换层 → 第 " + targetLevel + " 层";
                if (!_traffic.HoldsLift2(this))
                {
                    yield return _traffic.WaitForLift2(this, targetLevel);
                    // ★ 轿厢必须先在【本车所在层】就位，车再开进去。
                    //   反过来（车先进格、轿厢再从高层降下来）轿厢会从车身正上方穿过小车模型。
                    yield return _traffic.BringCarriageTo2(Level);
                    yield return StartCoroutine(DriveToNode(lift2, 900));
                }
                yield return _traffic.BringCarriageTo2(Level);

                if (Cart.CurrentNode != lift2)
                {
                    // ★ 不许“平移”过去：StepTo 是直线位移，跨半张图会直接从货架里穿过去。
                    //   走到不了二号梯就解锁、暂时不选二号梯。
                    _traffic.ReleaseLiftLock(this);
                    _skipLift2Until = Time.time + 4f;
                    // ★ 2026-12-02：这单要是绑着 2 号梯（右半边库区），就别急着改用 1 号梯 ——
                    //   那正是用户报的「1 号梯送上楼、又搬到 2 号梯那边去」。先松手等 6 秒重试，
                    //   连试 3 次还开不进去，才退而用 1 号梯（日志会写明原因）。
                    if (prefer == 1 && _bindRetry < 3)
                    {
                        _bindRetry++;
                        SimLog.Warn("CartAgent", Index + " 号车一时开不到二号提升机的格子（" + Cart.CurrentNode
                            + "），这单绑的就是 2 号梯，等 6 秒再试（第 " + _bindRetry + " 次）。");
                        yield return new WaitForSeconds(6f);
                        yield return StartCoroutine(LiftTo(targetLevel, 1));
                        yield break;
                    }
                    SimLog.Warn("CartAgent", Index + " 号车进不去二号提升机的格子（" + Cart.CurrentNode
                        + " → " + lift2 + "），解锁后改用一号提升机重试。");
                    yield return new WaitForSeconds(0.4f);
                    yield return StartCoroutine(LiftTo(targetLevel));
                    yield break;
                }
                _bindRetry = 0;

                Status = "乘二号提升机：" + Level + " 层 → " + targetLevel + " 层";
                yield return StartCoroutine(Cart.RideLift(model2, targetLevel));
                Level = targetLevel;
                Cart.Level = targetLevel;
                _traffic.NotifyLevel(this, targetLevel);

                RackNode exit2 = null;
                float t2 = 0f;
                while (exit2 == null)
                {
                    exit2 = _traffic.PickExitNear(lift2, this, null);
                    if (exit2 != null) { ExitPrefer = null; break; }

                    t2 += Time.deltaTime;
                    if (t2 > 20f)
                    {
                        t2 = 0f;
                        SimLog.Warn("CartAgent", Index + " 号车到第 " + targetLevel + " 层后等出口（二号提升机）。");
                    }
                    yield return null;
                }

                if (exit2 != lift2)
                {
                    yield return StartCoroutine(Cart.StepTo(exit2));
                    if (Cart.CurrentNode == exit2) { _traffic.OnArrived(this, lift2, exit2); NoteStep(lift2); }
                }
                if (Cart.CurrentNode != lift2) _traffic.ReleaseLift2(this);
                _traffic.ReleaseLiftLock(this);   // 规则②：到目标楼层就解锁，提升机随后按规则回 1 层
                yield break;
                }
            }

            RackNode liftNear = _dir.LiftNode;
            bool adjacent = Cart.CurrentNode != null && liftNear != null
                && Cart.CurrentNode.Neighbors.Contains(liftNear);

            if (!_traffic.HoldsLift(this))
            {
                Status = "去提升机换层 → 第 " + targetLevel + " 层";
                // ★ 先拿令牌（连同目的地楼层和本层交通区），再开进换轨排 —— 见 TransitLiftZone 的说明
                yield return _traffic.WaitForLift(this, targetLevel);
                yield return StartCoroutine(ApproachLift());          // 开到提升机前一格
            }
            else if (!adjacent)
            {
                // ★ BUGFIX（2026-12-02）：以前这里只要"令牌还在手上"就直接 StepTo(lift)，
                //   而车可能正在货架深处取货（令牌是换层后没交回去留下的）。StepTo 是直线位移，
                //   于是车身斜着穿过货架滑到提升机 —— 用户看到的"没按轨道走、直接平移过去"。
                //   现在不管令牌，必须先沿轨道开到提升机前一格。
                Status = "去提升机换层 → 第 " + targetLevel + " 层";
                SimLog.Write("CartAgent", Index + " 号车还握着提升机锁，但人在 " + Cart.CurrentNode
                    + "，先沿轨道开回提升机前一格再换层。");
                yield return StartCoroutine(ApproachLift());
            }
            yield return _traffic.BringCarriageTo(Level);

            RackNode lift = _dir.LiftNode;
            if (Cart.CurrentNode != lift)
            {
                RackNode from = Cart.CurrentNode;
                bool adjacentToLift = from != null && lift != null && from.Neighbors.Contains(lift);
                if (!adjacentToLift)
                {
                    // ★ ApproachLift 找不到路时会悄悄退出，这里再沿轨道开一次（不直接 StepTo ——
                    //   那会从货架深处斜着穿过去），最后才用 StepTo 进梯格。
                    SimLog.Warn("CartAgent", Index + " 号车还没到提升机前一格（当前 " + from
                        + "），先沿轨道开过去再进梯格。");
                    yield return StartCoroutine(DriveToNode(lift, 600));
                }
                if (Cart.CurrentNode != lift)
                {
                    _traffic.ClaimCell(this, lift);
                    yield return StartCoroutine(Cart.StepTo(lift));
                    if (Cart.CurrentNode == lift) { _traffic.OnArrived(this, from, lift); NoteStep(from); }
                }
            }

            Status = "乘提升机：" + Level + " 层 → " + targetLevel + " 层";
            yield return StartCoroutine(Cart.RideLift(_dir.Lift, targetLevel));
            Level = targetLevel;
            Cart.Level = targetLevel;
            _traffic.NotifyLevel(this, targetLevel);

            RackNode exit = null;
            float t = 0f;
            bool diagExit = false;
            while (exit == null)
            {
                exit = _traffic.PickExitNode(this, null, ExitPrefer);
                if (exit != null) { ExitPrefer = null; break; }

                t += Time.deltaTime;
                if (!diagExit && t > 5f)
                {
                    diagExit = true;
                    SimLog.Warn("CartAgent", Index + " 号车到第 " + targetLevel + " 层后等出口："
                        + _traffic.DescribeExitBlock(this));
                }
                if (t > 20f)
                {
                    t = 0f;
                    SimLog.Warn("CartAgent", Index + " 号车到第 " + targetLevel + " 层后等出口（持有锁）。"
                        + _traffic.DescribeExitBlock(this));
                }
                yield return null;
            }

            if (exit != lift)
            {
                yield return StartCoroutine(Cart.StepTo(exit));
                if (Cart.CurrentNode == exit) { _traffic.OnArrived(this, lift, exit); NoteStep(lift); }
            }
            if (Cart.CurrentNode != lift) _traffic.ReleaseLift(this);
            _traffic.ReleaseLiftLock(this);   // 规则②：到达目标楼层就解锁
        }

        // ==================================================================
        // 顶升 / 放下
        // ==================================================================
        IEnumerator PickupFrom(RackNode node, int level, CargoUnit unit)
        {
            if (unit == null) yield break;

            Status = "顶起货物 " + node + " 第 " + level + " 层";
            float contact = _dir.ContactTravelFor(node, level);

            yield return StartCoroutine(Cart.MovePlatformTo(
                contact + Cart.liftClearance, contact,
                delegate
                {
                    unit.AttachTo(Cart.Rig.Platform, this, level);
                    Cargo = unit;
                }));

            yield return new WaitForSeconds(0.1f);
        }

        IEnumerator DropTo(RackNode node, int level, CargoUnit unit)
        {
            if (unit == null) yield break;

            Status = "放下货物 " + node + " 第 " + level + " 层";
            float contact = _dir.ContactTravelFor(node, level);
            float restY = _dir.StackY(node, level);

            yield return StartCoroutine(Cart.MovePlatformTo(
                contact, contact,
                delegate
                {
                    unit.PlaceAt(node, restY, level);
                    Cargo = null;
                }));

            yield return StartCoroutine(Cart.MovePlatformTo(0f));
            yield return new WaitForSeconds(0.1f);
        }
    }
}
