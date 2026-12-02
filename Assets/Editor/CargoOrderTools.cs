// =====================================================================
//  工具菜单：工具 / 精准放货 / 指定下一个待取货物
//  （与「工具 / 精准取货」是一对：精准取货 = 立刻把某件货取出来；
//    精准放货 = 指定下一件补到取货口的货，放在哪根轨道上）
//  ---------------------------------------------------------------------
//  用法（编辑器里下指令，Play 时执行）：
//    1. 打开窗口，选品类 A~F（A→第 1 层 … F→第 6 层，楼层由品类固定）
//    2. 选一个取货口（端口2 / 端口3，或"任一"）
//    3. 在合法货位列表里点一个（列表里已排除：不许摆的、现在有货的、取不出来的）
//       —— 也可以直接手输「纵向轨道编号」x.x.x，点"按编号校验"
//    4. 点「下设这份申请」
//  到了 Play 里，该取货口的货被取走、要补下一件时：
//    生成的正是你指定的品类，落位也钉在你选的那根轨道上（运行时还会再过一遍
//    "放进去还取得出来"的体检，不通过就改回自动选位并写日志）。
// =====================================================================
using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using ShuttleRack;

namespace RackFill
{
    public class CargoOrderWindow : EditorWindow
    {
        int _family;
        int _port;                  // 0=任一  1=端口2(4,0)  2=端口3(6,0)
        int _level = 1;
        int _selA = 2, _selB = 4;
        string _manualCode = "2.4.1";
        string _msg = "";
        string _err = "";
        Vector2 _scroll;

        RackGrid _grid;
        ShuttleDirector _dir;
        readonly List<RackNode> _storage = new List<RackNode>();
        readonly HashSet<RackNode> _flank = new HashSet<RackNode>();
        readonly List<CellInfo> _cells = new List<CellInfo>();

        class CellInfo
        {
            public RackNode node;
            public bool occupied;
            public bool reachable;
        }

        // 菜单：工具 / 精准放货 （与「工具 / 精准取货」对称：
        //   精准取货 = 立刻把某件货从货架取出来；精准放货 = 指定下一件补到取货口的货）
        const string MenuRoot = "工具/精准放货/";

        [MenuItem(MenuRoot + "1-指定下一个待取货物...", false, 12)]
        public static void Open()
        {
            CargoOrderWindow w = GetWindow<CargoOrderWindow>("指定待取货物");
            w.minSize = new Vector2(560, 600);
            w.Refresh();
        }

        [MenuItem(MenuRoot + "2-撤销指定货物", false, 13)]
        public static void CancelOrder()
        {
            CargoLogistics.ClearManualOrder();
            Debug.Log("[指定货物] 已撤销申请单（下次补货回到自动选品类/自动选位）。");
        }

        void OnEnable() { Refresh(); }

        // ------------------------------------------------------------------
        void Refresh()
        {
            _grid = UnityEngine.Object.FindObjectOfType<RackGrid>();
            _dir = UnityEngine.Object.FindObjectOfType<ShuttleDirector>();
            _storage.Clear();
            _flank.Clear();
            _err = "";

            if (_grid == null)
            {
                _msg = "场景里没有 RackGrid 组件（它挂在「运动系统」上）。";
                return;
            }
            if (_grid.CellNodes == null || _grid.CellNodes.Count == 0)
            {
                try { _grid.Build(); }
                catch (Exception e) { _err = "RackGrid.Build() 出错：" + e.Message; }
            }
            CargoLogistics.CollectStorageCells(_grid, _dir, _storage, _flank);
            ScanCells();
        }

        /// <summary>列出当前品类楼层里所有「合法且现在能取出来」的货位</summary>
        void ScanCells()
        {
            _cells.Clear();
            if (_grid == null || _storage.Count == 0) return;

            _level = CargoLogistics.LevelOfFamily(_family);
            HashSet<RackNode> occ = LayoutOccupancy(_level);
            RackNode port = PickPortNode(_port);

            int unreachable = 0, occupied = 0;
            foreach (RackNode n in _storage)
            {
                if (!CargoLogistics.IsStorageCellAt(n, _level, _storage, _flank, _dir)) continue;
                CellInfo ci = new CellInfo();
                ci.node = n;
                ci.occupied = occ.Contains(n);
                ci.reachable = !ci.occupied && Reachable(port, n, occ);
                if (ci.occupied) occupied++;
                else if (!ci.reachable) unreachable++;
                _cells.Add(ci);
            }
            _cells.Sort((x, y) => x.node.A != y.node.A
                ? x.node.A.CompareTo(y.node.A)
                : x.node.B.CompareTo(y.node.B));

            _msg = "第 " + _level + " 层（" + CargoLogistics.ZoneLetter(_family) + " 区）合法货位 "
                 + _cells.Count + " 个；现在有货 " + occupied + " 个，取不出来 " + unreachable + " 个。";
        }

        RackNode PickPortNode(int port)
        {
            int a = port == 2 ? 6 : 4;
            RackNode n;
            if (_grid != null && _grid.TryGetCell(a, 0, out n) && n != null) return n;
            if (_grid != null && _grid.TryGetCell(4, 0, out n) && n != null) return n;
            return null;
        }

        /// <summary>从当前 cargo-layout.txt 读出某层已经摆了货的格子（近似"此刻占用"）</summary>
        HashSet<RackNode> LayoutOccupancy(int level)
        {
            var occ = new HashSet<RackNode>();
            try
            {
                string path = Path.Combine(Directory.GetParent(Application.dataPath).FullName, "cargo-layout.txt");
                if (!File.Exists(path)) return occ;
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] p = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length < 3) continue;
                    int lv, a, b;
                    if (!int.TryParse(p[0], out lv) || !int.TryParse(p[1], out a) || !int.TryParse(p[2], out b)) continue;
                    if (lv != level) continue;
                    RackNode n;
                    if (_grid.TryGetCell(a, b, out n) && n != null) occ.Add(n);
                }
            }
            catch (Exception e) { _err = "读 cargo-layout.txt 失败：" + e.Message; }
            return occ;
        }

        /// <summary>车从端口出发、只走空格子，能不能开到目标格（单向横向轨也照规则判）</summary>
        bool Reachable(RackNode from, RackNode to, HashSet<RackNode> occ)
        {
            if (from == null || to == null) return false;
            if (from == to) return true;
            var seen = new HashSet<RackNode>();
            var q = new Queue<RackNode>();
            q.Enqueue(from);
            seen.Add(from);
            int guard = 0;
            while (q.Count > 0 && guard++ < 20000)
            {
                RackNode cur = q.Dequeue();
                if (cur.Neighbors == null) continue;
                foreach (RackNode nb in cur.Neighbors)
                {
                    if (nb == null || seen.Contains(nb)) continue;
                    if (nb != to && occ.Contains(nb)) continue;          // 有货的格子开不进去
                    if (!Passable(cur, nb)) continue;                    // 单向横向轨
                    if (nb == to) return true;
                    seen.Add(nb);
                    q.Enqueue(nb);
                }
            }
            return false;
        }

        bool Passable(RackNode from, RackNode to)
        {
            if (from.Kind != RackNodeKind.Transverse || to.Kind != RackNodeKind.Transverse) return true;
            if (from.P != to.P) return true;
            if (_dir == null || _dir.Scheduler == null) return true;
            int d = _dir.Scheduler.DirOfRow(from.P);
            return (to.A - from.A) * d > 0;
        }

        // ------------------------------------------------------------------
        void OnGUI()
        {
            EditorGUILayout.Space();
            GUILayout.Label("指定下一个待取货物", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "取货口的货被取走后，本单会让下一件货按你指定的品类、在你指定的轨道上生成。\n"
                + "落位只能选「合法 + 现在没货 + 取得出来」的位置；运行时还会再体检一次。",
                MessageType.None);

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("重新扫描场景/货位", GUILayout.Width(180))) Refresh();
                if (GUILayout.Button("撤销申请单", GUILayout.Width(120))) { CargoLogistics.ClearManualOrder(); _msg = "申请单已撤销。"; }
            }
            if (!string.IsNullOrEmpty(_msg)) EditorGUILayout.HelpBox(_msg, MessageType.Info);
            if (!string.IsNullOrEmpty(_err)) EditorGUILayout.HelpBox(_err, MessageType.Error);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("1) 货物类型（决定楼层）", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                for (int f = 0; f < CargoLogistics.FamilyCount; f++)
                {
                    bool on = _family == f;
                    string label = CargoLogistics.ZoneLetter(f) + " 区\n第 " + CargoLogistics.LevelOfFamily(f) + " 层";
                    if (GUILayout.Toggle(on, label, "Button", GUILayout.Height(42)) != on)
                    {
                        _family = f;
                        ScanCells();
                    }
                }
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("2) 哪个取货口", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                string[] names = { "任一取货口", "端口2 (4,0)", "端口3 (6,0)" };
                int pick = GUILayout.Toolbar(_port, names, GUILayout.Height(24));
                if (pick != _port) { _port = pick; ScanCells(); }
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("3) 落位（点一个，或直接输轨道编号）", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                _manualCode = EditorGUILayout.TextField("纵向轨道编号", _manualCode);
                if (GUILayout.Button("按编号校验", GUILayout.Width(100))) CheckManualCode();
            }
            EditorGUILayout.LabelField("已选", _selA + "." + _selB + "." + _level);

            _scroll = EditorGUILayout.BeginScrollView(_scroll, GUILayout.MinHeight(220));
            int count = 0;
            foreach (CellInfo ci in _cells)
            {
                string code = ci.node.A + "." + ci.node.B + "." + _level;
                bool selected = ci.node.A == _selA && ci.node.B == _selB;
                string state = ci.occupied ? "  [已有货]" : (ci.reachable ? "  可取" : "  [取不出来]");
                Color old = GUI.backgroundColor;
                if (selected) GUI.backgroundColor = new Color(0.55f, 0.85f, 1f);
                else if (ci.occupied || !ci.reachable) GUI.backgroundColor = new Color(1f, 0.85f, 0.85f);
                bool click = GUILayout.Button("纵向轨道" + code + state, GUILayout.Height(20));
                GUI.backgroundColor = old;
                if (click && !ci.occupied && ci.reachable)
                {
                    _selA = ci.node.A;
                    _selB = ci.node.B;
                    _manualCode = code;
                }
                count++;
            }
            if (count == 0) EditorGUILayout.LabelField("（没有可选货位：先点「重新扫描场景/货位」）");
            EditorGUILayout.EndScrollView();

            EditorGUILayout.Space();
            using (new EditorGUILayout.HorizontalScope())
            {
                GUI.backgroundColor = new Color(0.6f, 1f, 0.6f);
                if (GUILayout.Button("下设这份申请", GUILayout.Height(34)))
                {
                    bool ok = ApplyOrder(_selA, _selB, _level);
                    if (ok) _msg = "已下设：下一件 " + CargoLogistics.ZoneLetter(_family) + " 区的货落在纵向轨道"
                                 + _selA + "." + _selB + "." + _level + "（" + PortName() + "）。";
                }
                GUI.backgroundColor = Color.white;
            }

            EditorGUILayout.Space();
            CargoLogistics.ManualOrder cur = CargoLogistics.LoadManualOrder();
            if (cur != null)
                EditorGUILayout.HelpBox("当前申请单：" + CargoLogistics.ZoneLetter(cur.family) + " 区货，落位纵向轨道"
                    + cur.RailCode + "，" + (cur.portA == 0 && cur.portB == 0 ? "任一取货口" : "端口(" + cur.portA + "," + cur.portB + ")")
                    + "。等那一口补货时生效。", MessageType.Warning);
            else
                EditorGUILayout.HelpBox("当前没有申请单（补货全部按自动规则）。", MessageType.None);
        }

        string PortName()
        {
            return _port == 0 ? "任一取货口" : (_port == 1 ? "端口2 (4,0)" : "端口3 (6,0)");
        }

        void CheckManualCode()
        {
            int a, b, c;
            if (!ParseCode(_manualCode, out a, out b, out c))
            {
                _err = "编号写法不对，要写成 x.x.x（例如 2.4.2）";
                return;
            }
            if (_grid == null) { _err = "没有 RackGrid。"; return; }
            RackNode node;
            if (!_grid.TryGetCell(a, b, out node) || node == null)
            {
                _err = "场景里没有纵向轨道 " + a + "." + b + "。";
                return;
            }
            int expectLevel = CargoLogistics.LevelOfFamily(_family);
            if (c != expectLevel)
            {
                _err = "第 " + c + " 层不是 " + CargoLogistics.ZoneLetter(_family) + " 区（该区固定在第 "
                     + expectLevel + " 层）。";
                return;
            }
            if (!CargoLogistics.IsStorageCellAt(node, c, _storage, _flank, _dir))
            {
                _err = "纵向轨道" + a + "." + b + "." + c + " 不是合法货位（井道/端口/梯口/第1层库前/两条换轨排外侧那排等）。";
                return;
            }
            HashSet<RackNode> occ = LayoutOccupancy(c);
            if (occ.Contains(node)) { _err = "纵向轨道" + a + "." + b + "." + c + " 现在有货。"; return; }
            if (!Reachable(PickPortNode(_port), node, occ))
            {
                _err = "纵向轨道" + a + "." + b + "." + c + " 放进去以后取不出来（车开不过去）。";
                return;
            }
            _selA = a; _selB = b; _level = c;
            _err = "";
            _msg = "校验通过：纵向轨道" + a + "." + b + "." + c + " 可以放，也可以取出来。";
        }

        bool ApplyOrder(int a, int b, int level)
        {
            if (_grid == null) { _err = "没有 RackGrid。"; return false; }
            // 楼层由品类固定（A→1 层 … F→6 层），这里以品类为准，免得申请单自相矛盾
            level = CargoLogistics.LevelOfFamily(_family);
            _level = level;
            RackNode node;
            if (!_grid.TryGetCell(a, b, out node) || node == null) { _err = "场景里没有纵向轨道 " + a + "." + b; return false; }
            if (!CargoLogistics.IsStorageCellAt(node, level, _storage, _flank, _dir))
            {
                _err = "纵向轨道" + a + "." + b + "." + level + " 不是合法货位。";
                return false;
            }
            HashSet<RackNode> occ = LayoutOccupancy(level);
            if (occ.Contains(node)) { _err = "纵向轨道" + a + "." + b + "." + level + " 现在有货。"; return false; }
            if (!Reachable(PickPortNode(_port), node, occ))
            {
                _err = "纵向轨道" + a + "." + b + "." + level + " 放进去以后取不出来。";
                return false;
            }

            CargoLogistics.ManualOrder mo = new CargoLogistics.ManualOrder();
            mo.active = true;
            mo.family = _family;
            mo.cellA = a;
            mo.cellB = b;
            mo.level = level;
            if (_port == 1) { mo.portA = 4; mo.portB = 0; }
            else if (_port == 2) { mo.portA = 6; mo.portB = 0; }
            else { mo.portA = 0; mo.portB = 0; }
            CargoLogistics.SaveManualOrder(mo);
            _err = "";

            LogToProjectFile("[下设] 品类=" + CargoLogistics.ZoneLetter(_family) + "区（第 " + level + " 层）"
                + " 落位=纵向轨道" + a + "." + b + "." + level + " 取货口=" + PortName());
            return true;
        }

        static bool ParseCode(string s, out int a, out int b, out int c)
        {
            a = b = c = 0;
            if (string.IsNullOrEmpty(s)) return false;
            string[] p = s.Trim().Split('.');
            if (p.Length != 3) return false;
            return int.TryParse(p[0], out a) && int.TryParse(p[1], out b) && int.TryParse(p[2], out c)
                && a > 0 && b >= 0 && c > 0;
        }

        static void LogToProjectFile(string line)
        {
            try
            {
                string path = Path.Combine(Directory.GetParent(Application.dataPath).FullName, "指定货物申请.txt");
                File.AppendAllText(path, "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + line + "\n",
                    new System.Text.UTF8Encoding(false));
            }
            catch { }
        }
    }
}
