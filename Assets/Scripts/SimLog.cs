using System;
using System.IO;
using UnityEngine;

namespace ShuttleRack
{
    /// <summary>
    /// 关键日志同时写进 Unity Console 和【项目根目录的 sim-log.txt】。
    ///
    /// 为什么需要它：Unity 的 Console 默认开着 Clear on Play，
    /// 下一次 Play 会把上一轮的日志清掉，想回传就得手快复制。
    /// 落盘之后跑完直接看 txt 就行，也方便贴给别人。
    /// </summary>
    public static class SimLog
    {
        const string FileName = "sim-log.txt";

        static string FilePath
        {
            get
            {
                try
                {
                    DirectoryInfo root = Directory.GetParent(Application.dataPath);
                    if (root == null) return null;
                    return Path.Combine(root.FullName, FileName);
                }
                catch { return null; }
            }
        }

        /// <summary>清空日志文件（每次重新搭建时调用一次）</summary>
        public static void Clear()
        {
            try
            {
                string p = FilePath;
                if (p == null) return;
                File.WriteAllText(p, "# 穿越车货架仿真日志\n# 文件位置：项目根目录 / sim-log.txt\n\n");
            }
            catch { }
        }

        public static void Write(string tag, string message)
        {
            Debug.Log("[" + tag + "] " + message);
            Append(tag, message);
        }

        public static void Warn(string tag, string message)
        {
            Debug.LogWarning("[" + tag + "] " + message);
            Append(tag, "*** 警告 ***\n" + message);
        }

        static void Append(string tag, string message)
        {
            try
            {
                string p = FilePath;
                if (p == null) return;
                if (!File.Exists(p)) File.WriteAllText(p, "# 穿越车货架仿真日志\n\n");
                File.AppendAllText(p, "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + tag + "\n" + message + "\n\n");
            }
            catch { }
        }
    }
}
