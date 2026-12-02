using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace ShuttleRack
{
    /// <summary>
    /// 场景里的一个进出货口（运行时）。编号由调度器按列号自动分配。
    /// </summary>
    public class PortSlot
    {
        public int index;               // 1..N
        public Vector2Int cell;
        public PortMode mode;
        public RackNode node;
        public CargoUnit unit;          // 端口上最多放 1 个货物

        public string Label { get { return "端口" + index + "(" + cell.x + "," + cell.y + ")"; } }
        public string ModeName { get { return PortConfig.ModeName(mode); } }
    }

    /// <summary>
    /// 一个取/放货任务。
    ///
    /// 优先级分数（越大越先派）：
    ///   · 出库 100 / 入库 0          —— 出货口有卡车在等，先出后进
    ///   · 端口分（编号越小越高）      —— 1 号口 > 2 号口 > 3 号口
    ///   · 等待老化（每秒 +2，上限 60）—— 防止低优先级任务饿死
    ///   · 入库货位离提升机越近加分    —— 缩短占用提升机的时间
    /// </summary>
    public class CargoJob
    {
        public int id;
        public JobKind kind;
        public PortSlot port;
        public CargoUnit unit;
        public RackNode cell;
        public int level;
        public float createdAt;
        public float storeBonus;
        public CartAgent claimedBy;

        /// <summary>「精准取货」菜单手工点名的任务：优先级远高于自动任务，但不打断在途任务</summary>
        public bool urgent;

        /// <summary>
        /// 这单必须走哪台提升机：0 = 1 号（A 列 1~5 那片），1 = 2 号（A 列 6~9 那片），-1 = 不限（第 1 层不用换层）。
        /// 这是「双提升机分区绑定」的落点：货从哪台梯上楼，就只存在它负责的那半库区，
        /// 不会出现“从 1 号梯上楼、被搬到 2 号梯旁边”的横穿全库搬运。
        /// </summary>
        public int liftIndex = -1;

        public string Describe()
        {
            string prefix = urgent ? "【精准】" : "";
            string lift = liftIndex < 0 ? "" : (liftIndex == 0 ? "〔1号梯区〕" : "〔2号梯区〕");
            if (kind == JobKind.StoreIn)
                return prefix + "入库#" + id + "  端口" + (port != null ? port.index.ToString() : "?") +
                       " → " + cell + " 第 " + level + " 层" + lift;
            return prefix + "出库#" + id + "  " + cell + " 第 " + level + " 层 → 端口" +
                   (port != null ? port.index.ToString() : "?") + lift;
        }

        public float Priority(float now)
        {
            float p = kind == JobKind.RetrieveOut ? 100f : 0f;
            if (port != null) p += (4 - port.index) * 5f;
            p += Mathf.Min((now - createdAt) * 2f, 60f);
            p += storeBonus;
            // 出库优先高楼层（高层先清空），入库优先低楼层（低层先填满）
            if (kind == JobKind.RetrieveOut) p += level * 3f;
            if (urgent) p += 10000f;                 // 精准取货：排在所有自动任务前面
            return p;
        }
    }

    /// <summary>
    /// 货物 / 端口 / 任务池。
    /// 它只负责“该搬什么、搬到哪”，具体怎么跑由 CartAgent + CartTraffic 决定。
    /// </summary>
    public class CargoLogistics
    {
        public const int MaxOpenJobs = 6;

        /// <summary>
        /// 同时最多挂几张"入库"任务。2 张 = 一台车在最高层、另一台在相邻的下一层，
        /// 这正是用户要的「可同时向两个相邻高楼层存放」；再多就会出现第三台车跑到
        /// 第 4、3 层（实测 120 秒里入库任务一路掉到 2 层，每单白跑两趟提升机）。
        /// </summary>
        public const int MaxOpenStoreJobs = 2;

        /// <summary>已完成的任务数（吞吐量指标，供运行时面板 / 自动化测试读取）</summary>
        public int CompletedCount { get; private set; }

        /// <summary>初始货物布局文件（项目根目录）。第一次随机生成后写入，之后就照它摆</summary>
        public const string LayoutFileName = "cargo-layout.txt";
        const int LayoutSeed = 20260301;

        readonly ShuttleDirector _dir;
        readonly RackGrid _grid;
        readonly RackNode _liftNode;

        readonly List<PortSlot> _ports = new List<PortSlot>();
        readonly List<CargoUnit> _units = new List<CargoUnit>();
        readonly List<CargoJob> _jobs = new List<CargoJob>();
        readonly List<RackNode> _storageCells = new List<RackNode>();

        /// <summary>换轨排正旁边那一排货位（见 BuildRailFlankCells 的几何说明），一律留空。</summary>
        readonly HashSet<RackNode> _railFlankCells = new HashSet<RackNode>();

        int _jobSeq;
        float _jobTimer;

        public IList<PortSlot> Ports { get { return _ports; } }
        public IList<CargoUnit> Units { get { return _units; } }
        public IList<CargoJob> Jobs { get { return _jobs; } }

        public CargoLogistics(ShuttleDirector dir, RackGrid grid, List<PortSlot> ports,
                              List<CargoUnit> units, RackNode liftNode)
        {
            _dir = dir;
            _grid = grid;
            _liftNode = liftNode;
            if (ports != null) _ports.AddRange(ports);
            if (units != null) _units.AddRange(units);

            // 可存放的货位：规则统一写在静态方法 CollectStorageCells 里
            //（工具菜单「指定下一个待取货物」的位置校验也调它，避免运行时和编辑器两套规则跑偏）。
            // 早期版本以为「2 层以上只有提升机那一列有纵向轨」，因为场景里 2 层以上的
            // 换轨排没被命名、程序按名字扫不到。实测模型里每层都有整套换轨排，
            // 车在任意一层都能换列，所以这里不把 A 限制在提升机列。
            CollectStorageCells(grid, dir, _storageCells, _railFlankCells);
            if (_railFlankCells.Count > 0)
            {
                SimLog.Write("CargoLogistics", "换轨排外侧留空：共 " + _railFlankCells.Count
                    + " 个货位不摆货（外侧那排离换轨排只有 1.26 m，驮货车经过时托盘 1.589 宽必然重叠；"
                    + "两条换轨排中间的第 3、4 根轨道不在此限）。");
            }
        }

        /// <summary>
        /// 按「跟楼层无关」的规则收出可用货位（storage）与换轨排外侧要留空的位（flank）。
        /// 运行时构造函数、工具菜单的位置校验都走这一份，改规则只改这里。
        /// </summary>
        public static void CollectStorageCells(RackGrid grid, ShuttleDirector dir,
                                               List<RackNode> storage, HashSet<RackNode> flank)
        {
            if (storage == null) return;
            storage.Clear();
            if (flank != null) flank.Clear();
            if (grid == null) return;

            Vector2Int l1 = dir != null ? dir.liftCell : new Vector2Int(3, 1);
            Vector2Int l2 = dir != null ? dir.liftCell2 : new Vector2Int(8, 1);

            foreach (RackNode n in grid.CellNodes)
            {
                if (n == null) continue;
                // 两台提升机的格子都不许摆货
                if ((n.A == l1.x && n.B == l1.y) || (n.A == l2.x && n.B == l2.y)) continue;
                // 两条提升机井道的整条纵向巷道都不许摆货
                if (n.B >= 1 && (n.A == l1.x || n.A == l2.x)) continue;
                // B=0 站台排（出货口/取货口）
                if (n.B == 0) continue;
                if (grid.IsPortCell(n.A, n.B)) continue;
                // 2 号梯梯口那一格（8.2）永远留空
                if (n.A == l2.x && n.B == l2.y + 1) continue;
                // 待避格（让路/等令牌的车要有地方退）
                if (dir != null && dir.Scheduler != null && dir.Scheduler.IsSiding(n)) continue;
                if (dir != null && dir.storageRows != null && dir.storageRows.Length > 0 &&
                    System.Array.IndexOf(dir.storageRows, n.B) < 0) continue;
                storage.Add(n);
            }

            BuildRailFlank(grid, storage, flank);
        }

        /// <summary>
        /// 这一格在某一层能不能当货位（只判静态规则，不判占用）。
        /// 运行时和工具菜单共用。
        /// </summary>
        public static bool IsStorageCellAt(RackNode n, int level, List<RackNode> storage,
                                           HashSet<RackNode> flank, ShuttleDirector dir)
        {
            if (n == null || storage == null || !storage.Contains(n)) return false;
            if (flank != null && flank.Contains(n)) return false;   // 换轨排外侧那排必须留空
            if (level <= 1 && n.B <= 2) return false;               // 第 1 层库前理货通道
            if (level <= 1 && dir != null
                && Mathf.Abs(n.A - dir.liftCell.x) <= 1 && Mathf.Abs(n.B - dir.liftCell.y) <= 1) return false;
            return true;
        }

        /// <summary>
        /// 找出「换轨排正旁边那一排」货位。
        ///
        /// 驮着货的车开到换轨排上时，车身沿 X 走、托盘横跨 Z（宽 1.589 → 半宽 0.79）；
        /// 货位上的托盘深 1.41（半深 0.70）。两者要互不重叠，中心距必须 ≥1.49 m。
        /// 所以离得不够的那排整排留空。2026-11-27 用户报「取货去出货口途中和存货撞体积」就是这条。
        ///
        /// 2026-12-02 用户补充：两条换轨排【中间】那一段（每列的第 3、4 根纵向轨道）不做留空 ——
        /// 它们左右各有一条换轨排，取放货可以从另一侧取，不该因为贴着一侧就整排空着。
        /// 实测（相对换轨排节点，节点是车真正走的中线）：B1=3.49、B2=1.77、B3=1.23、
        /// B4=1.77、B5=1.81；B3/B4 夹在 P1/P2 之间，B2/B5 在两条排的外侧。
        /// </summary>
        static void BuildRailFlank(RackGrid grid, List<RackNode> storage, HashSet<RackNode> flank)
        {
            if (flank == null) return;
            flank.Clear();
            if (grid == null || storage == null) return;
            const float minClear = 1.49f;

            // 每列「两条换轨排之间」的 Z 区间（中间段豁免留空）
            var bandLo = new System.Collections.Generic.Dictionary<int, float>();
            var bandHi = new System.Collections.Generic.Dictionary<int, float>();
            foreach (RackNode t in grid.Nodes)
            {
                if (t == null || t.Kind != RackNodeKind.Transverse) continue;
                float z = t.Pos.z;
                if (!bandLo.ContainsKey(t.A)) { bandLo[t.A] = z; bandHi[t.A] = z; }
                else
                {
                    if (z < bandLo[t.A]) bandLo[t.A] = z;
                    if (z > bandHi[t.A]) bandHi[t.A] = z;
                }
            }

            foreach (RackNode t in grid.Nodes)
            {
                if (t == null || t.Kind != RackNodeKind.Transverse) continue;
                for (int k = 0; k < storage.Count; k++)
                {
                    RackNode c = storage[k];
                    if (c.A != t.A) continue;
                    if (Mathf.Abs(c.Pos.z - t.Pos.z) >= minClear) continue;
                    // 夹在两条换轨排中间 → 两侧都能取放，允许摆货
                    if (bandLo.ContainsKey(c.A) && c.Pos.z > bandLo[c.A] && c.Pos.z < bandHi[c.A]) continue;
                    flank.Add(c);
                }
            }
        }

        /// <summary>是不是提升机占用的那个格子（两台都算）</summary>
        bool InLiftCell(RackNode n)
        {
            if (n == null || _dir == null) return false;
            if (n.A == _dir.liftCell.x && n.B == _dir.liftCell.y) return true;
            return n.A == _dir.liftCell2.x && n.B == _dir.liftCell2.y;
        }

        /// <summary>
        /// 这个格子在这一层能不能当货位。
        ///
        /// `_storageCells` 管的是「跟楼层无关」的排除（提升机格/井道列、端口格、2 号梯梯口格、
        /// 待避格、B=0 站台排）；这里叠两条**只对第 1 层生效**的规则：
        ///   · 第 1 层的 B=1/B=2（提升机排 + 第一条横向轨道 P1 的库前侧）整段留作库前理货通道；
        ///   · 1 号提升机的 3×3 九宫格只在第 1 层禁摆（用户 2026-12-02 修订），
        ///     2~6 层与 2 号梯一致，只禁梯口格 (3,2)。
        /// </summary>
        bool IsStorageCell(RackNode n, int level)
        {
            return IsStorageCellAt(n, level, _storageCells, _railFlankCells, _dir);
        }

        /// <summary>某一层一共多少个合法货位（日志用）</summary>
        int CountStorageCells(int level)
        {
            int n = 0;
            foreach (RackNode c in _storageCells)
                if (IsStorageCell(c, level)) n++;
            return n;
        }

        /// <summary>
        /// 提升机旁的禁摆区（同一层内按 (A,B) 算）。
        ///
        /// 2026-12-02 用户规则（两次修订后的最终版）：
        ///   · 1 号提升机 3×3 九宫格禁摆 —— **只禁第 1 层**（第 1 层是库前理货通道，几台车
        ///     进出瓶颈全挤在这一小片里）；2~6 层与 2 号提升机一样，只禁梯口那一格 (3,2)。
        ///   · 2 号提升机全程只禁梯口那一格 (A=liftCell2.x, B=liftCell2.y+1)，即 8.2.x。
        /// 具体每层的判定在 IsStorageCell(level) 里做（这里只保留「跟楼层无关」的那条）。
        /// </summary>
        bool InLiftExclusionZone(RackNode n)
        {
            if (n == null || _dir == null) return false;

            // 2 号提升机：只禁梯口那一格（提升机正下方那格），其余放开
            return n.A == _dir.liftCell2.x && n.B == _dir.liftCell2.y + 1;
        }

        // ==================================================================
        // 存放策略：分区分类存储（A~F 六区，区 = 楼层）
        //   · 六个品类 A/B/C/D/E/F 固定放在第 1/2/3/4/5/6 层 ——「分区分类存放」
        //   · 楼层之内：同品类连续码放 → 靠近提升机 → 列号/段号小的优先 ——「连续 + 就近」
        //   · 放货前做可达性检查，绝不把货放到被别的货堵死的格子里
        // （菜单「工具/穿梭车货架/说明/1-货物存放逻辑说明」里有完整文字说明）
        // ==================================================================
        /// <summary>品类数 = A~F 六区</summary>
        public const int FamilyCount = 6;

        /// <summary>品类 → 区字母：0→A … 5→F</summary>
        public static string ZoneLetter(int f)
        {
            return ((char)('A' + Mathf.Clamp(f, 0, FamilyCount - 1))).ToString();
        }

        /// <summary>品类 → 楼层：A 区 = 第 1 层 … F 区 = 第 6 层</summary>
        public static int LevelOfFamily(int f) { return Mathf.Clamp(f, 0, FamilyCount - 1) + 1; }

        /// <summary>楼层 → 品类：第 1 层 = A 区 … 第 6 层 = F 区</summary>
        public static int FamilyOfLevel(int lv) { return Mathf.Clamp(lv, 1, FamilyCount) - 1; }

        /// <summary>货物属于哪个品类：0=A 区（第 1 层）… 5=F 区（第 6 层）</summary>
        public static int FamilyOf(CargoUnit u)
        {
            if (u == null) return 0;
            return Mathf.Clamp(u.Family, 0, FamilyCount - 1);
        }

        public static string FamilyName(int f)
        {
            return ZoneLetter(f) + " 区（第 " + LevelOfFamily(f) + " 层）";
        }

        /// <summary>入货口随机分配品类用的随机源（用 LayoutSeed 播种 → 每次演示的随机序列都一样）</summary>
        System.Random _rng;

        int NextFamily()
        {
            if (_rng == null) _rng = new System.Random(LayoutSeed);
            return _rng.Next(FamilyCount);
        }

        /// <summary>同一层里、和 c 上下左右相邻（网格意义）且是同一品类的货有几件 —— 用来做"连续码放"</summary>
        public int SameFamilyNeighbors(RackNode c, int lv, int family)
        {
            if (c == null) return 0;
            int n = 0;
            for (int i = 0; i < _units.Count; i++)
            {
                CargoUnit u = _units[i];
                if (u == null || u.Hidden || u.Carrier != null || u.Cell == null) continue;
                if (u.Level != lv) continue;
                if (FamilyOf(u) != family) continue;
                if (Mathf.Abs(u.Cell.A - c.A) + Mathf.Abs(u.Cell.B - c.B) == 1) n++;
            }
            return n;
        }

        /// <summary>
        /// 这个货位（某一层的某一格）是不是被"已经存放在货架里的货"占着。
        /// A* 寻路用它来封锁货位：车不会开进已经放了货的格子。
        /// 注意：网格只有一份，同一格在不同楼层是不同货位，所以必须按 (格, 层) 判断。
        /// </summary>
        public bool IsBlockedByStoredCargo(RackNode n, int level)
        {
            if (n == null || _units == null) return false;
            if (n.B == 0) return false;                       // 端口行永远不停货
            for (int i = 0; i < _units.Count; i++)
            {
                CargoUnit u = _units[i];
                if (u == null || u.Hidden || u.Carrier != null) continue;
                if (u.Cell == n && u.Level == level) return true;
            }
            return false;
        }

        /// <summary>
        /// 这一格附近（clearance 米以内，俯视投影）是不是有已经存放的货。
        /// 用途：驮着货的车车身比格子宽（托盘 1.589 × 1.555，车体格距 1.88），
        /// 在换轨点那种窄地方会蹭到旁边货位上的托盘 —— 所以驮货时除了目标格，
        /// 连"离某件存货太近的格子"也要封掉。
        /// </summary>
        public bool TooCloseToStoredCargo(RackNode n, int level, float clearance)
        {
            if (n == null || _units == null) return false;
            if (clearance <= 0f) return false;
            for (int i = 0; i < _units.Count; i++)
            {
                CargoUnit u = _units[i];
                if (u == null || u.Hidden || u.Carrier != null || u.Cell == null) continue;
                if (u.Level != level) continue;
                if (u.Cell == n) continue;                     // 目标格本身由 IsBlockedByStoredCargo 判
                float dx = u.Cell.Pos.x - n.Pos.x;
                float dz = u.Cell.Pos.z - n.Pos.z;

                // 换轨排节点只按 0.9 m 判：换轨排是「另一条道」，同列货位跟它在 Z 方向差 1.2 m，
                // 车身最宽 0.79 + 托盘半宽 0.62 = 1.41，只有进到那一格才蹭得上，单纯路过不挡路。
                // 早先一律按 1.35 m 的圆判，第 3 排（离换轨排 1.23 m）一摆上货，整条换轨排就被封死，
                // 驮着货的车从端口开不到任何一台提升机 —— 2026-12-02 那条
                //「2 号车换层路上找不到 L(A6,B0,C1) → L(A8,B1,C1) 的路径」就是它（T(P1,A7) 被 (7,3) 的货封了）。
                float r = n.Kind == RackNodeKind.Transverse ? Mathf.Min(clearance, 0.9f) : clearance;
                if (dx * dx + dz * dz < r * r) return true;
            }
            return false;
        }

        public int NeighborLoad(RackNode c, int lv)
        {
            int n = 0;
            for (int i = 0; i < _units.Count; i++)
            {
                CargoUnit u = _units[i];
                if (u.Hidden || u.Cell == null || u.Cell == c) continue;
                if (u.Level != lv) continue;
                if (Mathf.Abs(u.Cell.A - c.A) <= 1 && Mathf.Abs(u.Cell.B - c.B) <= 1) n++;
            }
            return n;
        }

        /// <summary>这一层的这个货位是不是已经有货（或已被这次布局选中）——按"层+格"判，不按格判</summary>
        bool HasAt(List<CellLevel> chosen, RackNode c, int lv)
        {
            for (int i = 0; i < chosen.Count; i++)
                if (chosen[i].cell == c && chosen[i].level == lv) return true;
            return false;
        }

        /// <summary>
        /// 一个货位的"存放代价"，越小越应该往这儿放（楼层已经由品类定死，这里只比较同层内的格子）：
        ///   ① 靠近提升机：双机并列在端部（B=1），离最近那台越近越先占（真实多穿库的库前区逻辑）
        ///   ② 同一排已经摆了几件就加价：货在排与排之间散开，不要把整排摆满变成一堵墙
        ///   ③ 同品类连续码放：和本品类的货上下左右挨着 → 便宜 45
        ///   ④ 低列号 / 低段号优先：保证同样的条件下摆放是确定的，演示可复现
        ///   ⑤ 这一层已经有一张"存货"任务没做完 → 重罚，让第二台车去别的格子
        /// </summary>
        float StorageCost(RackNode c, int lv, CargoUnit u, List<CellLevel> chosen, int boundLift = -1)
        {
            int fam = u != null ? FamilyOf(u) : FamilyOfLevel(lv);
            float cost = 0f;

            // ① 靠近提升机：提升机现在都在库区端部（B=1），货先占离它最近的格子。
            //    以前这里是 -B*40（越深越便宜），结果每层都把货堆在最里面那一排，
            //    整排摆满等于一堵墙，只有一条道能进（2026-11-27 00:19 那次的布局就是整排 B5）。
            //    绑定了提升机（分区存放）时只看它自己那台的步数，不再"哪台近就往哪边放"。
            cost += (boundLift >= 0 ? StepsToLift(c, boundLift) : NearestLiftSteps(c)) * 6f;

            // ② 这一排已经摆了几件就加价：让货在排与排之间散开，不要整排摆满
            if (chosen != null)
            {
                int rowLoad = 0;
                for (int i = 0; i < chosen.Count; i++)
                    if (chosen[i].level == lv && chosen[i].cell.B == c.B) rowLoad++;
                cost += rowLoad * 55f;
            }

            cost -= SameFamilyNeighbors(c, lv, fam) * 45f;                       // ③ 连续码放
            cost += (c.A * 10 + c.B) * 0.2f;                                     // ④ 低列号/低段号
            cost += FloorStoreBooks(lv) * 3000f;                                 // ⑤ 这层已经有车在存货
            return cost;
        }

        /// <summary>到指定那台提升机的网格步数</summary>
        int StepsToLift(RackNode c, int liftIndex)
        {
            if (c == null || _dir == null) return 0;
            Vector2Int p = liftIndex == 1 ? _dir.liftCell2 : _dir.liftCell;
            return Mathf.Abs(c.A - p.x) + Mathf.Abs(c.B - p.y);
        }

        /// <summary>
        /// 到最近那台提升机的网格步数（|Δ列| + |Δ段|）。
        /// 两台的格子相同时只算一台；都没建好时返回 0（不影响排序）。
        /// </summary>
        int NearestLiftSteps(RackNode c)
        {
            if (c == null || _dir == null) return 0;
            int best = int.MaxValue;
            Vector2Int a = _dir.liftCell;
            Vector2Int b = _dir.liftCell2;
            int d1 = Mathf.Abs(c.A - a.x) + Mathf.Abs(c.B - a.y);
            best = d1;
            if (b.x != a.x || b.y != a.y)
            {
                int d2 = Mathf.Abs(c.A - b.x) + Mathf.Abs(c.B - b.y);
                if (d2 < best) best = d2;
            }
            return best == int.MaxValue ? 0 : best;
        }

        // ==================================================================
        // 双提升机分区绑定（方案 A）
        //   真实多穿库/AS-RS 里「每台提升机/穿梭车负责一片货架」，否则会出现
        //   "从 1 号梯上楼、被搬到 2 号梯旁边"的横穿全库搬运（用户 2026-11-27 报的第 2 个 bug）。
        //   这里以两台提升机列的中线为界：A 列 ≤ 中线 → 1 号梯区，> 中线 → 2 号梯区。
        // ==================================================================

        /// <summary>中线列号：两台提升机列号的中间值（如 3 与 8 → 5）</summary>
        int SplitColumn
        {
            get
            {
                if (_dir == null) return 4;
                int a = _dir.liftCell.x, b = _dir.liftCell2.x;
                if (a == b) return a;
                int lo = Mathf.Min(a, b), hi = Mathf.Max(a, b);
                return (lo + hi) / 2;
            }
        }

        /// <summary>这一列归哪台提升机：0 = 1 号（左片），1 = 2 号（右片）</summary>
        public int LiftIndexOfColumn(int col)
        {
            if (_dir == null) return 0;
            if (_dir.liftCell2.x == _dir.liftCell.x) return 0;
            return col <= SplitColumn ? 0 : 1;
        }

        /// <summary>这个货位归哪台提升机</summary>
        public int LiftIndexOfCell(RackNode c)
        {
            if (c == null) return 0;
            return LiftIndexOfColumn(c.A);
        }

        /// <summary>某台提升机负责的那片里、这一层还有多少个空货位</summary>
        int FreeCellsInHalf(int liftIndex, int level)
        {
            int n = 0;
            for (int i = 0; i < _storageCells.Count; i++)
            {
                RackNode c = _storageCells[i];
                if (LiftIndexOfCell(c) != liftIndex) continue;
                if (!IsStorageCell(c, level)) continue;
                if (IsCellTaken(c, level)) continue;
                n++;
            }
            return n;
        }

        /// <summary>某台提升机那片现在有几张在途的存货任务</summary>
        int CountOpenStoreJobs(int liftIndex)
        {
            int n = 0;
            for (int i = 0; i < _jobs.Count; i++)
            {
                CargoJob j = _jobs[i];
                if (j == null || j.kind != JobKind.StoreIn) continue;
                if (j.liftIndex == liftIndex) n++;
            }
            return n;
        }

        /// <summary>
        /// 给一件要入库的货挑提升机：哪片还有空位、哪片在途任务少、离取货口最近。
        /// 返回 -1 表示两片都满了（这单先不建）。
        /// </summary>
        int ChooseStoreLift(int level, RackNode portNode)
        {
            if (_dir == null || _dir.liftCell2.x == _dir.liftCell.x) return 0;

            int free0 = FreeCellsInHalf(0, level);
            int free1 = FreeCellsInHalf(1, level);
            if (free0 == 0 && free1 == 0) return -1;
            if (free0 == 0) return 1;
            if (free1 == 0) return 0;

            int q0 = CountOpenStoreJobs(0);
            int q1 = CountOpenStoreJobs(1);
            if (q0 != q1) return q0 < q1 ? 0 : 1;

            if (portNode != null)
            {
                int d0 = Mathf.Abs(portNode.A - _dir.liftCell.x) + Mathf.Abs(portNode.B - _dir.liftCell.y);
                int d1 = Mathf.Abs(portNode.A - _dir.liftCell2.x) + Mathf.Abs(portNode.B - _dir.liftCell2.y);
                if (d0 != d1) return d0 < d1 ? 0 : 1;
            }
            return 0;
        }


        /// <summary>这一层现在有几张"存货"任务没做完（已派单在途、正在放货都算）</summary>
        int FloorStoreBooks(int lv)
        {
            int n = 0;
            for (int i = 0; i < _jobs.Count; i++)
            {
                CargoJob j = _jobs[i];
                if (j == null || j.kind != JobKind.StoreIn) continue;
                if (j.level == lv) n++;
            }
            return n;
        }

        /// <summary>现在一共还有几张"存货"任务没做完（用来控制同时最多挂两张）</summary>
        int CountOpenStoreJobs()
        {
            int n = 0;
            for (int i = 0; i < _jobs.Count; i++)
            {
                CargoJob j = _jobs[i];
                if (j != null && j.kind == JobKind.StoreIn) n++;
            }
            return n;
        }

        /// <summary>同一层内摆货先后：列号小的优先，列号相同看段号（行号）</summary>
        static int CompareStorePriority(RackNode x, RackNode y)
        {
            return (x.A * 10 + x.B).CompareTo(y.A * 10 + y.B);
        }

        // ==================================================================
        // 初始化：各楼层都摆一批货（第一次随机，之后按第一次的位置）
        // ==================================================================
        public void Initialize()
        {
            List<CellLevel> layout = BuildInitialLayout();

            int placed = 0;
            for (int i = 0; i < layout.Count && placed < _units.Count; i++)
            {
                CargoUnit u = _units[placed];
                u.SetFamily(FamilyOfLevel(layout[i].level));   // 品类跟着楼层走：第 1 层=A 区 … 第 6 层=F 区
                PlaceInCell(u, layout[i].cell, layout[i].level);
                u.HomeCell = layout[i].cell;
                u.HomeLevel = layout[i].level;
                placed++;
            }

            // 剩下的货在外面排队等卡车送到取货口
            for (int i = placed; i < _units.Count; i++)
            {
                CargoUnit u = _units[i];
                u.Hide();
                u.ReadyAt = Time.time + 1.5f + 0.6f * (i - placed);
            }

            // 取货口先各摆一个（入货口进来的货，品类随机分配）
            for (int i = 0; i < _ports.Count; i++)
            {
                PortSlot p = _ports[i];
                if (p.mode != PortMode.Pickup || p.unit != null) continue;
                CargoUnit u = FirstHiddenReady();
                if (u != null) PlaceAtPort(u, p);
            }

            SimLog.Write("CargoLogistics", string.Format(
                "货物池初始化：{0} 个货物单元；货架内 {1} 个，取货口 {2} 个，其余等卡车送来。\n" +
                "  初始布局：{3}（规则：A~F 六个区依次在第 1~6 层，每层开局都有货；A 区 {4} 件，其余区各 {5} 件）\n" +
                "  可存放货位：第 1 层 {6} 个（B≤2 的库前理货区不摆货），第 2~{7} 层各 {8} 个",
                _units.Count, CountInRack(), CountAtPorts(), DescribeLayout(layout),
                _dir.initialPerLevelA, _dir.initialPerLevel,
                CountStorageCells(1), Mathf.Max(_dir.MaxLevel, 1), CountStorageCells(2)));

            // 摆完以后给每层做一次通行体检：剩下的空位必须还连成一片，车才不会被货围死
            {
                var sb = new System.Text.StringBuilder("摆货后通行检查（把已存货位当墙走一遍）：");
                for (int lv = 1; lv <= Mathf.Max(_dir.MaxLevel, 1); lv++)
                {
                    HashSet<RackNode> occ = StoredCellsOn(lv);
                    if (occ.Count == 0) continue;
                    sb.Append("\n  ").Append(ZoneLetter(lv - 1)).Append(" 区（第 ").Append(lv).Append(" 层）：存货 ")
                      .Append(occ.Count).Append(" 件，剩余空位")
                      .Append(WouldTrapTraffic(occ) ? "不连通 ✗" : "连通 ✓");
                }
                SimLog.Write("CargoLogistics", sb.ToString());
            }
        }

        /// <summary>一层里要摆的一件货</summary>
        struct CellLevel
        {
            public RackNode cell;
            public int level;
        }

        /// <summary>
        /// 初始货物布局：A~F 六个区（第 1~6 层）每层都摆一批货，按「同层连续 + 低列号/低段号优先」摆。
        /// 第一层（A 区）是高频区，多摆一些（initialPerLevelA，默认 12 件）；
        /// 其余楼层每层 initialPerLevel 件（默认 5 件）。
        /// 第一次生成后写进项目根目录的 cargo-layout.txt，之后每次运行照文件摆，
        /// 这样演示场景每次打开都一模一样。删掉那个文件就会按当前策略重新生成。
        /// </summary>
        List<CellLevel> BuildInitialLayout()
        {
            int maxLevel = Mathf.Max(_dir.MaxLevel, 1);
            var result = new List<CellLevel>();

            if (TryLoadLayout(maxLevel, result)) return result;

            int next = 0;
            for (int lv = 1; lv <= maxLevel && next < _units.Count; lv++)
            {
                int quota = LayoutQuota(lv);
                if (quota <= 0) continue;

                // 同一层里按 StorageCost 逐件挑（每挑一件都要重算：已经选中的货会影响
                // “这一排满没满 / 会不会把通道堵死”，只按静态排序会把整排摆满）
                var cands = LayoutCandidates(lv);
                var occ = new HashSet<RackNode>();

                for (int k = 0; k < quota && next < _units.Count; k++)
                {
                    RackNode best = null;
                    float bestCost = float.MaxValue;

                    for (int i = 0; i < cands.Count; i++)
                    {
                        RackNode c = cands[i];
                        // ★ 去重必须按"层 + 货位"来判：网格只有一份（第 1 层的格子被各层共用），
                        //   若按格子本身去重，第 2 层以后就永远不能再用 A=3/A=4 这些近处格子。
                        if (HasAt(result, c, lv)) continue;

                        // 摆货按"已存货位就是墙"来算：不能把这一层切成几片，也不能把车围死，
                        // 更不能把某件货夹在中间取不出来（无阻塞存放）
                        occ.Add(c);
                        bool trap = WouldTrapTraffic(occ) || WouldBlockRetrieval(occ, lv);
                        occ.Remove(c);
                        if (trap) continue;

                        float cost = StorageCost(c, lv, null, result);
                        if (cost >= bestCost) continue;
                        bestCost = cost;
                        best = c;
                    }

                    if (best == null) break;
                    occ.Add(best);
                    result.Add(new CellLevel { cell = best, level = lv });
                    next++;
                }
            }

            SaveLayout(result);
            return result;
        }

        /// <summary>开局每层摆几件：A 区（第 1 层）用 initialPerLevelA，其余区用 initialPerLevel</summary>
        int LayoutQuota(int lv)
        {
            return lv == 1 ? Mathf.Max(_dir.initialPerLevelA, 0) : Mathf.Max(_dir.initialPerLevel, 0);
        }

        /// <summary>开局货架里一共要摆多少件（ShuttleDirector 用它反推货物池要多大）</summary>
        public int InitialRackUnits
        {
            get
            {
                int maxLevel = Mathf.Max(_dir.MaxLevel, 1);
                int total = 0;
                for (int lv = 1; lv <= maxLevel; lv++) total += LayoutQuota(lv);
                return total;
            }
        }

        /// <summary>
        /// 某一层可以摆货的货位：每一层都一样（全库任意列，因为每层都有整套换轨排），
        /// 只排除提升机单元格、端口格、以及提升机周围的九宫格。
        /// </summary>
        List<RackNode> LayoutCandidates(int level)
        {
            var list = new List<RackNode>();
            if (_grid == null) return list;

            foreach (var n in _grid.CellNodes)
            {
                // ★ 一律以构造函数算出来的 _storageCells 为准（那里已经排除了
                //   提升机巷道整列、九宫格、端口格、待避格、storageRows）。
                //   以前这里自己又拼了一套过滤条件，漏掉了“巷道不许存货”，
                //   结果新生成的布局照样把货摆进 L(A2,B3) 这类格子，
                //   车接到的任务永远开不进去 → 放弃任务 → 重新派一单同一个格子 → 无限循环
                //   （2026-11-27 10:23 那次“三辆车 30 秒不动、日志刷满放弃任务”就是这个）。
                if (!IsStorageCell(n, level)) continue;
                if (IsLiftCell(n)) continue;
                if (_dir.IsPortNode(n)) continue;
                if (InLiftExclusionZone(n)) continue;
                if (IsCartParked(n, level)) continue;      // 开局车就停在这些格子上，别把货摆到车身上
                list.Add(n);
            }
            return list;
        }

        /// <summary>是不是提升机那条纵向巷道里的格子（两条巷道都不允许存货，车没有令牌开不进去）</summary>
        bool IsShaftLaneCell(RackNode n)
        {
            if (n == null || _dir == null) return false;
            if (n.B < 1) return false;                       // B=0 是库前区，不算井道段
            return n.A == _dir.liftCell.x || n.A == _dir.liftCell2.x;
        }

        /// <summary>是不是提升机占用的单元格（现在有两台，两台都不能摆货）</summary>
        bool IsLiftCell(RackNode n)
        {
            if (n == null) return false;
            if (n == _liftNode) return true;
            return _dir != null && n == _dir.LiftNode2;
        }

        static void Shuffle(List<RackNode> list, System.Random rng)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int k = rng.Next(i + 1);
                RackNode t = list[i]; list[i] = list[k]; list[k] = t;
            }
        }

        string LayoutPath
        {
            get
            {
                try
                {
                    DirectoryInfo root = Directory.GetParent(Application.dataPath);
                    if (root == null) return null;
                    return Path.Combine(root.FullName, LayoutFileName);
                }
                catch { return null; }
            }
        }

        /// <summary>
        /// 布局文件的版本标记。历史：v2 是"靠端口那头先摆"（会把车围在里侧）、v3 改成从里往外摆、
        /// v4/v5 陆续修了"巷道不许存货""排内分散"。
        ///
        /// v6 起把【两台提升机的位置】也写进标记里：提升机挪过位置以后，按老位置生成的那份
        /// 布局必须自动作废（否则就是用户 2026-11-27 报的"旧货没删、新的又加"）。
        ///
        /// v7：布局改为【严格无阻塞】——每件货放进去时就算过"驮着它能不能开到站台"，
        /// 并且空车也不再允许穿过货位（CartAgent.CargoBlocked）。v6 那份里还留着
        /// (2,4)+(2,5) 这种"后一件被前一件埋住"的组合，必须作废重排。
        /// v8：换轨排两侧那一排货位一律留空（驮货车走换轨排时必然和那排的托盘重叠），
        /// 所以 v7 那份也得作废重排。
        /// </summary>
        string LayoutHeaderTag
        {
            get
            {
                if (_dir == null) return "# v8 zone-layout lifts=?";
                return string.Format("# v8 zone-layout lifts={0},{1};{2},{3}",
                    _dir.liftCell.x, _dir.liftCell.y, _dir.liftCell2.x, _dir.liftCell2.y);
            }
        }

        bool TryLoadLayout(int maxLevel, List<CellLevel> into)
        {
            string p = LayoutPath;
            if (p == null || !File.Exists(p)) return false;

            try
            {
                string[] lines = File.ReadAllLines(p);
                if (lines.Length == 0 || lines[0].Trim() != LayoutHeaderTag)
                {
                    SimLog.Write("CargoLogistics",
                        "现有的 cargo-layout.txt 不是当前规则生成的（版本标记或提升机位置对不上）→ 按新规则重新生成一份。");
                    return false;
                }
                var tmp = new List<CellLevel>();
                var used = new HashSet<string>();
                bool stale = false;

                for (int i = 0; i < lines.Length; i++)
                {
                    string s = lines[i].Trim();
                    if (s.Length == 0 || s.StartsWith("#")) continue;

                    string[] parts = s.Split(new char[] { ' ', '\t', ',' }, System.StringSplitOptions.RemoveEmptyEntries);
                    int lv, a, b;
                    if (parts.Length < 3) { stale = true; continue; }
                    if (!int.TryParse(parts[0], out lv)) { stale = true; continue; }
                    if (!int.TryParse(parts[1], out a)) { stale = true; continue; }
                    if (!int.TryParse(parts[2], out b)) { stale = true; continue; }
                    if (lv < 1 || lv > maxLevel) { stale = true; continue; }

                    RackNode node;
                    if (_grid == null || !_grid.TryGetCell(a, b, out node) || node == null) { stale = true; continue; }
                    if (IsLiftCell(node) || _dir.IsPortNode(node)) { stale = true; continue; }
                    if (InLiftExclusionZone(node)) { stale = true; continue; }            // 旧文件里有紧挨提升机的货
                    if (!IsStorageCell(node, lv)) { stale = true; continue; }   // 不在该层的可存放货位列表里

                    string key = lv + "_" + a + "_" + b;
                    if (!used.Add(key)) { stale = true; continue; }

                    tmp.Add(new CellLevel { cell = node, level = lv });
                }

                if (stale || tmp.Count == 0)
                {
                    // 旧布局里含已作废的位置（例如紧挨提升机的那一格）→ 整份重排并覆盖
                    SimLog.Write("CargoLogistics",
                        "旧的初始货物布局已作废（含紧挨提升机 / 不可达的位置），重新生成一份新的。");
                    return false;
                }

                into.AddRange(tmp);
                SimLog.Write("CargoLogistics", string.Format(
                    "沿用上一次的初始货物布局（{0} 件，文件 {1}）。删掉这个文件就会重新随机。",
                    tmp.Count, LayoutFileName));
                return true;
            }
            catch (System.Exception e)
            {
                SimLog.Warn("CargoLogistics", "读取初始货物布局失败（" + e.Message + "），改为重新随机生成。");
                return false;
            }
        }

        void SaveLayout(List<CellLevel> layout)
        {
            string p = LayoutPath;
            if (p == null) return;
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine(LayoutHeaderTag);
                sb.AppendLine("# 穿梭车货架 —— 初始货物布局（每行：层号 列号A 行号B；第 1~6 层 = A~F 六个区）");
                sb.AppendLine("# 删掉本文件，下次运行会重新随机生成");
                for (int i = 0; i < layout.Count; i++)
                    sb.AppendLine(string.Format("{0} {1} {2}", layout[i].level, layout[i].cell.A, layout[i].cell.B));
                File.WriteAllText(p, sb.ToString(), new System.Text.UTF8Encoding(false));
            }
            catch { }
        }

        static string DescribeLayout(List<CellLevel> layout)
        {
            var cnt = new Dictionary<int, int>();
            for (int i = 0; i < layout.Count; i++)
                cnt[layout[i].level] = (cnt.TryGetValue(layout[i].level, out int c) ? c : 0) + 1;

            var keys = new List<int>(cnt.Keys);
            keys.Sort();
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < keys.Count; i++)
                sb.AppendFormat("C{0}={1} ", keys[i], cnt[keys[i]]);
            return sb.ToString().Trim();
        }

        // ==================================================================
        public void Tick()
        {
            float now = Time.time;

            // 1) 定时复位 / 未入场的货按时进场
            for (int i = 0; i < _units.Count; i++)
            {
                CargoUnit u = _units[i];

                if (u.ResetAt > 0f && now >= u.ResetAt)
                {
                    u.ResetAt = 0f;
                    if (u.ResetCell != null) { PlaceInCell(u, u.ResetCell, u.ResetLevel); continue; }
                    if (u.ResetPort != null)
                    {
                        if (u.ResetPort.unit == null && !PortCellBusy(u.ResetPort)) { PlaceAtPort(u, u.ResetPort); }
                        else { u.Hide(); u.ReadyAt = now + 0.5f; }
                    }
                    continue;
                }

                if (!u.Hidden) continue;

                if (u.ReadyAt > 0f && now >= u.ReadyAt)
                {
                    PortSlot p = FirstEmptyPickupPort();
                    // ★ 端口上还有车（或车刚开走不到 1.6 m）就先别补，否则货物会生成在车身里
                    if (p != null && !PortCellBusy(p))
                    {
#if UNITY_EDITOR
                        if (!TryManualPortStock(u, p)) PlaceAtPort(u, p);
#else
                        PlaceAtPort(u, p);
#endif
                    }
                    else u.ReadyAt = now + 0.5f;
                }
            }

            // 2) 出货口：卡车定时把货拉走（或按演示模式复位回货架）
            for (int i = 0; i < _ports.Count; i++)
            {
                PortSlot p = _ports[i];
                if (p.mode != PortMode.Outbound || p.unit == null) continue;
                if (now - p.unit.PortArrivalTime < _dir.outboundHoldTime) continue;

                CargoUnit u = p.unit;
                p.unit = null;

                if (_dir.demoMode == DemoMode.RetrieveOnly && u.HomeCell != null)
                {
                    u.Hide();
                    u.ResetAt = now + _dir.resetPause;
                    u.ResetCell = u.HomeCell;
                    u.ResetLevel = u.HomeLevel;
                    u.ResetPort = null;
                }
                else
                {
                    u.Hide();
                    u.ReadyAt = now + _dir.recycleDelay;
                }
                SimLog.Write("CargoLogistics", string.Format(
                    "【出库完成】货物 {0} 已从{1}装上卡车。", u.Serial, p.Label));
            }

            // 3) 定时生成新任务（一次最多补两类各一个，避免一下子刷一堆）
            _jobTimer += Time.deltaTime;
            if (_jobTimer >= 0.4f) { _jobTimer = 0f; CreateJobs(); }

            // 4) 取货口保持有货：真实仓储里取货口是「到货即取」的传送带，不能空着等
            EnsurePickupPortsStocked();
        }

        /// <summary>
        /// 取货口从"被车取走"到"补上新货"之间的最短间隔（秒）。
        /// 实测补货太快会在车还没开出端口时就把新货生成在车身上，直接体积重合。
        /// </summary>
        public const float PortRestockDelay = 2.0f;

        /// <summary>每个取货口上一次"变成空"的时刻，用来计算补货间隔</summary>
        readonly Dictionary<PortSlot, float> _portEmptyAt = new Dictionary<PortSlot, float>();

        /// <summary>
        /// 有没有车还压在端口这一格上（或紧贴着它）。
        /// 有车时绝对不能补货 —— 新货会直接长在车身里。
        /// </summary>
        bool PortCellBusy(PortSlot p)
        {
            if (p == null || p.node == null || _dir == null) return false;
            for (int i = 0; i < _dir.fleet.Count; i++)
            {
                CartAgent a = _dir.fleet[i];
                if (a == null) continue;
                if (a.Cart != null && a.Cart.CurrentNode == p.node) return true;
                if (a.transform != null && Vector3.Distance(a.transform.position, p.node.Pos) < 1.6f) return true;
            }
            return false;
        }

#if UNITY_EDITOR
        // ==================================================================
        // 工具菜单「指定下一个待取货物」（编辑器里下指令，运行时执行）
        //   指令写在 EditorPrefs 里，Play 时读出来；
        //   等某个取货口空了要补货时，就把下一件货按指定品类生成在那儿，
        //   并把落位钉在申请单里选的那根纵向轨道上。
        // ==================================================================
        public const string ManualOrderKey = "ShuttleRack.ManualCargoOrder";

        /// <summary>一张「指定货物」申请单</summary>
        [System.Serializable]
        public class ManualOrder
        {
            public bool active;
            public int family;      // 0..5 = A~F
            public int cellA = 2;   // 纵向轨道 A
            public int cellB = 4;   // 纵向轨道 B
            public int level = 1;   // 纵向轨道 C（= 品类对应楼层）
            public int portA;       // 0/0 = 任一取货口；否则指定取货口所在格
            public int portB;

            public string RailCode { get { return cellA + "." + cellB + "." + level; } }
        }

        public static ManualOrder LoadManualOrder()
        {
            string s = UnityEditor.EditorPrefs.GetString(ManualOrderKey, "");
            if (string.IsNullOrEmpty(s)) return null;
            try
            {
                ManualOrder o = JsonUtility.FromJson<ManualOrder>(s);
                return (o != null && o.active) ? o : null;
            }
            catch { return null; }
        }

        public static void SaveManualOrder(ManualOrder o)
        {
            if (o == null) { ClearManualOrder(); return; }
            o.active = true;
            UnityEditor.EditorPrefs.SetString(ManualOrderKey, JsonUtility.ToJson(o));
        }

        public static void ClearManualOrder()
        {
            UnityEditor.EditorPrefs.DeleteKey(ManualOrderKey);
        }
#endif

        /// <summary>
        /// 取货口（端口 2 / 端口 3）必须一直有货：空了就补一件，但有两条硬约束：
        ///   ① 取走之后至少等 PortRestockDelay 秒（让车先开出端口）；
        ///   ② 端口格上还有车（或车紧贴着）时不补货。
        /// 出货口（端口 1）不补货 —— 只有小车把货送到时才有货，卡车拉走后就空着。
        /// </summary>
        void EnsurePickupPortsStocked()
        {
            float now = Time.time;
            for (int i = 0; i < _ports.Count; i++)
            {
                PortSlot p = _ports[i];
                if (p.mode != PortMode.Pickup) continue;

                // 有货 / 已派单在途 → 计时器清零，等真正空出来的那一刻再开始计时
                if (p.unit != null) { _portEmptyAt[p] = now; continue; }
                if (PortClaimed(p)) { _portEmptyAt[p] = now; continue; }

                float since;
                if (!_portEmptyAt.TryGetValue(p, out since)) { _portEmptyAt[p] = now; continue; }
                if (now - since < PortRestockDelay) continue;   // 车刚取走，先让它开走
                if (PortCellBusy(p)) continue;                  // 车还压在端口上，补货会穿模

                CargoUnit u = FirstHiddenReady();
                if (u == null) u = FirstHiddenAny();
                if (u == null) continue;
#if UNITY_EDITOR
                // 工具菜单挂了「指定货物」申请：这一口补的就是它（品类、落位都按申请单来）
                if (TryManualPortStock(u, p)) continue;
#endif
                PlaceAtPort(u, p);
            }
        }

#if UNITY_EDITOR
        /// <summary>
        /// 处理工具菜单挂着的「指定货物」申请：这一口要补货时，把这件货按申请单的
        /// 品类放到这里，并把落位钉在指定的轨道上。
        /// 返回 true = 这件货已经按申请单摆好，调用方不用再走默认补货。
        /// </summary>
        bool TryManualPortStock(CargoUnit u, PortSlot p)
        {
            if (u == null || p == null) return false;
            ManualOrder mo = LoadManualOrder();
            if (mo == null) return false;
            if (mo.portA != 0 || mo.portB != 0)
            {
                if (p.node == null || p.node.A != mo.portA || p.node.B != mo.portB) return false;
            }

            RackNode cell = null;
            if (_grid == null || !_grid.TryGetCell(mo.cellA, mo.cellB, out cell) || cell == null)
            {
                SimLog.Warn("CargoLogistics", "【指定货物】场景里没有纵向轨道" + mo.RailCode + "，这份申请作废，改回自动选位。");
                ClearManualOrder();
                return false;
            }
            if (!IsStorageCell(cell, mo.level))
            {
                SimLog.Warn("CargoLogistics", "【指定货物】纵向轨道" + mo.RailCode + " 这一层不是合法货位，这份申请作废。");
                ClearManualOrder();
                return false;
            }
            if (IsCellTaken(cell, mo.level) || CellClaimed(cell, mo.level) || IsCartParked(cell, mo.level))
            {
                SimLog.Warn("CargoLogistics", "【指定货物】纵向轨道" + mo.RailCode
                    + " 现在占着（有货/有单/有车），申请先留着，等它空出来再补。");
                return false;
            }

            PlaceAtPort(u, p, mo.family);
            u.ForcedCell = cell;
            u.ForcedLevel = mo.level;
            u.ManualSpawn = true;
            ClearManualOrder();
            SimLog.Write("CargoLogistics", "【指定货物】" + u.Code + " " + CargoUnit.FamilyLabel(mo.family)
                + " 已生成在" + p.Label + "（工具菜单指定），落位预定：纵向轨道" + mo.RailCode + "。");
            return true;
        }
#endif

        /// <summary>
        /// 工具菜单钉住的落位能不能真用：合法货位、现在空着、放进去以后这一层的货还都取得出来。
        /// 不满足就打日志并把钉子拔掉（改回自动选位）。
        /// </summary>
        bool TryUseForcedCell(CargoUnit u, out RackNode cell, out int level)
        {
            cell = u != null ? u.ForcedCell : null;
            level = (u != null && u.ForcedLevel > 0) ? u.ForcedLevel : 1;
            if (cell == null) return false;

            string code = cell.A + "." + cell.B + "." + level;
            if (!IsStorageCell(cell, level))
            {
                SimLog.Warn("CargoLogistics", "【指定货物】纵向轨道" + code + " 这一层不是合法货位，改回自动选位。");
                u.ForcedCell = null;
                return false;
            }
            if (IsCellTaken(cell, level) || CellClaimed(cell, level) || IsCartParked(cell, level))
            {
                SimLog.Warn("CargoLogistics", "【指定货物】纵向轨道" + code + " 现在占着（有货/有单/有车），改回自动选位。");
                u.ForcedCell = null;
                return false;
            }
            HashSet<RackNode> occ = StoredCellsOn(level);
            occ.Add(cell);
            if (WouldTrapTraffic(occ) || WouldBlockRetrieval(occ, level))
            {
                SimLog.Warn("CargoLogistics", "【指定货物】纵向轨道" + code
                    + " 放进去会把这一层的车或货堵死，改回自动选位。");
                u.ForcedCell = null;
                return false;
            }
            return true;
        }

        /// <summary>任意一件还没入场、也没被任务占着的货（不等 ReadyAt，专门给取货口补货用）</summary>
        CargoUnit FirstHiddenAny()
        {
            for (int i = 0; i < _units.Count; i++)
            {
                CargoUnit u = _units[i];
                if (!u.Hidden || u.ResetAt > 0f) continue;
                if (UnitClaimed(u)) continue;
                return u;
            }
            return null;
        }

        // ==================================================================
        // 任务生成
        // ==================================================================
        void CreateJobs()
        {
            // 0) 精准取货：先把手工排队的单子建出来
            TryBuildManualJob();

            if (_jobs.Count >= MaxOpenJobs) return;

            bool wantOut = _dir.demoMode != DemoMode.StoreOnly;
            bool wantIn = _dir.demoMode != DemoMode.RetrieveOnly;

            if (wantOut)
            {
                PortSlot port = FirstFreeOutboundPort();
                if (port != null)
                {
                    CargoUnit u = FirstRackUnitUnclaimed();
                    if (u != null)
                        NewJob(JobKind.RetrieveOut, port, u, u.Cell, u.Level, LiftIndexOfCell(u.Cell));
                }
            }

            if (wantIn && _jobs.Count < MaxOpenJobs && CountOpenStoreJobs() < MaxOpenStoreJobs)
            {
                PortSlot port = null;
                CargoUnit pu = null;
                for (int i = 0; i < _ports.Count; i++)
                {
                    PortSlot p = _ports[i];
                    if (p.mode != PortMode.Pickup || p.unit == null) continue;
                    if (UnitClaimed(p.unit)) continue;
                    port = p; pu = p.unit; break;
                }
                if (port != null)
                {
                    RackNode cell;
                    int level;
                    // 工具菜单的「指定货物」：落位已经在申请单里钉死了，先按它建单
                    if (pu.ForcedCell != null && TryUseForcedCell(pu, out cell, out level))
                    {
                        int forcedLift = level > 1 ? LiftIndexOfCell(cell) : -1;
                        NewJob(JobKind.StoreIn, port, pu, cell, level, forcedLift);
                        pu.ForcedCell = null;
                    }
                    else
                    {
                        // 品类决定楼层；楼层 ≥2 的货要乘提升机上楼 → 先按"分区绑定"挑那台梯，
                        // 再只在那台梯负责的那片里选货位。
                        int wantLevel = LevelOfFamily(FamilyOf(pu));
                        int liftIndex = wantLevel > 1 ? ChooseStoreLift(wantLevel, port.node) : -1;
                        if (liftIndex > -1 ? TryAllocStorageCell(out cell, out level, pu, liftIndex)
                                           : TryAllocStorageCell(out cell, out level, pu))
                            NewJob(JobKind.StoreIn, port, pu, cell, level, liftIndex);
                    }
                }
            }
        }

        CargoJob NewJob(JobKind kind, PortSlot port, CargoUnit unit, RackNode cell, int level, int liftIndex = -1)
        {
            var j = new CargoJob();
            j.id = ++_jobSeq;
            j.kind = kind;
            j.port = port;
            j.unit = unit;
            j.cell = cell;
            j.level = level;
            j.liftIndex = level > 1 ? liftIndex : -1;      // 第 1 层不用换层，不绑提升机
            j.createdAt = Time.time;
            if (kind == JobKind.StoreIn && _liftNode != null)
                j.storeBonus = Mathf.Clamp(10f - Vector3.Distance(cell.Pos, _liftNode.Pos), 0f, 10f)
                             + (Mathf.Max(_dir.MaxLevel, 1) + 1 - level) * 2f;   // 低楼层优先

            _jobs.Add(j);
            SimLog.Write("CargoLogistics", "【新任务】" + j.Describe());
            return j;
        }

        // ==================================================================
        // 精准取货（工具菜单里按货物编号点名取货）
        // ==================================================================

        /// <summary>还没轮到加工的精准取货申请（货物编号，先进先出）</summary>
        readonly List<int> _manualQueue = new List<int>();

        public int ManualQueueCount { get { return _manualQueue.Count; } }

        /// <summary>清空还没轮到加工的精准取货申请（已经在路上的任务不受影响）</summary>
        public void ClearManualQueue() { _manualQueue.Clear(); }

        public CargoUnit FindBySerial(int serial)
        {
            for (int i = 0; i < _units.Count; i++)
            {
                CargoUnit u = _units[i];
                if (u != null && u.Serial == serial) return u;
            }
            return null;
        }

        /// <summary>
        /// 登记一张精准取货申请：货在货架里 → 立刻排队；货在车上/在入货口 → 等它入库后再取。
        /// 返回 false 时 message 里是给用户看的原因。
        /// </summary>
        public bool TryRequestPickup(int serial, out string message)
        {
            CargoUnit u = FindBySerial(serial);
            if (u == null)
            {
                message = "没有编号 #" + serial.ToString("D4") + " 的货物（本场货物编号 1~" + _units.Count + "）";
                return false;
            }

            for (int i = 0; i < _jobs.Count; i++)
            {
                CargoJob j = _jobs[i];
                if (j != null && j.urgent && j.unit == u)
                {
                    message = u.Code + " 已经在精准取货队列里（任务#" + j.id + "），不用重复下单。";
                    return false;
                }
            }
            for (int i = 0; i < _manualQueue.Count; i++)
            {
                if (_manualQueue[i] == serial)
                {
                    message = u.Code + " 已经在排队（前面还有 " + i + " 单）。";
                    return false;
                }
            }

            if (u.Hidden)
            {
                message = u.Code + " 还没进库（等卡车送来），暂时不能取。";
                return false;
            }
            if (u.Port != null && u.Port.mode == PortMode.Outbound)
            {
                message = u.Code + " 已经在出货口了，等卡车拉走即可，不用再取。";
                return false;
            }

            _manualQueue.Add(serial);
            message = "已受理：" + u.Code + " → " + u.LocationCode + "（" + u.StatusText + "）；" +
                      "排在精准取货队列第 " + _manualQueue.Count + " 位，当前任务结束后立即前往。";
            SimLog.Write("CargoLogistics", "【精准取货申请】" + u.Code + " " + u.LocationCode +
                                           "（队列 " + _manualQueue.Count + " 单）");
            return true;
        }

        /// <summary>把排队里的下一个精准取货单变成正式任务（同一时刻只挂一张）</summary>
        void TryBuildManualJob()
        {
            if (_manualQueue.Count == 0) return;

            for (int i = 0; i < _jobs.Count; i++)
            {
                if (_jobs[i] != null && _jobs[i].urgent) return;   // 已经有一单在路上
            }

            while (_manualQueue.Count > 0)
            {
                int serial = _manualQueue[0];
                CargoUnit u = FindBySerial(serial);

                if (u == null) { _manualQueue.RemoveAt(0); continue; }              // 货没了 → 丢单
                if (u.Port != null && u.Port.mode == PortMode.Outbound)
                { _manualQueue.RemoveAt(0); continue; }                              // 已经在出货口
                if (u.Hidden || u.Carrier != null || u.Cell == null) return;         // 还没进库 → 等

                PortSlot port = FirstFreeOutboundPort();
                if (port == null) return;                                            // 出货口全占着 → 等

                _manualQueue.RemoveAt(0);
                CargoJob j = NewJob(JobKind.RetrieveOut, port, u, u.Cell, u.Level, LiftIndexOfCell(u.Cell));
                j.urgent = true;
                SimLog.Write("CargoLogistics", "【精准取货】任务#" + j.id + "：" + u.Code + " @ " +
                                               u.LocationCode + "（第 " + u.Level + " 层）→ 出货口");
                return;
            }
        }

        // ==================================================================
        // 派单
        // ==================================================================
        public CargoJob ClaimBest(CartAgent cart)
        {
            CargoJob best = null;
            float bestScore = float.MinValue;
            float now = Time.time;

            for (int i = 0; i < _jobs.Count; i++)
            {
                CargoJob j = _jobs[i];
                if (j.claimedBy != null) continue;

                if (j.kind == JobKind.StoreIn)
                {
                    if (j.port == null || j.port.unit != j.unit) continue;
                }
                else
                {
                    if (j.unit == null || j.unit.Cell != j.cell || j.unit.Carried || j.unit.Hidden) continue;
                }

                float score = j.Priority(now) - RouteCost(cart, j) * 0.25f;
                if (score > bestScore) { bestScore = score; best = j; }
            }

            if (best == null) return null;
            best.claimedBy = cart;

            SimLog.Write("CargoLogistics", string.Format(
                "【派单】{0} 号车 ← {1}（优先级 {2:F0}）", cart.Index, best.Describe(), best.Priority(now)));
            return best;
        }

        public void Complete(CargoJob job, CartAgent cart)
        {
            if (job == null) return;
            if (!_jobs.Remove(job)) return;      // 已经被撤回（Abort）过
            job.claimedBy = null;
            CompletedCount++;

            CargoUnit u = job.unit;
            if (u != null)
            {
                if (job.kind == JobKind.StoreIn)
                {
                    u.HomePort = job.port;
                    u.HomeCell = job.cell;
                    u.HomeLevel = job.level;
                    if (_dir.demoMode == DemoMode.StoreOnly)
                    {
                        u.ResetAt = Time.time + _dir.resetPause;
                        u.ResetPort = job.port;
                        u.ResetCell = null;
                    }
                }
                else
                {
                    u.HomeCell = job.cell;
                    u.HomeLevel = job.level;
                }
            }

            SimLog.Write("CargoLogistics", string.Format(
                "【完成】{0} 号车  {1}", cart != null ? cart.Index : 0, job.Describe()));
        }

        float RouteCost(CartAgent cart, CargoJob j)
        {
            if (cart == null || cart.Cart == null || cart.Cart.CurrentNode == null) return 0f;

            RackNode first = j.kind == JobKind.StoreIn ? (j.port != null ? j.port.node : null) : j.cell;
            float d = first != null ? Vector3.Distance(cart.Cart.CurrentNode.Pos, first.Pos) : 0f;

            // ★ 全部任务都算层差代价（以前只算出库）。全库只有一台提升机，
            //   "让已经在那一层的车顺手做掉"比"再从 1 层乘梯上去"快得多。
            d += Mathf.Abs(cart.Level - j.level) * 40f;
            return d;
        }

        // ==================================================================
        // 查询
        // ==================================================================
        public int CountInRack()
        {
            int n = 0;
            for (int i = 0; i < _units.Count; i++)
            {
                CargoUnit u = _units[i];
                if (!u.Hidden && u.Cell != null && u.Port == null) n++;
            }
            return n;
        }

        public int CountAtPorts()
        {
            int n = 0;
            for (int i = 0; i < _ports.Count; i++)
                if (_ports[i].unit != null) n++;
            return n;
        }

        bool UnitClaimed(CargoUnit u)
        {
            for (int i = 0; i < _jobs.Count; i++)
                if (_jobs[i].unit == u) return true;
            return false;
        }

        bool CellClaimed(RackNode cell, int level)
        {
            for (int i = 0; i < _jobs.Count; i++)
                if (_jobs[i].cell == cell && _jobs[i].level == level) return true;
            return false;
        }

        bool IsCellTaken(RackNode cell, int level)
        {
            if (CellClaimed(cell, level)) return true;
            for (int i = 0; i < _units.Count; i++)
            {
                CargoUnit u = _units[i];
                if (u.Hidden || u.Cell != cell) continue;
                if (u.Level == level) return true;
            }
            return false;
        }

        PortSlot FirstEmptyPickupPort()
        {
            for (int i = 0; i < _ports.Count; i++)
                if (_ports[i].mode == PortMode.Pickup && _ports[i].unit == null) return _ports[i];
            return null;
        }

        PortSlot FirstFreeOutboundPort()
        {
            for (int i = 0; i < _ports.Count; i++)
            {
                PortSlot p = _ports[i];
                if (p.mode != PortMode.Outbound) continue;
                if (p.unit != null) continue;
                if (PortClaimed(p)) continue;
                return p;
            }
            return null;
        }

        bool PortClaimed(PortSlot p)
        {
            for (int i = 0; i < _jobs.Count; i++)
                if (_jobs[i].port == p) return true;
            return false;
        }

        /// <summary>
        /// 挑一件在货架里、还没被派单的货出库。出库代价 = 平面距离（就近拣选，少跑换轨排）
        /// + 层代价（低层先出，少乘一次提升机） + 先进先出（存得久的略优先）
        /// + 同一小片里已有货被派单则后延（三台车别挤在同一个 3×3 里）。
        /// </summary>
        CargoUnit FirstRackUnitUnclaimed()
        {
            CargoUnit best = null;
            float bestC = float.MaxValue;

            for (int i = 0; i < _units.Count; i++)
            {
                CargoUnit u = _units[i];
                if (u.Hidden || u.Carried || u.Cell == null || u.Port != null) continue;
                if (UnitClaimed(u)) continue;

                float d = _liftNode != null ? Vector3.Distance(u.Cell.Pos, _liftNode.Pos) : 0f;
                float cost = d + Mathf.Max(0, u.Level - 1) * 6f;

                // 先进先出：存得越久越优先（最多抵扣 6，避免完全盖过距离）
                if (u.StoreTime > 0f)
                    cost -= Mathf.Clamp((Time.time - u.StoreTime) * 0.2f, 0f, 6f);

                // 别和已经派出去的出库任务挤在同一小片
                for (int k = 0; k < _jobs.Count; k++)
                {
                    CargoJob j = _jobs[k];
                    if (j.kind != JobKind.RetrieveOut || j.cell == null) continue;
                    if (j.level != u.Level) continue;
                    if (Mathf.Abs(j.cell.A - u.Cell.A) <= 1 && Mathf.Abs(j.cell.B - u.Cell.B) <= 1)
                        cost += 8f;
                }

                if (cost < bestC) { bestC = cost; best = u; }
            }
            return best;
        }

        CargoUnit FirstHiddenReady()
        {
            for (int i = 0; i < _units.Count; i++)
            {
                CargoUnit u = _units[i];
                if (!u.Hidden || u.ResetAt > 0f) continue;
                return u;
            }
            return null;
        }

        /// <summary>
        /// 选一个空货位给入库的货：品类决定楼层（A 区=第 1 层 … F 区=第 6 层），楼层之内按存放策略
        /// 取"存放代价"最小的空位，并且要求从提升机那一层出发能走过去（不会被别的货堵死）。
        /// </summary>
        bool TryAllocStorageCell(out RackNode cell, out int level, CargoUnit u = null, int liftIndex = -1)
        {
            cell = null;
            level = u != null ? LevelOfFamily(FamilyOf(u)) : 1;      // 品类 → 楼层，固定不串区
            level = Mathf.Clamp(level, 1, Mathf.Max(_dir.MaxLevel, 1));

            // 代价最小的未必能用：可能被已经存着的货堵死在两头之间。
            // 那就把它排除掉再挑下一个，最多试 8 个候选（正常情况下第一个就通过）。
            var rejected = new List<RackNode>();
            for (int attempt = 0; attempt < 8; attempt++)
            {
                float bestC = float.MaxValue;
                RackNode best = null;
                for (int i = 0; i < _storageCells.Count; i++)
                {
                    RackNode c = _storageCells[i];
                    if (!IsStorageCell(c, level)) continue;
                    // ★ 分区绑定：这单走哪台提升机，就只在那台负责的那片里挑货位
                    if (liftIndex >= 0 && LiftIndexOfCell(c) != liftIndex) continue;
                    if (IsCellTaken(c, level)) continue;
                    if (rejected.Contains(c)) continue;
                    if (IsCartParked(c, level)) continue;      // 别把货放到正停着的那台车身上
                    if (BlocksCartBehind(c, level)) continue;  // 别把同列更深处的车封死

                    float cost = StorageCost(c, level, u, null, liftIndex);
                    if (cost >= bestC) continue;
                    bestC = cost;
                    best = c;
                }

                if (best == null) break;

                // 存放以后，这一层剩下的空位必须还连成一片：
                // 车进得去、货取得出来。不然就会像之前那样把车围死在一条轨道里。
                HashSet<RackNode> occ = StoredCellsOn(level);
                occ.Add(best);
                if (WouldTrapTraffic(occ)) { rejected.Add(best); continue; }
                // ★ 无阻塞存放：这一格放进去以后，这一层【每一件】货都还必须能被
                //   驮着货的车开出来（否则就是用户问的“货被夹在中间、取不出来”）。
                if (WouldBlockRetrieval(occ, level)) { rejected.Add(best); continue; }

                cell = best;
                break;
            }

            // 兜底：严格挑不出来时（旧布局里本来就已经埋了货），仍然**必须**过「无阻塞」这一关，
            // 只放宽「挑最优」的循环次数——宁可这一层暂时不收这件货，也不能再埋出一件取不出来的。
            // （11/27 15:11 那次就是兜底只查“车开得进去”，把 (2,5) 的货埋在了 (2,4) 后面，
            //   车取上货以后前后都被堵死，只能在货位和换轨排之间来回蹭。）
            if (cell == null)
            {
                float bestC = float.MaxValue;
                RackNode best = null;
                for (int i = 0; i < _storageCells.Count; i++)
                {
                    RackNode c = _storageCells[i];
                    if (!IsStorageCell(c, level)) continue;
                    if (liftIndex >= 0 && LiftIndexOfCell(c) != liftIndex) continue;
                    if (IsCellTaken(c, level)) continue;
                    if (IsCartParked(c, level)) continue;
                    if (BlocksCartBehind(c, level)) continue;
                    float cost = StorageCost(c, level, u, null, liftIndex);
                    if (cost >= bestC) continue;
                    HashSet<RackNode> occ0 = StoredCellsOn(level);
                    occ0.Add(c);
                    if (WouldTrapTraffic(occ0)) continue;
                    if (WouldBlockRetrieval(occ0, level)) continue;
                    bestC = cost;
                    best = c;
                }
                cell = best;
                if (cell == null)
                {
                    SimLog.Warn("CargoLogistics",
                        "第 " + level + " 层找不到「放进去还取得出来」的空位（这一层已有 " +
                        StoredCellsOn(level).Count + " 件），这件货暂不安排入库。");
                }
            }
            return cell != null;
        }

        /// <summary>
        /// 无阻塞检查（blockage-free storage assignment）：
        /// 把 occ 这些格子当成"货"，逐件问——驮着这件货的车，能不能只走空格子开到站台？
        ///
        /// 为什么必须单独判：空车车壳顶面 0.130 &lt; 托盘底面 0.160，所以【空车】能从已存货
        /// 的托盘下方钻过去，A* 里的 CargoBlocked 也只对驮着货的车生效。于是"开得进去"
        /// 和"开得出来"是两件事——把货夹在两件货中间，车能开到目标格，举升之后就再也退
        /// 不出来（前后两件货都在同一个高度带）。
        /// 参考：《Blockage-free storage assignment and storage/retrieval scheduling in
        /// autonomous vehicle storage and retrieval systems》。
        /// </summary>
        bool WouldBlockRetrieval(HashSet<RackNode> occ, int level)
        {
            if (occ == null || occ.Count == 0) return false;
            if (_grid == null || _ports == null || _ports.Count == 0) return false;

            foreach (RackNode c in occ)
            {
                if (c == null) continue;
                if (CanExitWithCargo(c, occ, level)) continue;
                return true;                                   // 这件货被埋住了
            }
            return false;
        }

        /// <summary>从货位 c 出发、只走空格子，能不能开到某个站台（B=0 的端口格）</summary>
        bool CanExitWithCargo(RackNode from, HashSet<RackNode> occ, int level)
        {
            // 站台集合：所有端口格（出货口/取货口都在 B=0）
            var goal = new HashSet<RackNode>();
            for (int i = 0; i < _ports.Count; i++)
            {
                if (_ports[i] != null && _ports[i].node != null) goal.Add(_ports[i].node);
            }
            if (goal.Contains(from)) return true;

            var seen = new HashSet<RackNode>();
            var queue = new Queue<RackNode>();
            seen.Add(from);
            queue.Enqueue(from);
            while (queue.Count > 0)
            {
                RackNode n = queue.Dequeue();
                var nbs = n.Neighbors;
                if (nbs == null) continue;
                for (int i = 0; i < nbs.Count; i++)
                {
                    RackNode nb = nbs[i];
                    if (nb == null || nb == from) continue;
                    if (occ.Contains(nb)) continue;             // 驮着货钻不过去
                    if (goal.Contains(nb)) return true;
                    if (seen.Add(nb)) queue.Enqueue(nb);
                }
            }
            return false;
        }

        /// <summary>这一层已经存着的货位格</summary>
        HashSet<RackNode> StoredCellsOn(int level)
        {
            var set = new HashSet<RackNode>();
            if (_units == null) return set;
            for (int i = 0; i < _units.Count; i++)
            {
                CargoUnit u = _units[i];
                if (u == null || u.Hidden || u.Carried || u.Cell == null) continue;
                if (u.Level != level) continue;
                set.Add(u.Cell);
            }
            return set;
        }

        /// <summary>
        /// 把 occ 这些货位当成"墙"以后，这一层会不会被堵出死胡同：
        ///   ① 还有空货位开不过去（车会被围死）；
        ///   ② 有货位四周全是货、根本开不进去（那件货就永远取不出来了）。
        /// 只要有一条成立就返回 true，这一格就不能放货。
        /// </summary>
        bool WouldTrapTraffic(HashSet<RackNode> occ)
        {
            if (occ == null || occ.Count == 0) return false;
            if (_grid == null || _liftNode == null) return false;

            // ① 先把"不受封锁影响"的整张图摸一遍（含纵向格、换轨排节点、提升机格）
            var all = new HashSet<RackNode>();
            var queue = new Queue<RackNode>();
            all.Add(_liftNode);
            queue.Enqueue(_liftNode);
            while (queue.Count > 0)
            {
                RackNode n = queue.Dequeue();
                var nbs = n.Neighbors;
                if (nbs == null) continue;
                for (int i = 0; i < nbs.Count; i++)
                {
                    RackNode nb = nbs[i];
                    if (nb == null || all.Contains(nb)) continue;
                    all.Add(nb);
                    queue.Enqueue(nb);
                }
            }

            // ② 再把封锁格当墙走一遍：剩下的空位必须连成一片
            var seen = new HashSet<RackNode>();
            queue.Clear();
            seen.Add(_liftNode);
            queue.Enqueue(_liftNode);
            while (queue.Count > 0)
            {
                RackNode n = queue.Dequeue();
                var nbs = n.Neighbors;
                if (nbs == null) continue;
                for (int i = 0; i < nbs.Count; i++)
                {
                    RackNode nb = nbs[i];
                    if (nb == null || occ.Contains(nb) || seen.Contains(nb)) continue;
                    seen.Add(nb);
                    queue.Enqueue(nb);
                }
            }

            foreach (RackNode n in all)
            {
                if (occ.Contains(n)) continue;                 // 空位（含换轨排节点）必须都走得到
                if (!seen.Contains(n)) return true;
            }

            foreach (RackNode c in occ)
            {
                bool ok = false;                               // ③ 存货格至少要留一个能开过去的邻格
                var nbs = c.Neighbors;
                if (nbs != null)
                {
                    for (int i = 0; i < nbs.Count; i++)
                    {
                        RackNode nb = nbs[i];
                        if (nb == null || occ.Contains(nb)) continue;
                        if (seen.Contains(nb)) { ok = true; break; }
                    }
                }
                if (!ok) return true;
            }
            return false;
        }

        /// <summary>这个货位现在有没有车停着（开局车辆就停在货架里，不能把货摆在车身上）</summary>
        bool IsCartParked(RackNode c, int level)
        {
            if (c == null || _dir == null || _dir.fleet == null) return false;
            for (int i = 0; i < _dir.fleet.Count; i++)
            {
                CartAgent a = _dir.fleet[i];
                if (a == null || a.Cart == null) continue;
                if (a.Level != level) continue;
                if (a.Cart.CurrentNode == c) return true;
            }
            return false;
        }

        /// <summary>这一层的这个格子和提升机之间还走得通吗（把已经存货的格子当成墙）</summary>
        public bool IsReachableFromLift(RackNode cell, int level)
        {
            if (cell == null || _grid == null) return false;
            RackNode start = _liftNode;
            if (start == null || start == cell) return true;
            int lv = level;
            System.Collections.Generic.List<RackNode> path =
                _grid.FindPath(start, cell, false, null, n => IsBlockedByStoredCargo(n, lv));
            return path != null && path.Count > 0;
        }

        /// <summary>
        /// 往 c 这一格放货，会不会把同一列里更深处的车封死？
        ///
        /// 为什么必须查：11/27 15:11 那次，1 号车正驮着货停在 L(A2,B5)，2 号车把货放进了
        /// L(A2,B4) —— 那一下就把 1 号车唯一的出口（沿着 A=2 这列往 B 小的方向走）封住了，
        /// 于是它算出"静态不可达"，只能在 (2,5) 和 T(P2,A2) 之间来回蹭，就是用户看到的
        /// "在存货格和横向轨道之间往复"。
        /// 货位的无阻塞检查只算"货"，没算"车"，所以这里单独补一条。
        /// </summary>
        bool BlocksCartBehind(RackNode c, int level)
        {
            if (c == null || _dir == null || _dir.fleet == null) return false;
            for (int i = 0; i < _dir.fleet.Count; i++)
            {
                CartAgent a = _dir.fleet[i];
                if (a == null || a.Cart == null) continue;
                if (a.Level != level) continue;
                RackNode at = a.Cart.CurrentNode;
                if (at == null || at.A != c.A) continue;
                if (at.B > c.B) return true;       // 同列、比我更深 → 我这一放就把它的出口堵了
                if (at == c) return true;          // 车正停在这格（车身高低也压不住）
            }
            return false;
        }

        // ==================================================================
        void PlaceInCell(CargoUnit u, RackNode cell, int level)
        {
            u.PlaceAt(cell, _dir.StackY(cell, level), level);
            u.StoreTime = Time.time;          // 记入库时间，出库时做先进先出
        }

        void PlaceAtPort(CargoUnit u, PortSlot p, int family = -1)
        {
            p.unit = u;
            u.Port = p;
            u.PortArrivalTime = Time.time;
            u.ResetAt = 0f;
            u.ReadyAt = 0f;
            u.ResetCell = null;
            u.ResetPort = null;
            u.ForcedCell = null;          // 重新出场就按正常规则走，除非调用方随后再钉一次
            u.ForcedLevel = 1;
            u.ManualSpawn = false;

            // 入货口进来的是"新货" → 随机分配成六个品类之一（存哪个区看它的品类）
            // family >= 0 时是工具菜单点名的品类，不掷骰子。
            if (family >= 0) u.SetFamily(Mathf.Clamp(family, 0, FamilyCount - 1));
            else if (p.mode == PortMode.Pickup) u.SetFamily(NextFamily());

            u.PlaceAt(p.node, _dir.StackY(p.node, 1), 1);
            u.Port = p;
        }

        /// <summary>某端口上的货物被小车取走了</summary>
        public void PickedFromPort(PortSlot p, CargoUnit u)
        {
            if (p != null && p.unit == u) p.unit = null;
            if (u != null) u.Port = null;
        }

        /// <summary>
        /// 任务做不下去时撤回：把货物放回原处，任务从队列里移除（下次重新生成）。
        /// </summary>
        public void Abort(CargoJob job, CartAgent cart)
        {
            if (job == null) return;

            _jobs.Remove(job);
            job.claimedBy = null;

            CargoUnit u = job.unit;
            if (u != null && u.Carrier == cart)
            {
                if (job.kind == JobKind.StoreIn && job.port != null)
                    u.PlaceAt(job.port.node, _dir.StackY(job.port.node, 1), 1);
                else if (job.cell != null)
                    u.PlaceAt(job.cell, _dir.StackY(job.cell, job.level), job.level);

                if (cart != null) cart.Cargo = null;
            }

            SimLog.Warn("CargoLogistics", "【任务撤回】" + job.Describe());

            // ★ 货位非法（落在提升机巷道里 = 车永远开不进去）→ 必须把货收走，
            //   否则下一轮又给它派同一单，变成"派单 → 放弃 → 再派同一格"的死循环，
            //   三台车会一直原地不动、日志刷屏（2026-11-27 10:23 那次就是）。
            if (job.cell != null && IsShaftLaneCell(job.cell))
            {
                if (u != null)
                {
                    u.Hide();
                    if (cart != null && cart.Cargo == u) cart.Cargo = null;
                }
                SimLog.Warn("CargoLogistics",
                    "货位 " + job.cell + " 在提升机巷道里（该列不允许存货），已把货物移出系统，不再派单。");
            }

            // 精准取货任务被撤回 → 重新排到队首，别把用户点的单子丢掉
            if (job.urgent && job.unit != null && _manualQueue.IndexOf(job.unit.Serial) < 0)
                _manualQueue.Insert(0, job.unit.Serial);
        }

        /// <summary>货物被小车放到了出货口上（开始计时，等卡车来拉）</summary>
        public void DeliveredToPort(PortSlot p, CargoUnit u)
        {
            if (p == null || u == null) return;
            p.unit = u;
            u.Port = p;
            u.PortArrivalTime = Time.time;
        }
    }
}
