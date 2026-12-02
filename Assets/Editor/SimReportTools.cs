using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using ShuttleRack;

namespace ShuttleRack.EditorTools
{
    /// <summary>
    /// 演示与验收用的三件小工具：
    ///   · 演示参数恢复推荐值（答辩前防手滑）
    ///   · 导出本次运行报告（把 sim-log.txt 统计成一张 markdown 表）
    ///   · 生成工程说明 README（结构 / 菜单 / 参数 / 已知限制）
    /// </summary>
    public static class SimReportTools
    {
        private const string MenuRoot = "工具/穿梭车货架/";

        // 推荐参数 —— 与 ShuttleDirector 的默认值保持一致，改这里记得同步改那边
        // 2026-12-02 用户确认：提升机速度按 2 走（比默认 3.2 慢，演示节奏更好看），
        // 所以这里维护 2 而不是脚本里的 3.2。改场景里的 liftSpeed 时记得同步这里。
        private const float RecCartSpeed       = 3.4f;
        private const float RecSwitchDuration  = 0.6f;
        private const float RecPlatformDuration = 0.8f;
        private const float RecLiftSpeed       = 2f;

        // ==================================================================
        // 运行控制 / 1-演示参数恢复推荐值
        // （2026-12-02 用户要求：菜单项撤掉，方法留着，需要时把下面这行注释放开即可）
        // ==================================================================
        // [MenuItem(MenuRoot + "运行控制/1-演示参数恢复推荐值", false, 10)]
        public static void ResetDemoParameters()
        {
            ShuttleDirector dir = UnityEngine.Object.FindObjectOfType<ShuttleDirector>();
            if (dir == null)
            {
                EditorUtility.DisplayDialog("演示参数",
                    "场景里没有 ShuttleDirector。\n请先执行「搭建/1-一键搭建运动系统」。", "好");
                return;
            }

            Undo.RecordObject(dir, "恢复演示参数");
            dir.cartSpeed        = RecCartSpeed;
            dir.switchDuration   = RecSwitchDuration;
            dir.platformDuration = RecPlatformDuration;
            dir.liftSpeed        = RecLiftSpeed;
            EditorUtility.SetDirty(dir);
            EditorSceneManager.MarkSceneDirty(dir.gameObject.scene);

            Debug.LogFormat(dir,
                "[演示参数] 已恢复推荐值：cartSpeed={0} / switchDuration={1} / platformDuration={2} / liftSpeed={3}",
                RecCartSpeed, RecSwitchDuration, RecPlatformDuration, RecLiftSpeed);

            EditorUtility.DisplayDialog("演示参数",
                string.Format("已恢复推荐值：\n\n小车速度 {0}\n换轨耗时 {1} s\n顶升耗时 {2} s\n提升机速度 {3}\n\n（可用 Ctrl+Z 撤销）",
                    RecCartSpeed, RecSwitchDuration, RecPlatformDuration, RecLiftSpeed), "好");
        }

        // ==================================================================
        // 说明 / 3-导出本次运行报告
        // ==================================================================
        [MenuItem(MenuRoot + "说明/3-导出本次运行报告", false, 14)]
        public static void ExportRunReport()
        {
            string root = Directory.GetParent(Application.dataPath).FullName;
            string logPath = Path.Combine(root, "sim-log.txt");
            if (!File.Exists(logPath))
            {
                EditorUtility.DisplayDialog("运行报告",
                    "找不到 sim-log.txt。\n先按 Play 跑一轮仿真，再来导出。", "好");
                return;
            }

            string[] lines = File.ReadAllLines(logPath, Encoding.UTF8);

            // 统计各类事件（这些关键字就是 SimLog 里写进去的原文）
            var keys = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("完成（出库+入库）", "【完成】"),
                new KeyValuePair<string, string>("出库完成（卡车拉走）", "【出库完成】"),
                new KeyValuePair<string, string>("新任务", "【新任务】"),
                new KeyValuePair<string, string>("派单", "【派单】"),
                new KeyValuePair<string, string>("体积重合", "【体积重合】"),
                new KeyValuePair<string, string>("移动超时", "【移动超时】"),
                new KeyValuePair<string, string>("重入", "【重入】"),
                new KeyValuePair<string, string>("交通兜底（挪车）", "【交通兜底】"),
                new KeyValuePair<string, string>("等待图成环", "【等待图成环】"),
                new KeyValuePair<string, string>("避让 / 让行", "【避让/"),
                new KeyValuePair<string, string>("交通区放行", "【交通区放行】"),
                new KeyValuePair<string, string>("提升机放行", "【提升机放行】"),
                new KeyValuePair<string, string>("提升机排队", "【提升机排队】"),
                new KeyValuePair<string, string>("等待超时警告", "等 T("),
                new KeyValuePair<string, string>("幽灵占位（已作废登记）", "【幽灵占位】"),
                new KeyValuePair<string, string>("非邻格（拒绝直线穿越）", "【非邻格】"),
                new KeyValuePair<string, string>("位置漂移", "【位置漂移】"),
                new KeyValuePair<string, string>("跨格步进", "【跨格步进】"),
                new KeyValuePair<string, string>("指定货物（工具菜单指令）", "【指定货物】"),
                new KeyValuePair<string, string>("精准取货（人工插单）", "【精准取货】"),
            };

            var counts = new Dictionary<string, int>();
            foreach (var kv in keys) counts[kv.Key] = 0;
            int warn = 0;
            string firstTime = "", lastTime = "";

            foreach (string raw in lines)
            {
                if (raw.IndexOf("*** 警告 ***", StringComparison.Ordinal) >= 0) warn++;
                if (firstTime.Length == 0) firstTime = ExtractTime(raw);
                string t = ExtractTime(raw);
                if (t.Length > 0) lastTime = t;
                // SimLog 的格式是「[HH:mm:ss] tag」一行 +「消息正文」若干行，
                // 事件关键字（【完成】等）都落在【正文行】上，所以这里不能只统计以 '[' 开头的行。
                if (raw.Length == 0) continue;

                foreach (var kv in keys)
                    if (raw.IndexOf(kv.Value, StringComparison.Ordinal) >= 0)
                        counts[kv.Key] = counts[kv.Key] + 1;
            }

            // 注意：这些关键字可能一行里同时出现（如「等待超时」与「等 T(」），只做粗略统计，够写报告用
            var sb = new StringBuilder();
            sb.AppendLine("# 穿梭车货架仿真 · 运行报告");
            sb.AppendLine();
            sb.AppendLine("- 生成时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("- 日志文件：sim-log.txt（" + lines.Length + " 行）");
            sb.AppendLine("- 日志时间范围：" + (firstTime.Length > 0 ? firstTime : "?") +
                          " ~ " + (lastTime.Length > 0 ? lastTime : "?"));
            sb.AppendLine();
            sb.AppendLine("## 一、吞吐与动作次数");
            sb.AppendLine();
            sb.AppendLine("| 事件 | 次数 |");
            sb.AppendLine("|---|---:|");
            foreach (var kv in keys)
                sb.AppendLine("| " + kv.Key + " | " + counts[kv.Key] + " |");
            sb.AppendLine("| 警告（*** 警告 ***） | " + warn + " |");
            sb.AppendLine();

            sb.AppendLine("## 二、健康判据");
            sb.AppendLine();
            sb.AppendLine("| 判据 | 结果 | 说明 |");
            sb.AppendLine("|---|---|---|");
            sb.AppendLine(Verdict(counts, "体积重合", "必须为 0：两台车车身相交"));
            sb.AppendLine(Verdict(counts, "移动超时", "必须为 0：某一步卡住被吸附"));
            sb.AppendLine(Verdict(counts, "重入", "必须为 0：同一台车被两个协程同时驱动"));
            sb.AppendLine(Verdict(counts, "交通兜底（挪车）", "越少越好：75 秒不动被强行挪走"));
            sb.AppendLine(Verdict(counts, "等待图成环", "越少越好：检测到互相等待"));
            sb.AppendLine();

            int done = counts["完成（出库+入库）"];
            sb.AppendLine("## 三、结论");
            sb.AppendLine();
            sb.AppendLine("- 本轮共完成 **" + done + "** 个搬运任务（出库完成 " +
                          counts["出库完成（卡车拉走）"] + " 单）。");
            sb.AppendLine("- 体积重合 " + counts["体积重合"] + " 次、移动超时 " + counts["移动超时"] +
                          " 次、重入 " + counts["重入"] + " 次。");
            sb.AppendLine("- 数据来源：工程根目录 sim-log.txt，由 SimLog 逐事件写入。");

            string outPath = Path.Combine(root, "运行报告-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".md");
            File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));
            AssetDatabase.Refresh();

            Debug.Log("[运行报告] 已导出：" + outPath);
            EditorUtility.DisplayDialog("运行报告",
                "已导出到工程根目录：\n" + Path.GetFileName(outPath) +
                "\n\n完成 " + done + " 单，体积重合 " + counts["体积重合"] + " 次。", "好");
            EditorUtility.RevealInFinder(outPath);
        }

        private static string ExtractTime(string line)
        {
            // 日志行形如 "[20:51:31] CartTraffic"
            if (line.Length < 10 || line[0] != '[') return "";
            int close = line.IndexOf(']');
            if (close < 0) return "";
            string t = line.Substring(1, close - 1);
            return t.IndexOf(':') > 0 ? t : "";
        }

        private static string Verdict(Dictionary<string, int> counts, string key, string note)
        {
            int n = counts.ContainsKey(key) ? counts[key] : 0;
            string mark = n == 0 ? "✅ 通过" : "❌ 未通过";
            return "| " + key + " = " + n + " | " + mark + " | " + note + " |";
        }

        // ==================================================================
        // 说明 / 4-工程说明（README）
        // ==================================================================
        [MenuItem(MenuRoot + "说明/4-生成工程说明（README）", false, 15)]
        public static void WriteReadme()
        {
            string root = Directory.GetParent(Application.dataPath).FullName;
            string path = Path.Combine(root, "README-工程说明.md");

            var sb = new StringBuilder();
            sb.AppendLine("# 四向穿梭车货架 · 仿真工程说明");
            sb.AppendLine();
            sb.AppendLine("> 本文件由菜单「工具/穿梭车货架/说明/4-生成工程说明」自动生成，");
            sb.AppendLine("> 修改脚本结构后重新生成一次即可。");
            sb.AppendLine();
            sb.AppendLine("## 1. 工程概况");
            sb.AppendLine();
            sb.AppendLine("- Unity 2022.3.62f3c1（URP）。场景：`Assets/Scenes/003-3号.unity`。");
            sb.AppendLine("- 货架：9 列（A=1..9）× 6 层（C=1..6），每层两条换轨排（P1 / P2）。");
            sb.AppendLine("- 两台提升机：1 号在 (A=3,B=1)、2 号在 (A=8,B=1)（两台都在 B=1 端部排；`ShuttleDirector.MigrateLiftCells()` 会把老场景的 (2,1)/(7,3) 自动迁到这两位）。");
            sb.AppendLine("- 三个端口都在 B=0：端口1 (2,0) 出货，端口2 (4,0)、端口3 (6,0) 取货。");
            sb.AppendLine("- 四台穿梭车并行作业（`fleetSize = 4`）；Play 后由 `ShuttleDirector` 自动解算网格、建车、摆货。");
            sb.AppendLine();
            sb.AppendLine("## 2. 脚本职责（Assets/Scripts）");
            sb.AppendLine();
            sb.AppendLine("| 脚本 | 作用 |");
            sb.AppendLine("|---|---|");
            sb.AppendLine("| ShuttleDirector | 总控：建网格、建车、建提升机、建货物，左上角状态面板 |");
            sb.AppendLine("| RackGrid | 把场景里的轨道物体解算成节点图（含交叉口、按层校准） |");
            sb.AppendLine("| CartTraffic | 交通调度：格子预约、交通区锁、提升机令牌、让行、兜底 |");
            sb.AppendLine("| CartAgent | 单台车的任务执行：取货 / 放货 / 换层（协程状态机） |");
            sb.AppendLine("| ShuttleCart | 单台车的运动：行驶、换轨、乘梯、顶升 |");
            sb.AppendLine("| CartRig | 车体模型的构建与动画参数（railMix / platformLift） |");
            sb.AppendLine("| CargoLogistics | 货物流：任务生成、派单、存放策略、端口补货 |");
            sb.AppendLine("| RackLift | 提升机：立柱 / 轿厢 / 升降 |");
            sb.AppendLine("| SimLog | 写 sim-log.txt（工程根目录） |");
            sb.AppendLine();
            sb.AppendLine("## 3. 菜单：工具 / 穿梭车货架");
            sb.AppendLine();
            sb.AppendLine("- **菜单结构**：`工具/穿梭车货架/` 下只保留 **说明**（货物存放逻辑、避让与取放货优先级、运行报告、工程说明）与 **运行控制**（演示模式、端口状态）两部分；搭建 / 诊断 / 补全 这些开发期工具已从菜单上撤掉，代码仍保留在各 .cs 里（需要时把对应的 `[MenuItem]` 注释放开即可）");
            sb.AppendLine("- **运行控制/**：演示模式（自动循环 / 仅取货 / 仅放货）、端口状态（三个端口逐个切取货/出货）");
            sb.AppendLine("- **已从菜单撤掉的开发工具**：搭建（一键搭建运动系统/清理场景/小车模型/提升机模型/镜像/抬高）、诊断（场景结构、轨道截面、样件删除、横向轨道校准）、补全（第 1 列轨道与 X 型连接件）");
            sb.AppendLine("- **说明/**：货物存放逻辑说明、避让与取放货优先级、导出本次运行报告、生成本说明");
            sb.AppendLine();
            sb.AppendLine("## 4. 关键参数（Inspector：运动系统 → ShuttleDirector）");
            sb.AppendLine();
            sb.AppendLine("| 参数 | 推荐值 | 含义 |");
            sb.AppendLine("|---|---|---|");
            sb.AppendLine("| cartSpeed | 3.4 | 小车直线速度（m/s） |");
            sb.AppendLine("| switchDuration | 0.6 | 换轨（升/降轮）耗时（s） |");
            sb.AppendLine("| platformDuration | 0.8 | 顶升/落货台耗时（s） |");
            sb.AppendLine("| liftSpeed | 2 | 提升机升降速度（m/s）。默认 3.2，本场景按演示节奏定为 2 |");
            sb.AppendLine("| initialPerLevel | 5 | 开局第 2~6 层每层摆几件货 |");
            sb.AppendLine("| initialPerLevelA | 8 | 开局第 1 层（A 区，高频区）摆几件货 |");
            sb.AppendLine("| cargoUnitCount | 40（运行时自动抬高到 57） | 托盘池大小；不够摆满六个区时 ShuttleDirector 会自动抬高 |");
            sb.AppendLine("| palletOverallScale | 0.9 | 托盘整体缩放（1 = 原始尺寸）；0.9 即当前尺寸的 9/10，中心仍对准车体 |");
            sb.AppendLine();
            sb.AppendLine("## 5. 运行与观察");
            sb.AppendLine();
            sb.AppendLine("1. 打开场景，按 Play。左上角显示每台车的当前位置、楼层、优先级、状态与端口状态。");
            sb.AppendLine("2. 运行日志写到工程根目录 `sim-log.txt`；用「说明/3-导出本次运行报告」可统计成表。");
            sb.AppendLine("3. 想改货物初始布局：删除工程根的 `cargo-layout.txt` 后重新 Play，会按当前策略重新生成。");
            sb.AppendLine();
            sb.AppendLine("## 6. 设计取舍与已知限制");
            sb.AppendLine();
            sb.AppendLine("- 交通区按「层 + 排」分锁：同一层 P1/P2 两条换轨排可并行使用，提升机列单独一把锁。");
            sb.AppendLine("- 交叉口预约：跨列的纵向一跳会先占住中间那条换轨排节点，避免两车在交叉口对穿。");
            sb.AppendLine("- 换轨动作在交叉口原地完成（先开到交叉口再抬轮），不是在上一格提前换。");
            sb.AppendLine("- 入库策略：高层优先 + 存满下推；同一层按「列号×10+段号」从小到大；同时最多两张入库任务（相邻两层各一台车）。");
            sb.AppendLine("- 已知限制：换轨排是单车道，一层同时只建议一台车在排上作业；物流是演示级简化，不考虑真实动力学。");

            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            AssetDatabase.Refresh();
            Debug.Log("[工程说明] 已写入：" + path);
            EditorUtility.DisplayDialog("工程说明", "已生成：\n" + Path.GetFileName(path), "好");
            EditorUtility.RevealInFinder(path);
        }
    }
}
