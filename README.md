# 琉璃的宝石（ruri）

本改版由 Jinyu 维护，原作者为 [kano](https://github.com/KanoNoUta/ruri-open)。2026-12-30 发布的 0.1.9.6 版接入 [SirenCraft](https://github.com/extrant/SirenCraft)，新增游戏内制作求解器，优化宇宙探索制作。

[插件库链](https://raw.githubusercontent.com/Jinjyu1211/Dalamud/master/pluginmaster.json) · [下载发布包](https://github.com/Jinjyu1211/ruri-open/releases/latest)

FFXIV 国服的 Dalamud 插件：下订单后自动规划材料，并完成制作、采集、钓鱼、购买；另外带练级、任务、票据、宇宙探索、无人岛等日常功能。

这是开源版。没有账号和激活，设置、订单和方案只保存在本机；市场行情来自 [Universalis](https://universalis.app)。

> 自动化插件违反游戏用户协议，使用风险自负。标「测试」的功能还没有在游戏里完整跑过。

## 功能

- **生产**：批量订单、计划检查、方案、收益计算、SirenCraft 制作求解器（原算法降级）、制作笔记
- **采集**：自动采集、钓鱼和刺鱼、采集笔记
- **练级与任务**：生产/采集职业练级、自动任务、友好部族
- **日常与兑换**：军队筹备、理符、老主顾、收藏品、点数兑换
- **长期内容**：天穹街与云冠群岛、宇宙探索、古武工具、无人岛
- **物品**：玩家发货、雇员上架与改价、精选、分解、背包清理

## 需要的插件

| 插件 | 用途 |
|---|---|
| Navex 或 vnavmesh | 寻路，除纯制作外都需要 |
| Omni Toolbox | NPC 和市场购买、雇员上架和改价查价（需启用「虚空市场板」）、跨服（可选） |
| Lifestream | 传送、跨服、回家（可选） |
| PromeRotation、Questionable、AutoDuty、AutoRetainer | 战斗、任务、副本、雇员相关联动（可选） |

常用命令：`/ruri` 打开主窗口，`/ruri stop` 停止，`/ruri ack` 解除紧急停止，`/ruri status` 查看状态。其余命令见插件安装器里的说明。

## 编译

需要 Windows x64、.NET SDK 10.0.301 或更新的 10.0.x，以及 Dalamud CN API 15 的开发文件。默认从 `%APPDATA%\XIVLauncherCN\addon\Hooks\dev` 读取，放在别处时设置环境变量 `DALAMUD_HOME`。

```powershell
dotnet restore Ruri.sln --locked-mode
dotnet build Ruri.sln -c Release --no-restore
dotnet test Ruri.sln -c Release --no-build
```

插件在 `src/Ruri.Plugin/bin/Release/ruri.dll`，打好的包在 `src/Ruri.Plugin/bin/Release/ruri/latest.zip`。`tools/` 下是数据导出、求解器测试和界面预览工具，不参与插件编译。

## 来源

用到了代码或数据的：

| 来源 | 用了什么 | 许可证 |
|---|---|---|
| [SirenCraft](https://github.com/extrant/SirenCraft) | 生产求解内核与估值网络 | MIT |
| [Artisan](https://github.com/PunishXIV/Artisan) | 制作公式和求解器接口写法 | BSD-3-Clause |
| [LlamaLibrary](https://github.com/nt153133/__LlamaLibrary) | 订单 JSON 字段 | MIT |
| Lumin ImGui（Pondot） | 界面样式和控件 | MIT |
| [GatherBuddyReborn](https://github.com/AtmoOmen/GatherBuddyReborn) | 采集点、站位、鱼类数据 | Apache-2.0 |
| [Questionable](https://github.com/PunishXIV/Questionable) | 任务步骤和采集点数据 | AGPL-3.0 |
| [ICE](https://github.com/QiongHHHZZZ/Ices-Cosmic-Exploration) | 宇宙探索路线、钓点、基础分数据 | GPL-3.0 |
| [Garland Tools CN](https://github.com/ClayLivince/GarlandTools-CN) | NPC 商店和生产装备数据 | MIT |

只参考了做法或公开资料、没有放入代码的：AutoHook、raphael-rs、BOCCHI、FFXIVClientStructs、ChilledLeves、LeveDeliver、DailyRoutines、Omni Toolbox（IPC 文档）、ffxiv_satisfy、IslandWorkshopSolver、ffxiv-datamining。

完整说明和许可证原文见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

## 许可证

[AGPL-3.0](LICENSE)。第三方部分按各自的许可证。

FINAL FANTASY XIV 及其数据、名称归 Square Enix 所有，本项目与 Square Enix 和盛趣游戏无关。
