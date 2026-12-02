using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace ShuttleRack
{
    /// <summary>
    /// 提升机 —— 占用一个单元格，把穿梭车在各层之间垂直搬运。
    ///
    /// 结构（全部由代码生成，不需要手动建模）：
    ///
    ///   提升机                       ← 根节点，原点在单元格中心、y = 0
    ///    ├─ 提升机_底座             落地的底板
    ///    ├─ 提升机_立柱 ×4          四角立柱（在单元格四角，不挡小车进出的方向）
    ///    ├─ 提升机_顶梁 ×4          顶部把立柱连起来
    ///    └─ 提升机_轿厢             ← 唯一会升降的部件；**原点就在轿厢顶面**
    ///        ├─ 提升机_轿厢板
    ///        └─ 提升机_轿厢梁 ×2
    ///
    /// 轿厢原点 = 顶面，所以 MoveToLevel(c) 只需把轿厢的 Y 设成 levelTopY[c]，
    /// 也就是小车第 c 层时的行驶平面，上下车完全贴合。
    /// </summary>
    [DisallowMultipleComponent]
    public class RackLift : MonoBehaviour
    {
        public const string LiftName     = "\u63D0\u5347\u673A";              // 提升机
        public const string CarriageName = "\u63D0\u5347\u673A_\u8F7F\u53A2"; // 提升机_轿厢
        const string BaseName  = "\u5E95\u5EA7";      // 底座
        const string PostName  = "\u7ACB\u67F1";      // 立柱
        const string BeamName  = "\u9876\u6881";      // 顶梁
        const string PlateName = "\u8F7F\u53A2\u677F";  // 轿厢板
        const string RibName   = "\u8F7F\u53A2\u6881";  // 轿厢梁

        [Header("位置")]
        [Tooltip("提升机占用的单元格 (A,B)")]
        public Vector2Int cell = new Vector2Int(2, 1);

        [Header("速度")]
        [Tooltip("轿厢升降速度（单位/秒）")]
        public float moveSpeed = 2.0f;
        [Tooltip("起停的最小耗时")]
        public float minMoveTime = 0.6f;

        [Header("尺寸")]
        [Tooltip("底座相对最低层的下沉量")]
        public float baseDrop = 0.35f;
        [Tooltip("立柱相对最高层的上伸量")]
        public float postRise = 0.45f;
        [Tooltip("顶梁的目标高度（世界 Y）。大于 0 时直接用它，让提升机顶部和货架第 6 层顶部齐平；0 = 用「最高层 + postRise」")]
        public float topYTarget = 0f;
        [Tooltip("轿厢相对小车轮廓的外扩量")]
        public float carriageMargin = 0.10f;
        [Tooltip("模块【长度方向（Z，即纵向轨道方向）】缩放。立柱截面不变，只改变立柱间距（0.8 × 0.9 = 0.72）")]
        public float lengthScale = 0.72f;
        [Tooltip("模块【宽度方向（X）】缩放。一般为 1（不变）")]
        public float widthScale = 1f;
        [Tooltip("跟随货架偏航（让立柱的局部 X/Z 与横向/纵向轨道轴线严格平行）")]
        public bool alignToRackYaw = true;

        [Header("外观")]
        public Color colorFrame = new Color(0.34f, 0.37f, 0.42f);
        public Color colorCarriage = new Color(0.95f, 0.62f, 0.16f);

        [Header("运行时（只读）")]
        public Transform Carriage;
        public int CurrentLevel = 1;
        /// <summary>轿厢是否正在升降</summary>
        public bool IsMoving;
        public int MaxLevel = 6;
        public float CarriageTopY;

        float[] _levelTopY;      // 下标 1..MaxLevel
        RackGrid _grid;          // 建库时记下，供 RebuildTop 重建用
        int _maxLevel;

        /// <summary>是否已经建好（轿厢存在）</summary>
        public bool HasBuilt { get { return Carriage != null && _levelTopY != null; } }

        /// <summary>建库里用的车体宽度；跟当前车体对不上就重建（否则轿厢比车窄）</summary>
        public float builtCartWidth = -1f;
        /// <summary>建库里用的车体长度；跟当前车体对不上就重建（车体长度变了，立柱间距/轿厢板都要跟着变）</summary>
        public float builtCartDepth = -1f;
        /// <summary>建库里用的长度/宽度缩放（改了要重建）</summary>
        public float builtLengthScale = -1f;
        public float builtWidthScale = -1f;
        /// <summary>建库时用的顶梁目标高度（改了就重建）</summary>
        public float builtTopY = -1f;

        void ClearParts()
        {
            Carriage = null;
            var kids = new List<Transform>();
            for (int i = 0; i < transform.childCount; i++) kids.Add(transform.GetChild(i));
            for (int i = 0; i < kids.Count; i++)
            {
                if (kids[i] == null) continue;
                if (Application.isPlaying) Destroy(kids[i].gameObject);
                else DestroyImmediate(kids[i].gameObject);
            }
        }

        /// <summary>第 c 层时小车行驶平面的世界 Y（= 轿厢顶面应处的高度）</summary>
        /// <summary>
        /// 用新的顶梁高度重建整台提升机（编辑期用，例如按用户选中的横梁对齐）。
        /// 需要这台提升机之前 Build 过一次（记下了网格与轿厢尺寸）。
        /// </summary>
        public void RebuildTop(float topY)
        {
            if (_grid == null || _levelTopY == null)
            {
                Debug.LogWarning("[RackLift] 还没建过，无法按新顶高重建。", this);
                return;
            }
            topYTarget = topY;
            Build(_grid, _levelTopY, _maxLevel, builtCartWidth, builtCartDepth);
        }

        public float LevelTopY(int c)
        {
            if (_levelTopY == null) return float.NaN;
            return _levelTopY[Mathf.Clamp(c, 1, _maxLevel)];
        }

        // ==================================================================
        public void Build(RackGrid grid, float[] levelTopY, int maxLevel,
                          float cartWidth, float cartDepth)
        {
            _levelTopY = levelTopY;
            _maxLevel = maxLevel;
            MaxLevel = maxLevel;
            _grid = grid;
            builtCartWidth = cartWidth;
            builtCartDepth = cartDepth;
            ClearParts();

            Vector3 cellPos;
            // 该货位的轨道物体可能被人为删掉（为了避开提升机穿模）→ EnsureCell 会插值出位置
            var n0 = grid.EnsureCell(cell.x, cell.y);
            if (n0 == null)
            {
                Debug.LogError("[RackLift] 无法确定提升机单元格 (A=" + cell.x + ",B=" + cell.y + ") 的位置。", this);
                return;
            }
            cellPos = n0.Pos;
            CurrentLevel = 1;

            // 单元格尺寸：取相邻节点的间距
            // ★ B4→B5 之间是两倍行距（3.58 m，少一排货位），若直接拿 RowSpacing 当格长，
            //   建在 B4 上的提升机会被撑成一台"巨型提升机"（比第一台大一倍）。
            //   这里统一夹到正常行距范围，保证两台提升机尺寸完全一致。
            float cellX = Mathf.Clamp(grid.ColumnSpacing(), 1.0f, 2.4f);
            float cellZ = Mathf.Clamp(grid.RowSpacing(cell.y), 1.0f, 2.4f);

            transform.position = new Vector3(cellPos.x, 0f, cellPos.z);
            // 跟着货架偏航：立柱的局部 X 与横向轨道轴线平行，局部 Z 与纵向轨道轴线平行
            float yawDeg = alignToRackYaw ? grid.RackYawDeg() : 0f;
            transform.rotation = Quaternion.Euler(0f, yawDeg, 0f);

            float bottomY = LevelTopY(1) - baseDrop;
            float topY = LevelTopY(maxLevel) + postRise;
            // topYTarget：让顶梁与货架第 6 层顶部（层顶横梁）齐平。用户要求"提升机顶部结构与货架第六层顶部同高"。
            if (topYTarget > bottomY + 1f && Mathf.Abs(topYTarget - topY) > 0.001f) topY = topYTarget;
            float postH = Mathf.Max(topY - bottomY, 0.5f);

            // 立柱放在小车轮廓之外、单元格之内，保证不挡进出的路
            // 长度方向（Z）/ 宽度方向（X）各自缩放；立柱截面 post 不变，变的是立柱间距
            float ls = lengthScale > 0.01f ? lengthScale : 1f;
            float ws = widthScale > 0.01f ? widthScale : 1f;
            float postX = Mathf.Min(cartWidth * 0.5f + 0.10f, cellX * 0.47f) * ws;
            float postZ = Mathf.Min(cartDepth * 0.5f + 0.10f, cellZ * 0.45f) * ls;
            float post = 0.09f;

            // ---------- 底座 ----------
            MakeBox(BaseName, new Vector3(cellX * 0.94f * ws, 0.14f, cellZ * 0.82f * ls),
                    new Vector3(0f, bottomY + 0.07f, 0f), colorFrame);

            // ---------- 立柱 ×4 ----------
            var px = new float[] { -postX, postX };
            var pz = new float[] { -postZ, postZ };
            int idx = 0;
            for (int i = 0; i < 2; i++)
                for (int j = 0; j < 2; j++)
                {
                    idx++;
                    MakeBox(PostName + "_" + idx, new Vector3(post, postH, post),
                            new Vector3(px[i], bottomY + postH * 0.5f, pz[j]), colorFrame);
                }

            // ---------- 顶梁 ----------
            MakeBox(BeamName + "_1", new Vector3(postX * 2f + post, 0.10f, post),
                    new Vector3(0f, topY - 0.05f, -postZ), colorFrame);
            MakeBox(BeamName + "_2", new Vector3(postX * 2f + post, 0.10f, post),
                    new Vector3(0f, topY - 0.05f, postZ), colorFrame);
            MakeBox(BeamName + "_3", new Vector3(post, 0.10f, postZ * 2f + post),
                    new Vector3(-postX, topY - 0.05f, 0f), colorFrame);
            MakeBox(BeamName + "_4", new Vector3(post, 0.10f, postZ * 2f + post),
                    new Vector3(postX, topY - 0.05f, 0f), colorFrame);

            // ---------- 轿厢（原点 = 顶面）----------
            var car = new GameObject(CarriageName);
            car.transform.SetParent(transform, false);
            Carriage = car.transform;

            float plateT = 0.07f;
            // 轿厢板在长度方向收到立柱内侧，避免模块缩短后轿厢板穿过立柱
            float plateW = cartWidth + carriageMargin * 2f;
            float plateD = Mathf.Min(cartDepth + carriageMargin * 2f,
                                     (postZ - post * 0.5f - 0.005f) * 2f);
            MakeBox(PlateName, new Vector3(plateW, plateT, plateD),
                    new Vector3(0f, -plateT * 0.5f, 0f), colorCarriage, Carriage);
            MakeBox(RibName + "_1", new Vector3(plateW, 0.05f, 0.06f),
                    new Vector3(0f, -plateT - 0.025f,  plateD * 0.42f), colorFrame, Carriage);
            MakeBox(RibName + "_2", new Vector3(plateW, 0.05f, 0.06f),
                    new Vector3(0f, -plateT - 0.025f, -plateD * 0.42f), colorFrame, Carriage);

            MoveToLevelImmediate(1);

            builtLengthScale = ls;
            builtWidthScale = ws;
            builtTopY = topY;

            Debug.Log(string.Format(
                "[RackLift] 提升机已建成：单元格 (A={0},B={1})，中心 {2}，偏航 {13:F3}°，\n" +
                "  行程 {3:F3} → {4:F3}（共 {5} 层）\n" +
                "  轿厢/立柱：车体宽 {14:F3} 深 {15:F3}\n" +
                "  立柱间距：X ±{6:F3}（宽 {8:F3}）  Z ±{7:F3}（长 {9:F3}）—— 缩放 长×{10:F3} 宽×{11:F3}，立柱截面 {12:F3} 不变",
                cell.x, cell.y, cellPos.ToString("F3"),
                LevelTopY(1), LevelTopY(maxLevel), maxLevel, postX, postZ,
                postX * 2f + post, postZ * 2f + post, ls, ws, post, yawDeg,
                cartWidth, cartDepth), this);
        }

        // ==================================================================
        public void MoveToLevelImmediate(int c)
        {
            if (Carriage == null || _levelTopY == null) return;
            CurrentLevel = Mathf.Clamp(c, 1, _maxLevel);
            CarriageTopY = LevelTopY(CurrentLevel);
            Carriage.position = new Vector3(Carriage.position.x, CarriageTopY, Carriage.position.z);
        }

        public IEnumerator MoveToLevel(int c)
        {
            if (Carriage == null || _levelTopY == null) yield break;

            IsMoving = true;
            try
            {
                c = Mathf.Clamp(c, 1, _maxLevel);

                float from = Carriage.position.y;
                float to = LevelTopY(c);
                float dur = Mathf.Max(Mathf.Abs(to - from) / Mathf.Max(moveSpeed, 0.01f), minMoveTime);

                float t = 0f;
                float guard = 0f;      // 看门狗：轿厢卡住时也能收尾，避免 IsMoving 永久为真
                while (t < 1f)
                {
                    t += Time.deltaTime / dur;
                    guard += Time.deltaTime;
                    float k = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t));
                    Carriage.position = new Vector3(Carriage.position.x, Mathf.Lerp(from, to, k), Carriage.position.z);

                    if (guard > dur * 3f + 5f)
                    {
                        Debug.LogWarning("[RackLift] 轿厢升降超时（" + guard.ToString("F1") + " 秒），强制收尾到第 " + c + " 层。", this);
                        break;
                    }
                    yield return null;
                }
                MoveToLevelImmediate(c);
            }
            finally
            {
                IsMoving = false;
            }
        }

        // ==================================================================
        GameObject MakeBox(string name, Vector3 size, Vector3 localPos, Color c, Transform parent = null)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var col = go.GetComponent<Collider>();
            if (col != null)
            {
                if (Application.isPlaying) Destroy(col); else DestroyImmediate(col);
            }
            go.name = name;
            go.transform.SetParent(parent != null ? parent : transform, false);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = size;
            go.transform.localPosition = localPos;
            Tint(go, c);
            return go;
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
                mat.name = "MatLift_" + key.ToString("X6");
                if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", c);
                if (mat.HasProperty("_Color")) mat.SetColor("_Color", c);
                else mat.color = c;
                if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0.3f);
                if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0.3f);
                MaterialCache[key] = mat;
            }
            r.sharedMaterial = mat;
        }
    }
}
