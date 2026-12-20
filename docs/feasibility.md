# 戴森球计划 Mod 可行性评估：货船共享

**目标**：运输船（星际物流运输船，物品 5002）不再绑定到单个物流站，而是为整个运输网络服务；可全网自由调拨物资、按成本选择最优指派、自行获取能量与翘曲器、空闲时返回母港。

**评估基准**：本机游戏 **DSP v0.10.29**（Unity 2022.3.62f3c1），BepInEx 5.4.17（含 0Harmony），已装 DSPModSave 1.2.2 等 20+ 个 mod。
反编译产物：`feasibility/decompiled/`（关键类型摘录）、`feasibility/full/`（Assembly-CSharp 全量 2037 个类型）。

---

## 0. 结论

**可行，属于「中等偏上工程量的机制改造型 mod」，不是小修小补。**

原版从派单、飞行、装卸、供能到渲染、存档、UI、统计，全部以「船属于某个站点」为前提写死。真正落地"共享船队"的正确路线不是硬改原版的调度与飞行，而是：

> **把共享船从原版站点船位中"收编"出来，由 mod 自己持有、调度、模拟飞行；只复用原版的三样东西：站点的船盘泊位（当停车位/渲染槽）、`shipRenderers` GPU 实例缓冲（当渲染通道）、物品与 DSPModSave 存档通道。**

推荐路线下：**MVP（收编 + 首飞）约 5–8 人日，完整版约 10–16 人日**。

---

## 1. 环境与工具链现状

| 项 | 状态 |
|---|---|
| 游戏 | 已安装：`C:\Program Files (x86)\Steam\steamapps\common\Dyson Sphere Program`，v0.10.29 |
| 运行时框架 | BepInEx 5.4.17 已装（`BepInEx/core` 含 0Harmony、Mono.Cecil、MonoMod）；`BepInEx/plugins` 已有 20+ mod |
| 存档侧通道 | DSPModSave 1.2.2 已装，可直接复用；或自写存档片段 |
| 反编译 | `ilspycmd` 8.2 已装；需 `DOTNET_ROLL_FORWARD=Major` 才能在 .NET 8 运行时下跑；全量反编译约 1min47s |
| 编译 | 本机**没有 .NET SDK**（只有 .NET 8 运行时）。需要装 SDK：`dot.net` 安装脚本端点已验证可达（HTTP 200），NuGet 可达（302）。GitHub 直连不通（000），模板需手写工程文件 |
| 结论 | 唯一前置是装一个 .NET SDK；编译 net472 类库、引用游戏的 `Assembly-CSharp.dll` / `UnityEngine.*.dll` 与 `BepInEx/core/0Harmony.dll` 即可，不影响方案可行性判断 |

---

## 2. 原版机制关键事实（决定方案形状）

### 2.1 船不是独立实体，是站点的"船位槽"

- `StationComponent` 持有：`workShipDatas : ShipData[]`、`workShipOrders : RemoteLogisticOrder[]`、`shipRenderers`、`shipUIRenderers`、`shipDiskPos/Rot`，长度都等于 `PrefabDesc.stationMaxShipCount`（星际物流站 10 个船位；行星物流站不能装船）。
- 空闲 / 出勤由两个 `ulong` 位图 + 计数器维护：`idleShipIndices / workShipIndices / idleShipCount / workShipCount`；操作入口 `QueryIdleShip / IdleShipGetToWork / WorkShipBackToIdle`（`StationComponent.cs` L1360–1412）。
- `deliveryShips` **不是船数**，而是 0–100 的运力百分比：`carry = (shipCarries-1) * deliveryShips / 100`（L3384）。真实船数只取决于实际塞进去的船（玩家手动放入 / 自动补充，物品 5002）。
- 退船 / 清空：`PlanetTransport.TakeBackItems_Station / TryTakeBackItems_Station / ThrowItems_Station / ClearItems_Station`（L475–646）只看 `idleShipCount` 计数器，按 5002 退还或清零；空闲位图由 `ShipRenderersOnTick` 懒清理。

### 2.2 派单：每个站自己决定自己的船

- `GalacticTransport.GameTick`（主线程）按 6 个优先级桶轮询每个星际站，调用 `station.DetermineDispatch(...)`（`GalacticTransport.cs` L208–245）。
- `StationComponent.DetermineDispatch`（L3353–3719）：遍历本站的 `remotePairs`（`SupplyDemandPair` 供需配对，按 `remotePairOffsets[0..6]` 分段），检查本站库存 / 订单、`tripRangeShips`、`warpEnableDist`、`warperNecessary`、**本站** `idleShipCount`、**本站** `energy > 6000000`，然后：
  - `DispatchSupplyShip` / `DispatchDemandShip`（L3753–3890）：取本站空闲船位，把任务写进 `workShipDatas[workShipCount]`（`stage=-2`、`planetA=本站星球`、`planetB=对方星球`、`otherGId=对方站`、`shipIndex=本站泊位`、货物与订单）→ **从本站 `warperCount` 扣 0–2 个翘曲器** → 在对方 `storage[].remoteOrder` 记订单 → `this.energy -= CalcTripEnergyCost(距离, 速度, canWarp)`（L3892）。
- 也就是说：**能量、翘曲器、配对表、空闲船全部是站点属性**。要"共享"，必须把这三件事从站点抽离。

### 2.3 飞行：所属站的 tick 推进自己的船

- `PlanetTransport.GameTick` 对每个工厂的每个星际站调用 `InternalTickRemote`（L862–865）；多线程模式下不同星球并行（`GameLogic.cs` L4809 / L4787），所以跨站读写必须加锁（原版自己就用 `lock(storage)`、`lock(consumeRegister)`）。
- `StationComponent.InternalTickRemote`（L2024–2945，约 920 行）：遍历本站 `workShipDatas[0..workShipCount]`，推进 `stage` 状态机（-2 待发 / -1 起降升降动画 / 0 巡航·接近·翘曲 / 1 对接装卸 / 2 离站），做星际坐标换算（`astroPoses[planetA]` ↔ `astroPoses[planetB]` 实时公转参考系）、翘曲（`warperCnt`、`warpState`），在对方站 `shipDockPos/shipDockRot` 对接，并通过 `workShipOrders`（thisIndex / otherIndex）直接读写 `other.storage[]` 装卸货：
  - 卸货：`other.AddItem(...)` + `factory.NotifyShipDelivery(...)`（L2689–2717）
  - 装货：`other.TakeItem(...)`（L2780–2810）
  - 还内置「到对方站后不空返，顺手接一单反向运输」的链路逻辑（L2718–2894）
- 船的"家"永远是其所属站：起飞点用本站 `shipDiskPos[shipIndex]`，最终回程 `AddItem` 永远加回本站 `storage`。

### 2.4 其它耦合点（不阻塞，但必须自洽）

- **渲染**：`LogisticShipRenderer.Update` 每帧把所有站的 `shipRenderers[0..renderShipCount]` 直接拷进 GPU 实例数组（L105–135）。`renderShipCount` 与每槽的 `ShipRenderingData{gid,pos,vel,rot,anim,itemId}` 由 `StationComponent.ShipRenderersOnTick`（L1414–1495）重建：空闲船画在 `shipDiskPos[k]`，非 idle/work 的槽位会被清成 `gid=0`；出勤船的姿态由 tick 里的 `SetPose(...)` 写入。
- **存档**：`StationComponent.Export/Import` 全量序列化船只相关字段；**自定义数据不能塞进原版字段**，走 DSPModSave。
- **读取船只计数的系统**：`UIControlPanelStationEntry / UIControlPanelStationInspector`（面板显示与"补充运输船"）、`ProductionStatistics`（统计 5002）、`EntityBriefInfo`、`AstroTransportStatPlan`、`BuildingParameters`（蓝图复制站点参数）、`GD_GroupInterstellarLogistics`（物流组）。
- **三个会往站里塞船的入口**（必须处理，否则超员 / 复制船）：
  - `PlanetFactory.EntityFastFillIn`（玩家手动把运输船放进站点，L12106 段）
  - `PlanetFactory.EntityAutoReplenishIfNeeded`（打开站点面板时的自动补充，L12751 段）
  - `PlanetFactory.StationAutoReplenishIfNeeded`（自动补充按钮，L12854 段）
- **返还/清空入口**：`PlanetTransport.TakeBackItems_Station / TryTakeBackItems_Station / ThrowItems_Station / ClearItems_Station`；拆站：`PlanetTransport.RemoveStationComponent` / `GalacticTransport.RemoveStationComponent`。

### 2.5 有利事实

1. `InternalTickRemote` 本身已有"多段/接力"的雏形（到站卸货后直接接反向单），证明货物与订单字段可拆分。
2. `DetermineDispatch` 是普通 public 实例方法、主线程单点调用 → Harmony prefix 返回 false 即可干净地让指定站"不再自己派船"，不影响其他系统。
3. `ShipRenderersOnTick` 在 `InternalTickRemote` 末尾每 tick 调用、只读本站数据 → 可用 postfix 在同一线程推进 mod 自己的船并覆盖渲染槽，天然按母港分线程，避开大部分并发竞争。
4. 各站的 `remotePairs` 由原版 `RematchRemotePairs` 维护，已包含距离、翘曲需求、`ERemoteRoutePriority`、`remoteGroupMask` 分组等玩家配置 → 可直接当"任务候选图"读，不必重写玩家意图解析。
5. `CalcTripEnergyCost`、翘曲规则、对接偏移等公式都是公开可读的纯数学，可照抄进 mod 模拟器，保证观感与耗时和原版一致。

---

## 3. 需求 → 实现映射

| 需求 | 原版障碍 | 方案 A 的做法 | 难度 |
|---|---|---|---|
| 船不绑站点 | 船位 / 位图 / 泊位都在 `StationComponent` | 共享船由 mod 船队表持有；占母港泊位只作"停车位 + 渲染槽" | 中 |
| 全网自由转运 | `planetA` 固定为所属站星球 | mod 自写航段状态机：任意 S→D 直飞；待命可停任意站或归港 | 中高 |
| 最优路径 | 原版无路径概念（直飞最快） | 任务批次 + 成本矩阵（空驶距离、能量、翘曲器）+ 贪心 / 匈牙利指派；任务链（卸完就地接下一单） | 中 |
| 获取能量 / 翘曲器 | 从派单站扣 | 复用原版 `CalcTripEnergyCost` 与翘曲规则；付费方可配：受益站 / 母港 / 船自仓（M3） | 低中 |
| 无任务回母港 | 无母港概念 | 待命超过阈值（如 600 tick）→ 航段"返港" | 低 |
| 不破坏原版 | 全耦合 | 共享船**永不进入**任何站的 `workShipDatas`；原版站队照常（混合模式）或仅禁用自派（纯净模式） | 中 |

---

## 4. 三条路线对比

| 路线 | 做法 | 优点 | 缺点 | 建议 |
|---|---|---|---|---|
| **A 母港舰队（推荐）** | 共享船挂母港泊位 + mod 调度与自模拟飞行；原版站可保留自有船或禁用自派 | 改动面可控、可灰度、与原版系统并存、存档走 DSPModSave | 单母港最多 10 个可见泊位（多母港横向扩展）；要自己保证计数自洽 | 首版采用 |
| B 全量接管 | 所有星际船收归全局池，停用原版星际派单 + 飞行 | 体验最彻底 | 要重写站点面板 / 统计 / 蓝图 / 拆站返还 / 教程成就，冲突与回归面大 | 不推荐首版 |
| C 轻量借船 | 仍用原版飞行与派单，只在 A 站缺船时从别站"过户"空闲船位 | 1–2 天可出 demo | 船仍绑站，做不到归港 / 最优指派，只能当过渡验证 | 仅作 M1 验证 |

---

## 5. 推荐方案（A）设计要点

### 5.1 核心对象

- **母港 Hub**：玩家指定的星际物流站（`isStellar && !isCollector && !isVeinCollector`），每站贡献 `stationMaxShipCount`（10）个泊位；母港不参与原版自派（`DetermineDispatch` prefix 跳过）。可多个。
- **共享船 SharedShip**：`{ id, hubGid, slot(0..9), 状态(IdleAtHub / IdleAtStation / Flying / Docked), 当前航段{ targetGid, targetPlanet, stage, t, uPos, uRot, uVel, uSpeed, warpState, warperCnt }, 货物{itemId,count,inc}, homeStationGid, idleTicks }`。
- **任务 Task**：`{ supplyGid, supplyIdx, demandGid, demandIdx, itemId, want, assignedShipId }`。候选来自各站 `remotePairs` 去重后的边；库存 / 订单检查仿照 `DetermineDispatch` 的 `remoteSupplyCount / totalSupplyCount / remoteDemandCount / totalDemandCount` + `remoteOrder` 预留，防止与其他船重复超卖。

### 5.2 船的"收编"与归还（关键机制）

- **收编**：每个 tick，母港在自己的 `ShipRenderersOnTick` postfix 里检查位图中"尚未登记"的 idle 船位（玩家塞入的、自动补充的、读档遗留的）：记入 Fleet 表，`RemoveIdleShip(slot); idleShipCount--`，并把该槽标为 mod 持有（例如占 `workShipIndices` 位但不进 `workShipDatas`，或采用等价的"占位"标记，使原版的懒分配 / `QueryIdleShip` / 自动补充都不会再碰它）。从此该船位归 mod 全权模拟与渲染，原版计数不再把它当空闲船。
- **归还**：给玩家 / 拆站 / 淘汰时，mod 把船作为 5002 放回玩家背包（`player.TryAddItemToPackage(5002, n, 0, true, entityId)`）或写回 `hub.idleShipCount / AddIdleShip(slot)` 交还原版，并清掉 blob。
- **占位不变量**（必须守住，否则会出现负数、幻影船、复制船）：
  - `idleShipCount == bitcount(idleShipIndices)`（原版 `ShipRenderersOnTick` 有 `Assert.Zero` 检查）
  - `workShipCount` 只统计 `workShipDatas` 里的真实条目（共享船不进，永远为 0）
  - 母港的 `stationMaxShipCount = 已收编船 + 原版可见空闲船 + 原版出勤船`
  - 上述三个塞船入口与 `TakeBack / Clear / Throw / RemoveStationComponent` 对母港走 mod 逻辑（或加容量校正）
- **存档 / 读档**：收编状态与飞行航段存 DSPModSave；读档后校验 hub gid / 槽位一致性：空闲船重写泊位渲染，飞行船按保存的航段续飞，不一致（母港被拆 / 蓝图重建）时尝试塞回任一有效母港泊位，放不下则退 5002 给玩家。

### 5.3 调度循环（主线程，每 30 tick 一次，可配）

1. 扫 `GalacticTransport.stationPool` 的有效星际站，读 `remotePairs`（去重 pair → 候选任务）。
2. 过滤：供给余量、需求缺口（扣 `remoteOrder` 预留与本 mod 已指派未完成量）、优先级、距离 / 翘曲条件。
3. 成本矩阵：每艘空闲（或可接续）共享船 × 每个任务：
   `cost = 空驶代价(当前位置→供货站) + 载货代价(供货站→需求站) + λ1·翘曲器 + λ2·能量 + λ3·等待惩罚`
   贪心或匈牙利求最小总成本（船 ≤ 几百、任务 ≤ 几千，可分批）。
4. 派发：为船生成航段序列（当前位置→S 空驶 → D 载货 → 待命）；已在 D 的船直接省掉空驶段。
5. 空闲船 `idleTicks++`，超过阈值（默认 600 tick）→ 生成返港航段。

### 5.4 航段状态机（mod 自模拟，挂母港线程）

- 状态：`PendingTakeoff → Ascending（垂直升空 25m）→ Cruise（加速 / 对准目标站对接点）→ Warp（距离 > warpEnableDist 且船有翘曲器，按原版 warpState 曲线）→ Decel → Docking（在目标站 shipDockPos / shipDockRot 下降对接）→ 装 / 卸货（持 lock 读写目标站 storage 与 remoteOrder 结算）→ 下一航段 / 待命 / 返港`。
- 位置解算：复用原版同一套输入——`astroPoses[planetId]`（母港星球）与 `astroPoses[planetB]`（目标星球）的 `uPos / uRot`，起飞点 `hub.shipDiskPos[slot]`，对接点 `target.shipDockPos`；公式照抄原版 `InternalTickRemote`（速度 / 翘曲 / 尾段偏移 `normalized * -14.4f`、升降 39.4m 等），保证观感、耗时、能耗一致。
- 渲染：在 `ShipRenderersOnTick` postfix 里写 `hub.shipRenderers[slot].SetPose(...)`、`anim.z / w`（起降与翘曲动画）、`gid = hub.gid`，并 `renderShipCount = max(原值, 最大已用槽 + 1)`；星图模式同时写 `shipUIRenderers[slot].SetPose(...)`。
- 能量与翘曲器：派发时按 `CalcTripEnergyCost` 预扣（默认需求站付，可配母港 / 均摊）；翘曲器沿用原版规则（跨 `warpEnableDist` 且已解锁曲率驱动才消耗，通常 2 个，起点付，不足可到站后从到访站 `warperCount` 补 1，对应原版 L2680–2688）；`warperNecessary` 为真且无翘曲器则不派。M3 可选"船自仓"：船自带 `warperCnt`，空闲归港时从母港 `warperCount / storage[1210]` 补满。

### 5.5 并发与锁

- 调度器在主线程（`GalacticTransport.GameTick` postfix），只读配对表 + 改待派队列 + 设置船的目标航段（持全局 fleet 锁），不直接改站点 storage。
- 船模拟在母港所在星球的 transport 线程（`ShipRenderersOnTick` postfix）；跨站库存读写沿用原版加锁顺序（先对方 `storage` 后本站），避免 AB-BA 死锁。
- 共享船不进 `workShipDatas` ⇒ 原版 `InternalTickRemote` 对它们零参与，不存在两边互抢状态的问题。

### 5.6 模式开关（BepInEx cfg）

- `SharedFleetOnly`（纯净模式，推荐默认）：所有星际站禁止原版自派，运输完全由共享船队承担；玩家只需往母港塞船 + 供能 + 供翘曲器。
- `Hybrid`：原版站队照常，共享船队作为增量运力。
- 每座母港独立开关；母港列表按存档存 DSPModSave。

---

## 6. Harmony 挂点清单（均已核对签名）

| # | 目标 | 时机 | 用途 |
|---|---|---|---|
| 1 | `StationComponent.DetermineDispatch` | prefix | 母港 / 纯净模式下 return false 跳过原版自派；否则放行 |
| 2 | `StationComponent.ShipRenderersOnTick(AstroData[] astroPoses, ref VectorLF3 rPos, ref Quaternion rRot)` | postfix | 母港专属 tick：收编 lazy 分配的空闲船位、推进本港共享船航段、覆盖渲染数据与 `renderShipCount` |
| 3 | `GalacticTransport.GameTick(long)` | postfix | 主线程跑 Fleet 调度器（每 30 tick 结算指派） |
| 4 | `PlanetTransport.TakeBackItems_Station / TryTakeBackItems_Station / ThrowItems_Station / ClearItems_Station` | prefix + postfix | 母港被取回 / 清空 / 丢弃时，把共享船（含飞行中）退还 5002 或迁移，避免凭空消失 / 复制 |
| 5 | `PlanetTransport.RemoveStationComponent` / `GalacticTransport.RemoveStationComponent` | postfix | 母港失效时迁移或退还船队并清理引用 |
| 6 | `PlanetFactory.EntityFastFillIn` / `EntityAutoReplenishIfNeeded` / `StationAutoReplenishIfNeeded` | prefix / postfix | 母港的塞船入口改用 mod 容量核算，避免超员与计数错位 |
| 7 | （可选 UI）`UIStationWindow` / `UIControlPanelStationInspector` | postfix | 站点面板加"设为母港 / 船队"按钮与船队状态面板 |

> 不需要 patch `StationComponent.Export / Import`：用 DSPModSave 存 mod 自己的状态。
> 不 patch `InternalTickRemote` 本体——这是控制回归风险的关键。

---

## 7. 风险与缓解

| 风险 | 等级 | 说明 | 缓解 |
|---|---|---|---|
| 游戏更新改内部实现 | 高 | 0.10.x 迭代快，字段改名 / 方法改签名都出现过；本 mod 深度依赖船位字段与状态机语义 | 只 Harmony 公开稳定方法；字段访问集中在 `GameRefs` 一层；公式抄进自己代码而非反射调原版方法；manifest 声明已验证版本 |
| 计数不自洽 → 面板 / 统计异常、幻影船 / 复制船 | 中高 | `idleShipCount / workShipCount` 被 UI、统计、自动补充、拆站返还引用 | 守住 §5.2 占位不变量；接管所有塞船 / 退船入口；每次变更打自检日志（不变量不成立即回滚） |
| 拆母港 / 蓝图重建 / 旧存档 | 中高 | 站点被 `Reset()` 或重建会清空船位状态 | 读档与 tick 双重校验；退船保底；母港有在飞船只时延迟拆除或自动切换母港 |
| 并发 / 死锁 | 中 | 多星球 transport tick 并行 | 调度只在主线程、模拟只在母港线程；锁顺序与原版一致；船状态只由母港线程写 |
| 视觉瑕疵 | 中 | 自模拟与原生不完全一致可能穿模 / 抖动 | 参数照抄原版；先做直线插值点亮管线，再逐项对齐升降 / 翘曲 / 对接动画 |
| 与其它物流类 mod 冲突 | 中 | 本机就装了 20+ mod，物流 / UI 类不少 | 不 patch `InternalTickRemote`；prefix 精确到母港站；cfg 可关；Hybrid 模式共存 |
| 卸载 mod 后共享船不可见 | 中 | 收编后的船不在原版计数里 | 提供"归还全部共享船"；文档写明先归还再卸载 |
| 性能 | 低 | 船数量百级；每 tick O(船数) 简单数学；调度 30 tick 一次 O(船×任务) | 可增量 / 分批结算，影响可忽略 |

---

## 8. 里程碑

| 里程碑 | 内容 | 验收标准 | 估算 |
|---|---|---|---|
| M0 骨架 | 装 .NET SDK；BepInEx 插件工程 + Harmony 初始化 + cfg + 日志 + `GameRefs`；ilspycmd 流程固化 | 进游戏日志能列出全部星际站与候选母港 | 0.5–1 人日 |
| M1 收编 | 母港标记；idle 船位收编；停靠渲染；归还 5002；占位不变量自检；三个塞船入口处理 | 塞进母港的船被稳定收编并停在船盘；拆港 / 取回 / 归还无丢失无复制 | 1–2 人日 |
| M2 首飞 | 航段状态机跑通：母港 → 任意供货站 → 任意需求站 → 返港；起降 / 巡航 / 翘曲 / 对接 / 装卸 / 能量翘曲器扣费 / DSPModSave | 纯净模式下一张星际网络由 10 艘共享船完整跑起来，库存与统计一致 | 3–5 人日 |
| M3 调度 | 任务去重与优先级；成本矩阵指派；任务链（不空返）；待命超时归港；多母港 | 与纯原版同规模对比：总运力 / 空驶率明显改善且无货损 | 2–3 人日 |
| M4 体验 | 母港按钮与船队面板（位置 / 任务 / 货物 / 翘曲器）；异常恢复；cfg 细化；常见 mod 回归 | 可日常游玩；异常场景（拆母港、旧档、卸载）均有清晰处理 | 2–4 人日 |

合计：**MVP（M0–M2）5–8 人日；完整版 10–16 人日**。

---

## 9. 关于"最优路径"的边界说明（先说清楚，避免预期错位）

- 戴森球里船速固定、直飞没有任何惩罚（距离越远只是时间线性变长 + 翘曲器 / 能量变贵），所以**多跳中转在时间上永远不优于直飞**；原版也没有"航路带宽"概念。
- 因此本 mod 的"最优路径"实际是：
  1. **全局船-任务指派**：在全部空闲 / 可接续共享船里，为每个运输任务选成本最低的船与取送顺序（少空驶、少翘曲、少能量、快周转）；
  2. **任务链**：船卸完货不空返，就地在需求站接下一单，或顺路取货再送（原版只有同站配对表内的有限接力）；
  3. 对比原版"船只能回自己站的配对表里找活"，这是本质提升。
- 若之后仍想做"图论意义上的多跳网络流 / 中转仓接力"（例如跨星系只走短跳规避翘曲），可作为调度器的策略插件扩展，无需再动底层；但收益存疑，不建议放进首版。

---

## 10. 需要拍板的点

1. **船位归属的展示**：收编后共享船不再出现在原版面板的"运输船数量"里；是接受（推荐，另给船队面板 / HUD），还是必须让原版面板数字保持可见（需要额外镜像逻辑）？
2. **能量 / 翘曲器付费方**：需求站（贴近原版）/ 母港 / 船自仓 + 归港补给——是否三种都做 cfg 选项？推荐默认"需求站付能量与翘曲器，母港可补"。
3. **默认模式**：首版默认纯净模式（关原版自派）还是混合模式？是否首版就支持多母港？
4. **卸载策略**：接受"先归还共享船再卸载 mod"吗？

---

## 附录：关键代码索引

| 主题 | 位置（v0.10.29） |
|---|---|
| 船位 / 位图 / 计数器 | `StationComponent.cs` L39–68, L1360–1412 |
| 船员配额 `deliveryShips` | `StationComponent.cs` L111, L297–298, L3384 |
| 派单 | `GalacticTransport.cs` L208–245；`StationComponent.cs` L3353–3890 |
| 航程能耗 | `StationComponent.cs` L3892–3909 |
| 飞行状态机 | `StationComponent.cs` L2024–2945（卸货 L2689–2717，装货 L2780–2810，回家卸货 L2117–2130） |
| 渲染同步 | `StationComponent.cs` L1414–1495, L2914–2935；`LogisticShipRenderer.cs` L105–135 |
| 订单 / 库存结构 | `StationStore.cs`、`RemoteLogisticOrder.cs`、`SupplyDemandPair.cs`、`ShipData.cs` |
| 塞船 / 退船 / 清空 | `PlanetFactory.cs` L12106, L12751, L12854；`PlanetTransport.cs` L475–646 |
| 多线程 transport tick | `GameLogic.cs` L4809（并行）、L949（单线程）、L1527（渲染更新） |
| 求解器可复用公式 | `CalcTripEnergyCost`、`CalcRemoteSingleTripTime`、`CalcArrivalRemainingTime`（`StationComponent.cs` L2962–3350） |
