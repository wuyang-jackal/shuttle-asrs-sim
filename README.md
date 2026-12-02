# 穿梭车货架仿真系统（Shuttle Rack Simulation）

基于 Unity 的**穿梭车货架仓储**仿真项目：按货位网格搭建多层货架，穿梭车沿轨道取放托盘，提升机负责跨层转运，多车运行时由调度器分配任务、避让与排队。

> 项目为课程/研究性质的工程仿真，重点在“布局建模 + 车辆调度 + 运行可视化”，不是生产级 WMS/WCS。

![系统分层架构](preview/arch.png)

## 架构：自底向上 6 层依赖

调用方向自下而上，上层提请求、下层给能力：

- **场景解算 `RackGrid`** —— 把场景里的轨道物体解算成节点图（9 列 × 6 层 × 两换轨排）并做 A\* 寻路，是全系统唯一的地图来源
- **调度策略 `TrafficScheduler`** —— 决定“什么时候、谁、走哪条”：派单优先级、单向行驶、待避点、跟车距离、时空 A\*
- **交通管制 `CartTraffic`** —— 全场唯一的“交通警察”：格子预约、交通区锁、提升机令牌与锁定、让行、死锁检测
- **业务与货流 `CargoLogistics` / `CargoUnit` / `PortDefinition` / `PalletFactory`** —— 货物台账、入库 / 出库 / 取货排队、三个端口、托盘外观生成
- **车辆与提升机 `CartAgent` / `ShuttleCart` / `CartRig` / `RackLift`** —— 任务状态机（取货→提升→送货→归位）、沿轨运动学、整车装配、轿厢升降与载车
- **总控与呈现 `ShuttleDirector` / `RackAnnotations` / `SimLog`** —— 建场与配置、状态面板、货位 / 楼层 / 端口标注、统一日志出口

此外 **`Assets/Editor` 下 17 个编辑器脚本**只在编辑器内运行：一键建场、装车校对、取货菜单、报告导出、场景自检。

## 功能概览

| 模块 | 说明 | 主要脚本 |
| --- | --- | --- |
| 货架与货位 | 按列 / 层 / 位生成货位网格，记录每个货位的占用状态 | `RackGrid.cs`、`RackAnnotations.cs` |
| 穿梭车 | 车体模型装配、沿轨道寻路、取货 / 放货、车体与轨道对齐 | `ShuttleCart.cs`、`CartAgent.cs`、`CartRig.cs` |
| 提升机 | 跨层升降、与穿梭车在梯口交接 | `RackLift.cs` |
| 调度与交通 | 多车任务分配、路口互斥、排队与死锁规避 | `ShuttleDirector.cs`、`TrafficScheduler.cs`、`CartTraffic.cs` |
| 货物与托盘 | 托盘 / 货物生成、外观与标签 | `PalletFactory.cs`、`CargoUnit.cs` |
| 物流流程 | 按布局文件生成货位与初始货物，驱动取放货流程 | `CargoLogistics.cs`、`PortDefinition.cs` |
| 日志与统计 | 运行日志、结果汇总 | `SimLog.cs` |
| 编辑器工具 | 一键搭货架、铺轨道、建车、建提升机、场景诊断 | `Assets/Editor/` 下各 `*Tools.cs` |

## 环境要求

- **Unity 2022.3.62f3c1**（其他 2022.3.x 版本通常也能打开，首次打开会升级 `ProjectSettings`，建议先备份）
- **Blender**：货架模型以 `.blend` 源文件保存，Unity 导入 `.blend` 时会调用本机 Blender 转换。仅运行场景不需要编辑模型，但**机器上没装 Blender 时 `.blend` 会导入失败**，货架会显示为缺失。安装 Blender 3.x/4.x 并在 `Edit → Preferences → External Tools` 里指定路径即可。
- Git LFS（仓库里的大模型文件用 LFS 存储）

## 快速开始

```bash
# 1. 克隆（需要 git-lfs，否则 .blend 只会拿到指针文件）
git lfs install
git clone https://github.com/<你的用户名>/shuttle-rack-sim.git
```

2. Unity Hub → `Add project from disk` → 选择克隆下来的目录 → 用 **2022.3.62f3c1** 打开
3. 打开场景 `Assets/Scenes/003-3号.unity`
4. 点 Play 运行；或先用菜单 `工具 → 穿梭车货架 → 搭建` 里的工具重新生成一套场景

## 编辑器菜单

所有工具集中在 **`工具 / 穿梭车货架`** 下：

- **搭建**：货架骨架、轨道补全、穿梭车、提升机、台阶面等一键生成
- **说明**：演示模式与讲解面板
- **诊断**：轨道探测、横向轨道标定、场景几何审计（导出包围盒 / 顶点数清单）
- **订单 / 取货**：模拟订单生成与指定货物取货
- **仿真报告**：跑完后汇总吞吐、耗时等指标

运行时会在工程根目录输出 `cargo-layout.txt`、`sim-log.txt` 等文本，便于离线分析。

## 目录结构

```
Assets/
  Scenes/          主场景（003-3号.unity）与备份场景
  Scripts/         运行时脚本（命名空间 ShuttleRack）
  Editor/          编辑器工具（菜单 工具/穿梭车货架）
  *.blend          货架 / 托盘的模型源文件（Blender）
Docs/              设计与交付文档（本地保留，未入库）
ProjectSettings/   Unity 工程配置
Packages/          包依赖清单
```

## 已知限制

- 主场景内含约 **6000 个独立网格**（每个立方体一份网格资源），网格内存约 195 MB，编辑与运行对机器有一定要求；后续可在 Blender 中合并同材质网格来优化。
- 调度器面向“单巷道 / 少量车辆”的演示规模，未做大规模压力测试。
- 场景中的部分尺寸、轨道位置是按具体仓库图纸标定的，换布局需要重新跑轨道补全与标定工具。

## 许可

本项目采用 [MIT License](LICENSE)。
