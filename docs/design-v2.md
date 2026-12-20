# 货船共享 · 详细设计 v2

> 依据 2026-12-20 确认的五点需求修订。基准版本 DSP v0.10.29；证据见 `feasibility/货船共享-可行性评估.md`。

## 0. 已确认的需求（设计输入）

1. 原版面板的运输船数量保持可见；另做船队面板；母港提供"召回船"按钮。
1.5 每个运输站两个开关：
   - **船队共享**（share）：开 → 本站的运输船并入共享船队（本站成为母港）；关 → 按原版逻辑跑。
   - **接受共享船**（accept）：开 → 共享船队可以为本站的供应/需求任务服务；关 → 不接本站的单。
2. 船自带翘曲器库存：一次最多 2 个、每段需要翘曲的航程消耗 1 个；在停靠站按需补充（例如到站还剩 1 个、后面只需再翘 1 次就只取 1 个）；当前站没有翘曲器时，路线规划器把"顺路且有翘曲器的站"插进航线去补货。
3. 支持多个母港。
4. 接受"先归还共享船再卸载 mod"。
5. 任务优先级按 目标港稀缺度 × 满载可行性 × 距离 综合评分，并保证任何有需求的站不会长期分不到船（防饿死）。

---

## 1. 状态模型（比 v1 方案更简化）

### 1.1 站点开关
按 `gid`（附 `planetId` 校验）存 mod 状态：`{ Share, Accept }`。默认全关（与原版完全一致）。

- `Share=ON` 的站 = **母港**（可多个，每站 10 个船位），不再执行原版自派（`DetermineDispatch` 跳过）。
- 首次打开 `Share` 时自动打开 `Accept`（用户可再手动关掉）。
- `Share: ON → OFF`：立即撤销该站船队的全部任务，所有船（含在途）恢复为停靠本站船盘的待命状态，本站恢复原版派单。
- 任务可被共享船队服务的条件：**两端站都 `Accept=ON`**（共享船要能在 S 装货、在 D 卸货）。

### 1.2 船位与"原版可见"（关键技巧）

**共享船永远保留它在母港的原版 idle 位与计数**：

- 船停靠母港、在途、在异站待命、装货/卸货中——`idleShipIndices` 对应位始终为 1，`idleShipCount` 始终统计它。
- 出勤与否只存在于 mod 层的 `SharedShip.state`；在 `ShipRenderersOnTick` postfix 里覆盖该槽位的渲染姿态即可。
- 好处：
  - 原版全部槽位算术（`EntityFastFillIn`、`EntityAutoReplenishIfNeeded`、`StationAutoReplenishIfNeeded` 的 `len - idleCount - workCount`、`ShipRenderersOnTick` 的 `Assert.Zero`）**自动保持正确，无需 patch**；
  - 原版"取回 / 清空 / 丢弃"会把 `idleShipCount` 一次性按 5002 退还并清位——共享船随站一起退，不需要逐个 hook；
  - 原版面板"船数"读到的是真实总数。
- 面板显示修正（只改显示，不改计数）：`UIControlPanelStationInspector.UpdateDelivery` 与 `UIControlPanelStationEntry` 里的 `shipCountText`，对母港改为 `停靠待命数 / 总数`（"出勤中" = mod 层统计）；未开共享的站完全不动。
- 收编与释放同步：`ShipRenderersOnTick` postfix 里以 `idleShipIndices` 为唯一真相——位上无记录的槽 → 新建共享船（停靠待命）；记录在而位没了（退船/清空/切回原版）→ 删记录、取消任务（在途也从 mod 层消失，原版侧已是待命或已退还）。

### 1.3 共享船（SharedShip）
```
hubGid, slot(0..9)            // 归属母港与船位（渲染槽、船盘泊位）
state                         // DockAtHub / Flying / Docked(装卸/中转) 
curStationGid                 // 当前停靠站（DockAtHub/Flying 时为 0 或目标）
legs[]                        // 规划好的剩余航段（见 §3）
legIndex
pos(uPos), rot(uRot), speed, warpState   // 飞行模拟状态（仅 Flying 有效）
warperCnt (0..2)              // 船自负翘曲器库存
cargo { itemId, count, inc }  // 船载货物
taskId / 任务链               // 当前执行任务
idleSinceTick                 // 空船待命起始 tick（超时返港用）
recallFlag                    // 召回中（送完当前货即返港）
```

### 1.4 任务（Task）
候选来自 `remotePairs`（去重后的一条 供给站槽 → 需求站槽 边），运行时字段：
```
supplyGid, supplyIdx, demandGid, demandIdx, itemId
want            // 本轮可运量 = min(供给可用, 需求缺口, 单船最大载货)
reservedSupply / reservedDemand   // mod 已承诺未完成的量（派发即记账，取消即释放）
waitSinceTick   // 首次成为可执行任务的 tick（老化用）
assignedShip    // 空 = 待指派
```
预留口径沿用原版：供给可用 = `count - modReserved`；需求缺口 = `max - count - remoteOrder(原版) - modReservedIncoming`。

---

## 2. 站点开关 / 面板 / 交互

| 位置 | 元素 | 行为 |
|---|---|---|
| `UIControlPanelStationInspector` 运输设置区（`shipAutoReplenishButton` 同排/下方，克隆其按钮） | 「共享船队：开/关」 | 切换 `Share`；开时自动开 `Accept`；关闭时撤销任务、船回船盘 |
| 同上 | 「接受共享船：开/关」 | 切换 `Accept`（仅星际站显示） |
| 同上（`Share=ON` 时显示） | 「召回共享船」 | 所有在外的本站船：空船直接返港；载货船先完成当前送达再返港；清空其后续任务 |
| `UIStationWindow`（旧窗口） | 同上三按钮 | 同逻辑（M4 补齐，M1 先做 Inspector） |
| 全局热键（默认 F9，可配）+ 船队面板内按钮 | **船队面板** | 见下 |
| 母港站面板船数文本 | `待命数/总数` | 只读显示修正（出勤 = 总数 − 停靠待命） |

**船队面板（IMGUI，MVP 用 `OnGUI` 快速实现，后续可换皮）**：
- 全局摘要：共享船总数 / 停靠待命 / 出勤 / 待命任务数 / 因能量·翘曲·距离·无船被拒计数。
- 船列表：编号(母港+槽)、状态（停靠/飞往X/装货/卸货/返港/召回中）、位置、货物与数量、翘曲器、当前任务/下一停靠。
- 任务列表：S→D、物品、待运/已预留、评分（稀缺、满载、距离分项）、等待时长。
- 按钮：「全部召回」。

---

## 3. 航段规划与翘曲器（需求 2）

### 3.1 规则
- 船自负 `warperCnt`（0..2）。一段航程若距离 ≥ `warpEnableDist` 且已解锁曲率驱动（`history.logisticShipWarpDrive`）→ 可选翘曲：消耗 1 个、速度按原版曲线；没有翘曲器则只能亚光速（很慢，除非 `warperNecessary=false` 且任务不值得等）。
- **补给规则**：每次在站停靠（装/卸/中转/待命）时，看规划中从本站起的后续航段里"还需要翘曲的次数" `k`：
  `目标库存 = min(2, k)`；若 `warperCnt < 目标库存` 且本站 `warperCount > 0` → 取 `min(缺额, 站库存)`，`station.warperCount -= n`（等价于原版船到站拿翘曲器，见 L2680–2688）。
  - 用户例：B 取 2 → 翘到 C 剩 1；C→D 需翘 → 只缺 1，C 有就补 1；C 没有 → 去顺路有翘曲器的 E，C→E 不需翘则到 E 还剩 1，此时只需再取 1。
- **取用范围**：默认只从 `Accept=ON` 的站（网络成员）取；cfg 可放开为任意星际站。
- `warperNecessary=true` 且后续没有可翘的航段、也没有可达补货站 → 该任务当前不可执行（记入"被拒"）。

### 3.2 规划算法（带翘曲器状态的扩展图最短路）
- 必停序列：`当前位置 → S(装货) → D(卸货) → [下一任务 S' → D' …] → 待命/返港`。
- 扩展图节点 `(station gid, w)`，w∈{0,1,2}；边 = 直飞并做"到达后补给"转移；飞行代价（时间为主，能量/翘曲为罚项）：
  - 可翘：`t_warp(d)`（复刻原版加速/翘曲巡航曲线，`CalcRemoteSingleTripTime` 等价物），消耗 1 warper；
  - 不可翘：`t_sail(d)`（亚光速直飞，很慢）；能量 = `CalcTripEnergyCost(d, speed, canWarp)`。
- 在必停点之间允许插入 0..2 个补给站（枚举或用 Dijkstra 在扩展图上自然得到）：选择 `时间增量 + λ·能量增量` 最小的补给站；**不会为了翘曲器绕远路**（绕行惩罚随绕路增大，只有"顺路"或在节省总时间/能量时才插入）。
- 船在途中也可以重新规划（每到达一个停靠点重算；未起飞前每轮调度可重算）。
- 简化实现：先实现"必停点之间 0/1 个补给点"的枚举（候选 = 有 `warperCount>0` 且 `Accept` 的站，按绕路增量排序取前 N 个），同时保留扩展图接口；两者等价（w 状态最多补 2 次，枚举已覆盖）。

---

## 4. 调度：评分、指派与防饿死（需求 5）

每 30 tick（可配）一轮，主线程：

1. **收集任务**：遍历 `Accept=ON` 站点的 `remotePairs` → 去重 → 供需两端都 `Accept` → 计算 `want` > 0 → 合并/维护 Task 表；不可执行的旧任务保留 `waitSinceTick`。
2. **评分**（每任务）：
   ```
   Need  = (max - count) / max                     // 目标港该货物稀缺度 (0..1]，越缺越高
   Fill  = min(cap, 可供量, 缺口) / cap             // 满载可行性，cap = 当前可用最大单船载货
   Dist  = 1 / (1 + d / D0)                         // 距离衰减（D0 可配，默认同星系尺度）
   base  = wN * Need + wF * Fill + wD * Dist        // 默认 wN=0.5, wF=0.3, wD=0.2
   score = base * (1 + waitTicks / T_aging)         // 老化：等待越久加分越高
   ```
   评分只决定**顺序**；能否被服务由后续防饿死规则兜底。
3. **指派顺序**：按 score 降序遍历任务；对每个任务，在"空闲船"里选**到位代价最低**的船（到位代价 = 从船当前位置到 S 的规划时间 + 载货段代价；同代价取最近），并调用 §3 规划整条航段；规划失败（无翘曲/超 `tripRangeShips`/能量不足）→ 跳过该船试下一艘，全失败则任务保持排队并记录原因。
4. **防饿死三条**（"不能出现有的地方没船运"）：
   - **老化**：`waitTicks` 线性放大分数，久等任务迟早超过新任务。
   - **保底**：每站维护 `lastServedTick`；某站有可执行缺口且 `now - lastServedTick > T_starve`（默认 1800 tick）→ 该站任务进入"保底队列"，本轮最优先指派（即使分数不是最高）；若当前无空闲船，则为其**预留**下一艘回港/完成任务的船（预约制）。
   - **每站配额**：单轮内同一需求站最多分到 `max(1, floor(空闲船数 × capRatio))` 艘（默认 capRatio 0.5），防止高分站一轮吃光。
5. **指派后**：写任务预留、生成船 leg 序列；船立即转入 Flying（从当前位置/泊位起飞）。
6. **待命与归港**：任务完成后的船在 D 站停靠待命（`idleSinceTick`）；下一轮若被指派则直接从 D 起飞（任务链）；连续空闲超过 `idleReturnTicks`（默认 600 tick）或收到召回 → 规划返港航段。
7. **能量**：每段起飞时按 `CalcTripEnergyCost(段距离, 当前船速, 是否翘曲)` 从付费方扣：默认需求站（与原版 demand 船一致）；不足则该任务本轮不派（记账"能量不足"）。cfg 可选母港付 / 均摊。

---

## 5. 飞行模拟（mod 自管，沿用 v1 §5.4）

- 每 tick 在母港的 `ShipRenderersOnTick` postfix 里推进该母港全部共享船：`Dock → Ascend(25m) → Cruise(加速/对准) → Warp(按原版 warpState 曲线) → Decel → Dock 对接`。
- 坐标：`astroPoses[hub.planetId]` 作为 home 参考；目标行星 `astroPoses[leg.targetPlanet]`；起飞点 `hub.shipDiskPos[slot]`，对接点 `target.shipDockPos/shipDockRot`（尾段偏移 `-14.4f`、升降 `39.4f` 等原版常量照抄）。
- 渲染：写 `hub.shipRenderers[slot]`（`SetPose` + `anim.z` 升降 / `anim.w` 翘曲 + `gid`），星图写 `hub.shipUIRenderers[slot]`；原版 `renderShipCount` 因 idle 位仍在已覆盖该槽。停靠母港待命时不覆盖（原版已画在船盘）。
- 停靠异站：同样只用母港的渲染槽；物理位置 = 目标站 `shipDockPos` 附近；装/卸货持 `lock(target.storage)` 按 §1.4 口径结算并更新 `remoteOrder` 与 `TrafficStatistics`（`RegisterPlanetInputStat` 等，仿原版）。
- 装卸：到站对接 → 装货（S 槽 `count -= n`、`inc` 按比例）→ 起飞；到 D → `storage[demandIdx].count += n`、`remoteOrder -= 已订`、统计 → 任务完成。

---

## 6. 存档（DSPModSave，`IModCanSave`）

`Export/Import`：`version` + 站点开关表 + 共享船表（含在途位置/航段/货物/翘曲器/idle/recall）+ 任务预留表。
读档后重建：按 `hubGid` 找站，校验 `idleShipIndices`：
- 存档无记录但站开着共享 → 所有 idle 位收编为停靠待命；
- 记录槽位与现位不符 → 以现位为准（多余的船丢弃记录、缺记录的吸收）；
- 船所在站 gid 失效、任务两端站失效 → 该船取消任务原地待命/返港，任务释放预留。
`Share: ON → OFF` 与卸载前：提供"归还全部共享船"= 把每个母港的 `idleShipCount` 置 0（船已全额计入）并清空船队表 → 原版照常退 5002。

---

## 7. 挂点清单（修订）

| 目标 | 时机 | 用途 |
|---|---|---|
| `StationComponent.DetermineDispatch` | prefix | `Share=ON` 的站 return false（不原版自派） |
| `StationComponent.ShipRenderersOnTick` | postfix | 母港：收编/释放同步（以 idle 位为真相）、推进共享船、覆盖渲染、写 UI 状态 |
| `GalacticTransport.GameTick` | postfix | 主线程调度器（任务评分/指派/规划/预留/老化/保底）、召回处理 |
| `GalacticTransport.RemoveStationComponent`（及 `PlanetTransport.RemoveStationComponent`） | postfix | 母港被拆：船（含在途）退 5002 给玩家/释放任务；普通站被拆：释放其任务与预留 |
| `UIControlPanelStationInspector._OnCreate` | postfix | 克隆按钮：共享船队 / 接受共享船 / 召回共享船 |
| `UIControlPanelStationInspector.UpdateDelivery` | postfix | 船只数量显示改为 待命/总数；按钮显隐与高亮/文案 |
| `UIControlPanelStationEntry`（列表条目刷新，含船数文本） | postfix | 同步显示口径 |
| `UIStationWindow`（旧窗口） | postfix | M4 补齐同样的按钮与文本 |
| （不再需要）`PlanetFactory.EntityFastFillIn / EntityAutoReplenishIfNeeded / StationAutoReplenishIfNeeded`、`PlanetTransport.TakeBack/Clear/Throw` | — | 因 idle 位保留方案，原版算术自然正确；取回/清空/丢弃由 `ShipRenderersOnTick` 同步点自动感知 |
| （不 patch）`InternalTickRemote` / `Export/Import` | — | 复用公式、DSPModSave 自存 |

---

## 8. 里程碑（修订）

| 阶段 | 内容 | 验收 |
|---|---|---|
| M0 | SDK + 工程骨架 + cfg + 日志 + 反射访问层 | 构建出 DLL，进游戏日志列出星际站与开关状态 |
| M1 | 开关数据（暂用 cfg/热键）、收编同步、停靠渲染、原版面板船数显示、召回、取回/清空兼容 | 进游戏开开关：船被收编、数量显示正确；取回/清空/关开关均无丢失无复制 |
| M2 | 航段规划（含翘曲器补给）、飞行模拟、装卸结算、能量扣费、DSPModSave | 两站间 + 需要中转补给翘曲器的任务整条跑通，存档读档续飞 |
| M3 | 调度评分、多母港、任务链、防饿死、召回策略 | 多站网络挂机稳定，无饿死站，面板数字与库存一致 |
| M4 | 站点面板按钮（Inspector + 旧窗口）、船队面板、异常兜底、cfg 细化 | 全流程可日常使用 |

估算：MVP(M0–M2) ≈ 6–9 人日；完整版 ≈ 11–17 人日。

---

## 9. 实现备注（v0.3.0 实际落地与设计的差异）

源码：`mod/FleetShare/`（`src/Plugin.cs`、`State.cs`、`FleetManager.cs`、`RoutePlanner.cs`、`ShipSim.cs`、`FleetPanel.cs`、`Patches.cs`）。

1. **站点开关位置**：v0.3.1 起在两种站点窗口（旧 `UIStationWindow` 与控制面板 `UIControlPanelStationInspector`）上方贴一条 IMGUI 操作条（`StationOverlay.cs`）：`共享: 开/关`、`接受共享: 开/关`、`召回船` 与在途数；开关同时保留在船队面板（F9）的「站点开关」页。操作条按窗口 `RectTransform` 的实时屏幕矩形定位（上方放不下则放下方），未向原版 uGUI 层级注入控件。原版船数文本在两种窗口里都修正为「停靠待命/总数」（patch `UpdateDelivery` 与 `UIStationWindow._OnUpdate`）。
2. **空闲位保留方案已落地**：`ShipRenderersOnTick` postfix 以 `idleShipIndices` 为唯一真相做收编/释放；未 patch 任何塞船/退船/拆站返还方法；`planetId` 参与配置校验防止 gid 复用。
3. **能量付费**：任务航段（含任务路线中的翘曲器补给停靠）统一由**需求站**的 `energy` 支付；返港、闲置归港航段由**母港**支付。能量不足时任务不派/返港推迟。
4. **翘曲器**：船自负 0–2 个；规划器输出每个航段的 `RefillBefore`（起飞前在本站从 `warperCount` 取几个）；到达补给站不装卸货，只补翘曲器；全局默认只从 `Share` 或 `Accept` 的星际站取（`AllowAnyStationRefill=true` 可放开到任意星际站）。多船同一轮引用同一份库存时，后执行的船可能少拿，自动降级为亚光速继续飞（不会卡死）。
5. **任务余量口径**：`Remaining = max(0, min(供给现存 − 承诺未装, 需求缺口 − 承诺未装 − 在途))`，每轮 `BuildTasks` 重算，指派后立即扣减。
6. **评分公式实际参数**：`base = 0.5×稀缺度 + 0.3×满载可行性 + 0.2×距离因子`，`score = base × (1 + 1.5×等待/StarveThresholdTicks)`；距离因子 = `1/(1 + 距离/DistanceScale)`（默认 5,000,000）；单轮每需求站配额 = `max(1, 空闲船数/2)`，单轮最多指派 32 艘，单船评估用“到位时间粗排前 8 艘”再精确规划（带 `(起点站, 翘曲器数, 供, 需, 母港)` 计划缓存）。
7. **配置项（BepInEx cfg，`workbuddy.dsp.fleetshare.cfg`）**：`UI/FleetPanelHotkey=F9`、`Diagnostics/DumpStationsHotkey=F8`、`Dispatch/SchedulerIntervalTicks=30`、`Dispatch/IdleReturnTicks=600`、`Dispatch/StarveThresholdTicks=1800`、`Dispatch/DistanceScale=5000000`、`Warper/ShipWarperCapacity=2`、`Warper/AllowAnyStationRefill=false`。
8. **未实现/留待实机打磨**：`UIControlPanelStationEntry` 列表船数口径（仍显示原版总数）；船体飞行/对接动画为解析近似（位置=对接点线性插值 + 25m 升降；对接姿态复用原版 dock 旋转）；`routePriority` 仅通过原版 `remotePairs` 配对表间接生效；统计面板未记入 mod 的装卸（库存本身正确）；站点窗口操作条为 IMGUI 贴条（非原版 uGUI 控件），窗口贴近屏幕边缘时可能遮挡少量内容。
9. **v0.3.2 轨迹连续性修正**：`DockRef` 统一各站停靠姿态——母港（`st.gid == ship.HubGid`）用船盘环形泊位 `shipDiskPos[slot] / shipDiskRot[slot]`（与原件 idle 渲染一致）；外站用对接点法线悬停位 `shipDockPos + normalize*(−14.4 + 7.27 + (slot%10)*0.9)`（与到达后 `WriteDockPose` 一致）。飞行路径改为：停靠姿态 →（0.5s）沿外法线升 25m → 两端“停靠位 + 25m 外法线”之间线性插值巡航 →（0.5s）沿外法线降回停靠姿态；朝向在起飞/降落前 0.5s 用 Slerp 与泊位朝向过渡。修复了“母港→首站”的瞬移（旧版起点用对接点而非船盘位、以及 25m 升降与巡航端点不衔接）。
