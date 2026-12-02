using System.Collections.Generic;
using UnityEngine;

namespace ShuttleRack
{
    /// <summary>
    /// 货物单元 = 托盘 +（可选的）货物箱体。
    /// 根节点的原点被归一化到"单元底面中心"，因此放置到货位时只需给出 (X, 底面Y, Z)。
    /// </summary>
    [DisallowMultipleComponent]
    public class CargoUnit : MonoBehaviour
    {
        public const string UnitName   = "\u8D27\u7269\u5355\u5143";  // 货物单元
        public const string PalletName = "\u6258\u76D8";               // 托盘
        public const string CargoName  = "\u8D27\u7269";               // 货物

        /// <summary>当前所在货位；null 表示不在货架上（在车上 / 在端口 / 未入场）</summary>
        public RackNode Cell;

        /// <summary>当前所在层（1..6）；在车上时由小车决定</summary>
        public int Level = 1;

        /// <summary>货物单元编号（1 起，用于日志与界面区分）</summary>
        public int Serial;

        /// <summary>当前所在的端口；null = 不在端口上</summary>
        public PortSlot Port;

        /// <summary>正在驮着它的车；null = 不在车上</summary>
        public CartAgent Carrier;

        /// <summary>是否未入场（被卡车拉走 / 还没送到端口）</summary>
        public bool Hidden;

        /// <summary>未入场货物什么时候可以再出现（&lt;=0 表示不按时间入场）</summary>
        public float ReadyAt;

        /// <summary>定时复位：到点后按 ResetPort / ResetCell 重新出现</summary>
        public float ResetAt;
        public PortSlot ResetPort;
        public RackNode ResetCell;
        public int ResetLevel = 1;

        /// <summary>货到出货口的时间（卡车按这个时间把货拉走）</summary>
        public float PortArrivalTime;

        /// <summary>它上一次所在的货位（仅取货演示复位用）</summary>
        public RackNode HomeCell;
        public int HomeLevel = 1;

        /// <summary>它从哪个取货口来的（仅放货演示复位用）</summary>
        public PortSlot HomePort;

        /// <summary>上一次进入货架的时刻（入库时间；出库选货按它做先进先出）</summary>
        public float StoreTime;

        // ==================================================================
        // 货物编号 / 品类（A~F 六区）
        // ==================================================================
        /// <summary>品类 0..5 = A~F 区；-1 = 还没分配（未入场 / 初始布局前）。A 区=第 1 层 … F 区=第 6 层</summary>
        public int Family = -1;

        // ==================================================================
        // 工具菜单「指定下一个待取货物」用
        // ==================================================================
        /// <summary>手工指定的落位（工具菜单里选的那根纵向轨道）；null = 走自动选位</summary>
        public RackNode ForcedCell;

        /// <summary>ForcedCell 所在楼层（= 品类的层，选位时校验过）</summary>
        public int ForcedLevel = 1;

        /// <summary>是不是工具菜单点名生成的「指定货物」（日志用）</summary>
        public bool ManualSpawn;

        /// <summary>货物编号（终身不变，显示成 #0007）</summary>
        public string Code { get { return "#" + Mathf.Max(0, Serial).ToString("D4"); } }

        /// <summary>区字母：A~F（按当前所在层算；不在货架上时按品类算）</summary>
        public string ZoneLetter
        {
            get
            {
                int lv = Cell != null ? Level : (Family >= 0 ? Family + 1 : 1);
                return ((char)('A' + Mathf.Clamp(lv - 1, 0, 5))).ToString();
            }
        }

        /// <summary>库位码，如 A-03-2（A 区 / 第 3 列 / 第 2 行）。不在货位上时返回状态文字</summary>
        public string LocationCode
        {
            get
            {
                if (Cell == null) return "不在货位";
                return ZoneLetter + "-" + Cell.A.ToString("D2") + "-" + Cell.B.ToString();
            }
        }

        /// <summary>状态：在货架 / 在车上 / 在取货口 / 在出货口 / 未入场</summary>
        public string StatusText
        {
            get
            {
                if (Hidden) return "未入场";
                if (Carrier != null) return "在车上";
                if (Cell != null) return "在货架";
                if (Port != null) return Port.mode == PortMode.Outbound ? "在出货口" : "在取货口";
                return "空闲";
            }
        }

        /// <summary>0..5 → A..F 区的中文名</summary>
        public static string FamilyLabel(int f)
        {
            int i = Mathf.Clamp(f, 0, 5);
            return ((char)('A' + i)).ToString() + " 区";
        }

        // 六品类颜色（A 黄 / B 蓝 / C 绿 / D 橙 / E 紫 / F 红）
        static readonly Color[] FamilyColors =
        {
            new Color(0.85f, 0.72f, 0.40f),
            new Color(0.36f, 0.62f, 0.86f),
            new Color(0.45f, 0.78f, 0.48f),
            new Color(0.88f, 0.53f, 0.32f),
            new Color(0.66f, 0.52f, 0.86f),
            new Color(0.80f, 0.42f, 0.48f),
        };
        static Material[] _familyMats;
        Renderer _boxRenderer;

        /// <summary>设置品类并立刻换色（货物箱按品类上色，货架上六种颜色一眼能分开）</summary>
        public void SetFamily(int f)
        {
            Family = Mathf.Clamp(f, 0, 5);
            ApplyFamilyColor();
        }

        void ApplyFamilyColor()
        {
            if (_boxRenderer == null) return;
            int i = Family >= 0 ? Mathf.Clamp(Family, 0, 5) : 0;
            _boxRenderer.sharedMaterial = FamilyMaterial(i);
        }

        static Material FamilyMaterial(int i)
        {
            if (_familyMats == null) _familyMats = new Material[FamilyColors.Length];
            if (_familyMats[i] != null) return _familyMats[i];

            var shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null) shader = Shader.Find("Standard");
            var mat = new Material(shader);
            mat.name = "CargoFamily_" + ((char)('A' + i));
            Color c = FamilyColors[i];
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", c);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", c);
            else mat.color = c;
            _familyMats[i] = mat;
            return mat;
        }

        /// <summary>货物单元底面（托盘底面）在世界里的静止高度</summary>
        public float restBottomY;

        /// <summary>是否正被小车驮着</summary>
        public bool OnCart { get { return Carrier != null; } }

        /// <summary>同上（语义化别名，任务池里用它判断“在车上”）</summary>
        public bool Carried { get { return Carrier != null; } }

        public float UnitHeight { get; private set; }
        public float UnitWidth { get; private set; }
        public float UnitDepth { get; private set; }

        /// <summary>托盘本身的高度（= 托盘顶面，因为托盘底面已经对齐到单元原点）</summary>
        public float PalletHeight { get; private set; }
        /// <summary>货箱高度</summary>
        public float BoxHeight { get; private set; }

        // ==================================================================
        public void Build(Transform sourcePallet, bool addCargoBox, Transform visualParent,
                          float palletScale = 1f, float cargoBoxScale = 0.62f, float palletWidthTrim = 1f,
                          float overallScale = 1f)
        {
            gameObject.name = UnitName + (Serial > 0 ? Serial.ToString() : "");
            if (visualParent != null) transform.SetParent(visualParent, false);

            float w = 1f, d = 1f;
            float palletTop = 0f;                                  // 托盘顶面（单元局部坐标）
            float k = Mathf.Max(palletScale, 0.01f);
            float ko = Mathf.Clamp(overallScale, 0.05f, 4f);        // 整体缩放（0.9 = 缩到 9/10）

            if (sourcePallet != null)
            {
                // 直接复制整棵托盘子树 —— 多子网格的托盘也能完整显示
                GameObject go = Instantiate(sourcePallet.gameObject, transform, false);
                go.name = PalletName;
                go.transform.rotation = sourcePallet.rotation;             // 世界朝向与原托盘一致
                go.transform.localScale = new Vector3(
                    sourcePallet.lossyScale.x * k * Mathf.Clamp(palletWidthTrim, 0.1f, 4f) * ko,
                    sourcePallet.lossyScale.y * k * ko,
                    sourcePallet.lossyScale.z * k * ko);                   // 宽度单独微调，深度/高度不跟着变

                // 精确的局部包围盒：必须直接算网格顶点。
                // 用 Renderer.bounds（世界 AABB）的话，只要托盘有哪怕 0.7° 倾角，
                // 高度就会虚胖几厘米 —— 于是托盘悬空、货物也浮在托盘上方。
                Vector3 min, max;
                MeshBoundsLocal(go.transform, out min, out max);

                // 把托盘的底面中心对到单元原点（不是 3D 中心）：
                // 托盘要坐在台面/轨面上，底面必须贴住；XZ 方向仍然是中心对准，
                // 所以整体缩放后"托盘中心相对于车体的横向位置"纹丝不动，
                // 只有竖直中心跟着缩量往下挪半个高度差（0.9 倍时约 9.5 mm）。
                go.transform.localPosition -= new Vector3((min.x + max.x) * 0.5f, min.y, (min.z + max.z) * 0.5f);

                MeshBoundsLocal(go.transform, out min, out max);
                w = max.x - min.x;
                d = max.z - min.z;
                palletTop = max.y;
                UnitHeight = max.y - min.y;
                PalletHeight = UnitHeight;

                if (Serial <= 1) SimLog.Write(UnitName, string.Format(
                    "托盘：宽 {0:F3}  深 {1:F3}  高 {2:F3}（底面已对齐到单元原点 → 顶面 = {2:F3}；整体缩放 {3:F3}）",
                    w, d, UnitHeight, ko));
            }

            UnitWidth = w;
            UnitDepth = d;

            if (addCargoBox)
            {
                var box = GameObject.CreatePrimitive(PrimitiveType.Cube);
                var col = box.GetComponent<Collider>();
                if (col != null) Destroy(col);
                box.name = CargoName;
                box.transform.SetParent(transform, false);
                float h = Mathf.Max(UnitHeight * 1.6f, 0.3f);
                float kb = Mathf.Clamp(cargoBoxScale, 0.1f, 1.2f);
                box.transform.localScale = new Vector3(w * kb, h, d * kb);
                // 货物底面 = 托盘顶面（严格接触，不留缝）
                box.transform.localPosition = new Vector3(0f, palletTop + h * 0.5f, 0f);
                _boxRenderer = box.GetComponent<Renderer>();
                ApplyFamilyColor();
                BoxHeight = h;
                UnitHeight += h;

                if (Serial <= 1) SimLog.Write(UnitName, string.Format(
                    "货物箱：宽 {0:F3}  高 {1:F3}  底面 {2:F3}  托盘顶面 {2:F3} → 间隙 0.000（两两接触）",
                    w * kb, h, palletTop));

                if (Serial <= 1) SimLog.Write(UnitName, string.Format(
                    "竖向装配：托盘底面 0.000 ～ 托盘顶面 {0:F3}（高 {1:F3}）；" +
                    "货箱底面 {0:F3} ～ 顶面 {2:F3}（高 {3:F3}）→ 车顶 = 台面 = 托盘底，托盘顶 = 箱底，无重合。",
                    palletTop, PalletHeight, palletTop + h, h));
            }
        }

        /// <summary>
        /// 把 root 及其子物体下所有网格的顶点变换到本物体的局部坐标，取精确包围盒。
        /// （不能用 Renderer.bounds —— 那是世界 AABB，有倾角时会虚胖）
        /// </summary>
        void MeshBoundsLocal(Transform root, out Vector3 min, out Vector3 max)
        {
            min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            var filters = root.GetComponentsInChildren<MeshFilter>(true);
            for (int i = 0; i < filters.Length; i++)
            {
                Mesh m = filters[i].sharedMesh;
                if (m == null) continue;
                Vector3[] vs = m.vertices;
                Transform ft = filters[i].transform;
                for (int j = 0; j < vs.Length; j++)
                {
                    Vector3 lp = transform.InverseTransformPoint(ft.TransformPoint(vs[j]));
                    min = Vector3.Min(min, lp);
                    max = Vector3.Max(max, lp);
                }
            }
            if (min.x > max.x) { min = Vector3.zero; max = Vector3.one; }
        }

        // ==================================================================
        /// <summary>被小车顶起后挂到放货台上</summary>
        public void AttachTo(Transform platform, CartAgent carrier, int level)
        {
            // 诊断：挂车时货物与放货台的距离（正常应在 0.5 m 以内；偏大说明货物没跟着车走）
            if (platform != null)
            {
                float gap = Vector3.Distance(transform.position, platform.position);
                if (gap > 0.6f)
                    SimLog.Warn("CargoUnit", string.Format(
                        "【挂货错位】{0} 货物在 {1}，放货台在 {2}，相差 {3:F2} m（本层 {4}）",
                        name, transform.position.ToString("F2"), platform.position.ToString("F2"), gap, level));
            }
            transform.SetParent(platform, true);
            Cell = null;
            Port = null;
            Hidden = false;
            ReadyAt = 0f;
            ResetAt = 0f;
            ResetCell = null;
            ResetPort = null;
            Carrier = carrier;
            Level = level;
        }

        /// <summary>
        /// 放到某个货位上（脱离小车）。bottomY = 该货位所在层对应的托盘底面高度。
        /// visualParent 是货物池（让 Hierarchy 干净），用世界坐标摆放，所以不会受父级变换影响。
        /// </summary>
        public void PlaceAt(RackNode node, float bottomY, int level)
        {
            if (visualParent != null) transform.SetParent(visualParent, true);
            transform.position = new Vector3(node.Pos.x, bottomY, node.Pos.z);
            Cell = node;
            Port = null;
            Carrier = null;
            Hidden = false;
            ReadyAt = 0f;
            ResetAt = 0f;
            ResetCell = null;
            ResetPort = null;
            Level = level;
            gameObject.SetActive(true);
        }

        /// <summary>放到某个货位上，用默认（第 1 层）高度</summary>
        public void PlaceAt(RackNode node)
        {
            PlaceAt(node, restBottomY, 1);
        }

        /// <summary>被卡车拉走 / 尚未入场：从画面里拿掉，但保留数据</summary>
        public void Hide()
        {
            Cell = null;
            Port = null;
            Carrier = null;
            Hidden = true;
            gameObject.SetActive(false);
        }

        public void Show()
        {
            Hidden = false;
            gameObject.SetActive(true);
        }

        /// <summary>货物池根节点（PlaceAt 会把货物挂回去）</summary>
        public Transform visualParent;

        /// <summary>当前底面世界 Y</summary>
        public float BottomY { get { return transform.position.y; } }

        // ------------------------------------------------------------------
        void LocalBounds(Renderer r, out Vector3 min, out Vector3 max)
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
                Vector3 lp = transform.InverseTransformPoint(corner);
                min = Vector3.Min(min, lp);
                max = Vector3.Max(max, lp);
            }
        }

        static void Tint(GameObject go, Color c)
        {
            var r = go.GetComponent<Renderer>();
            if (r == null) return;
            var shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null) shader = Shader.Find("Standard");
            if (shader == null) return;
            var mat = new Material(shader);
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", c);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", c);
            else mat.color = c;
            r.sharedMaterial = mat;
        }
    }
}
