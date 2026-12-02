using System;
using UnityEngine;

namespace ShuttleRack
{
    /// <summary>
    /// 进出货口的状态。
    ///   取货（Pickup）  ：货物从这里被取走、存进货架  → 产生【入库】任务
    ///   出货（Outbound）：货物从货架取出、送到这里    → 产生【出库】任务
    /// 状态可以在菜单「工具/穿梭车货架/端口状态」里随时改，运行中改下一轮生效。
    /// </summary>
    public enum PortMode
    {
        Pickup = 0,
        Outbound = 1
    }

    /// <summary>
    /// 场景里的一个进出货口配置（可序列化，存在 ShuttleDirector 上）。
    /// 编号 1..N 不手填，由调度器按【列号 A 从小到大】自动编号：
    /// 场景里 B=0 的那一排就是进出货口（当前模型是 A=2 / A=4 / A=6 三个）。
    /// </summary>
    [Serializable]
    public class PortConfig
    {
        [Tooltip("端口所在货位 (A,B)。B=0 那一排是进出货口")]
        public Vector2Int cell = new Vector2Int(4, 0);

        [Tooltip("取货 = 货物从这里进库；出货 = 货物从这里出库")]
        public PortMode mode = PortMode.Pickup;

        public PortConfig() { }

        public PortConfig(int a, int b, PortMode m)
        {
            cell = new Vector2Int(a, b);
            mode = m;
        }

        public static string ModeName(PortMode m)
        {
            return m == PortMode.Pickup ? "取货" : "出货";
        }
    }

    /// <summary>任务类型</summary>
    public enum JobKind
    {
        /// <summary>入库：取货口 → 货架货位</summary>
        StoreIn = 0,
        /// <summary>出库：货架货位 → 出货口</summary>
        RetrieveOut = 1
    }
}
