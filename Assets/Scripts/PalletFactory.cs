using System.Collections.Generic;
using UnityEngine;

namespace ShuttleRack
{
    /// <summary>
    /// 程序生成的"调试用木托盘"。
    ///
    /// 背景：场景里原来那块「托盘」物体被删掉了，于是 CargoUnit 只能用默认的
    /// 1.0×1.0 裸箱出行 —— 货架上、车上的货都没有托盘，看起来就不对。
    /// 这里按原托盘的实测尺寸（1.14 × 0.95 × 0.19）用 17 块木板合成一个 Mesh，
    /// 作为 CargoUnit.Build 的 sourcePallet 传入；17 块板合并成一个网格，
    /// 40~60 个货物单元也只有 40~60 个 Renderer，不会拖慢场景。
    ///
    /// 以后用户导入真实托盘模型时：把场景里的托盘物体命名为「托盘」（或 Inspector 上的
    /// ShuttleDirector.palletObjectName），ShuttleDirector 就会接管它，本工厂自动停用。
    /// </summary>
    public static class PalletFactory
    {
        /// <summary>生成的模板物体名。刻意不含「托盘」二字，避免下次启动被当成真实托盘模板接管</summary>
        public const string ProtoName = "PalletProto";

        // 与原场景托盘实测尺寸一致：宽(X) 1.14  深(Z) 0.95  高(Y) 0.19
        public const float Width  = 1.14f;
        public const float Depth  = 0.95f;
        public const float Height = 0.19f;

        const float DeckThick   = 0.022f;   // 面板厚
        const float StringerH   = 0.090f;   // 纵梁高
        const float StringerW   = 0.120f;   // 纵梁宽
        const float BlockH      = 0.056f;   // 垫块高
        const float BoardCount  = 5f;       // 面板条数

        static Mesh _mesh;
        static Material _mat;

        /// <summary>造一个位于原点的托盘模板（调用方用完请 Destroy，避免留在场景里）</summary>
        public static GameObject CreateTemplate()
        {
            var go = new GameObject(ProtoName);
            go.transform.position = Vector3.zero;
            go.transform.rotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            var mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = GetMesh();

            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = GetMaterial();
            return go;
        }

        public static Mesh GetMesh()
        {
            if (_mesh != null) return _mesh;

            var verts = new List<Vector3>();
            var norms = new List<Vector3>();
            var tris  = new List<int>();

            float hw = Width * 0.5f;
            float hd = Depth * 0.5f;

            // ---------- ① 面板：5 条沿 X 方向通长，沿 Z 排开 ----------
            float deckTop = Height;                       // 顶面 = 总高
            float deckBot = deckTop - DeckThick;
            float pitch = Depth / BoardCount;
            float boardD = pitch * 0.72f;                 // 板宽留缝，像真托盘
            for (int i = 0; i < (int)BoardCount; i++)
            {
                float cz = -hd + pitch * (i + 0.5f);
                AddBox(verts, norms, tris,
                       new Vector3(0f, (deckTop + deckBot) * 0.5f, cz),
                       new Vector3(Width, DeckThick, boardD));
            }

            // ---------- ② 纵梁：3 条沿 Z 通长，托住面板 ----------
            float strTop = deckBot;
            float strBot = strTop - StringerH;
            for (int i = -1; i <= 1; i++)
            {
                float cx = i * (hw - StringerW * 0.5f);
                AddBox(verts, norms, tris,
                       new Vector3(cx, (strTop + strBot) * 0.5f, 0f),
                       new Vector3(StringerW, StringerH, Depth));
            }

            // ---------- ③ 垫块：9 个（纵梁下、三排），给地牛/叉车留叉孔 ----------
            float blkTop = strBot;
            float blkBot = Mathf.Max(0f, blkTop - BlockH);
            float blkH = blkTop - blkBot;
            for (int r = -1; r <= 1; r++)
            {
                float cz = r * (hd - BlockH * 0.5f);
                for (int i = -1; i <= 1; i++)
                {
                    float cx = i * (hw - StringerW * 0.5f);
                    AddBox(verts, norms, tris,
                           new Vector3(cx, (blkTop + blkBot) * 0.5f, cz),
                           new Vector3(StringerW, blkH, StringerW));
                }
            }

            // ---------- ④ 底板：3 条沿 X，贴在垫块底下 ----------
            float botTop = blkBot;
            float botBot = Mathf.Max(0f, botTop - DeckThick);
            float botH = botTop - botBot;
            for (int r = -1; r <= 1; r++)
            {
                float cz = r * (hd - DeckThick * 0.5f);
                AddBox(verts, norms, tris,
                       new Vector3(0f, (botTop + botBot) * 0.5f, cz),
                       new Vector3(Width, botH, Mathf.Max(0.001f, BlockH * 0.9f)));
            }

            var mesh = new Mesh();
            mesh.name = "PalletMesh";
            // 顶点数 < 65535，用 UInt16 索引即可
            mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt16;
            mesh.SetVertices(verts);
            mesh.SetNormals(norms);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            _mesh = mesh;

            SimLog.Write("PalletFactory", string.Format(
                "已程序生成调试用木托盘：宽 {0:F2}  深 {1:F2}  高 {2:F2}（{3} 顶点 / {4} 三角面）。\n" +
                "  导入真实托盘模型后，把场景里的托盘物体命名为「托盘」即可自动接管，本工厂不再启用。",
                Width, Depth, Height, verts.Count, tris.Count / 3));
            return _mesh;
        }

        public static Material GetMaterial()
        {
            if (_mat != null) return _mat;
            var shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null) shader = Shader.Find("Standard");
            _mat = new Material(shader);
            Color wood = new Color(0.72f, 0.56f, 0.34f);
            if (_mat.HasProperty("_BaseColor")) _mat.SetColor("_BaseColor", wood);
            if (_mat.HasProperty("_Color")) _mat.SetColor("_Color", wood);
            else _mat.color = wood;
            _mat.name = "PalletWood";
            return _mat;
        }

        // ------------------------------------------------------------------
        // 网格拼装
        // ------------------------------------------------------------------
        static void AddBox(List<Vector3> verts, List<Vector3> norms, List<int> tris,
                           Vector3 center, Vector3 size)
        {
            Vector3 h = size * 0.5f;
            Vector3 p000 = center + new Vector3(-h.x, -h.y, -h.z);
            Vector3 p100 = center + new Vector3(h.x, -h.y, -h.z);
            Vector3 p010 = center + new Vector3(-h.x, h.y, -h.z);
            Vector3 p110 = center + new Vector3(h.x, h.y, -h.z);
            Vector3 p001 = center + new Vector3(-h.x, -h.y, h.z);
            Vector3 p101 = center + new Vector3(h.x, -h.y, h.z);
            Vector3 p011 = center + new Vector3(-h.x, h.y, h.z);
            Vector3 p111 = center + new Vector3(h.x, h.y, h.z);

            AddQuad(verts, norms, tris, p001, p101, p111, p011, Vector3.forward);    // +Z
            AddQuad(verts, norms, tris, p100, p000, p010, p110, Vector3.right);      // +X
            AddQuad(verts, norms, tris, p000, p001, p011, p010, Vector3.back);       // -Z
            AddQuad(verts, norms, tris, p101, p100, p110, p111, Vector3.left);       // -X
            AddQuad(verts, norms, tris, p010, p011, p111, p110, Vector3.up);         // +Y
            AddQuad(verts, norms, tris, p100, p101, p001, p000, Vector3.down);       // -Y
        }

        /// <summary>加一个四边形。a/b/c/d 按任意方向给，内部会自动把绕序修正成 Unity 的正面（顺时针朝外）</summary>
        static void AddQuad(List<Vector3> verts, List<Vector3> norms, List<int> tris,
                            Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n)
        {
            int i0 = verts.Count;
            verts.Add(a); verts.Add(b); verts.Add(c); verts.Add(d);
            for (int k = 0; k < 4; k++) norms.Add(n);

            AddTri(verts, tris, i0 + 0, i0 + 1, i0 + 2, n);
            AddTri(verts, tris, i0 + 0, i0 + 2, i0 + 3, n);
        }

        /// <summary>加一个三角形，并按期望法线把绕序修正成 Unity 的正面方向（顺时针朝外）</summary>
        static void AddTri(List<Vector3> verts, List<int> tris, int x, int y, int z, Vector3 n)
        {
            Vector3 gn = Vector3.Cross(verts[y] - verts[x], verts[z] - verts[x]);
            if (Vector3.Dot(gn, n) < 0f)
            {
                tris.Add(x); tris.Add(z); tris.Add(y);
            }
            else
            {
                tris.Add(x); tris.Add(y); tris.Add(z);
            }
        }
    }
}
