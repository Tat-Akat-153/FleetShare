# FleetShare · 货船共享（戴森球计划 Mod）

让星际物流运输船（货船）不再被绑在单个物流站上：开启「共享」的站点组成共享船队，由 mod 统一调度到全网任意供需之间运输，按需顺路补翘曲器，空闲时返回母港待命。

- 适配游戏版本：**Dyson Sphere Program v0.10.29**（Unity 2022.3.62）
- 运行时：**BepInEx 5.4.17（x64 / Mono）**，需安装 **DSPModSave 1.2.2**（用于存档共享船队状态）
- 当前版本：v0.3.2（首个功能完整版本；实机长时间运行仍在验证，欢迎反馈日志）

## 功能

- **站点窗口操作条（v0.3.1 新增）**：打开任意星际物流站（点击站点弹出的物流站窗口，或控制面板里的站点检查器）时，窗口上方会贴一条「货船共享」操作条：`共享: 开/关`、`接受共享: 开/关`、`召回船`，并显示在途船数。F9 船队面板的「站点开关」页保留同样的开关，方便批量设置。
- **站点级双开关**（站点窗口操作条 & 船队面板 F9 →「站点开关」页，对每个星际物流站）
  - **共享**：开 → 本站的运输船并入共享船队，本站成为母港（每站 10 个船位），不再走原版派单；关 → 全部共享船立刻回到本站船盘，恢复原版逻辑。首次打开会自动打开「接受共享」。
  - **接受共享**：开 → 共享船队可以为本站的供需任务服务；关 → 不接本站的单。一个任务要求供货站与需求站两端都开启。
- **多母港**：任何开启「共享」的星际物流站都是母港；每艘共享船保留自己的母港与泊位。
- **原版数量可见**：共享船始终保留在母港的原版 `idleShipIndices / idleShipCount` 中（出勤只是 mod 层状态，渲染姿态由 mod 覆盖），所以原版槽位算术、自动补充、取回/清空/拆站按 5002 退还全部自然正确；站点面板的「运输船 待命/总数」会把在途船显示为出勤。另提供 F9 船队面板查看每艘船的位置/状态/货物/翘曲器。
- **任务评分与防饿死**
  - 评分 = `0.5×目标港稀缺度(1 − count/max) + 0.3×满载可行性 + 0.2×距离因子`，再乘 `(1 + 1.5×等待时长/StarveThresholdTicks)`。
  - 防饿死：等待老化无限放大分数；单轮每需求站最多分到一半空闲船（第二轮才放开）；久等站点自然排到最前；被拒原因可在任务队列/日志中观察。
- **带翘曲器补给的路线规划**
  - 共享船自带 0–2 个翘曲器（原版一次取 2 个）；每段需要翘曲的航程消耗 1 个；某段距离 ≥ 母港的“曲率航行距离”且已解锁曲率驱动才翘曲。
  - 停靠时按后续还需翘曲的次数补货：`目标库存 = min(2, 还需要翘曲的次数)`——例如到站只剩 1 个、后面只再翘 1 次，就只补 1 个。
  - 当前站没有翘曲器时，规划器用扩展图最短路（节点 = 已走航点、所在站、船载翘曲器数）自动把**顺路且有翘曲器的网络站**插进航线补货；绕远不划算时宁可不补（全程亚光速也比绕路快）。
- **能量**：每段航程按原版 `CalcTripEnergyCost` 从需求站的 `energy` 扣除（返港/闲置归港由母港支付）；需求站能量不足时该任务不派发，与原版“没电不派船”一致。
- **任务链**：船卸完货不空返，就地待命等下一轮指派（从当前位置算空驶代价，越近越优先）；长时间无任务或收到召回才规划返港。
- **召回**：船队面板「全部召回」或站点行「召回船」。空载任务立即撤销，在飞则到站后停靠待命；已载货的船完成当前送达后返港。
- **归还**：船队面板「归还全部共享船并关闭共享」会把所有共享船按 5002 退还玩家并清空状态（**卸载 mod 前请先点它**）。
- **存档**：通过 DSPModSave 保存站点开关、共享船（含在途位置、航段、货物、翘曲器、召回标记）、任务与承诺量；读档后按母港空闲位自动校验/重建。

## 安装

1. 安装 BepInEx 5.4.x（x64）与 [DSPModSave](https://github.com/kremnev8/DSP-Mods/tree/master/Mods/DSPModSave) 1.2.2。
2. 把 `FleetShare.dll` 放入 `Dyson Sphere Program/BepInEx/plugins/FleetShare/`。
3. 启动游戏，日志出现 `FleetShare 货船共享 v0.3.2 loaded` 即加载成功。

## 使用

1. 照原版方式建好星际物流站，并在两端设好远程供应 / 远程需求（原版 `remotePairs` 配对表是任务来源）。
2. 点击任意星际物流站，窗口上方会出现「货船共享」操作条：点 `共享: 关` 打开共享（会自动打开「接受共享」），按钮变为 `共享: 开`；需要被共享船服务的其他站确认 `接受共享: 开`。也可以按 **F9** 在船队面板 →「站点开关」页批量设置。
3. 把 **物流运输船（5002）** 放进开了「共享」的站（手动放入或自动补充都行）。下一个 tick 起它们被收编为共享船，可在「船队」页看到；操作条右侧显示 `在途 N`。
4. 保证母港与需求站有电；如果跨星系，把**翘曲器**放进网络内任意站点的翘曲器槽（原版会把站点存储的翘曲器自动充入 `warperCount`）。
5. 「船队」页看每艘船状态；「任务队列」页看候选任务、评分分项与等待时长；需要船回港时点站点操作条的 `召回船` 或面板的 `全部召回`。按 **F8** 可把全部星际站船位/计数/开关状态打到日志（只读诊断）。

## 配置（`BepInEx/config/workbuddy.dsp.fleetshare.cfg`）

| 段/键 | 默认 | 说明 |
|---|---|---|
| `UI/FleetPanelHotkey` | `F9` | 船队面板快捷键 |
| `Diagnostics/DumpStationsHotkey` | `F8` | 只读诊断输出快捷键 |
| `Dispatch/SchedulerIntervalTicks` | `30` | 调度结算间隔（tick，60 = 1 秒） |
| `Dispatch/IdleReturnTicks` | `600` | 异站待命超过该 tick 自动返港；0 = 不自动返港 |
| `Dispatch/StarveThresholdTicks` | `1800` | 老化/防饿死时间尺度：等待达到该值，评分额外 ×2.5 |
| `Dispatch/DistanceScale` | `5000000` | 距离衰减尺度：距离因子 = `1/(1 + 距离/该值)` |
| `Warper/ShipWarperCapacity` | `2` | 共享船自负翘曲器上限（1–2） |
| `Warper/AllowAnyStationRefill` | `false` | 是否允许从任意星际站（不仅是共享/接受共享的网络站）补翘曲器 |

## 工作原理（简化）

- 原版运输船是站点上的 `workShipDatas` 槽位 + `idleShipIndices` 位图；派单在 `StationComponent.DetermineDispatch`，飞行在 `InternalTickRemote`（900+ 行，与所属站深度耦合）。
- 本 mod **不修改 `InternalTickRemote`**、不把共享船放进任何站的 `workShipDatas`：
  - `DetermineDispatch` prefix：开启「共享」的站直接跳过原版派单；
  - `ShipRenderersOnTick` postfix（母港所在星球的 transport 线程）：以 `idleShipIndices` 为真相收编/释放共享船、推进航段模拟、覆盖 `shipRenderers` 姿态与 `renderShipCount`；
  - `GalacticTransport.GameTick` postfix（主线程）：每 N tick 做任务生成、评分、指派、路线规划、预留与返港；
  - `GalacticTransport.RemoveStationComponent` postfix：站点被拆时清理任务/船；
  - `UIControlPanelStationInspector.UpdateDelivery` postfix：母港船数显示改为 待命/总数。
- 航段模拟：`起飞(0.5s，上升 25m) → 巡航(线性插值, 按母港 warpEnableDist 决定是否翘曲) → 降落(0.5s) → 到站动作(装货/卸货/补翘曲器)`；位置基于 `astroPoses` 实时行星位姿与站点 `shipDockPos/shipDockRot`。
- 详细设计与可行性论证：[docs/design-v2.md](docs/design-v2.md)、[docs/feasibility.md](docs/feasibility.md)。

## 已知限制

- **站点窗口操作条是 IMGUI 贴条**：贴在站点窗口上方（顶部放不下时贴下方），不是原版 UI 体系内的控件，风格与原版略有差异；窗口贴近屏幕边缘且上下都放不下时可能遮挡少量内容，可拖动窗口解决。原版船数文本仍会被修正为「停靠待命/总数」。
- 船体飞行/起降动画为解析近似（巡航为直线插值 + 25m 垂直升降，姿态在起降 0.5s 内平滑过渡）；v0.3.2 起起飞/降落与各自站点的停靠位完全衔接连续（母港用船盘环形泊位 `shipDiskPos[slot]`，外站用对接点悬停位），不再是逐帧复刻原版物理；远看无碍，近距离可能看出差别。
- 任务来自原版 `remotePairs` 配对表：需要两端先形成远程供需配对；`ERemoteRoutePriority` 等规则通过配对表间接生效。
- 能量固定由需求站支付（暂未做成 cfg 可选项）；能量不足时任务会一直等待。
- 同一轮多艘船同时规划同一补给站的翘曲器时，实际库存可能少于计划，后飞的船会自动降级为亚光速，不会卡死。
- 关闭「共享」/取回/清空/拆站即时生效：在途船上的货物会随之中断（与原版拆站同理）。长时间挂机前建议先备份存档。
- 仅面向单人模式；未与多人 mod 或其它改物流的 mod 一起验证。与修改 `ShipRenderersOnTick / DetermineDispatch` 的 mod 可能冲突。
- 针对 v0.10.29 的字段与方法编写；游戏更新后可能需要重新适配。

## 构建

需要 .NET SDK 8（含 net472 引用程序集包，NuGet 还原）：

```powershell
dotnet build mod/FleetShare/FleetShare.csproj -c Release
# 游戏路径不同可覆盖：-p:GameDir="D:\SteamLibrary\steamapps\common\Dyson Sphere Program"
# 输出：mod/FleetShare/bin/FleetShare.dll
```

依赖（均为编译期引用，不打进 DLL）：游戏 `DSPGAME_Data/Managed` 下的 `Assembly-CSharp.dll`、`UnityEngine*.dll`；`BepInEx/core` 下的 `BepInEx.dll`、`0Harmony.dll`；`BepInEx/plugins/DSPModSave/DSPModSave.dll`。

## 目录结构

```
FleetShare.csproj
src/
  Plugin.cs       入口、配置项、DSPModSave 接口、F8 诊断
  State.cs        数据模型（SharedShip / Leg / TaskRec / StationCfg）
  FleetManager.cs 站点开关、收编/释放、任务评分、指派、召回、归还、存档
  RoutePlanner.cs 带翘曲器状态的扩展图最短路（含顺路补给站）
  ShipSim.cs      航段状态机、装卸结算、能量/翘曲器扣费、姿态与渲染
  FleetPanel.cs   F9 船队面板（IMGUI）：船队 / 站点开关 / 任务队列
  StationOverlay.cs 站点窗口上方的「货船共享」IMGUI 操作条（旧窗口 + 控制面板检查器）
  Patches.cs      Harmony 挂点
docs/
  design-v2.md      详细设计（含实现备注与差异）
  feasibility.md    可行性评估（反编译证据索引）
```

## 更新记录

- **v0.3.2**：修复共享船从母港起飞到首个目标站时“瞬移”的问题。原因有三处位置不连续：母港停靠姿态在船盘环形泊位 `shipDiskPos[slot]`，而飞行起点却用了对接点 `shipDockPos - 14.4`；起飞升空 25m 后巡航又从原始停靠点重新插值（瞬间掉回 25m）；巡航终点与降落起点也差了 25m。现在按“停靠姿态 → 沿外法线升 25m → 两端 25m 高空之间插值巡航 → 沿外法线降回停靠姿态”连续衔接；`DockRef` 统一了停靠/起飞/降落/巡航姿态，姿态朝向在起降 0.5s 内用 Slerp 过渡；外站停靠位与到达后的 `WriteDockPose` 位置完全一致。
- **v0.3.1**：新增站点窗口上方的「货船共享」操作条（共享 / 接受共享 / 召回船 / 在途数），兼容旧物流站窗口与控制面板站点检查器。
- **v0.3.0**：首个功能完整版本。

## 许可

MIT（见 LICENSE）。非官方 mod，与 Youthcat Studio 无关。
