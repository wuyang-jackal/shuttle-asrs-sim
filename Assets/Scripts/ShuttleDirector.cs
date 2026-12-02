using System.Collections.Generic;
using UnityEngine;

namespace ShuttleRack
{
    /// <summary>演示模式</summary>
    public enum DemoMode
    {
        [InspectorName("自动循环（进出货同时）")] Auto = 0,
        [InspectorName("仅取货（货架 → 出货口）")] RetrieveOnly = 1,
        [InspectorName("仅放货（取货口 → 货架）")] StoreOnly = 2
    }

    /// <summary>
    /// 穿梭车货架总调度器 —— 挂在场景里任意一个空物体上即可。
    ///
    /// 现在同时调度【三台穿梭车】【三个进出货口】【一台提升机】：
    ///
    ///   进出货口：场景里 B=0 那一排就是端口（当前是 A=2 / A=4 / A=6），
    ///     按列号从小到大自动编号为 端口1 / 端口2 / 端口3；
    ///     每个口都能在菜单「工具/穿梭车货架/端口状态」里设成【取货】或【出货】：
    ///       · 取货 → 货物从这里进库（产生入库任务）
    ///       · 出货 → 货物从这里出库（产生出库任务）
    ///
    ///   三台车：每台车一个 CartAgent，各自领任务、并行作业；
    ///     所有移动都要经过 CartTraffic 的空间预约（一格一车），
    ///     所以三台车同时在轨也不会互相穿模；被挡时按优先级让行 / 后退。
    ///
    /// 位置约定：生成的车体外观会与原「小车」物体的世界包围盒完全重合，
    ///           第 2 台起的车体是第 1 台的克隆，尺寸完全一致。
    /// </summary>
    [DisallowMultipleComponent]
    public class ShuttleDirector : MonoBehaviour
    {
        public const string CartName = "\u5C0F\u8F66";            // 小车
        public const string PalletName = "\u6258\u76D8";          // 托盘
        public const string RigRootName = "\u7A7F\u68AD\u8F66";   // 穿梭车
        public const string LiftRootName = "\u63D0\u5347\u673A";  // 提升机
        public const string PoolRootName = "\u8D27\u7269\u6C60";  // 货物池

        [Header("源物体名（Hierarchy 里显示的名字）")]
        public string cartObjectName = CartName;
        public string palletObjectName = PalletName;

        [Header("自动搭建")]
        public bool buildOnStart = true;
        [Tooltip("菜单 7 生成的小车模型。留空则自动查找场景里的「穿梭车」根节点；都没有才现场生成")]
        public Transform prebuiltRig;
        [Tooltip("场景里已有的提升机根节点，留空则自动查找「提升机」；都没有才现场生成")]
        public Transform prebuiltLift;
        [Tooltip("场景里已有的第二台提升机根节点（常驻模型「提升机2」），留空则自动查找；都没有才在运行时新建")]
        public Transform prebuiltLift2;

        [Header("演示模式")]
        public DemoMode demoMode = DemoMode.Auto;
        [Tooltip("单一模式演示时，货物复位前的停顿（秒）")]
        public float resetPause = 2.0f;
        [Tooltip("是否显示左上角的运行时按钮与状态")]
        public bool showRuntimeButtons = true;

        [Header("场景标注")]
        [Tooltip("在场景里用线框圈出两条换轨排、两台提升机、三个端口（运行时生成，不写进场景）")]
        public bool showAnnotations = true;

        [Header("车队（多车同时运行）")]
        [Tooltip("同时在轨运行的小车数量。1 = 单车道旧演示，3 = 三车并行")]
        [Range(1, 6)] public int fleetSize = 3;
        [Tooltip("纵向行驶速度（单位/秒）")]
        public float cartSpeed = 3.4f;
        [Tooltip("横向换轨时的速度倍率")]
        [Range(0.05f, 1f)] public float switchSpeedFactor = 0.5f;
        [Tooltip("换轨升降动作耗时（秒）")]
        public float switchDuration = 0.6f;
        [Tooltip("放货台顶升 / 下降总耗时（秒）")]
        public float platformDuration = 0.8f;

        [Header("进出货口（B=0 那一排，编号按 A 从小到大自动分配）")]
        [Tooltip("自动识别场景里 B=0 的货位作为进出货口。关掉就只用下面列出的端口")]
        public bool autoDetectPorts = true;
        [Tooltip("端口状态：取货 = 货物从这里进库；出货 = 货物从这里出库")]
        public List<PortConfig> portConfigs = new List<PortConfig>
        {
            new PortConfig(2, 0, PortMode.Outbound),
            new PortConfig(4, 0, PortMode.Pickup),
            new PortConfig(6, 0, PortMode.Pickup)
        };
        [Tooltip("货物送到出货口后，停多久被卡车拉走（秒）")]
        public float outboundHoldTime = 5f;
        [Tooltip("货物被卡车拉走后，多久可以再从取货口进场（秒）")]
        public float recycleDelay = 2f;

        [Header("提升机")]
        public bool buildLift = true;
        [Tooltip("提升机占用的单元格 (A,B)")]
        public Vector2Int liftCell = new Vector2Int(2, 1);

        [Header("第二台提升机")]
        [Tooltip("再建一台提升机（和第一台同款、同样只占一个单元格）。全库只有一台提升机时，三台车必须在 A=2 列交叉口排队，实测会把换轨排锁死")]
        public bool buildSecondLift = true;
        [Tooltip("第二台提升机占用的单元格 (A,B)。默认放在第 7 列第 3 行（即纵向轨道 7.3.1 那一格）：远离 A=2 的端口/交叉口，两侧都有纵向轨道可进出")]
        public Vector2Int liftCell2 = new Vector2Int(7, 3);
        [Tooltip("轿厢升降速度（单位/秒）")]
        public float liftSpeed = 3.2f;
        [Tooltip("提升机模块【长度方向（Z）】缩放（立柱截面不变，只改立柱间距）")]
        public float liftLengthScale = 0.72f;
        [Tooltip("提升机模块【宽度方向（X）】缩放")]
        public float liftWidthScale = 1f;

        [Header("小车几何")]
        public bool autoWheelRadius = true;
        public float wheelRadius = 0.1f;

        [Header("轮距（实测值，来自 纵向轨道 / 横向轨道 的截面）")]
        [Tooltip("纵向车轮左右间距 = 纵向轨道两根轨的间距")]
        public float gaugeLongitudinal = 1.44f;
        [Tooltip("横向车轮左右间距 = 横向轨道一对轨的间距")]
        public float gaugeTransverse = 1.15f;
        [Tooltip("轨道台阶高 = 高处平面（托托盘）− 低处平面（跑车轮）")]
        public float railStepHeight = 0.16f;

        [Header("顶升与高度")]
        [Tooltip("把货物顶离轨面的高度（会被 CartRig 自动夹到不穿模的最大值，实际值看日志）")]
        public float liftClearance = 0.1f;
        [Tooltip("托盘底面相对高处平面的偏移（0 = 直接坐在轨面上）")]
        public float palletOffsetY = 0f;
        [Tooltip("小车高度手动微调（车轮平面已经直接坐在轨道低处平面上，一般不用改）")]
        public float rideYOffset = 0f;

        [Header("货物")]
        public bool createCargoBox = true;
        [Tooltip("托盘宽度倍率（相对纵向轮距）。1 = 与纵向轮距同宽；1.3125 = 原 1.05 的 1.25 倍")]
        public float palletWidthFactor = 1.3125f;
        [Tooltip("托盘宽度再单独微调（只缩 X 向宽度，深度和高度都不变）。10/11 ≈ 0.909 → 宽度变成上一版的 10/11")]
        public float palletWidthTrim = 10f / 11f;
        [Tooltip("托盘整体缩放（X/Y/Z 同比例）。0.9 = 缩到当前的 9/10；托盘中心在 XZ 上仍然对准车体中心，" +
                 "底面仍然贴着台面（所以竖直中心会随之下降半个缩量）")]
        [Range(0.3f, 1.5f)] public float palletOverallScale = 0.9f;
        [Tooltip("车体宽度倍率。车轮贴在车体两侧外壁上，会跟着一起内外移动，轮厚不变")]
        public float bodyWidthFactor = 0.95f;
        [Tooltip("车体纵向长度（Z）倍率。纵向车轮的前后间距不变，只有车壳/内壳/放货台变短")]
        [Range(0.3f, 1.5f)] public float bodyLengthFactor = 0.75f;
        [Tooltip("自动把托盘宽度缩放到 = 纵向轮距（否则托盘会比两条轨的内间距还窄，直接漏下去）")]
        public bool autoFitPalletToGauge = true;
        [Tooltip("autoFitPalletToGauge 关闭时手动指定托盘缩放倍率")]
        public float palletScale = 1f;
        [Tooltip("货物箱体相对托盘的尺寸比例")]
        [Range(0.1f, 1.2f)] public float cargoBoxScale = 0.62f;
        [Tooltip("货物单元（托盘）总数。它们在 取货口 / 货架 / 出货口 / 卡车上 循环")]
        public int cargoUnitCount = 120;
        [Tooltip("开局每个区（楼层）摆几件货。第 1 层（A 区）用下面的 initialPerLevelA，其余区用这个数")]
        public int initialPerLevel = 5;
        [Tooltip("开局第 1 层（A 区，高频区）摆几件货")]
        public int initialPerLevelA = 8;

        [Header("立体库")]
        [Tooltip("放货时依次使用的层（现在由品类决定：A 区=1 层 … F 区=6 层，这个数组只用于兼容旧场景）")]
        public int[] storageLevels = new int[] { 1, 2, 3, 4, 5, 6 };
        [Tooltip("可以存放货物的行号 B。留空 = 全部行都可以")]
        public int[] storageRows = new int[0];

        [Header("节奏")]
        public float pauseBetweenJobs = 1.0f;
        public float startDelay = 1.0f;

        [Header("调试")]
        [Tooltip("在 Scene 视图里画出高度参考线，用来检查车轮是否坐在轨道低处平面上")]
        public bool showReferenceLines = true;
        public float refLineLength = 3f;
        [Tooltip("每 5 秒往 sim-log.txt 写一次车位占用 / 提升机令牌 / 同层车辆情况")]
        public bool logTrafficPeriodically = false;

        [Header("运行时（只读）")]
        public RackGrid grid;
        public RackLift lift;
        [Tooltip("第二台提升机（buildSecondLift 打开时自动生成）")]
        public RackLift lift2;
        public List<CartAgent> fleet = new List<CartAgent>();
        public List<PortSlot> ports = new List<PortSlot>();
        public string status = "-";

        float _palletBottomY;
        float[] _levelTopY;
        int _maxLevel = 6;
        RackNode _liftNode;
        RackNode _liftNode2;
        bool _built;

        CartTraffic _traffic;
        CargoLogistics _logistics;
        TrafficScheduler _scheduler;
        RackAnnotations _annotations;
        Transform _poolRoot;
        Transform _srcCart;
        GameObject _generatedPallet;
        readonly List<GameObject> _spawned = new List<GameObject>();
        readonly List<CargoUnit> _units = new List<CargoUnit>();
        float _logTimer;

        // ==================================================================
        void Awake()
        {
            if (buildOnStart) Build();
        }

        /// <summary>供菜单 / 运行时按钮调用</summary>
        public void SetDemoMode(DemoMode m)
        {
            demoMode = m;
            Debug.Log("[ShuttleDirector] 演示模式切换为：" + ModeName(m), this);
        }

        static string ModeName(DemoMode m)
        {
            switch (m)
            {
                case DemoMode.RetrieveOnly: return "\u4EC5\u53D6\u8D27";   // 仅取货
                case DemoMode.StoreOnly: return "\u4EC5\u653E\u8D27";      // 仅放货
                default: return "\u81EA\u52A8\u5FAA\u73AF";                // 自动循环
            }
        }

        // ==================================================================
        // 对外接口
        // ==================================================================
        public RackGrid Grid { get { return grid; } }
        public RackLift Lift { get { return lift; } }
        public RackNode LiftNode { get { return _liftNode; } }
        /// <summary>第二台提升机所在的单元格（没建就是 null）</summary>
        public RackNode LiftNode2 { get { return _liftNode2; } }
        /// <summary>第二台提升机（没建就是 null）</summary>
        public RackLift Lift2 { get { return lift2; } }
        public int MaxLevel { get { return _maxLevel; } }
        public CargoLogistics Logistics { get { return _logistics; } }
        public CartTraffic Traffic { get { return _traffic; } }
        /// <summary>调度策略层（闭塞区间 / 待避格 / 单向换轨排 / 交叉口路权）</summary>
        public TrafficScheduler Scheduler { get { return _scheduler; } }

        /// <summary>某个货位、某一层处轨面的真实高度（托盘就坐在这个高度上）</summary>
        public float RailTopFor(RackNode node, int level) { return LocalRailTopY(node, level); }

        /// <summary>货物底面（托盘底面）在世界里的高度</summary>
        public float StackY(RackNode node, int level) { return LocalRailTopY(node, level) + palletOffsetY; }

        /// <summary>小车在某个货位、某一层时的行驶平面（车轮接触面）</summary>
        public float RideYForLevel(RackNode node, int level)
        {
            // ★ 换轨排上也按【纵向轨道】的行驶高度走，不看横向轨道自己的轨面。
            //   横向轨道（那两根跑轮台阶面）的顶面比纵向轨道轨面低 5 厘米左右，
            //   以前这里用 TransRailTopY，车一踏上换轨排整台车就往下沉 5 厘米，
            //   看着像"换轨时车掉下去"。统一用本层纵向轨面高度 = 换轨前后车身高度不变。
            return RailTop(level) - railStepHeight;
        }

        /// <summary>平台从收起位置到“刚好碰到托盘底面”的行程（逐货位算）</summary>
        public float ContactTravelFor(RackNode node, int level) { return ContactTravel(node, level); }

        public bool IsPortNode(RackNode n)
        {
            if (n == null) return false;
            for (int i = 0; i < ports.Count; i++)
                if (ports[i].node == n) return true;
            return false;
        }

        /// <summary>
        /// 这个端口是不是在提升机单元格的“外侧”（只能穿过提升机单元格才能到）。
        /// 1 号端口 (A=2,B=0) 就是这种情况：它的唯一相邻货位就是提升机单元格。
        /// </summary>
        public bool NeedsLiftPass(RackNode n)
        {
            return n != null && IsPortNode(n) && _liftNode != null && _liftNode.Neighbors.Contains(n);
        }

        public PortSlot PortByIndex(int index)
        {
            for (int i = 0; i < ports.Count; i++)
                if (ports[i].index == index) return ports[i];
            return null;
        }

        /// <summary>切换某个端口的状态（取货 / 出货）。运行中切换下一轮任务生效。</summary>
        public void SetPortMode(int index, PortMode mode)
        {
            PortSlot p = PortByIndex(index);
            if (p != null)
            {
                p.mode = mode;
                SetConfigMode(p.cell, mode);
                SimLog.Write("ShuttleDirector", "【端口状态】" + p.Label + " → " + PortConfig.ModeName(mode));
                return;
            }

            if (index >= 1 && index <= portConfigs.Count)
            {
                portConfigs[index - 1].mode = mode;
                SimLog.Write("ShuttleDirector", "【端口状态】端口" + index + " → " + PortConfig.ModeName(mode));
            }
        }

        void SetConfigMode(Vector2Int cell, PortMode mode)
        {
            for (int i = 0; i < portConfigs.Count; i++)
                if (portConfigs[i].cell == cell) portConfigs[i].mode = mode;
        }

        /// <summary>
        /// 把老场景里序列化下来的参数迁移到"分区存放"这套新规则上：
        ///   · storageLevels 以前是 {2,3,4,5,6}（1 层不放货），现在六层全用
        ///   · cargoUnitCount 以前是 40（只够摆 15 件），现在每层都摆货，要按配额抬高
        /// </summary>
        void MigrateZoneSettings()
        {
            int maxLevel = Mathf.Max(_maxLevel, 1);

            bool lacksLevel = storageLevels == null || storageLevels.Length < maxLevel;
            if (!lacksLevel)
            {
                for (int lv = 1; lv <= maxLevel; lv++)
                    if (System.Array.IndexOf(storageLevels, lv) < 0) { lacksLevel = true; break; }
            }
            if (lacksLevel)
            {
                storageLevels = new int[maxLevel];
                for (int lv = 1; lv <= maxLevel; lv++) storageLevels[lv - 1] = lv;
                SimLog.Write("ShuttleDirector",
                    "storageLevels 旧值不含第 1 层 → 已改为全部 " + maxLevel + " 层（A~F 六区，每层都存货）。");
            }

            int want = Mathf.Max(initialPerLevelA, 0)
                     + Mathf.Max(initialPerLevel, 0) * Mathf.Max(maxLevel - 1, 0) + 24;
            if (cargoUnitCount < want)
            {
                SimLog.Write("ShuttleDirector", string.Format(
                    "cargoUnitCount 旧值 {0} 不够摆满六个区（开局就要 {1} 件，另留 24 件在取货口/卡车上循环）→ 自动抬高到 {2}。",
                    cargoUnitCount, want - 24, want));
                cargoUnitCount = want;
            }

            if (initialPerLevel < 1) initialPerLevel = 5;
            if (initialPerLevelA < 1) initialPerLevelA = 8;

            // 第 1 层（A 区）开局 8 件就够：旧默认 12 会把最里面那一排塞满，
            // 一旦有车要进那一排取货，通道就只剩一条，容易互相顶死。序列化字段不会自动取新默认值，这里做一次性迁移。
            if (initialPerLevelA == 12)
            {
                initialPerLevelA = 8;
                SimLog.Write("ShuttleDirector",
                    "initialPerLevelA 旧默认 12（A 区塞满最里侧一排）→ 已按新默认改为 8，通道留空。");
            }

            // 托盘宽度 ×1.25（旧默认 1.05 → 1.3125）。序列化字段不会自动取新默认值，这里做一次性迁移。
            if (Mathf.Abs(palletWidthFactor - 1.05f) < 0.001f)
            {
                palletWidthFactor = 1.3125f;
                SimLog.Write("ShuttleDirector",
                    "palletWidthFactor 旧值 1.05（托盘宽 1.399）→ 按 ×1.25 改为 1.3125（托盘宽约 1.748）。");
            }
        }

        // ==================================================================
        // 提升机 / 出入库口的位置：按真实多层穿梭车库的布置迁移
        // ==================================================================

        /// <summary>
        /// 提升机位置迁移。
        /// 真实的多层穿梭车立库（多穿 / 四向穿梭板库）里，换层提升机设在货架【端部】——
        /// 就是靠出入库口的那一端；一个巷道一台，或者同一端并排两台（一台主用、一台分担/备用）。
        /// 提升机不会摆在库区正中间：那样车要先钻进存储区才够得着井道，
        /// 而且那一列会被当成通道用，和存货格互相抢路。
        /// 旧版第二台提升机默认放在 (A=7,B=3)，正在库区中部，这里做一次性迁移到端部。
        /// </summary>
        void MigrateLiftCells()
        {
            // 用户要求：两台提升机都朝「纵向轨道列号变大」的方向挪一格。
            // 场景里序列化的旧值是 (2,1) 与 (7,3)（第二台后来迁到过 (7,1)），这里统一迁到 (3,1) 与 (8,1)。
            if (liftCell.x == 2 && liftCell.y == 1)
            {
                liftCell = new Vector2Int(3, 1);
                SimLog.Write("ShuttleDirector",
                    "提升机1 位置：(A=2,B=1) → (A=3,B=1)（按要求的 +A 方向挪一格）。");
            }

            if (liftCell2 == liftCell) return;                       // 只开一台时不用管
            if ((liftCell2.x == 7 && liftCell2.y == 3) || (liftCell2.x == 7 && liftCell2.y == 1))
            {
                liftCell2 = new Vector2Int(8, 1);
                SimLog.Write("ShuttleDirector",
                    "提升机2 位置：(A=7) → (A=8,B=1)（按要求的 +A 方向挪一格，并回到端部那一排）。\n" +
                    "  两台提升机现在都在出入库口那一端、分列相距 5 格（真实多穿立库的布置：同端、分列，一台主用一台分担），\n" +
                    "  车不用再跑进库区中间去抢井道。");
            }
        }

        // ==================================================================
        public void Build()
        {
            if (_built) return;

            SimLog.Clear();

            // ---------- 1. 网格 ----------
            if (grid == null) grid = GetComponent<RackGrid>();
            if (grid == null) grid = gameObject.AddComponent<RackGrid>();
            grid.Build();
            if (grid.Nodes.Count == 0)
            {
                Debug.LogError("[ShuttleDirector] 没有扫描到任何轨道物体，请检查场景是否已加载、" +
                               "轨道物体是否命名为「纵向轨道A.B.C」「横向轨道P.Q」", this);
                return;
            }

            List<int> levels = grid.Levels;
            _maxLevel = levels.Count > 0 ? levels[levels.Count - 1] : 6;

            MigrateZoneSettings();
            MigrateLiftCells();

            // ---------- 2. 源物体 ----------
            Transform srcCart = RackGrid.FindByName(cartObjectName);
            if (srcCart == null) srcCart = RackGrid.FindByNameContains(CartName);
            Transform srcPallet = RackGrid.FindByName(palletObjectName);
            if (srcPallet == null) srcPallet = RackGrid.FindByNameContains(PalletName);
            _srcCart = srcCart;

            if (srcCart == null) Debug.LogError("[ShuttleDirector] 找不到「" + CartName + "」物体", this);

            // 场景里没有托盘模型（被删了）→ 程序生成一个调试用木托盘，货照样"坐在托盘上"。
            // 以后导入了真正的托盘模型，只要把它命名为「托盘」，这里就会自动改用真模型。
            if (srcPallet == null)
            {
                GameObject proto = PalletFactory.CreateTemplate();
                proto.transform.SetParent(transform, false);
                srcPallet = proto.transform;
                _generatedPallet = proto;
                SimLog.Write("ShuttleDirector",
                    "场景里没有「" + PalletName + "」模型 → 已程序生成调试用木托盘（1.14 × 0.95 × 0.19）。\n" +
                    "  导入真正的托盘模型后，把它命名为「" + PalletName + "」即可自动替换。");
            }

            _palletBottomY = 0f;
            if (srcPallet != null)
            {
                var r = srcPallet.GetComponentInChildren<Renderer>();
                if (r != null) _palletBottomY = r.bounds.min.y;
            }

            // ---------- 3. 主车模型 ----------
            GameObject primaryGo = null;
            if (prebuiltRig != null) primaryGo = prebuiltRig.gameObject;
            if (primaryGo == null)
            {
                Transform found = RackGrid.FindByName(RigRootName);
                if (found != null && found.parent == null) primaryGo = found.gameObject;
            }

            CartRig rig;
            if (primaryGo != null)
            {
                rig = primaryGo.GetComponent<CartRig>();
                if (rig == null) rig = primaryGo.AddComponent<CartRig>();
                Debug.Log("[ShuttleDirector] 接管场景中已有的小车模型：「" + primaryGo.name + "」", this);
            }
            else
            {
                primaryGo = new GameObject(RigRootName);
                primaryGo.transform.SetParent(transform, false);
                _spawned.Add(primaryGo);
                rig = primaryGo.AddComponent<CartRig>();
                rig.autoWheelRadius = autoWheelRadius;
                rig.wheelRadius = wheelRadius;
                rig.gaugeLongitudinal = gaugeLongitudinal;
                rig.gaugeTransverse = gaugeTransverse;
                rig.stepHeight = railStepHeight;
                rig.liftClearance = liftClearance;
            }

            // 先用轨道真实截面标定轮厚，再把车体总宽定成托盘宽度，最后建模
            CalibrateRig(rig);

            float palletWidth;
            float usePalletScale = ComputePalletScale(srcPallet, rig, out palletWidth);

            if (rig.gaugeLongitudinal > 0.01f) rig.totalWidth = rig.gaugeLongitudinal;
            rig.bodyWidthScale = Mathf.Max(bodyWidthFactor, 0.2f);
            rig.bodyLengthScale = Mathf.Clamp(bodyLengthFactor, 0.2f, 1.5f);

            // ★ 横向轮距对齐到「横向轨道两条跑轮台阶面的轴线间距」：
            //   换轨排节点 Z 就落在两条台阶面正中，所以轴线间距 = 2 × 横向轴线偏移（transverseZShift）。
            //   给 0 表示没有可用测量，此时 CartRig 沿用 bodyLengthScale 的老算法。
            float railGaugeT = 2f * grid.transverseZShift;
            rig.transverseGaugeTarget = railGaugeT > 0.30f ? railGaugeT : 0f;

            rig.Build(srcCart);
            CacheRigMetrics(rig);

            // 车轮接触面 = 第1层轨面（高处平面）− 台阶高 = 【低处平面】
            float lowPlane = RailTop(1) - railStepHeight;
            float rideY = lowPlane + rideYOffset;

            // 用 CartRig 实际算出的举升量（它会把请求值夹到不穿模的最大值）
            float realLift = rig.realLiftClearance > 0.001f ? rig.realLiftClearance : liftClearance;
            float contactTravel = Mathf.Max(RailTop(1) - (rideY + rig.platformTopRetracted), 0.01f);

            // ---------- 4. 各层行驶平面 ----------
            bool hadCell = grid.TryGetCell(liftCell.x, liftCell.y, out _liftNode);
            if (!hadCell)
            {
                _liftNode = grid.EnsureCell(liftCell.x, liftCell.y);
                if (_liftNode != null)
                    SimLog.Warn("ShuttleDirector", string.Format(
                        "提升机单元格 (A={0},B={1}) 的轨道物体已不存在（可能被人为删掉）。\n" +
                        "  已按同列相邻货位插值出交接节点：位置 {2}。\n" +
                        "  提升机 / 交通管制 / 寻路都会照这个节点工作。",
                        liftCell.x, liftCell.y, _liftNode.Pos.ToString("F3")));
            }

            _levelTopY = new float[_maxLevel + 2];
            float y1 = RailTop(1);
            for (int c = 0; c < _levelTopY.Length; c++)
                _levelTopY[c] = _liftNode != null
                    ? RideYForLevel(_liftNode, Mathf.Clamp(c, 1, _maxLevel))
                    : rideY + (RailTop(c) - y1);

            // ---------- 5. 进出货口（先建端口，货物池要用它排货位）----------
            SetupPorts();

            // ---------- 5b. 调度策略层（第一刀：闭塞区间 / 待避格 / 单向 / 交叉口路权）----------
            // 必须在任务池之前建：待避格要参与“哪些格子不摆货”的判定。
            _scheduler = new TrafficScheduler(this, grid);
            _scheduler.Build();
            SimLog.Write("ShuttleDirector", _scheduler.Describe());

            // ---------- 6. 提升机 ----------
            BuildLift(rig, palletWidth);
            BuildSecondLift(rig, palletWidth);

            // ---------- 7. 货物池 ----------
            BuildCargoUnits(srcPallet, usePalletScale);
            LogAssemblyCheck(rig);

            // 程序生成的托盘模板只是"模具"，每个货物单元都已经 Instantiate 出一份自己的托盘，模具可以删掉
            if (_generatedPallet != null)
            {
                _generatedPallet.SetActive(false);
                Destroy(_generatedPallet);
                _generatedPallet = null;
                srcPallet = null;          // 模具已删，下面"隐藏原物体"就不用再管它
            }

            // ---------- 8. 交通管制 ----------
            _traffic = new CartTraffic(this, grid);
            _traffic.Scheduler = _scheduler;

            // ---------- 9. 任务池（必须在车队之前建好：司机要拿它领任务）----------
            _logistics = new CargoLogistics(this, grid, ports, _units, _liftNode);

            // ---------- 10. 车队 ----------
            BuildFleet(primaryGo, rideY, realLift, contactTravel);

            // ---------- 11. 初始货物摆放 ----------
            _logistics.Initialize();

            // ---------- 11. 隐藏原物体 ----------
            if (srcCart != null) srcCart.gameObject.SetActive(false);
            if (srcPallet != null) srcPallet.gameObject.SetActive(false);

            _built = true;

            // 场景标注（线框）：要等端口配置好之后再建，否则端口框会缺
            if (showAnnotations)
            {
                _annotations = RackAnnotations.Build(transform, grid, this);
                _annotations.SetVisible(true);
                SimLog.Write("ShuttleDirector", "已生成场景标注：两条换轨排（青）、两台提升机（橙）、三个端口（取绿 / 出粉红）。");
            }

            LogRailTopSpread();

            SimLog.Write("ShuttleDirector", string.Format(
                "搭建完成\n" +
                "  车体轮廓：宽 {0:F3} × 深 {1:F3}，平台空行程 {2:F3} + 顶升 {3:F3}\n" +
                "  轮距：纵向 {4:F3}  横向 {5:F3}，轨道台阶高 {6:F3}\n" +
                "  车轮接触面（低处平面）第1层 = {7:F3}\n" +
                "  各层行驶平面：{8}\n" +
                "  车队：{9} 台　　提升机单元格：{10}　　层数上限 {11}",
                rig.bodyWidth, rig.bodyDepth, contactTravel, realLift,
                rig.gaugeLongitudinal, rig.gaugeTransverse, railStepHeight,
                rideY, LevelTableString(), fleet.Count, liftCell, _maxLevel));

            SimLog.Write("ShuttleDirector", _traffic.Dump());
        }

        string LevelTableString()
        {
            var sb = new System.Text.StringBuilder();
            for (int c = 1; c <= _maxLevel; c++) sb.AppendFormat("C{0}={1:F2} ", c, _levelTopY[c]);
            return sb.ToString();
        }

        // ==================================================================
        // 端口
        // ==================================================================
        void SetupPorts()
        {
            ports.Clear();

            var found = new List<Vector2Int>();

            if (autoDetectPorts)
            {
                foreach (var n in grid.CellNodes)
                {
                    if (n.B != 0) continue;
                    var c = new Vector2Int(n.A, n.B);
                    if (!found.Contains(c)) found.Add(c);
                }
            }
            for (int i = 0; i < portConfigs.Count; i++)
                if (!found.Contains(portConfigs[i].cell)) found.Add(portConfigs[i].cell);

            found.Sort(delegate (Vector2Int a, Vector2Int b)
            {
                if (a.x != b.x) return a.x.CompareTo(b.x);
                return a.y.CompareTo(b.y);
            });

            var cells = new List<Vector2Int>();
            for (int i = 0; i < found.Count; i++)
            {
                RackNode n;
                if (!grid.TryGetCell(found[i].x, found[i].y, out n))
                    n = grid.EnsureCell(found[i].x, found[i].y);
                if (n == null) continue;

                var p = new PortSlot();
                p.index = cells.Count + 1;
                p.cell = found[i];
                p.node = n;
                p.mode = LookupMode(found[i]);
                ports.Add(p);
                cells.Add(found[i]);
            }

            // 同步给 RackGrid（IsPortCell 用它把端口排除在存货位之外）
            grid.portCells.Clear();
            grid.portCells.AddRange(cells);

            var names = new List<string>();
            for (int i = 0; i < ports.Count; i++)
                names.Add(ports[i].Label + "=" + ports[i].ModeName);

            SimLog.Write("ShuttleDirector", string.Format(
                "进出货口识别：共 {0} 个（B=0 那一排，按列号从小到大编号）\n  {1}\n" +
                "  取货 = 货物从这里进库；出货 = 货物从这里出库。可以在菜单「工具/穿梭车货架/端口状态」里改。",
                ports.Count, string.Join("　", names.ToArray())));
        }

        PortMode LookupMode(Vector2Int cell)
        {
            for (int i = 0; i < portConfigs.Count; i++)
                if (portConfigs[i].cell == cell) return portConfigs[i].mode;
            return PortMode.Pickup;
        }

        // ==================================================================
        // 提升机
        // ==================================================================

        /// <summary>
        /// 货架第 6 层顶部（层顶横梁）的世界高度。两台提升机的顶梁都对齐到这里，
        /// 这样提升机的顶部结构与货架顶层齐平，不会一高一矮。
        /// </summary>
        float RackTopY()
        {
            float top = float.MinValue;
            var rs = Object.FindObjectsOfType<Renderer>();
            for (int i = 0; i < rs.Length; i++)
            {
                var r = rs[i];
                if (r == null) continue;
                if (r.GetComponentInParent<RackLift>() != null) continue;   // 别把提升机自己算进去
                Bounds b = r.bounds;
                // 模型里混着一些跑到几百米外的零碎件，按尺寸与高度把它们排除掉
                if (b.max.y < 0.5f || b.max.y > 40f) continue;
                if (b.size.x > 60f || b.size.z > 60f) continue;
                // 竖直立柱/贴条（水平截面很小）的顶比横梁高，不能拿它当"第六层顶端的横梁"
                if (b.size.x < 0.6f && b.size.z < 0.6f) continue;
                if (b.max.y > top) top = b.max.y;
            }
            return top;
        }

        /// <summary>
        /// 诊断用：把一台提升机所有零件的世界包围盒汇总成「中心 + 尺寸」。
        /// 用来判断"模型看着跑出单元格"到底是根节点跑偏，还是零件建歪了。
        /// </summary>
        string LiftBoundsText(GameObject go)
        {
            if (go == null) return "(无)";
            var rs = go.GetComponentsInChildren<Renderer>(true);
            if (rs.Length == 0) return "(无渲染器)";
            Bounds b = rs[0].bounds;
            for (int i = 1; i < rs.Length; i++) b.Encapsulate(rs[i].bounds);
            return "中心 " + b.center.ToString("F2") + " 尺寸 " + b.size.ToString("F2");
        }

        /// <summary>
        /// 编辑期专用：把场景里那台「穿梭车」按【运行时同一套标定】重建一遍。
        /// 不进 Play 也能看到最终车型（轮距、车壳比例、轮厚都和运行时一致）。
        /// 运行时 Build() 会接管同一个物体再建一次，所以不会出现两套模型。
        /// </summary>
        public string BuildSceneCartModelForEditor(Transform targetRoot)
        {
            if (targetRoot == null) return "重建目标为空。";
            if (grid == null) grid = GetComponent<RackGrid>();
            if (grid == null) grid = gameObject.AddComponent<RackGrid>();
            grid.Build();
            if (grid.Nodes.Count == 0)
                return "没有扫描到任何轨道物体（检查轨道命名），无法标定轮距。";

            Transform srcCart = RackGrid.FindByName(cartObjectName);
            if (srcCart == null) srcCart = RackGrid.FindByNameContains(CartName);
            Transform srcPallet = RackGrid.FindByName(palletObjectName);
            if (srcPallet == null) srcPallet = RackGrid.FindByNameContains(PalletName);
            if (srcCart == null) return "找不到「" + CartName + "」源模型。";
            _srcCart = srcCart;

            _palletBottomY = 0f;
            if (srcPallet != null)
            {
                var pr = srcPallet.GetComponentInChildren<Renderer>();
                if (pr != null) _palletBottomY = pr.bounds.min.y;
            }

            var go = targetRoot.gameObject;
            var rig = go.GetComponent<CartRig>();
            if (rig == null) rig = go.AddComponent<CartRig>();

            rig.autoWheelRadius = autoWheelRadius;
            rig.wheelRadius = wheelRadius;
            rig.gaugeLongitudinal = gaugeLongitudinal;
            rig.gaugeTransverse = gaugeTransverse;
            rig.stepHeight = railStepHeight;
            rig.liftClearance = liftClearance;

            // 与运行时完全相同的三步标定
            CalibrateRig(rig);
            float palletWidth;
            ComputePalletScale(srcPallet, rig, out palletWidth);
            if (rig.gaugeLongitudinal > 0.01f) rig.totalWidth = rig.gaugeLongitudinal;
            rig.bodyWidthScale = Mathf.Max(bodyWidthFactor, 0.2f);
            rig.bodyLengthScale = Mathf.Clamp(bodyLengthFactor, 0.2f, 1.5f);
            float railGaugeT = 2f * grid.transverseZShift;
            rig.transverseGaugeTarget = railGaugeT > 0.30f ? railGaugeT : 0f;

            rig.Build(srcCart);

            return string.Format(
                "已按运行时标定重建：「{0}」\n\n" +
                "车壳：宽 {1:F3} × 深 {2:F3} × 高 {3:F3}\n" +
                "轮距：纵向 {4:F3}　横向 {5:F3}\n" +
                "车轮半径 {6:F3}　轮厚 纵向 {7:F3} / 横向 {8:F3}\n\n" +
                "运行时 Build() 会接管这台车再建一次，所以不会重复。",
                go.name, rig.bodyWidth, rig.bodyDepth, rig.shellHeight,
                rig.gaugeLongitudinal, rig.gaugeTransverse, rig.wheelRadius,
                rig.wheelWidthLong, rig.wheelWidthTran);
        }

        void BuildLift(CartRig rig, float palletWidth)
        {
            GameObject liftGo = null;
            if (prebuiltLift != null) liftGo = prebuiltLift.gameObject;
            if (liftGo == null)
            {
                Transform found = RackGrid.FindByName(LiftRootName);
                if (found != null && found.parent == null) liftGo = found.gameObject;
            }

            if (buildLift && liftGo == null)
            {
                liftGo = new GameObject(LiftRootName);
                liftGo.transform.SetParent(transform, false);
                _spawned.Add(liftGo);
            }
            if (liftGo == null) return;

            lift = liftGo.GetComponent<RackLift>();
            if (lift == null) lift = liftGo.AddComponent<RackLift>();

            // 单元格换了位置就必须重建：RackLift.Build 会把整台提升机的 transform 吸附到单元格中心，
            // 只改 cell 字段而不重建，模型就会还留在旧位置（看上去像“提升机没挪”）。
            bool cellChanged = lift.cell != liftCell;
            lift.cell = liftCell;
            // 场景里 liftSpeed 序列化成了 2，这里兜一个下限，保证演示节奏不要太拖
            lift.moveSpeed = Mathf.Max(liftSpeed, 3.2f);
            lift.lengthScale = Mathf.Max(liftLengthScale, 0.05f);
            lift.widthScale = Mathf.Max(liftWidthScale, 0.05f);

            float liftWidth = Mathf.Max(rig.bodyWidth, palletWidth > 0.01f ? palletWidth : rig.bodyWidth);
            // 顶梁对齐货架第 6 层顶部
            float rackTop = RackTopY();
            if (rackTop > 0f) lift.topYTarget = rackTop;

            if (cellChanged
                || !lift.HasBuilt
                || Mathf.Abs(lift.builtCartWidth - liftWidth) > 0.02f
                || Mathf.Abs(lift.builtCartDepth - rig.bodyDepth) > 0.02f
                || Mathf.Abs(lift.builtLengthScale - lift.lengthScale) > 0.001f
                || Mathf.Abs(lift.builtWidthScale - lift.widthScale) > 0.001f
                || Mathf.Abs(lift.builtTopY - lift.topYTarget) > 0.01f)
                lift.Build(grid, _levelTopY, _maxLevel, liftWidth, rig.bodyDepth);
        }

        /// <summary>
        /// 第二台提升机：和第一台完全同款（RackLift 自建模型、同样的 lengthScale/widthScale），只占一个单元格。
        /// 位置默认 (A=7,B=3)，也就是纵向轨道 7.3.1 那一格。
        /// 目的：三台车不必全部挤到 A=2 列那唯一的井道口排队（实测那里一堵就是三车互锁）。
        /// </summary>
        void BuildSecondLift(CartRig rig, float palletWidth)
        {
            lift2 = null;
            _liftNode2 = null;
            if (!buildSecondLift) return;

            if (liftCell2.x == liftCell.x && liftCell2.y == liftCell.y)
            {
                Debug.LogWarning("[ShuttleDirector] 第二台提升机和第一台选了同一个单元格，已跳过。", this);
                return;
            }

            _liftNode2 = grid.EnsureCell(liftCell2.x, liftCell2.y);
            if (_liftNode2 == null)
            {
                Debug.LogWarning("[ShuttleDirector] 第二台提升机的单元格 (A=" + liftCell2.x + ",B=" + liftCell2.y + ") 在网格里不存在，已跳过。", this);
                return;
            }

            // ★ 场景里已经有一台常驻的「提升机2」（编辑期菜单生成的）就复用它，
            //   不要再 new 一个，否则 Play 之后场景里会出现两台重叠的提升机2、而且退出 Play 就消失。
            GameObject go = null;
            if (prebuiltLift2 != null) go = prebuiltLift2.gameObject;
            if (go == null)
            {
                Transform found = RackGrid.FindByName(LiftRootName + "2");
                if (found != null && found.parent == null) go = found.gameObject;
            }
            bool isNew = false;
            if (go == null)
            {
                go = new GameObject(LiftRootName + "2");   // 提升机2
                go.transform.SetParent(transform, false);
                _spawned.Add(go);
                isNew = true;
            }

            lift2 = go.GetComponent<RackLift>();
            if (lift2 == null) lift2 = go.AddComponent<RackLift>();
            lift2.cell = liftCell2;
            lift2.moveSpeed = Mathf.Max(liftSpeed, 3.2f);
            lift2.lengthScale = Mathf.Max(liftLengthScale, 0.05f);
            lift2.widthScale = Mathf.Max(liftWidthScale, 0.05f);

            float liftWidth = Mathf.Max(rig.bodyWidth, palletWidth > 0.01f ? palletWidth : rig.bodyWidth);
            float rackTop = RackTopY();
            if (rackTop > 0f) lift2.topYTarget = rackTop;

            if (!lift2.HasBuilt
                || Mathf.Abs(lift2.builtCartWidth - liftWidth) > 0.02f
                || Mathf.Abs(lift2.builtCartDepth - rig.bodyDepth) > 0.02f
                || Mathf.Abs(lift2.builtLengthScale - lift2.lengthScale) > 0.001f
                || Mathf.Abs(lift2.builtWidthScale - lift2.widthScale) > 0.001f
                || Mathf.Abs(lift2.builtTopY - lift2.topYTarget) > 0.01f)
            {
                lift2.Build(grid, _levelTopY, _maxLevel, liftWidth, rig.bodyDepth);
            }
            else
            {
                // 不需要重建时也要把模型吸附到单元格中心：
                // 编辑期生成的位置可能来自旧版本的 liftCell2、或者被人手动挪过，
                // 不吸附的话 Play 之后它就会"留在原地"，看起来像是运行时偏了。
                Vector3 want = new Vector3(_liftNode2.Pos.x, 0f, _liftNode2.Pos.z);
                if ((go.transform.position - want).sqrMagnitude > 1e-6f)
                {
                    Debug.LogWarning("[ShuttleDirector] 提升机2 原位 " + go.transform.position.ToString("F3")
                        + " 与单元格 (A=" + liftCell2.x + ",B=" + liftCell2.y + ") 中心 "
                        + want.ToString("F3") + " 不一致，已吸附。", this);
                    go.transform.position = want;
                }
            }

            Debug.Log("[提升机2诊断] 复用=" + (!isNew) + " 物体=" + go.name
                      + " 父=" + (go.transform.parent != null ? go.transform.parent.name : "无")
                      + " 现位=" + go.transform.position.ToString("F3")
                      + " 单元格节点=" + _liftNode2.Pos.ToString("F3")
                      + " cell=(" + lift2.cell.x + "," + lift2.cell.y + ")"
                      + " 包围盒=" + LiftBoundsText(go), this);
            Debug.Log("[提升机2格位] (A=" + liftCell2.x + ",B=" + liftCell2.y + ")\n"
                      + grid.ExplainCell(liftCell2.x, liftCell2.y), this);

            Debug.Log("[ShuttleDirector] 第二台提升机" + (isNew ? "已新建" : "复用场景里的常驻模型")
                      + "：单元格 (A=" + liftCell2.x + ",B=" + liftCell2.y + ")，位置 "
                      + _liftNode2.Pos.ToString("F2"), this);
        }

        // ==================================================================
        // 货物池
        // ==================================================================
        void BuildCargoUnits(Transform srcPallet, float usePalletScale)
        {
            _units.Clear();

            var pool = new GameObject(PoolRootName);
            pool.transform.SetParent(transform, false);
            _poolRoot = pool.transform;
            _spawned.Add(pool);

            int count = Mathf.Max(1, cargoUnitCount);
            for (int i = 0; i < count; i++)
            {
                var go = new GameObject(CargoUnit.UnitName + (i + 1));
                go.transform.SetParent(_poolRoot, false);
                if (srcPallet != null) go.transform.rotation = srcPallet.root.rotation;

                var u = go.AddComponent<CargoUnit>();
                u.Serial = i + 1;
                u.restBottomY = _palletBottomY;
                u.visualParent = _poolRoot;
                u.Build(srcPallet, createCargoBox, _poolRoot, usePalletScale, cargoBoxScale, palletWidthTrim,
                        palletOverallScale);
                _units.Add(u);
            }
        }

        // ==================================================================
        // 车队
        // ==================================================================
        void BuildFleet(GameObject primaryGo, float rideY, float realLift, float contactTravel)
        {
            fleet.Clear();

            int n = Mathf.Clamp(fleetSize, 1, 6);

            var rigs = new List<GameObject>();
            rigs.Add(primaryGo);

            // 主车必须【先建好再克隆】：克隆是 Instantiate 整棵层级，
            // 顺序反了就会把重建之前的旧部件一起复制给 2、3 号车（外观/尺寸就对不上了）。
            CartRig primaryRig = primaryGo.GetComponent<CartRig>();
            if (primaryRig == null) primaryRig = primaryGo.AddComponent<CartRig>();
            primaryRig.Build(_srcCart);

            // 第 2 台起的车体直接克隆第 1 台（外观、轮距、平台完全一致）
            for (int i = 1; i < n; i++)
            {
                GameObject clone = Instantiate(primaryGo, transform, true);
                clone.name = RigRootName + "_" + (i + 1);
                rigs.Add(clone);
                _spawned.Add(clone);
            }

            for (int i = 0; i < rigs.Count; i++)
            {
                GameObject rigGo = rigs[i];
                rigGo.transform.position = new Vector3(rigGo.transform.position.x, rideY, rigGo.transform.position.z);

                CartRig rig = rigGo.GetComponent<CartRig>();
                if (rig == null) rig = rigGo.AddComponent<CartRig>();
                rig.AdoptClone();                      // 主车已是 _ready，这里直接返回；克隆体接管现成模型

                ShuttleCart cart = rigGo.GetComponent<ShuttleCart>();
                if (cart == null) cart = rigGo.AddComponent<ShuttleCart>();

                cart.speed = cartSpeed;
                cart.switchSpeedFactor = switchSpeedFactor;
                cart.switchDuration = switchDuration;
                cart.platformDuration = platformDuration;
                cart.Init(grid, rideY);

                ShuttleCart c = cart;                     // 闭包捕获用局部变量
                cart.NodeY = delegate (RackNode node) { return RideYForLevel(node, c.Level); };
                cart.NodeXZ = delegate (RackNode node) { return grid.NodePosAtLevel(node, c.Level); };
                cart.Level = 1;
                cart.liftClearance = realLift;
                cart.contactTravel = contactTravel;

                CartAgent agent = rigGo.GetComponent<CartAgent>();
                if (agent == null) agent = rigGo.AddComponent<CartAgent>();
                agent.Init(this, _traffic, _logistics, i + 1, cart);

                // 交接闸门：进提升机单元格前，轿厢必须在【本车所在层】
                CartAgent ca = agent;
                cart.gateNode = _liftNode;
                cart.gateReady = delegate { return LiftReadyForLevel(c.Level); };
                cart.gatePrepare = delegate
                {
                    if (lift == null || lift.Carriage == null || lift.IsMoving) return;
                    if (lift.CurrentLevel == c.Level) return;
                    if (_traffic == null) return;
                    if (!_traffic.HoldsLift(ca) && _traffic.LiftOwner != null) return;   // 别人在用，别抢
                    StartCoroutine(lift.MoveToLevel(c.Level));
                };
                cart.gateDetail = delegate
                {
                    if (lift == null || lift.Carriage == null) return "没有提升机";
                    return string.Format("轿厢第 {0} 层，升降中={1}，轿厢 Y={2:F3}，期望 Y={3:F3}，最大层={4}",
                        lift.CurrentLevel, lift.IsMoving,
                        lift.Carriage.position.y,
                        _levelTopY != null ? _levelTopY[Mathf.Clamp(c.Level, 1, _maxLevel)] : 0f,
                        _maxLevel);
                };

                RackNode start = PickStartNode(i);
                if (start != null) cart.TeleportTo(start);

                _traffic.Register(agent);
                fleet.Add(agent);
            }
        }

        RackNode PickStartNode(int i)
        {
            // 初始位置分散到不同列（都在提升机列以外：那一列是单通道，开局就占着会互相堵）
            var cands = new Vector2Int[]
            {
                new Vector2Int(liftCell.x + 1, 3),
                new Vector2Int(liftCell.x + 3, 3),
                new Vector2Int(liftCell.x - 1, 3),
                new Vector2Int(liftCell.x + 5, 3),
                new Vector2Int(liftCell.x - 3, 4),
                new Vector2Int(liftCell.x + 7, 3)
            };

            if (i < cands.Length)
            {
                RackNode n;
                if (grid.TryGetCell(cands[i].x, cands[i].y, out n) && n != _liftNode && !IsPortNode(n)) return n;
            }

            // 退而求其次：任意一个空着的纵向货位
            foreach (var c in grid.CellNodes)
            {
                if (c == _liftNode) continue;
                if (IsPortNode(c)) continue;
                bool taken = false;
                for (int k = 0; k < fleet.Count; k++)
                    if (fleet[k] != null && fleet[k].Cart != null && fleet[k].Cart.CurrentNode == c) { taken = true; break; }
                if (!taken) return c;
            }
            return null;
        }

        /// <summary>轿厢是否停在指定层（交接闸门用）</summary>
        bool LiftReadyForLevel(int level)
        {
            if (lift == null || lift.Carriage == null) return true;
            if (lift.IsMoving) return false;

            int lv = Mathf.Clamp(level, 1, _maxLevel);
            if (lift.CurrentLevel != lv) return false;

            float want = _levelTopY != null ? _levelTopY[lv] : 0f;
            return Mathf.Abs(lift.Carriage.position.y - want) <= 0.03f;
        }

        // ==================================================================
        // 层高与轨面
        // ==================================================================
        float RailTop(int c)
        {
            float t = grid.LevelRailTopY(c);
            if (float.IsNaN(t)) t = grid.LevelY(c);
            if (float.IsNaN(t)) return _palletBottomY;
            return t;
        }

        /// <summary>某个货位、某一层处轨面的【真实】高度（托盘就坐在这个高度上）</summary>
        float LocalRailTopY(RackNode node, int level)
        {
            if (node != null && grid != null)
            {
                if (node.Kind == RackNodeKind.Longitudinal)
                {
                    float y = grid.RailTopForCell(node.A, node.B, level, node.Pos);
                    if (!float.IsNaN(y)) return y;
                }
                else
                {
                    float y = grid.TransRailTopY(node.P, node.A, level);
                    if (!float.IsNaN(y)) return y;
                }
            }
            return RailTop(level);
        }

        /// <summary>
        /// 平台从收起位置升到“刚好碰到托盘底面”需要的行程。逐货位算（货架有倾斜）。
        /// </summary>
        float ContactTravel(RackNode node, int level)
        {
            float railTop = LocalRailTopY(node, level) + palletOffsetY;
            float rigY = LocalRailTopY(node, level) - railStepHeight;
            float t = railTop - (rigY + _platformTopRetracted);
            float max = Mathf.Max(_platformStroke, 0.005f);
            if (t > max)
            {
                SimLog.Warn("ShuttleDirector", string.Format(
                    "货位 {0}（第 {1} 层）处轨面 {2:F3} 比小车行驶平面 {3:F3} 高出太多（{4:F3}），" +
                    "超过平台总行程 {5:F3}，已夹紧。请检查轨面高度是否正常。",
                    node, level, railTop, rigY, t, max));
                t = max;
            }
            return Mathf.Max(t, 0.002f);
        }

        float _platformTopRetracted = 1f;
        float _platformStroke = 0.1f;

        /// <summary>把主车模型的平台尺寸记下来给 ContactTravel 用</summary>
        void CacheRigMetrics(CartRig rig)
        {
            _platformTopRetracted = rig.platformTopRetracted;
            _platformStroke = rig.platformStroke;
        }

        /// <summary>把所有货位第 1 层的实测轨面高度和层平均值比一下 —— 看货架到底斜多少</summary>
        void LogRailTopSpread()
        {
            if (grid == null) return;
            float avg = RailTop(1);
            float minD = 0f, maxD = 0f;
            RackNode minN = null, maxN = null;
            int cnt = 0;
            foreach (var n in grid.CellNodes)
            {
                float y = LocalRailTopY(n, 1);
                if (float.IsNaN(y)) continue;
                float d = y - avg;
                cnt++;
                if (d < minD) { minD = d; minN = n; }
                if (d > maxD) { maxD = d; maxN = n; }
            }
            if (cnt == 0) return;
            SimLog.Write("ShuttleDirector", string.Format(
                "轨面实测（第1层，共 {0} 个货位）：层平均值 = {1:F3}\n" +
                "  最低 {2:F3}（偏差 {3:F3}{4}）  最高 {5:F3}（偏差 {6:F3}{7}）\n" +
                "  → 货架倾斜导致的极差 = {8:F3}。托盘现在按【各自货位的实测轨面】落位，所以不会悬空。",
                cnt, avg,
                avg + minD, minD, minN != null ? " @ " + minN : "",
                avg + maxD, maxD, maxN != null ? " @ " + maxN : "",
                maxD - minD));
        }

        /// <summary>按场景里的真实轨道截面标定小车的轮距 / 轮宽 / 车宽上限</summary>
        void CalibrateRig(CartRig rig)
        {
            RackNode liftN;
            grid.TryGetCell(liftCell.x, liftCell.y, out liftN);

            var cands = new List<RackNode>();
            if (liftN != null) cands.Add(liftN);
            int guard = 0;
            foreach (var n in grid.CellNodes)
            {
                if (n == liftN) continue;
                cands.Add(n);
                if (++guard >= 8) break;
            }

            bool done = false;
            for (int i = 0; i < cands.Count && !done; i++)
            {
                var n = cands[i];
                Transform rail = grid.GetLongRail(n.A, n.B, grid.workLevel);
                if (rail == null) rail = grid.GetLongRail(n.A, n.B, 1);
                if (rail == null) continue;

                var p = grid.ProbeProfile(rail, null, n.Pos, true, railStepHeight);
                if (!p.Ok)
                {
                    SimLog.Write("ShuttleDirector", "【纵向轨道】截面实测（" + rail.name + "）失败：" + p.Note + "\n" + p.Dump);
                    continue;
                }
                SimLog.Write("ShuttleDirector", "【纵向轨道】截面实测（" + rail.name + "）：" + p + "\n" + p.Dump);
                rig.ApplyRailProfile(0f, p.LedgeWidth, 0f, 0f, 0f, 0f, true, false);
                done = true;
            }
            if (!done)
                SimLog.Warn("ShuttleDirector",
                    "【纵向轨道】所有候选轨道都测不出截面 → 只能退回 Inspector 里手填的轮距/轮宽（车轮可能仍与挡板重叠）。");

            int tried = 0;
            foreach (var n in grid.Nodes)
            {
                if (n.Kind != RackNodeKind.Transverse) continue;
                if (++tried > 6) break;

                Transform rail = grid.GetTransRail(n.P, n.A);
                if (rail == null) continue;

                var p = grid.ProbeProfile(rail, null, n.Pos, false, railStepHeight);
                if (!p.Ok)
                {
                    SimLog.Write("ShuttleDirector", "【横向轨道】截面实测（" + rail.name + "）失败：" + p.Note + "\n" + p.Dump);
                    continue;
                }
                SimLog.Write("ShuttleDirector", "【横向轨道】截面实测（" + rail.name + "）：" + p + "\n" + p.Dump);
                rig.ApplyRailProfile(p.SingleRail ? 0f : p.Gauge, p.LedgeWidth, 0f, 0f, 0f,
                                     p.LedgeCenter, false, p.SingleRail);
                break;
            }
        }

        /// <summary>
        /// 车 / 托盘 / 货箱 的竖向装配自检：三者两两接触、互不重合。
        /// 高度都相对「车轮接触面」（= 车体 rig 原点 = 该层行驶平面）。
        /// </summary>
        void LogAssemblyCheck(CartRig rig)
        {
            if (rig == null) return;

            CargoUnit sample = null;
            for (int i = 0; i < _units.Count; i++)
                if (_units[i] != null && _units[i].PalletHeight > 0.01f) { sample = _units[i]; break; }
            if (sample == null) return;

            float plate = rig.platformTopRetracted;                 // 台面收起时的顶面
            float stroke = rig.platformStroke;                      // 顶升行程
            float palletBottom = Mathf.Max(railStepHeight + palletOffsetY, 0f); // 托盘静置在轨道上平面时的高度
            float gapEmpty = palletBottom - plate;                  // 空车从托盘下方钻过时的间隙
            float palletTopOnCart = palletBottom + sample.PalletHeight;
            float boxTop = palletTopOnCart + sample.BoxHeight;

            string okEmpty = gapEmpty > 0.002f ? "不重合 ✓" : "会插进托盘 ✗";
            SimLog.Write("ShuttleDirector", string.Format(
                "竖向装配自检（高度都相对车轮接触面）：\n" +
                "  车壳顶面 {0:F3} ／ 放货台顶面：收起 {1:F3}、举升 {2:F3}（行程 {3:F3}）\n" +
                "  ① 空车从货位托盘下方通过：托盘底面 {4:F3} − 台面收起 {1:F3} = 间隙 {5:F3} → {6}\n" +
                "  ② 举升取货：台面顶面升到 {4:F3} = 托盘底面 → 间隙 0.000 → 接触 ✓\n" +
                "  ③ 驮货时：托盘 {4:F3} ~ {7:F3}（高 {8:F3}），货箱 {7:F3} ~ {9:F3}（高 {10:F3}）→ 箱底=托盘顶，间隙 0.000 → 接触 ✓\n" +
                "  竖向三段首尾相接、无任何重叠；横向托盘 {11:F3} 宽于车体（两侧悬出，悬在台面上方，不与车体重合）。",
                rig.shellTopY, plate, plate + stroke, stroke,
                palletBottom, gapEmpty, okEmpty,
                palletTopOnCart, sample.PalletHeight, boxTop, sample.BoxHeight,
                sample.UnitWidth));
        }

        /// <summary>算托盘缩放倍率（同时返回缩放后的托盘宽度）</summary>
        float ComputePalletScale(Transform srcPallet, CartRig rig, out float palletWidth)
        {
            float k = Mathf.Max(palletScale, 0.01f);
            palletWidth = 0f;
            if (srcPallet == null) return k;

            var rs = srcPallet.GetComponentsInChildren<Renderer>();
            float origW = 0f;
            if (rs != null && rs.Length > 0)
            {
                Bounds b = rs[0].bounds;
                for (int i = 1; i < rs.Length; i++) b.Encapsulate(rs[i].bounds);
                origW = b.size.x;
            }
            if (origW < 0.01f) return k;

            if (autoFitPalletToGauge)
            {
                float target = rig.gaugeLongitudinal * Mathf.Max(palletWidthFactor, 0.1f);
                k = target / origW;
                float trim = Mathf.Clamp(palletWidthTrim, 0.1f, 4f);
                SimLog.Write("ShuttleDirector", string.Format(
                    "托盘原宽 {0:F3}，纵向轮距 {1:F3} × 倍率 {2:F3} → 托盘目标宽 {3:F3}。\n" +
                    "  已把托盘缩放到 {4:F3} 倍；宽度再 × {5:F3}（palletWidthTrim）→ 最终宽 {6:F3}，深度/高度不变。",
                    origW, rig.gaugeLongitudinal, palletWidthFactor, target, k, trim, origW * k * trim));
            }
            else
            {
                SimLog.Write("ShuttleDirector",
                    "autoFitPalletToGauge 已关闭 → 托盘按 palletScale = " + k.ToString("F3") + " 缩放。");
            }

            palletWidth = origW * k * Mathf.Clamp(palletWidthTrim, 0.1f, 4f);
            return k;
        }

        // ==================================================================
        // 每帧
        // ==================================================================
        void Update()
        {
            if (!_built) return;

            if (Application.isPlaying && _logistics != null)
            {
                _logistics.Tick();
                if (_traffic != null)
                {
                    _traffic.TickLiveness();
                    // 提升机锁定规则③：没人锁着的提升机默认回 1 层
                    _traffic.TickLiftIdleReturn();
                }

                if (logTrafficPeriodically)
                {
                    _logTimer += Time.deltaTime;
                    if (_logTimer >= 5f)
                    {
                        _logTimer = 0f;
                        SimLog.Write("ShuttleDirector", _traffic.Dump());
                    }
                }
            }

            BuildStatusText();

            if (!showReferenceLines) return;

            RackNode node = null;
            float level = 1f;
            if (fleet.Count > 0 && fleet[0] != null && fleet[0].Cart != null && fleet[0].Cart.CurrentNode != null)
            {
                node = fleet[0].Cart.CurrentNode;
                level = fleet[0].Level;
            }
            if (node == null) return;

            Vector3 c = node.Pos;
            float high = RailTop((int)level);
            float low = high - railStepHeight;
            float wheel = fleet[0].Cart.travelY;

            Vector3 half = Vector3.back * refLineLength * 0.5f;
            Debug.DrawLine(c - half + Vector3.up * high, c + half + Vector3.up * high, new Color(0.2f, 1f, 0.3f));
            Debug.DrawLine(c - half + Vector3.up * low, c + half + Vector3.up * low, new Color(1f, 0.9f, 0.2f));
            Debug.DrawLine(c - half + Vector3.up * wheel, c + half + Vector3.up * wheel, new Color(0.3f, 0.9f, 1f));
        }

        void BuildStatusText()
        {
            if (_logistics == null) return;

            int busy = 0;
            for (int i = 0; i < fleet.Count; i++)
                if (fleet[i] != null && fleet[i].IsWorking) busy++;

            status = string.Format("车队 {0} 台（作业中 {1}）　货架内 {2} 件　端口 {3} 件　任务队列 {4}",
                fleet.Count, busy, _logistics.CountInRack(), _logistics.CountAtPorts(), _logistics.Jobs.Count);
        }

        // ==================================================================
        // 运行时界面
        // ==================================================================
        void OnGUI()
        {
            if (!showRuntimeButtons) return;

            const float width = 760f;
            const float lineH = 21f;

            int cartLines = 0;
            for (int i = 0; i < fleet.Count; i++) if (fleet[i] != null) cartLines++;

            float height = 26f                                   // 标题
                         + lineH + lineH                         // 统计 + 交通区
                         + lineH + lineH                         // 两台提升机
                         + 4f + cartLines * lineH                // 三台车
                         + 6f + ports.Count * 23f                // 端口
                         + 30f;                                  // 按钮行

            GUI.Box(new Rect(6f, 6f, width, height), GUIContent.none);

            float y = 10f;

            // ---------- 标题 ----------
            GUI.Label(new Rect(14f, y, width - 20f, lineH), "穿梭车货架　" + status);
            y += lineH;

            // ---------- 吞吐 ----------
            int done = _logistics != null ? _logistics.CompletedCount : 0;
            int inRack = _logistics != null ? _logistics.CountInRack() : 0;
            int atPorts = _logistics != null ? _logistics.CountAtPorts() : 0;
            GUI.Label(new Rect(14f, y, width - 20f, lineH), string.Format(
                "运行 {0:0} s　完成 {1} 单　货架 {2} 件　端口 {3} 件",
                Time.timeSinceLevelLoad, done, inRack, atPorts));
            y += lineH;

            // ---------- 交通区 ----------
            GUI.Label(new Rect(14f, y, width - 20f, lineH),
                "交通区（每层两排 + 井道列）：" + (_traffic != null ? _traffic.ZoneBrief() : "未启动"));
            y += lineH;

            // ---------- 两台提升机 ----------
            GUI.Label(new Rect(14f, y, width - 20f, lineH), LiftLine("提升机 1", lift,
                _traffic != null ? _traffic.LiftOwner : null,
                _traffic != null ? _traffic.LiftQueueCount : 0));
            y += lineH;

            GUI.Label(new Rect(14f, y, width - 20f, lineH), LiftLine("提升机 2", lift2,
                _traffic != null ? _traffic.Lift2Owner : null,
                _traffic != null ? _traffic.Lift2QueueCount : 0));
            y += lineH + 4f;

            // ---------- 三台车 ----------
            for (int i = 0; i < fleet.Count; i++)
            {
                CartAgent a = fleet[i];
                if (a == null) continue;

                string node = a.Cart != null && a.Cart.CurrentNode != null ? a.Cart.CurrentNode.ToString() : "?";
                GUI.Label(new Rect(14f, y, width - 20f, lineH), string.Format(
                    "{0} 号车　{1} 第{2}层　优先级 {3}　{4}{5}",
                    a.Index, node, a.Level,
                    _traffic != null ? _traffic.Priority(a) : 0,
                    a.Cargo != null ? "【载货】" : "",
                    a.Status));
                y += lineH;
            }

            // ---------- 端口 ----------
            y += 4f;
            for (int i = 0; i < ports.Count; i++)
            {
                PortSlot p = ports[i];
                GUI.Label(new Rect(14f, y, 250f, lineH), string.Format(
                    "{0}　{1}　{2}", p.Label, p.ModeName, p.unit != null ? "有货" : "空"));
                if (GUI.Button(new Rect(268f, y - 1f, 96f, 20f), p.mode == PortMode.Pickup ? "改为出货" : "改为取货"))
                    SetPortMode(p.index, p.mode == PortMode.Pickup ? PortMode.Outbound : PortMode.Pickup);
                y += 23f;
            }

            // ---------- 按钮 ----------
            y += 4f;
            GUI.Label(new Rect(14f, y, 74f, 22f), "演示模式：");
            float x = 92f;
            DrawModeButton(ref x, y, DemoMode.Auto, "\u81EA\u52A8\u5FAA\u73AF");
            DrawModeButton(ref x, y, DemoMode.RetrieveOnly, "\u4EC5\u53D6\u8D27");
            DrawModeButton(ref x, y, DemoMode.StoreOnly, "\u4EC5\u653E\u8D27");

            x += 10f;
            if (GUI.Button(new Rect(x, y, 112f, 22f), showAnnotations ? "标注：开" : "标注：关"))
            {
                showAnnotations = !showAnnotations;
                if (_annotations == null && grid != null)
                    _annotations = RackAnnotations.Build(transform, grid, this);
                if (_annotations != null) _annotations.SetVisible(showAnnotations);
            }
        }

        /// <summary>一行说清一台提升机：轿厢在哪层、有没有在动、谁占着、几个人排队。</summary>
        static string LiftLine(string name, RackLift l, CartAgent owner, int queue)
        {
            if (l == null) return name + "：未建";

            return string.Format("{0}：轿厢 {1} 层{2}　{3}　排队 {4}",
                name, l.CurrentLevel,
                l.IsMoving ? "（升降中）" : "",
                owner != null ? owner.Index + " 号车占用" : "空闲",
                queue);
        }

        void DrawModeButton(ref float x, float y, DemoMode m, string label)
        {
            bool on = demoMode == m;
            var old = GUI.color;
            GUI.color = on ? new Color(0.4f, 1f, 0.5f) : Color.white;
            if (GUI.Button(new Rect(x, y, 110f, 22f), label)) SetDemoMode(m);
            GUI.color = old;
            x += 116f;
        }
    }
}
