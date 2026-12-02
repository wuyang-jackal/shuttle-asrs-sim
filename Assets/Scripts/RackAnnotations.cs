using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace ShuttleRack
{
    /// <summary>
    /// 场景可视化标注（讲解 / 答辩用）。
    ///
    /// 用亮色线框把三类关键设施圈出来：
    ///   · 两条换轨排（P1 / P2）—— 每层各一条单车道，车要换列必须走这里；
    ///   · 两台提升机所在的单元格；
    ///   · 三个端口（取货口绿、出货口品红）。
    ///
    /// 线框全部是运行时生成的 LineRenderer，不写进场景文件、也没有碰撞体，
    /// 关掉的时候只是把根物体 SetActive(false)，下次再打开不用重建。
    /// </summary>
    public class RackAnnotations : MonoBehaviour
    {
        /// <summary>换轨排：青蓝色</summary>
        public static readonly Color RowColor = new Color(0.15f, 0.85f, 0.95f, 1f);
        /// <summary>提升机：橙色</summary>
        public static readonly Color LiftColor = new Color(1.00f, 0.62f, 0.10f, 1f);
        /// <summary>取货口：绿色</summary>
        public static readonly Color PickupColor = new Color(0.30f, 0.95f, 0.35f, 1f);
        /// <summary>出货口：品红</summary>
        public static readonly Color OutboundColor = new Color(0.95f, 0.30f, 0.80f, 1f);

        /// <summary>框的线宽（米）</summary>
        const float LineWidth = 0.055f;
        /// <summary>四角立柱高度（米），让框在平视角度也看得见</summary>
        const float PostHeight = 0.55f;

        static Material _lineMaterial;

        Transform _root;

        /// <summary>+1 表示 +Z 是"货架里面"，-1 表示 -Z 是里面（按 B 的走向自动判）</summary>
        float _inwardZ = 1f;

        /// <summary>标注文字离框的距离（米）</summary>
        const float LabelGap = 1.10f;

        /// <summary>标注文字抬高一点，免得埋进货架横梁或货物里（米）</summary>
        const float LabelRise = 0.30f;

        /// <summary>
        /// 在父物体下生成一套标注，返回组件本身（再用 SetVisible 开关）。
        /// </summary>
        public static RackAnnotations Build(Transform parent, RackGrid grid, ShuttleDirector dir)
        {
            GameObject go = new GameObject("场景标注");
            go.transform.SetParent(parent, false);

            RackAnnotations ann = go.AddComponent<RackAnnotations>();
            ann._root = go.transform;
            ann.BuildAll(grid, dir);
            return ann;
        }

        public void SetVisible(bool visible)
        {
            if (_root != null) _root.gameObject.SetActive(visible);
        }

        // ==================================================================
        void BuildAll(RackGrid grid, ShuttleDirector dir)
        {
            if (grid == null) return;
            ComputeInward(grid);
            BuildRowBoxes(grid);
            BuildLiftBoxes(dir);
            BuildPortBoxes(dir);
        }

        /// <summary>
        /// 判断"货架里面"是 +Z 还是 -Z：端口在 B=0，B 越大越往货架里。
        /// 提升机的标注朝里放，端口的标注朝外放，两者就不会挤在 B0/B1 之间那一小段里。
        /// </summary>
        void ComputeInward(RackGrid grid)
        {
            int minB = int.MaxValue, maxB = int.MinValue;
            float zMin = 0f, zMax = 0f;

            foreach (RackNode n in grid.CellNodes)
            {
                if (n == null) continue;
                if (n.B < minB) { minB = n.B; zMin = n.Pos.z; }
                if (n.B > maxB) { maxB = n.B; zMax = n.Pos.z; }
            }

            if (maxB > minB && !Mathf.Approximately(zMax, zMin))
                _inwardZ = Mathf.Sign(zMax - zMin);
        }

        /// <summary>两条换轨排：按排号分成两组，取各自节点的 X 跨度与 Z 位置。</summary>
        void BuildRowBoxes(RackGrid grid)
        {
            Dictionary<int, List<RackNode>> byRow = new Dictionary<int, List<RackNode>>();
            foreach (RackNode n in grid.Nodes)
            {
                if (n == null || n.Kind != RackNodeKind.Transverse) continue;

                List<RackNode> list;
                if (!byRow.TryGetValue(n.P, out list))
                {
                    list = new List<RackNode>();
                    byRow[n.P] = list;
                }
                list.Add(n);
            }

            foreach (var kv in byRow)
            {
                List<RackNode> list = kv.Value;
                if (list.Count < 2) continue;

                float minX = float.MaxValue, maxX = float.MinValue, sumZ = 0f, y = 0f;
                for (int i = 0; i < list.Count; i++)
                {
                    Vector3 p = list[i].Pos;
                    if (p.x < minX) minX = p.x;
                    if (p.x > maxX) maxX = p.x;
                    sumZ += p.z;
                    y = p.y;
                }

                Vector3 center = new Vector3((minX + maxX) * 0.5f, y + 0.02f, sumZ / list.Count);
                Vector3 size = new Vector3(maxX - minX + 1.55f, 0f, 0.42f);
                DrawFrame(center, size, RowColor);
                AddLabel(center + new Vector3(0f, LabelRise, -0.40f), "换轨排 P" + kv.Key, RowColor);
            }
        }

        /// <summary>两台提升机：各画一个方形框，标注朝货架里侧。</summary>
        void BuildLiftBoxes(ShuttleDirector dir)
        {
            RackNode n1 = dir.LiftNode;
            if (n1 != null)
            {
                DrawFrame(n1.Pos + new Vector3(0f, 0.02f, 0f), new Vector3(1.55f, 0f, 1.55f), LiftColor);
                AddLabel(n1.Pos + new Vector3(0f, LabelRise, _inwardZ * LabelGap), "提升机 1", LiftColor);
            }

            RackNode n2 = dir.LiftNode2;
            if (n2 != null)
            {
                DrawFrame(n2.Pos + new Vector3(0f, 0.02f, 0f), new Vector3(1.55f, 0f, 1.55f), LiftColor);
                AddLabel(n2.Pos + new Vector3(0f, LabelRise, _inwardZ * LabelGap), "提升机 2", LiftColor);
            }
        }

        /// <summary>三个端口：按当前模式着色，标注朝货架外侧（端口本来就在边上，外面没有东西挡）。</summary>
        void BuildPortBoxes(ShuttleDirector dir)
        {
            if (dir.ports == null) return;

            for (int i = 0; i < dir.ports.Count; i++)
            {
                PortSlot p = dir.ports[i];
                if (p == null || p.node == null) continue;

                bool pickup = p.mode == PortMode.Pickup;
                Color c = pickup ? PickupColor : OutboundColor;
                DrawFrame(p.node.Pos + new Vector3(0f, 0.02f, 0f), new Vector3(1.55f, 0f, 1.55f), c);
                AddLabel(p.node.Pos + new Vector3(0f, LabelRise, -_inwardZ * LabelGap),
                         (pickup ? "取货口 " : "出货口 ") + p.index, c);
            }
        }

        // ==================================================================
        // 画框 / 写字
        // ==================================================================
        void DrawFrame(Vector3 center, Vector3 size, Color color)
        {
            float hx = Mathf.Max(size.x, 0.2f) * 0.5f;
            float hz = Mathf.Max(size.z, 0.2f) * 0.5f;

            Vector3 c0 = center + new Vector3(-hx, 0f, -hz);
            Vector3 c1 = center + new Vector3(hx, 0f, -hz);
            Vector3 c2 = center + new Vector3(hx, 0f, hz);
            Vector3 c3 = center + new Vector3(-hx, 0f, hz);

            Vector3[] loop = new Vector3[4] { c0, c1, c2, c3 };
            LineRenderer lr = NewLine(color);
            lr.loop = true;
            lr.positionCount = 4;
            lr.SetPositions(loop);

            // 四角立柱：从框面往上竖一小段，平视时也能看见
            Vector3 up = new Vector3(0f, PostHeight, 0f);
            for (int i = 0; i < loop.Length; i++)
            {
                Vector3[] seg = new Vector3[2] { loop[i], loop[i] + up };
                LineRenderer post = NewLine(color);
                post.loop = false;
                post.positionCount = 2;
                post.SetPositions(seg);
            }
        }

        LineRenderer NewLine(Color color)
        {
            GameObject go = new GameObject("线框");
            go.transform.SetParent(_root, false);

            LineRenderer lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = true;
            lr.alignment = LineAlignment.View;
            lr.startWidth = LineWidth;
            lr.endWidth = LineWidth;
            lr.numCapVertices = 2;
            lr.numCornerVertices = 2;
            lr.material = LineMaterial();
            lr.startColor = color;
            lr.endColor = color;
            lr.shadowCastingMode = ShadowCastingMode.Off;
            lr.receiveShadows = false;
            lr.textureMode = LineTextureMode.Stretch;
            return lr;
        }

        static Material LineMaterial()
        {
            if (_lineMaterial != null) return _lineMaterial;

            Shader sh = Shader.Find("Sprites/Default");
            if (sh == null) sh = Shader.Find("Universal Render Pipeline/Unlit");
            if (sh == null) sh = Shader.Find("Unlit/Color");

            _lineMaterial = new Material(sh);
            _lineMaterial.hideFlags = HideFlags.DontSave;
            return _lineMaterial;
        }

        /// <summary>
        /// 在框旁边写一行字。字体优先用系统里的中文字体（微软雅黑等），
        /// 拿不到就退回内置字体（中文会显示成方块，但配色仍能区分设施）。
        /// </summary>
        void AddLabel(Vector3 worldPos, string text, Color color)
        {
            GameObject go = new GameObject("标注文字");
            go.transform.SetParent(_root, false);
            go.transform.position = worldPos;

            TextMesh tm = go.AddComponent<TextMesh>();
            tm.text = text;
            tm.anchor = TextAnchor.MiddleCenter;
            tm.alignment = TextAlignment.Center;
            tm.fontSize = 64;
            tm.characterSize = 0.045f;
            tm.color = color;

            Font f = LabelFont();
            MeshRenderer mr = go.GetComponent<MeshRenderer>();
            if (f != null)
            {
                tm.font = f;
                if (mr != null) mr.sharedMaterial = f.material;
            }

            // 材质保持字体自己的（换掉会变成没有贴图的纯色块，字就看不见了）
            if (mr != null)
            {
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
            }

            go.AddComponent<AnnotationFaceCamera>();
        }

        static Font _labelFont;

        static Font LabelFont()
        {
            if (_labelFont != null) return _labelFont;

            try
            {
                _labelFont = Font.CreateDynamicFontFromOSFont(
                    new string[] { "Microsoft YaHei", "微软雅黑", "SimHei", "SimSun", "Arial" }, 64);
            }
            catch (System.Exception)
            {
                _labelFont = null;
            }

            if (_labelFont == null)
            {
                try { _labelFont = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); }
                catch (System.Exception) { _labelFont = null; }
            }
            return _labelFont;
        }
    }

    /// <summary>让标注文字始终朝向主相机，绕着跑也能读。</summary>
    public class AnnotationFaceCamera : MonoBehaviour
    {
        void LateUpdate()
        {
            Camera cam = Camera.main;
            if (cam == null) return;
            transform.rotation = cam.transform.rotation;
        }
    }
}
