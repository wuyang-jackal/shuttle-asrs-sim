using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace ShuttleRack
{
    /// <summary>
    /// 穿梭车运动控制器。
    ///
    /// 运动规则（对应需求）：
    ///  · 纵向轨道上行驶：恒定速度 speed
    ///  · 进入换轨排：先做换轨升降动作（耗时 switchDuration），
    ///    然后在横向轨道上以 speed * switchSpeedFactor 慢速通过，便于演示换轨过程
    ///  · 放货台顶升 / 下降：耗时 platformDuration，带一个"刚接触货物"的回调点
    ///  · 行驶高度恒定（travelY），跨单元格时不会因为轨道高度微差而抖动
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(CartRig))]
    public class ShuttleCart : MonoBehaviour
    {
        [Header("速度")]
        [Tooltip("纵向轨道上的正常行驶速度 (单位/秒)")]
        public float speed = 2.5f;
        [Tooltip("横向换轨时的速度倍率，越小换轨演示越慢")]
        [Range(0.05f, 1f)] public float switchSpeedFactor = 0.32f;

        [Header("换轨动作")]
        [Tooltip("换轨升降动作耗时（秒）")]
        public float switchDuration = 1.1f;

        [Header("放货台")]
        [Tooltip("平台顶升 / 下降的总耗时（秒）")]
        public float platformDuration = 1.4f;
        [Tooltip("把货物顶离货架的高度")]
        public float liftClearance = 0.2f;
        [Tooltip("平台收起到刚接触货物之间的空行程（由调度器自动推算）")]
        public float contactTravel = 0.05f;

        [Header("提升机交接闸门")]
        [Tooltip("进入这个节点之前要等闸门打开（调度器会设成提升机所在单元格）")]
        public RackNode gateNode;
        [Tooltip("返回 true 表示闸门打开、可以进入 gateNode")]
        public Func<bool> gateReady;
        [Tooltip("闸门等太久时输出诊断信息")]
        public Func<string> gateDetail;
        [Tooltip("进闸门前先准备好（把轿厢叫到本层）。只有持令牌的车才会真的动")]
        public Action gatePrepare;
        [Tooltip("进入交接单元格前，在前一个单元格停顿的时间（秒）。0 = 不停顿")]
        public float gateStopTime = 0.4f;
        [Tooltip("等待时显示的状态文字（只读）")]
        public string statusNote = "";

        [Header("姿态")]
        [Tooltip("车头是否始终朝向行驶方向。**关掉**则小车永不转向（真实四向穿梭车不转弯，只切换轮子）")]
        public bool faceTravelDirection = false;
        [Tooltip("开启转向时的平滑速度")]
        public float turnLerp = 5f;
        [Tooltip("车体朝向的固定补偿角（模型不正对 +Z 时调整）")]
        public float bodyYawOffset = 0f;

        [Header("运行时状态（只读）")]
        public RackNode CurrentNode;
        public bool IsTransverse;
        public bool IsBusy;
        public float travelY;
        /// <summary>小车当前所在层（1..6）。由 CartAgent 维护，节点高度/横向校准都按它算</summary>
        public int Level = 1;

        public CartRig Rig { get; private set; }
        /// <summary>平台总行程 = 空行程 + 顶升高度</summary>
        public float PlatformStroke { get { return contactTravel + liftClearance; } }

        /// <summary>
        /// 由调度器注入：每个货位对应的行驶高度（车轮接触面）。
        /// 货架整体有倾斜，固定一个行驶高度的话车轮在远端会浮空或陷进轨道。
        /// </summary>
        public Func<RackNode, float> NodeY;

        /// <summary>
        /// 由调度器注入：节点在当前层的实际水平位置（横向节点会套用该层的校准偏移）。
        /// 留空则直接用 node.Pos。
        /// </summary>
        public Func<RackNode, Vector3> NodeXZ;

        RackGrid _grid;
        Coroutine _job;
        Quaternion _fixedRotation = Quaternion.identity;
        /// <summary>正在执行 StepTo（防止两个协程同时驱动同一台车，导致车原地来回抖）</summary>
        bool _stepping;
        /// <summary>中止当前移动（让卡住的步骤立刻收尾，而不是把协程杀掉）</summary>
        bool _abortMove;

        /// <summary>
        /// 让正在进行的移动尽快收尾。**不能**用 StopCoroutine/StopAllCoroutines：
        /// 父协程（CartAgent 的 DriveTo）在等子协程返回，子协程被杀掉父协程就永远不恢复了。
        /// </summary>
        public void AbortMove()
        {
            _abortMove = true;
            statusNote = "";
        }

        /// <summary>诊断用：正在哪一步（空 = 空闲）</summary>
        public string busyBy;

        /// <summary>
        /// 行驶中的车距检查（由 CartTraffic 装进来）：返回 false 表示前方有车、原地等一下。
        /// 起步前的预约只能挡"别人已经在路上"，两台车同一帧起步时挡不住，所以要在移动途中也判一次。
        /// </summary>
        public Func<Vector3, bool> advanceGuard;
        /// <summary>本次移动开始的时刻（卡死判定用）</summary>
        public float busySince;
        public bool Stepping { get { return _stepping; } }

        void Awake()
        {
            Rig = GetComponent<CartRig>();
        }

        public void Init(RackGrid grid, float y)
        {
            _grid = grid;
            travelY = y;
            if (Rig == null) Rig = GetComponent<CartRig>();

            // 记录固定朝向：小车全程保持这个姿态，不随行驶方向旋转
            _fixedRotation = transform.rotation;
            if (!faceTravelDirection) ApplyFixedRotation();
        }

        /// <summary>把小车摆到固定姿态（可选加一个补偿角）</summary>
        public void ApplyFixedRotation()
        {
            transform.rotation = _fixedRotation * Quaternion.Euler(0f, bodyYawOffset, 0f);
        }

        Vector3 Flat(RackNode n)
        {
            float y = (NodeY != null) ? NodeY(n) : travelY;
            Vector3 xz = (NodeXZ != null) ? NodeXZ(n) : n.Pos;
            return new Vector3(xz.x, y, xz.z);
        }

        /// <summary>把小车直接放到某个节点上</summary>
        public void TeleportTo(RackNode node)
        {
            if (node == null) return;
            CurrentNode = node;
            transform.position = Flat(node);
        }

        // ==================================================================
        // 行驶
        // ==================================================================
        public void GoTo(RackNode target, Action<RackNode> onArrive = null)
        {
            if (_job != null) StopCoroutine(_job);
            _job = StartCoroutine(GoToRoutine(target, onArrive));
        }

        public IEnumerator GoToAndWait(RackNode target)
        {
            yield return StartCoroutine(GoToRoutine(target, null));
        }

        IEnumerator GoToRoutine(RackNode target, Action<RackNode> onArrive)
        {
            IsBusy = true;

            List<RackNode> path = _grid.FindPath(CurrentNode, target);
            if (path.Count == 0 && CurrentNode != target)
                Debug.LogWarning("[ShuttleCart] 找不到到 " + target + " 的路径，请检查轨道网格！", this);

            for (int i = 0; i < path.Count; i++)
                yield return StartCoroutine(StepTo(path[i]));

            IsBusy = false;
            _job = null;
            if (onArrive != null) onArrive(target);
        }

        /// <summary>
        /// 走【一格】。换轨、等交接闸门都在这里做。
        /// 多车调度时由 CartTraffic 先预约目标节点，再由 CartAgent 调用本方法；
        /// 目标是提升机单元格时，必须已经拿到提升机令牌（否则会一直等到轿厢到位）。
        /// </summary>
        public IEnumerator StepTo(RackNode next)
        {
            if (next == null || next == CurrentNode) yield break;

            // 同一台车不允许两个协程同时开动：那会让 transform.position 被两边各拉一次，
            // 车就在两格之间来回抖、CurrentNode 永远不更新（实测卡死整支队）。
            if (_stepping)
            {
                SimLog.Warn("ShuttleCart", string.Format(
                    "【重入】{0} 正在移动，忽略新的移动请求 {1} → {2}。",
                    name, CurrentNode, next));
                yield break;
            }

            // ★ 防"平移"：StepTo 的语义是"走一格"。万一有调用点传进来一个不相邻的格
            //   （直线 MoveTo 会从货架里直接穿过去 —— 就是"小车取到货直接平移到出货口"那种怪象），
            //   这里改成按网格找路逐格走，并把调用点记进日志，方便查出是谁传错了。
            if (CurrentNode != null && !CurrentNode.Neighbors.Contains(next))
            {
                SimLog.Warn("ShuttleCart", string.Format(
                    "【非邻格】{0} 要求从 {1} 直接走到 {2}（两格不相邻）。改为沿轨道找路行走，避免直线穿越货架。",
                    name, CurrentNode, next));
                yield return StartCoroutine(GoToAndWait(next));
                yield break;
            }

            // 诊断：StepTo 进入时车身应该正好停在 CurrentNode 上。若对不上，说明 CurrentNode 与真实
            //   位置漂移了（被兜底传送过 / 父物体换过 / 协程被中断过），直线 MoveTo 就会穿货架。
            //   正常相邻一格间距最多 ~3.6 m，超过 5 m 说明这两格其实隔着好几格。
            {
                float flatY = travelY;
                Vector3 body = new Vector3(transform.position.x, flatY, transform.position.z);
                if (CurrentNode != null)
                {
                    Vector3 here = Flat(CurrentNode);
                    float drift = Vector3.Distance(body, new Vector3(here.x, flatY, here.z));
                    if (drift > 1.0f)
                        SimLog.Warn("ShuttleCart", string.Format(
                            "【位置漂移】{0} 记录在 {1}，车身实际位置 ({2:F2},{3:F2}) 与它在 XZ 上差 {4:F2} m。",
                            name, CurrentNode, transform.position.x, transform.position.z, drift));
                }

                Vector3 destXZ = Flat(next);
                float hop = Vector3.Distance(body, new Vector3(destXZ.x, flatY, destXZ.z));
                if (hop > 5.0f)
                    SimLog.Warn("ShuttleCart", string.Format(
                        "【跨格步进】{0} 从 {1} 走到 {2} 这一步要 {3:F2} m，超出正常格距。",
                        name, CurrentNode, next, hop));
            }

            _stepping = true;
            _abortMove = false;
            busyBy = "StepTo " + (CurrentNode != null ? CurrentNode.ToString() : "?") + "→" + next;
            busySince = Time.time;
            IsBusy = true;
            try
            {
            // 交接闸门：要进入提升机所在单元格前，先停在前一格，
            // 等轿厢停到【本车所在层】才放行（那一带轨道被删掉，没轿厢托着就会掉下去）
            if (gateNode != null && next == gateNode)
            {
                if (gatePrepare != null) gatePrepare();     // 幂等：把轿厢叫到本层
                if (gateStopTime > 0f) yield return new WaitForSeconds(gateStopTime);

                if (gateReady != null && !gateReady())
                {
                    statusNote = "等待提升机轿厢到位…";
                    float waited = 0f;
                    bool warned = false;
                    while (!gateReady() && !_abortMove)
                    {
                        waited += Time.deltaTime;

                        if (!warned && waited > 3f)
                        {
                            warned = true;
                            SimLog.Warn("ShuttleCart", string.Format(
                                "进入提升机单元格前等待轿厢超过 3 秒（车停在 {0}，本车 {1} 层）：{2}",
                                CurrentNode, Level, gateDetail != null ? gateDetail() : "无诊断信息"));
                        }                                                if (waited > 30f)
                        {
                            SimLog.Warn("ShuttleCart",
                                "等待轿厢超过 30 秒，放弃进入提升机单元格（避免整条通道被锁死）。");
                            statusNote = "";
                            yield break;
                        }
                        yield return null;
                    }
                    statusNote = "";
                }
            }

            // 上横向轨道前抬升，回纵向轨道前落下
            //
            // ★ 换轨动作必须发生在交叉口（横向轨道节点）上：
            //   · 进横向轨道：车还在纵向轨道上、离交叉口还有一格，所以要【先沿纵向开过去、再原地换轮】；
            //   · 回纵向轨道：车本来就停在交叉口，所以【先换轮、再沿纵向开走】。
            //   以前两种情况都"先换轮再开"，进横向轨道时轮子会在离交叉口一格的地方就抬起来，
            //   看上去就是"提前一格换轨"，然后斜着滑到交叉口、到了横向轨道上反而不再有换轨动作。
            bool nextIsTransverse = next.Kind == RackNodeKind.Transverse;
            bool needSwitch = nextIsTransverse != IsTransverse;

            if (needSwitch && !nextIsTransverse)
                yield return StartCoroutine(SwitchRail(false));

            float v = IsTransverse ? speed * switchSpeedFactor : speed;
            yield return StartCoroutine(MoveTo(Flat(next), v));

            if (needSwitch && nextIsTransverse)
                yield return StartCoroutine(SwitchRail(true));

            CurrentNode = next;
            }
            finally
            {
                IsBusy = false;
                _stepping = false;
                busyBy = "";
            }
        }

        IEnumerator MoveTo(Vector3 dest, float v)
        {
            float t = 0f;
            // 直接吸附到目标并结束 —— 否则 StepTo 永远不返回，这台车会永久"忙"住、
            // 后面的移动请求全被忽略，整支队就卡死了。
            float limit = Mathf.Max(Vector3.Distance(transform.position, dest) / Mathf.Max(v, 0.05f), 1f) + 4f;

            while (true)
            {
                Vector3 cur = transform.position;
                float remain = Vector3.Distance(cur, dest);
                if (remain < 1e-4f) break;

                // 行驶中保持车距：前方太近就先停一下（最多停 6 秒，超时放行，避免互相等死）
                if (advanceGuard != null)
                {
                    float hold = 0f;
                    while (!advanceGuard(dest))
                    {
                        hold += Time.deltaTime;
                        statusNote = "前方有车，稍候…";
                        if (hold > 6f) break;
                        yield return null;
                    }
                    statusNote = "";
                }

                t += Time.deltaTime;
                if (_abortMove || t > limit)
                {
                    SimLog.Warn("ShuttleCart", string.Format(
                        "【移动超时】{0} 从 {1} 到 {2} 用了 {3:F1} 秒还没到，直接吸附到目标位置。",
                        name, cur.ToString("F2"), dest.ToString("F2"), t));
                    break;
                }

                // 只在开启了“朝向行驶方向”时才旋转（默认关闭，小车不转弯）
                if (faceTravelDirection && turnLerp > 0f)
                {
                    Vector3 dir = dest - cur; dir.y = 0f;
                    if (dir.sqrMagnitude > 1e-8f)
                    {
                        float yaw = Quaternion.LookRotation(dir, Vector3.up).eulerAngles.y + bodyYawOffset;
                        transform.rotation = Quaternion.Slerp(transform.rotation,
                            Quaternion.Euler(0f, yaw, 0f), Time.deltaTime * turnLerp);
                    }
                }

                float step = Mathf.Max(v, 1e-3f) * Time.deltaTime;
                if (step >= remain) { transform.position = dest; break; }
                transform.position = Vector3.MoveTowards(cur, dest, step);
                yield return null;
            }
            transform.position = dest;
            if (!faceTravelDirection) ApplyFixedRotation();
        }

        // ==================================================================
        // 乘提升机换层
        // ==================================================================
        /// <summary>
        /// 乘提升机到指定层。轿厢原点就在轿厢顶面，而 rig 原点就是小车行驶平面，
        /// 所以把小车的 Y 对齐到轿厢原点即可，再挂上去跟着走。
        /// </summary>
        public IEnumerator RideLift(RackLift lift, int targetLevel)
        {
            if (lift == null || lift.Carriage == null)
            {
                Debug.LogWarning("[ShuttleCart] 提升机未就绪，无法换层", this);
                yield break;
            }

            IsBusy = true;
            busyBy = "RideLift " + targetLevel;
            busySince = Time.time;

            // 1) 对齐到轿厢顶面
            Vector3 p = transform.position;
            transform.position = new Vector3(p.x, lift.Carriage.position.y, p.z);

            // 2) 挂到轿厢上，随轿厢升降
            transform.SetParent(lift.Carriage, true);
            yield return StartCoroutine(lift.MoveToLevel(targetLevel));
            transform.SetParent(null, true);

            // 3) 更新行驶平面
            travelY = lift.LevelTopY(targetLevel);
            transform.position = new Vector3(transform.position.x, travelY, transform.position.z);
            Level = Mathf.Clamp(targetLevel, 1, lift.MaxLevel);

            // 换层后停在纵向轨道上，先回到纵向模式；之后要换列时 SwitchRail 会再切过去
            // （高层同样有换轨排，切换与低层完全一致）
            IsTransverse = false;
            Rig.railMix = 0f;

            IsBusy = false;
            busyBy = "";
        }

        // ==================================================================
        // 换轨
        // ==================================================================
        IEnumerator SwitchRail(bool toTransverse)
        {
            float from = Rig.railMix;
            float to = toTransverse ? 1f : 0f;
            float t = 0f;
            while (t < 1f && !_abortMove)
            {
                t += Time.deltaTime / Mathf.Max(switchDuration, 0.01f);
                Rig.railMix = Mathf.Lerp(from, to, Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t)));
                yield return null;
            }
            Rig.railMix = to;
            IsTransverse = toTransverse;
        }

        // ==================================================================
        // 放货台
        // ==================================================================
        /// <summary>
        /// 把放货台移动到指定的顶升量。
        /// contactAt >= 0 时，会在经过该顶升量的瞬间回调 onContact（用于"刚碰到货物就挂接"）。
        /// </summary>
        public IEnumerator MovePlatformTo(float target, float contactAt = -1f, Action onContact = null)
        {
            float from = Rig.platformLift;
            bool fired = false;
            float dur = Mathf.Max(platformDuration * Mathf.Abs(target - from) / Mathf.Max(PlatformStroke, 1e-4f), 0.05f);
            float t = 0f;

            while (t < 1f)
            {
                t += Time.deltaTime / dur;
                float k = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t));
                Rig.platformLift = Mathf.Lerp(from, target, k);

                if (!fired && onContact != null && contactAt >= 0f)
                {
                    bool passed = target >= from ? Rig.platformLift >= contactAt : Rig.platformLift <= contactAt;
                    if (passed) { fired = true; onContact(); }
                }
                yield return null;
            }

            Rig.platformLift = target;
            if (!fired && onContact != null) onContact();
        }

        public IEnumerator RaisePlatform() { yield return StartCoroutine(MovePlatformTo(PlatformStroke)); }
        public IEnumerator LowerPlatform() { yield return StartCoroutine(MovePlatformTo(0f)); }
    }
}
