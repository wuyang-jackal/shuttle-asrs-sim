using System.Collections.Generic;
using UnityEngine;

namespace ShuttleRack
{
    /// <summary>
    /// 穿梭车可动结构 —— 建模 + 换轨运动学。
    ///
    /// ┌─ 结构（rig 本地坐标，**原点 = 纵向轨道低处平面 = 车轮接触面**，+Y 向上）──────
    /// │
    /// │         ┌──────────────────────┐  ← 放货台顶面（像盖子一样扣在车壳之上）
    /// │         │      放货台           │     未运货时低于【高处平面】，举升时也不让车壳露出来
    /// │         │   ┌──────────────┐    │
    /// │         └───┤   外壳顶面     ├────┘  ← 放货台台壁一直盖到这里以下才松开
    /// │             │     外壳       │   ← 四面长方形筒，比内壳高，套在内壳外
    /// │             │ ┌──────────┐ │      纵向车轮装在外壳上，**轮轴沿 X**
    /// │             │ │  内壳    │ │   ← 四面长方形筒，套在外壳内，可相对外壳上下移动
    /// │             │ └──────────┘ │      横向车轮装在内壳上，**轮轴沿 Z**
    /// │             └──◎──────◎────┘
    /// └────────────────────────────────────────────────────────────────────
    ///
    /// 竖向约束（都是自动推算的，保证不穿模）：
    ///   shellTop  < 高处平面                  → 车壳不会顶到坐在轨面上的托盘
    ///   platformTop(收起) < 高处平面           → 未运货时放货台低于轨面
    ///   platformTop(举升) = 高处平面 + liftClearance  → 能把托盘顶离轨道
    ///   platformTop(举升) − wallH = shellTop   → 举升到顶也不露出车壳上平面
    ///
    /// 横向约束：
    ///   车壳半宽 ≤ 轮距/2 − 轨道挡板宽度      → 车壳塞在两条轨之间，不与竖向挡板重叠
    ///
    /// 纵向长度：
    ///   bodyLengthScale 只缩放车壳/内壳/放货台的 Z 长度，纵向车轮的前后间距按原车长算，保持不变。
    ///
    /// 横向车轮：
    ///   横向轨道两侧各有一条跑轮台阶面 → 横向轮分两排（±gaugeTransverse/2），各自压在一侧台阶面上；
    ///   实测只有一条台阶面（单轨）时两排重合，仍然只造一排。
    /// </summary>
    [DisallowMultipleComponent]
    public class CartRig : MonoBehaviour
    {
        /// <summary>模型结构版本。结构改了就把这个号 +1，旧模型会被自动重建</summary>
        public const int ModelVersion = 11;

        public const string ShellName     = "\u5916\u58F3";                  // 外壳
        public const string InnerName     = "\u5185\u58F3";                  // 内壳
        public const string WheelLongName = "\u7EB5\u5411\u8F66\u8F6E";      // 纵向车轮
        public const string WheelTranName = "\u6A2A\u5411\u8F66\u8F6E";      // 横向车轮
        public const string PlatformName  = "\u653E\u8D27\u53F0";            // 放货台

        const string ShellWall = "\u5916\u58F3\u58C1";   // 外壳壁
        const string InnerWall = "\u5185\u58F3\u58C1";   // 内壳壁
        const string PlatTop   = "\u53F0\u9762";         // 台面
        const string PlatWall  = "\u53F0\u58C1";         // 台壁
        const string Hub       = "\u8F6E\u6BC2";         // 轮毂

        [Header("横向尺寸（自动，只读）")]
        public float bodyWidth = 1.24f;
        public float bodyDepth = 1.39f;
        [Tooltip("车体连同两侧车轮的总横向宽度（作为上限参考）。>0 时车壳不得超过 总宽/2 − 轮厚；填 0 = 按轨道截面")]
        public float totalWidth = 0f;
        [Tooltip("车壳宽度缩放系数（1 = 原尺寸）。车轮贴在车壳外壁上，会跟着一起内外移动，轮厚不变")]
        public float bodyWidthScale = 1f;
        [Tooltip("车体纵向长度（Z）倍率（1 = 原长）。纵向车轮的前后间距保持不变，只有车壳/内壳/放货台变短")]
        public float bodyLengthScale = 0.75f;
        [Tooltip("原「小车」物体的宽度，仅用于日志对比；车壳宽度会被夹到轨道内间距以内")]
        public float sourceWidth;
        public float sourceDepth;

        [Header("车轮")]
        [Tooltip("车轮半径。**横向轮半径同时等于换轨时外壳被顶起的高度**")]
        public float wheelRadius = 0.045f;
        [Tooltip("按轨道台阶高自动推算轮半径（推荐）")]
        public bool autoWheelRadius = true;
        [Tooltip("车轮厚度。填 0 = 按轨道台阶面宽度自动")]
        public float wheelWidth = 0f;

        [Header("轨道自动标定（从场景轨道的真实截面推算，优先于上面的手填值）")]
        [Tooltip("自动把轮距 / 轮宽 / 车体宽度上限对齐到轨道真实截面。关掉就用 Inspector 里的手填值")]
        public bool autoFitToRail = true;
        [Tooltip("实测：跑轮台阶面靠内的边界（车体半宽上限）")]
        public float railInnerLimit = 0f;
        [Tooltip("实测：横向轨道跑轮台阶面靠内的边界")]
        public float railInnerLimitTrans = 0f;
        [Tooltip("实测：托托盘顶面靠内 / 靠外边界（托盘必须架在这上面）")]
        public float railTopInner = 0f;
        public float railTopOuter = 0f;
        [Tooltip("实测：纵向车轮组相对货位中心需要横向偏移多少")]
        public float wheelLatOffsetLong = 0f;
        [Tooltip("实测：横向车轮组相对货位中心需要横向偏移多少")]
        public float wheelLatOffsetTran = 0f;
        [Tooltip("实测：横向轨道只有一条轨（台阶面只有一条）—— 四个横向轮排在同一条线上（手动开关，默认关）")]
        public bool transSingleRail;
        [Tooltip("实测：阶梯面中心相对货位中心的偏移，用于日志参考")]
        public float railLedgeShiftLog;
        [Tooltip("实测：顶面靠内边界（没实测到时为 0）")]
        public float railTopInnerLog;

        [Header("实测车轮宽度（自动，只读）")]
        public float wheelWidthLong = 0f;
        public float wheelWidthTran = 0f;

        [Header("轮距（左右一对车轮的间距）")]
        [Tooltip("纵向车轮左右间距 = 纵向轨道两根轨的间距")]
        public float gaugeLongitudinal = 1.44f;
        [Tooltip("横向车轮左右间距 = 横向轨道一对轨的间距")]
        public float gaugeTransverse = 1.15f;
        [Tooltip("横向轮距的目标值 = 横向轨道两条跑轮台阶面的轴线间距。\n大于 0 时按它反推车体纵向长度，让两排横向轮正好压在两条台阶面的轴线上；0 = 沿用 bodyLengthScale 算出的结果")]
        public float transverseGaugeTarget = 0f;
        [Tooltip("轨道竖向挡板的宽度。车壳必须塞进 轮距−挡板 之内，否则会与挡板重叠")]
        public float railWidth = 0.09f;

        [Header("竖向尺寸（相对车轮接触面）")]
        [Tooltip("轨道台阶高 = 高处平面（托托盘）− 低处平面（跑车轮）")]
        public float stepHeight = 0.16f;
        [Tooltip("取货时把托盘顶离高处平面的高度（会被自动限制到不穿模的最大值）")]
        public float liftClearance = 0.10f;
        [Tooltip("车壳顶面比高处平面低多少（必须为正，否则车壳会顶到托盘）")]
        public float shellTopGap = 0.03f;
        [Tooltip("车壳底面 = 轮半径 × 这个值（车轮露出车壳下方）。最小会被抬到 1 倍轮半径，保证换轨时内壳不会插进轨道")]
        [Range(0.1f, 3f)] public float shellBottomOverR = 1f;
        [Tooltip("放货台顶面比车壳顶面高多少（像盖子一样扣住车壳）")]
        public float lidOverlap = 0.02f;

        [Header("外观")]
        public Color colorShell = new Color(0.86f, 0.30f, 0.18f);
        public Color colorInner = new Color(0.95f, 0.62f, 0.16f);
        public Color colorWheel = new Color(0.14f, 0.14f, 0.16f);
        public Color colorPlatform = new Color(0.24f, 0.66f, 0.90f);   // 蓝色放货台

        [Header("运动状态")]
        [Range(0f, 1f)]
        [Tooltip("0 = 纵向模式，1 = 横向模式")]
        public float railMix = 0f;
        [Tooltip("放货台的顶升量（米），0 = 收起")]
        public float platformLift = 0f;

        [Header("运行时（只读）")]
        [Tooltip("模型结构版本。若小于 CartRig.ModelVersion 说明是旧模型，会被自动重建")]
        public int modelVersion = 0;
        public bool UsesPrebuilt;
        public float shellRestY;
        public float innerRestY;
        public float platformRestY;
        public float shellHeight;
        public float shellTopY;
        public float innerHeight;
        public float platformTopRestY;
        public float platformTopMaxY;
        public float platformWallH;
        public float realLiftClearance;
        [Tooltip("平台收起时，平台顶面距 rig 原点的高度")]
        public float platformTopRetracted = 1f;
        [Tooltip("平台总行程")]
        public float platformStroke = 0.1f;

        public Transform Shell { get; private set; }
        public Transform Inner { get; private set; }
        public Transform Platform { get; private set; }

        /// <summary>纵向车轮宽度：优先用实测值</summary>
        public float WheelWidthLong { get { return wheelWidthLong > 0.001f ? wheelWidthLong : WheelWidthAuto; } }
        /// <summary>横向车轮宽度：优先用实测值</summary>
        public float WheelWidthTran { get { return wheelWidthTran > 0.001f ? wheelWidthTran : WheelWidthAuto; } }
        /// <summary>没实测值时的兜底轮宽：绝不允许超过轨道台阶面宽度</summary>
        public float WheelWidthAuto
        {
            get
            {
                float w = wheelWidth > 0.001f ? wheelWidth : wheelRadius * 0.55f;
                float cap = Mathf.Max(railWidth, 0.02f) * 0.6f;
                return Mathf.Clamp(w, 0.012f, cap);
            }
        }

        /// <summary>托盘的最小半宽 —— 托盘得够宽才能架在两条轨的顶面上，否则直接漏下去</summary>
        public float PalletMinHalfWidth
        {
            get
            {
                if (railTopInner > 0.001f)
                    return railTopInner + (railTopOuter > railTopInner ? (railTopOuter - railTopInner) * 0.4f : 0.03f);
                return gaugeLongitudinal * 0.5f;
            }
        }

        /// <summary>
        /// 用实测的轨道截面回填参数。由调度器在 Build 之前调用。
        /// </summary>
        public void ApplyRailProfile(float gauge, float ledgeWidth, float ledgeInner,
                                     float topInner, float topOuter, float latOffset,
                                     bool longitudinal, bool singleRail)
        {
            if (gauge > 0.001f)
            {
                if (longitudinal) gaugeLongitudinal = gauge; else gaugeTransverse = gauge;
            }
            if (ledgeWidth > 0.001f)
            {
                // 车轮轴向宽度只能取台阶面的一部分，否则会啃到轨道的竖向挡板
                float w = Mathf.Clamp(ledgeWidth * 0.8f, 0.014f, 0.06f);
                if (longitudinal) wheelWidthLong = w; else wheelWidthTran = w;
            }
            if (ledgeInner > 0.001f)
            {
                if (longitudinal) railInnerLimit = ledgeInner; else railInnerLimitTrans = ledgeInner;
            }
            if (topInner > 0.001f)
            {
                railTopInner = topInner;
                if (topOuter > topInner) railTopOuter = topOuter;
            }
            if (longitudinal) wheelLatOffsetLong = latOffset;
            else
            {
                wheelLatOffsetTran = latOffset;
                transSingleRail = singleRail;      // 横向轨道是一根 → 四个横向轮排在同一条线上
            }
        }

        bool _ready;

        public float PlatformTopWorldY
        {
            get
            {
                return transform.position.y + platformTopRetracted + platformLift
                     + (railMix * wheelRadius);
            }
        }

        // ==================================================================
        /// <summary>
        /// 主车：**每次都按参数重建**（不接管场景里存着的旧模型）。
        /// 这样 1 号车永远是当前参数的样子，2、3 号车再从它克隆 —— 三台车外形必然一致。
        /// </summary>
        public void Build(Transform sourceCart)
        {
            if (_ready) return;
            MigrateColors();
            BuildModel(sourceCart);
        }

        /// <summary>
        /// 老场景里把颜色序列化成了旧配色。版本 11 起放货台回到蓝色台板，
        /// 这里做一次性迁移（序列化字段不会自动取代码里的新默认值）。
        /// </summary>
        void MigrateColors()
        {
            if (modelVersion >= ModelVersion) return;
            if (modelVersion <= 0) return;                 // 全新的组件 → 已经用代码默认值

            colorPlatform = new Color(0.24f, 0.66f, 0.90f);
            SimLog.Write("CartRig", "放货台配色恢复为蓝色台板（模型版本 " +
                                    modelVersion + " → " + ModelVersion + "）。");
        }

        /// <summary>放货台默认配色：蓝色台板</summary>
        public static readonly Color PlateBlue = new Color(0.24f, 0.66f, 0.90f);

        /// <summary>克隆体：直接接管被克隆过来的现成模型（不再重建，保证和主车一模一样）</summary>
        public void AdoptClone()
        {
            if (_ready) return;
            if (AdoptExisting()) return;
            BuildModel(null);
        }

        // ==================================================================
        public void BuildModel(Transform sourceCart)
        {
            _ready = false;
            UsesPrebuilt = false;

            if (sourceCart != null) transform.rotation = sourceCart.root.rotation;

            // ---------- 1. 横向：车壳必须能塞进两条纵向轨道之间 ----------
            sourceWidth = 1.35f; sourceDepth = 1.39f;
            if (sourceCart != null)
            {
                var r = sourceCart.GetComponentInChildren<Renderer>();
                if (r != null) { sourceWidth = r.bounds.size.x; sourceDepth = r.bounds.size.z; }
            }

            float wLong = WheelWidthLong;
            float wTran = WheelWidthTran;
            float innerLimit;

            float gaugeHalf = gaugeLongitudinal * 0.5f;
            float latLong = autoFitToRail ? wheelLatOffsetLong : 0f;
            float latTran = autoFitToRail ? wheelLatOffsetTran : 0f;

            float limRail, limWheel, lidLimit;

            if (totalWidth > 0.01f)
            {
                // 【指定总宽】车体连同两侧车轮的总横向宽度 = totalWidth（调度器会传托盘宽度进来）。
                // 轮厚不变，靠挪轮距实现：轮轴心 = ±(总宽/2 − 轮厚/2)，车轮外侧面正好落在 ±总宽/2
                gaugeLongitudinal = Mathf.Max(totalWidth - wLong, 0.20f);
                gaugeHalf = gaugeLongitudinal * 0.5f;
                latLong = 0f;                                   // 实测的横向偏移不可靠，这里一律居中
                limWheel = gaugeHalf - wLong * 0.5f;            // 车轮内侧面 = 总宽/2 − 轮厚
                limRail = limWheel;                             // 不再被轨道的实测内边界限制
                lidLimit = totalWidth * 0.5f;
                innerLimit = Mathf.Min(sourceWidth * 0.5f, limWheel);
            }
            else
            {
                // 车壳两侧外壁的限制：
                //  ① 轨道台阶面靠内的边界 —— 车壳不能顶到轨道的竖向挡板
                //  ② 纵向车轮的内侧面 —— 车轮就装在车壳外壁上，车壳不能穿到车轮里面去
                limRail = (autoFitToRail && railInnerLimit > 0.001f)
                    ? railInnerLimit
                    : gaugeHalf - railWidth;
                limWheel = Mathf.Min(Mathf.Abs(latLong + gaugeHalf), Mathf.Abs(latLong - gaugeHalf))
                           - wLong * 0.5f;
                innerLimit = Mathf.Min(limRail, limWheel);
                if (innerLimit < 0.15f) innerLimit = 0.15f;

                // 放货台盖子可以比车壳外一点点，但不能超过轨道内边缘
                lidLimit = (autoFitToRail && railInnerLimit > 0.001f)
                    ? railInnerLimit
                    : gaugeHalf - railWidth * 0.3f;
            }

            float shellHalfW = Mathf.Min(sourceWidth * 0.5f, innerLimit) * Mathf.Max(bodyWidthScale, 0.2f);

            // 纵向长度：按倍率缩短车壳（纵向车轮的前后间距后面按【原长】算，保持不变）
            float sourceHalfD = sourceDepth * 0.5f;
            float shellHalfD = sourceHalfD * Mathf.Clamp(bodyLengthScale, 0.2f, 1.5f);

            // ★ 横向轮距对齐：两排横向轮装在内壳外壁上，间距 = 2 × (内壳半深 + 半个轮厚)。
            //   调度器把「横向轨道两条跑轮台阶面的轴线间距」当目标传进来，这里反推车体纵向长度，
            //   让轮距正好等于目标。横向宽度不变、轮厚不变，车体只沿纵向等比缩放。
            //   （内壳半深 = min(1.1 × (车壳半深 − 1.6 × 壁厚), 车壳半深 − 0.5 × 壁厚)，壁厚又跟车长有关，
            //     所以用几轮不动点迭代解出来，通常 2 轮就收敛。）
            if (transverseGaugeTarget > 0.01f && !transSingleRail)
            {
                float solved = shellHalfD;
                float gLast = 0f;
                for (int it = 0; it < 8; it++)
                {
                    float tt = Mathf.Clamp(Mathf.Min(shellHalfW * 2f, solved * 2f) * 0.05f, 0.02f, 0.08f);
                    float baseD = solved - tt * 1.6f;
                    if (autoFitToRail && railInnerLimitTrans > 0.001f) baseD = Mathf.Min(baseD, railInnerLimitTrans);
                    float inD = Mathf.Min(baseD * 1.1f, solved - tt * 0.5f);
                    if (inD < tt * 2f) inD = tt * 2f;

                    gLast = 2f * (inD + wTran * 0.5f);
                    if (Mathf.Abs(gLast - transverseGaugeTarget) < 0.0005f) break;
                    solved = Mathf.Clamp(solved * (transverseGaugeTarget / Mathf.Max(gLast, 0.01f)), 0.15f, 3f);
                }
                shellHalfD = solved;

                if (Mathf.Abs(gLast - transverseGaugeTarget) > 0.002f)
                    SimLog.Warn("CartRig", string.Format(
                        "横向轮距目标 {0:F3} 靠缩放车体调不到（最后一个解是 {1:F3}）：多半被轨道实测内边界 {2:F3} 卡住了，横向轮会略微偏外。",
                        transverseGaugeTarget, gLast, railInnerLimitTrans));
            }

            bodyWidth = shellHalfW * 2f;
            bodyDepth = shellHalfD * 2f;

            // ---------- 2. 车轮半径 ----------
            float R = wheelRadius;
            if (autoWheelRadius) R = Mathf.Clamp(stepHeight * 0.28f, 0.02f, 0.10f);
            wheelRadius = R;

            // ---------- 3. 竖向布局 ----------
            // rig 原点 = 车轮接触面（低处平面），所以：
            //   · 纵向车轮轴心必须在 +R —— 车轮下缘正好落在低处平面上
            //   · 换轨时外壳 +R / 内壳 -R，所以横向车轮轴心静止时必须在 +2R
            //   · 车壳底面必须 ≥ R（否则换轨降下内壳时会插进轨道）
            float highPlane = stepHeight;

            float shellTop = highPlane - shellTopGap;              // 车壳顶面：必须低于高处平面
            float minShellBottom = R;
            float maxShellBottom = shellTop - R * 1.2f;
            if (maxShellBottom < minShellBottom) maxShellBottom = minShellBottom;
            float wantShellBottom = R * shellBottomOverR;
            float shellBottom = Mathf.Clamp(wantShellBottom, minShellBottom, maxShellBottom);
            if (Mathf.Abs(shellBottom - wantShellBottom) > 0.001f)
                SimLog.Warn("CartRig", string.Format(
                    "shellBottomOverR × 轮半径 = {0:F3} 不合适（车壳底面必须落在 [{1:F3}, {2:F3}] 之间：\n" +
                    "  下限 = 轮半径 {1:F3}（再低换轨时内壳会插进轨道）；" +
                    "上限 = 车壳顶面 − 车壳最小高度 = {2:F3}）。已自动夹到 {3:F3}。",
                    wantShellBottom, minShellBottom, maxShellBottom, shellBottom));

            shellHeight = Mathf.Max(shellTop - shellBottom, R * 1.2f);
            shellTop = shellBottom + shellHeight;                  // 修正后的顶面

            float plateT = Mathf.Max(R * 0.30f, 0.012f);

            // 放货台顶面：收起时高于车壳顶面（盖子扣住），但仍低于高处平面
            platformTopRestY = shellTop + lidOverlap;
            float restLimit = highPlane - 0.008f;
            if (platformTopRestY > restLimit) platformTopRestY = restLimit;
            if (platformTopRestY < shellTop + 0.004f) platformTopRestY = shellTop + 0.004f;

            // 放货台举升到顶的高度
            float L = Mathf.Max(liftClearance, 0.01f);
            // 台壁高度 = 举升到顶时台壁下端正好落在车壳顶面 → 任何时候都不会露出车壳上平面
            float wallH = (highPlane + L) - shellTop;
            // 但收起时台壁下端不能低于车轮接触面（否则会插进轨道）
            float wallBottomRest = platformTopRestY - wallH;
            if (wallBottomRest < 0.005f)
            {
                float allowed = platformTopRestY + shellTop - highPlane;   // 由 wallBottomRest = 0 反解
                L = Mathf.Max(allowed, 0.01f);
                wallH = (highPlane + L) - shellTop;
                wallBottomRest = platformTopRestY - wallH;
                SimLog.Warn("CartRig", string.Format(
                    "liftClearance 请求 {0:F3} 太大（会把台壁下端压到车轮接触面以下，插进轨道）。\n" +
                    "  已自动限制为 {1:F3}。竖向可用空间 = 高处平面({2:F3}) − 车壳顶面({3:F3}) = {4:F3}。",
                    liftClearance, L, highPlane, shellTop, highPlane - shellTop));
            }

            realLiftClearance = L;
            platformTopMaxY = highPlane + L;
            platformWallH = wallH;
            platformStroke = platformTopMaxY - platformTopRestY;

            // ---------- 4. 建层级 ----------
            ClearOldParts();

            Shell = MakeChild(transform, ShellName);
            Inner = MakeChild(transform, InnerName);
            Platform = MakeChild(Shell, PlatformName);

            float t = Mathf.Clamp(Mathf.Min(bodyWidth, bodyDepth) * 0.05f, 0.02f, 0.08f);

            shellRestY = shellBottom;
            innerRestY = shellBottom;

            // 外壳（四面筒，比内壳高）
            MakeTube(Shell, ShellWall, shellHalfW, shellHalfD, t, 0f, shellHeight, colorShell);

            // 内壳（四面筒，套在外壳内，矮一些）
            float inHalfW = shellHalfW - t * 1.6f;

            // 内壳纵向长度：先定内壳（原来按"给横向轮让位"算，现在改为内壳定长度、轮子贴上去），
            // 再放长到原来的 11/10（不能捅出外壳外表面，最多到外壳壁厚的中线）。
            float inHalfDBase = shellHalfD - t * 1.6f;
            if (autoFitToRail && railInnerLimitTrans > 0.001f)
                inHalfDBase = Mathf.Min(inHalfDBase, railInnerLimitTrans);

            float inHalfD = Mathf.Min(inHalfDBase * 1.1f, shellHalfD - t * 0.5f);
            if (inHalfD < t * 2f) inHalfD = t * 2f;

            innerHeight = shellHeight * 0.78f;
            MakeTube(Inner, InnerWall, inHalfW, inHalfD, t * 0.8f, 0f, innerHeight, colorInner);

            // 纵向车轮：装在外壳两侧外壁上，轮轴沿 X（与横向轨道同向）
            // 轴心 = R（rig 坐标）→ 下缘正好落在低处平面（rig 原点）
            // 轮子的【内侧面】始终贴住车壳外壁 → 车壳变宽变窄时车轮跟着一起移动，轮厚不变
            float oxLong = shellHalfW + wLong * 0.5f;
            gaugeLongitudinal = oxLong * 2f;

            // 纵向车轮的前后间距按【原车长】算 —— 车体缩短不改变纵向车轮的位置
            float wheelHalfBase = sourceHalfD * 0.52f;
            float maxWheelHalfBase = Mathf.Max(shellHalfD - R * 1.1f, R * 1.2f);
            if (wheelHalfBase > maxWheelHalfBase) wheelHalfBase = maxWheelHalfBase;

            MakeWheelSet(Shell, WheelLongName,
                         new Vector3(0f, R - shellRestY, 0f), Quaternion.Euler(0f, 0f, 90f),
                         oxLong, wheelHalfBase, R, wLong, colorShell, false);

            // 横向车轮：装在内壳上，轮轴沿 Z（与纵向轨道同向）
            // 轴心静止时 = 2R → 换轨降下 R 后正好落到低处平面
            // 两排横向轮【贴在内壳外壁上】：轮子内侧面 = 内壳外壁（oz = 内壳半深 + 半个轮厚），
            // 于是换轨后两排落点之间的间距就等于内壳宽度方向的长度。
            // 实测只找到一条台阶面时（单轨），两排重合到同一条线上（oz = 0）。
            float ozT = transSingleRail ? 0f : inHalfD + wTran * 0.5f;
            float latTranW = transSingleRail ? latTran : 0f;
            if (!transSingleRail) gaugeTransverse = ozT * 2f;

            MakeWheelSet(Inner, WheelTranName,
                         new Vector3(0f, 2f * R - innerRestY, latTranW), Quaternion.Euler(90f, 0f, 0f),
                         inHalfW * 0.55f, ozT, R, wTran, colorInner, false);

            // ---------- 5. 放货台（下方开口的盒子：顶面 + 四面台壁，扣在外壳外面）----------
            Platform.localRotation = Quaternion.identity;
            Platform.localScale = Vector3.one;

            float lidHalfW = Mathf.Min(shellHalfW + t * 0.55f, lidLimit);
            float lidHalfD = shellHalfD + t * 0.55f;

            // 台面：一整块蓝色台板（回到旧造型 —— 用户要的就是这块蓝色放货台）。
            // 现在车顶上方真的有托盘了，靠颜色区分，不会再被看成"车驮着托盘"。
            MakeBox(Platform, PlatformName + PlatTop,
                    new Vector3(lidHalfW * 2f, plateT, lidHalfD * 2f),
                    new Vector3(0f, -plateT * 0.5f, 0f), colorPlatform);

            float wy = -plateT - wallH * 0.5f;
            MakeBox(Platform, PlatformName + PlatWall + "_1",
                    new Vector3(lidHalfW * 2f, wallH, t), new Vector3(0f, wy, lidHalfD - t * 0.5f), colorPlatform);
            MakeBox(Platform, PlatformName + PlatWall + "_2",
                    new Vector3(lidHalfW * 2f, wallH, t), new Vector3(0f, wy, -(lidHalfD - t * 0.5f)), colorPlatform);
            MakeBox(Platform, PlatformName + PlatWall + "_3",
                    new Vector3(t, wallH, (lidHalfD - t) * 2f), new Vector3(lidHalfW - t * 0.5f, wy, 0f), colorPlatform);
            MakeBox(Platform, PlatformName + PlatWall + "_4",
                    new Vector3(t, wallH, (lidHalfD - t) * 2f), new Vector3(-(lidHalfW - t * 0.5f), wy, 0f), colorPlatform);

            // ---------- 6. 静止姿态 ----------
            // Platform 是 Shell 的子节点：rig 坐标 = shellRestY + platformRestY
            platformRestY = platformTopRestY - shellRestY;
            platformTopRetracted = shellRestY + platformRestY;
            modelVersion = ModelVersion;

            _ready = true;
            Apply();
            EnsureRigidbody();

            SimLog.Write("CartRig", string.Format(
                "新模型生成完成（版本 {0}）\n" +
                "  横向：车壳半宽 {1:F3}（宽 {2:F3}；原小车半宽 {3:F3}，轨道台阶面内边界 {4:F3}，车轮内侧面 {5:F3}）\n" +
                "        车壳深度 {6:F3}   内壳深度 {28:F3}   放货台盖半宽 {7:F3}   总宽（含两侧车轮）= {27:F3}\n" +
                "  轮距：纵向 {8:F3}  横向 {9:F3}   轮半径 {10:F3}{26}\n" +
                "  轮厚：纵向 {11:F3}  横向 {12:F3}（都 ≤ 轨道台阶面宽度，不会啃到竖向挡板）\n" +
                "  竖向（相对车轮接触面 = rig 原点）：\n" +
                "    车轮轴心高度 = {13:F3}（= 轮半径 → 下缘正好落在低处平面 0.000）\n" +
                "    车壳底面 = {14:F3}   车壳顶面 = {15:F3}（低于高处平面 {16:F3}，不会顶到托盘）\n" +
                "    内壳高度 = {17:F3}   内壳静止底面 = {18:F3}（换轨降下后底面 = {19:F3}）\n" +
                "    放货台顶面 收起 = {20:F3}（高于车壳顶面，低于高处平面）\n" +
                "    放货台顶面 举升 = {21:F3}   台壁高 = {22:F3}   行程 = {23:F3}\n" +
                "    举升到顶时台壁下端 = {24:F3}（= 车壳顶面，不会露出车壳上平面）\n" +
                "    收起时台壁下端 = {25:F3}（≥ 0，不会插进轨道）",
                ModelVersion,
                shellHalfW, bodyWidth, sourceWidth * 0.5f, limRail, limWheel,
                bodyDepth, lidHalfW,
                gaugeLongitudinal, gaugeTransverse, R,
                wLong, wTran,
                R,
                shellBottom, shellTop, highPlane,
                innerHeight, innerRestY, innerRestY - R,
                platformTopRestY, platformTopMaxY, wallH, platformStroke,
                platformTopMaxY - wallH, platformTopRestY - wallH,
                transSingleRail
                    ? ("（横向轨道只有一根 → 横向轮全排在同一条线上，Z 偏移 " + latTran.ToString("F3") + "）")
                    : ("（横向轮分两排，贴在内壳外壁上：间距 " + gaugeTransverse.ToString("F3") +
                       "，内壳半深 " + inHalfD.ToString("F3") + "）"),
                gaugeLongitudinal + wLong,
                inHalfD * 2f));
        }

        // ------------------------------------------------------------------
        bool AdoptExisting()
        {
            Transform sh = FindChild(transform, ShellName);
            Transform inn = FindChild(transform, InnerName);
            Transform pf = sh != null ? FindChild(sh, PlatformName) : null;
            if (pf == null) pf = FindChild(transform, PlatformName);
            if (sh == null || pf == null) return false;

            // 结构版本不一致 → 拒绝接管，让 Build() 走 BuildModel 重建
            if (modelVersion != ModelVersion)
            {
                SimLog.Write("CartRig", string.Format(
                    "发现旧结构的小车模型（版本 {0}，当前要求 {1}）→ 丢弃旧部件并按新规格重建。",
                    modelVersion, ModelVersion));
                return false;
            }

            Shell = sh;
            Inner = inn != null ? inn : sh;
            Platform = pf;
            UsesPrebuilt = true;

            shellRestY = Shell.localPosition.y;
            innerRestY = Inner.localPosition.y;
            platformRestY = Platform.localPosition.y;

            _ready = true;
            Apply();
            platformTopRetracted = LocalTopY(Platform);
            EnsureRigidbody();

            SimLog.Write("CartRig", "接管已有模型（版本 " + modelVersion + " 匹配）：外壳静止 Y=" +
                shellRestY.ToString("F3") + "，平台收起顶面 Y=" + platformTopRetracted.ToString("F3"));
            return true;
        }

        // ==================================================================
        void Update() { Apply(); }

        public void Apply()
        {
            if (!_ready) return;
            float d = wheelRadius * railMix;

            Shell.localPosition = new Vector3(Shell.localPosition.x, shellRestY + d, Shell.localPosition.z);
            Inner.localPosition = new Vector3(Inner.localPosition.x, innerRestY - d, Inner.localPosition.z);
            Platform.localPosition = new Vector3(Platform.localPosition.x, platformRestY + platformLift, Platform.localPosition.z);
        }

        // ==================================================================
        // 建模辅助
        // ==================================================================
        /// <summary>四面长方形筒（无上下底）</summary>
        void MakeTube(Transform parent, string name, float halfW, float halfD, float t,
                      float bottomY, float height, Color c)
        {
            var g = MakeChild(parent, name);
            float cy = bottomY + height * 0.5f;

            MakeBox(g, name + "_1", new Vector3(halfW * 2f, height, t),
                    new Vector3(0f, cy, halfD - t * 0.5f), c);
            MakeBox(g, name + "_2", new Vector3(halfW * 2f, height, t),
                    new Vector3(0f, cy, -(halfD - t * 0.5f)), c);
            MakeBox(g, name + "_3", new Vector3(t, height, (halfD - t) * 2f),
                    new Vector3(halfW - t * 0.5f, cy, 0f), c);
            MakeBox(g, name + "_4", new Vector3(t, height, (halfD - t) * 2f),
                    new Vector3(-(halfW - t * 0.5f), cy, 0f), c);
        }

        void MakeWheelSet(Transform parent, string name, Vector3 originLocal, Quaternion wheelRot,
                          float ox, float oz, float R, float width, Color c, bool withHub)
        {
            var group = MakeChild(parent, name);
            group.localPosition = originLocal;

            var offs = new Vector3[]
            {
                new Vector3(-ox, 0f,  oz),
                new Vector3( ox, 0f,  oz),
                new Vector3(-ox, 0f, -oz),
                new Vector3( ox, 0f, -oz)
            };
            int count = Mathf.Abs(oz) < 0.005f ? 2 : 4;   // 单轨时前后两排重合，只造一排

            for (int i = 0; i < count; i++)
            {
                var wheel = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                wheel.name = name + "_" + (i + 1);
                wheel.transform.SetParent(group, false);
                wheel.transform.localRotation = wheelRot;
                wheel.transform.localScale = new Vector3(R * 2f, width * 0.5f, R * 2f);
                wheel.transform.localPosition = offs[i];
                Tint(wheel, colorWheel);

                if (withHub)
                    MakeBox(group, name + Hub + "_" + (i + 1),
                            new Vector3(width * 1.4f, R * 1.1f, width * 1.4f),
                            offs[i] + new Vector3(0f, R * 0.5f, 0f), c);
            }
        }

        GameObject MakeBox(Transform parent, string name, Vector3 size, Vector3 localPos, Color c)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(parent, false);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = size;
            go.transform.localPosition = localPos;
            Tint(go, c);
            return go;
        }

        void ClearOldParts()
        {
            // 必须【先脱离层级、再销毁】：
            //   Object.Destroy 在运行时是延迟到帧末才真正执行的，而调度器是同一帧里
            //   Instantiate 出 2、3 号车的 —— 不先摘下来，克隆体会把还没销毁的旧部件
            //   （车体外观 / 外壳底盘 / 内壳体 …）一起复制过去，结果就是 2、3 号车
            //   长得跟原始「小车」一模一样，而且比 1 号车大一圈、会互相穿模。
            var old = new List<Transform>();
            for (int i = 0; i < transform.childCount; i++) old.Add(transform.GetChild(i));
            for (int i = 0; i < old.Count; i++)
            {
                Transform t = old[i];
                if (t == null) continue;
                t.SetParent(null, false);
                Kill(t.gameObject);
            }
        }

        // ------------------------------------------------------------------
        void EnsureRigidbody()
        {
            var rb = GetComponent<Rigidbody>();
            if (rb == null) rb = gameObject.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;
            rb.constraints = RigidbodyConstraints.FreezeRotationX | RigidbodyConstraints.FreezeRotationZ;
        }

        static Transform MakeChild(Transform parent, string name)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            return go.transform;
        }

        static Transform FindChild(Transform parent, string name)
        {
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform c = parent.GetChild(i);
                if (c.name == name && c != parent) return c;
            }
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform r = FindChild(parent.GetChild(i), name);
                if (r != null) return r;
            }
            return null;
        }

        static void Kill(Object o)
        {
            if (Application.isPlaying) Object.Destroy(o); else Object.DestroyImmediate(o);
        }

        static void LocalBounds(Transform relativeTo, Renderer r, out Vector3 min, out Vector3 max)
        {
            Bounds wb = r.bounds;
            Vector3 c = wb.center, e = wb.extents;
            min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = c + new Vector3(
                    (i & 1) == 0 ? -e.x : e.x,
                    (i & 2) == 0 ? -e.y : e.y,
                    (i & 4) == 0 ? -e.z : e.z);
                Vector3 lp = relativeTo.InverseTransformPoint(corner);
                min = Vector3.Min(min, lp);
                max = Vector3.Max(max, lp);
            }
        }

        float LocalTopY(Transform t)
        {
            var rends = t.GetComponentsInChildren<Renderer>();
            float top = float.MinValue;
            for (int i = 0; i < rends.Length; i++)
            {
                Vector3 min, max;
                LocalBounds(transform, rends[i], out min, out max);
                if (max.y > top) top = max.y;
            }
            return top == float.MinValue ? 0f : top;
        }

        static readonly Dictionary<int, Material> MaterialCache = new Dictionary<int, Material>();

        static void Tint(GameObject go, Color c)
        {
            var r = go.GetComponent<Renderer>();
            if (r == null) return;
            int key = (Mathf.RoundToInt(c.r * 255f) << 16) | (Mathf.RoundToInt(c.g * 255f) << 8) | Mathf.RoundToInt(c.b * 255f);
            Material mat;
            if (!MaterialCache.TryGetValue(key, out mat) || mat == null)
            {
                var shader = Shader.Find("Universal Render Pipeline/Lit");
                if (shader == null) shader = Shader.Find("Standard");
                if (shader == null) return;
                mat = new Material(shader);
                mat.name = "MatCart_" + key.ToString("X6");
                if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", c);
                if (mat.HasProperty("_Color")) mat.SetColor("_Color", c);
                else mat.color = c;
                if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0.35f);
                if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0.35f);
                MaterialCache[key] = mat;
            }
            r.sharedMaterial = mat;
        }
    }
}
