using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace FleetShare
{
    public static class FleetLog
    {
        private static readonly HashSet<string> _seen = new HashSet<string>();

        public static void Info(string msg)
        {
            if (FleetSharePlugin.Log != null) FleetSharePlugin.Log.LogInfo("[Fleet] " + msg);
        }

        public static void Err(string where, Exception e)
        {
            if (FleetSharePlugin.Log == null) return;
            if (_seen.Add(where + "|" + e.GetType().Name + "|" + e.Message))
                FleetSharePlugin.Log.LogError("[Fleet:" + where + "] " + e);
            else
                FleetSharePlugin.Log.LogDebug("[Fleet:" + where + "] " + e.Message);
        }

        public static void ErrOnce(string key, string msg)
        {
            if (FleetSharePlugin.Log == null) return;
            if (_seen.Add("msg:" + key)) FleetSharePlugin.Log.LogWarning("[Fleet] " + msg);
        }
    }

    /// <summary>共享船队全局状态 + 主线程调度器。</summary>
    public static class FleetManager
    {
        public static readonly object Lock = new object();
        public static readonly Dictionary<int, StationCfg> Configs = new Dictionary<int, StationCfg>();
        public static readonly List<SharedShip> Ships = new List<SharedShip>();
        public static readonly Dictionary<long, TaskRec> Tasks = new Dictionary<long, TaskRec>();

        public static long CurrentTick;

        // 每轮调度临时数据
        private static readonly List<StationComponent> RefillCache = new List<StationComponent>();
        private static bool _refillCacheValid;
        private static readonly Dictionary<(int, int, int, int, int), RoutePlan> PlanCache = new Dictionary<(int, int, int, int, int), RoutePlan>();
        private static readonly List<SharedShip> _idleBuf = new List<SharedShip>();
        private static readonly List<TaskRec> _pendingBuf = new List<TaskRec>();
        private static readonly List<Cand> _candBuf = new List<Cand>();

        private struct Cand { public SharedShip ship; public double quick; }

        // ---------------- 配置 / 策略 ----------------
        public static int WarperCap
        {
            get
            {
                int c = FleetSharePlugin.WarperRefillMax != null ? FleetSharePlugin.WarperRefillMax.Value : 2;
                if (c < 1) c = 1;
                if (c > 2) c = 2;
                return c;
            }
        }

        public static bool AllowAnyRefill
        {
            get { return FleetSharePlugin.AllowAnyStationRefill != null && FleetSharePlugin.AllowAnyStationRefill.Value; }
        }

        public static double DistScale
        {
            get { double v = FleetSharePlugin.DistScale != null ? FleetSharePlugin.DistScale.Value : 5000000.0; return v > 1.0 ? v : 5000000.0; }
        }

        // ---------------- 基础查询 ----------------
        public static StationComponent GetStation(int gid)
        {
            try
            {
                GameData data = GameMain.data;
                if (data == null || data.galacticTransport == null) return null;
                GalacticTransport gt = data.galacticTransport;
                StationComponent[] pool = gt.stationPool;
                if (pool == null || gid <= 0 || gid >= pool.Length) return null;
                StationComponent st = pool[gid];
                if (st == null || st.gid != gid || st.id <= 0) return null;
                return st;
            }
            catch { return null; }
        }

        public static bool IsStellarUsable(StationComponent st)
        {
            return st != null && st.id > 0 && st.isStellar && !st.isCollector && !st.isVeinCollector && st.workShipDatas != null;
        }

        public static bool CanRefillAt(StationComponent st)
        {
            if (st == null || st.id <= 0 || !st.isStellar) return false;
            if (AllowAnyRefill) return true;
            return IsShareOn(st) || IsAcceptOn(st);
        }

        public static double DistPlanets(int planetA, int planetB)
        {
            if (planetA == planetB) return 0.0;
            GameData data = GameMain.data;
            if (data == null || data.galaxy == null || data.galaxy.astrosData == null) return 0.0;
            AstroData[] astro = data.galaxy.astrosData;
            if (planetA < 0 || planetA >= astro.Length || planetB < 0 || planetB >= astro.Length) return 0.0;
            AstroData a = astro[planetA];
            AstroData b = astro[planetB];
            VectorLF3 d = a.uPos - b.uPos;
            return d.magnitude + (double)a.uRadius + (double)b.uRadius;
        }

        // ---------------- 站点开关 ----------------
        private static StationCfg EnsureCfgLocked(StationComponent st)
        {
            StationCfg c;
            if (!Configs.TryGetValue(st.gid, out c) || c.PlanetId != st.planetId)
            {
                c = new StationCfg { PlanetId = st.planetId };
                Configs[st.gid] = c;
            }
            return c;
        }

        public static bool IsShareOn(StationComponent st)
        {
            if (st == null) return false;
            lock (Lock)
            {
                StationCfg c;
                return Configs.TryGetValue(st.gid, out c) && c.PlanetId == st.planetId && c.Share;
            }
        }

        public static bool IsAcceptOn(StationComponent st)
        {
            if (st == null) return false;
            lock (Lock)
            {
                StationCfg c;
                return Configs.TryGetValue(st.gid, out c) && c.PlanetId == st.planetId && c.Accept;
            }
        }

        public static void SetShare(StationComponent st, bool on)
        {
            if (!IsStellarUsable(st)) return;
            lock (Lock)
            {
                // 先清掉可能残留的旧 planetId 配置
                StationCfg stale;
                if (Configs.TryGetValue(st.gid, out stale) && stale.PlanetId != st.planetId) Configs.Remove(st.gid);
                StationCfg c = EnsureCfgLocked(st);
                if (on)
                {
                    c.Share = true;
                    c.Accept = true; // 首次开共享默认接受共享船，可再手动关
                    _refillCacheValid = false;
                    PlanCache.Clear();
                }
                else if (c.Share)
                {
                    c.Share = false;
                    ReleaseHubLocked(st.gid);
                    _refillCacheValid = false;
                    PlanCache.Clear();
                }
                if (!c.Share && !c.Accept) Configs.Remove(st.gid);
            }
        }

        public static void SetAccept(StationComponent st, bool on)
        {
            if (!IsStellarUsable(st)) return;
            lock (Lock)
            {
                StationCfg stale;
                if (Configs.TryGetValue(st.gid, out stale) && stale.PlanetId != st.planetId) Configs.Remove(st.gid);
                StationCfg c = EnsureCfgLocked(st);
                c.Accept = on;
                if (!c.Share && !c.Accept) Configs.Remove(st.gid);
                _refillCacheValid = false;
                PlanCache.Clear();
            }
        }

        public static void RecallHub(int hubGid)
        {
            lock (Lock)
            {
                for (int i = 0; i < Ships.Count; i++)
                {
                    SharedShip s = Ships[i];
                    if (s.HubGid == hubGid) s.Recall = true;
                }
            }
        }

        public static void RecallAll()
        {
            lock (Lock) { for (int i = 0; i < Ships.Count; i++) Ships[i].Recall = true; }
        }

        /// <summary>归还全部共享船（5002）给玩家并关闭所有共享开关；同时取消全部任务。用于卸载前/收尾。</summary>
        public static void ReturnAllToPlayer()
        {
            lock (Lock)
            {
                List<int> gids = new List<int>(Configs.Keys);
                foreach (int gid in gids)
                {
                    StationCfg c = Configs[gid];
                    if (c.Share)
                    {
                        StationComponent st = GetStation(gid);
                        if (st != null && st.idleShipCount > 0)
                        {
                            int n = st.idleShipCount;
                            try { GameMain.mainPlayer.TryAddItemToPackage(5002, n, 0, true, st.entityId); } catch (Exception e) { FleetLog.Err("ReturnAllToPlayer", e); }
                            st.idleShipCount = 0; // 位图由原版 ShipRenderersOnTick 懒清理
                        }
                    }
                    c.Share = false;
                }
                Configs.Clear();
                Ships.Clear();
                Tasks.Clear();
                PlanCache.Clear();
                RefillCache.Clear();
                _refillCacheValid = false;
                FleetLog.Info("已归还全部共享船（5002）给玩家并清空船队/任务。");
            }
        }

        public static int CountAwayLocked(int hubGid)
        {
            int n = 0;
            for (int i = 0; i < Ships.Count; i++)
            {
                SharedShip s = Ships[i];
                if (s.HubGid != hubGid) continue;
                if (s.Flying || s.StationGid != hubGid) n++;
            }
            return n;
        }

        private static void ReleaseHubLocked(int hubGid)
        {
            for (int i = Ships.Count - 1; i >= 0; i--)
            {
                SharedShip s = Ships[i];
                if (s.HubGid != hubGid) continue;
                DetachTaskLocked(s);
                Ships.RemoveAt(i);
            }
            // 任务表中属于该站的引用（安全起见再清扫一遍）
            PurgeTasksUsingStationLocked(hubGid);
        }

        private static void PurgeTasksUsingStationLocked(int gid)
        {
            List<long> drop = null;
            foreach (KeyValuePair<long, TaskRec> kv in Tasks)
            {
                TaskRec t = kv.Value;
                if (t.SupplyGid != gid && t.DemandGid != gid) continue;
                if (drop == null) drop = new List<long>();
                drop.Add(kv.Key);
            }
            if (drop == null) return;
            for (int i = 0; i < drop.Count; i++)
            {
                TaskRec t;
                if (!Tasks.TryGetValue(drop[i], out t)) continue;
                if (t.AssignedShipId != 0)
                {
                    SharedShip s = FindShipLocked(t.AssignedShipId);
                    if (s != null) { s.TaskKey = 0; s.ClaimCount = 0; }
                }
                Tasks.Remove(drop[i]);
            }
        }

        // ---------------- 船查询 / 生命周期 ----------------
        public static SharedShip FindShipLocked(int shipId)
        {
            for (int i = 0; i < Ships.Count; i++) if (Ships[i].Id == shipId) return Ships[i];
            return null;
        }

        private static SharedShip FindShipLocked(int hubGid, int slot)
        {
            for (int i = 0; i < Ships.Count; i++)
            {
                SharedShip s = Ships[i];
                if (s.HubGid == hubGid && s.Slot == slot) return s;
            }
            return null;
        }

        /// <summary>任务脱钩：释放承诺并把船清成无任务状态（不改变船位置/腿，除非调用方处理）。</summary>
        public static void DetachTaskLocked(SharedShip s)
        {
            long key = s.TaskKey;
            if (key != 0)
            {
                TaskRec t;
                if (Tasks.TryGetValue(key, out t))
                {
                    if (t.AssignedShipId == s.Id) t.AssignedShipId = 0;
                    t.ReservedOut = 0;
                    t.ReservedIn = 0;
                    CleanupTaskLocked(t);
                }
            }
            s.TaskKey = 0;
            s.ClaimCount = 0;
            s.CargoItem = 0;
            s.CargoCount = 0;
            s.CargoInc = 0;
        }

        public static void CleanupTaskLocked(TaskRec t)
        {
            if (t.AssignedShipId == 0 && t.ReservedOut <= 0 && t.ReservedIn <= 0) Tasks.Remove(t.Key);
        }

        /// <summary>每 tick（母港 transport 线程）调用：同步收编/释放 + 推进船只模拟与渲染。</summary>
        public static void HubTick(StationComponent hub)
        {
            if (hub == null || hub.workShipDatas == null) return;
            lock (Lock)
            {
                if (!IsShareOn(hub)) return;
                SyncHubLocked(hub);
                ShipSim.TickHubLocked(hub, CurrentTick);
            }
        }

        private static void SyncHubLocked(StationComponent hub)
        {
            int slots = hub.workShipDatas != null ? hub.workShipDatas.Length : 0;
            if (slots > 64) slots = 64; // 位图是 ulong（原版星际站 10 个船位）
            ulong bits = hub.idleShipIndices;

            // 1) 位图里没有的 → 释放（原版取回/清空/关闭共享后由原版清位）
            for (int i = Ships.Count - 1; i >= 0; i--)
            {
                SharedShip s = Ships[i];
                if (s.HubGid != hub.gid) continue;
                bool present = s.Slot >= 0 && s.Slot < slots && ((bits >> s.Slot) & 1UL) != 0UL;
                if (!present)
                {
                    DetachTaskLocked(s);
                    Ships.RemoveAt(i);
                }
            }

            // 2) 位图里有、但还没登记的 → 收编为停靠母港待命
            for (int slot = 0; slot < slots; slot++)
            {
                if (((bits >> slot) & 1UL) == 0UL) continue;
                if (FindShipLocked(hub.gid, slot) != null) continue;
                SharedShip s = new SharedShip();
                s.HubGid = hub.gid;
                s.Slot = slot;
                s.Flying = false;
                s.StationGid = hub.gid;
                s.IdleSinceTick = CurrentTick;
                Ships.Add(s);
            }
        }

        public static void OnStationRemoved(int gid)
        {
            try
            {
                lock (Lock)
                {
                    Configs.Remove(gid);
                    for (int i = Ships.Count - 1; i >= 0; i--)
                    {
                        SharedShip s = Ships[i];
                        if (s.HubGid != gid) continue;
                        DetachTaskLocked(s);
                        Ships.RemoveAt(i);
                    }
                    PurgeTasksUsingStationLocked(gid);
                    PlanCache.Clear();
                    _refillCacheValid = false;
                }
            }
            catch (Exception e) { FleetLog.Err("OnStationRemoved", e); }
        }

        // ---------------- 主线程调度 ----------------
        public static void OnGalacticTick(long time)
        {
            try
            {
                CurrentTick = time;
                int interval = FleetSharePlugin.SchedulerIntervalTicks != null ? FleetSharePlugin.SchedulerIntervalTicks.Value : 30;
                if (interval < 1) interval = 1;
                if ((time % interval) != 0L) return;
                Schedule(time);
            }
            catch (Exception e) { FleetLog.Err("OnGalacticTick", e); }
        }

        public static List<StationComponent> CollectRefillStations()
        {
            if (_refillCacheValid) return RefillCache;
            RefillCache.Clear();
            GameData data = GameMain.data;
            if (data != null && data.galacticTransport != null && data.galacticTransport.stationPool != null)
            {
                GalacticTransport gt = data.galacticTransport;
                StationComponent[] pool = gt.stationPool;
                int cursor = Math.Min(gt.stationCursor, pool.Length);
                for (int gid = 1; gid < cursor; gid++)
                {
                    StationComponent st = pool[gid];
                    if (st == null || st.gid != gid || st.id <= 0) continue;
                    if (!st.isStellar || st.isCollector || st.isVeinCollector) continue;
                    if (st.warperCount <= 0) continue;
                    if (!CanRefillAt(st)) continue;
                    RefillCache.Add(st);
                }
            }
            _refillCacheValid = true;
            return RefillCache;
        }

        private static void Schedule(long now)
        {
            lock (Lock)
            {
                _refillCacheValid = false;
                PlanCache.Clear();

                // 1) 清理失效母港/站点
                for (int i = Ships.Count - 1; i >= 0; i--)
                {
                    SharedShip s = Ships[i];
                    StationComponent hub = GetStation(s.HubGid);
                    if (hub == null || !IsShareOn(hub) || !IsStellarUsable(hub))
                    {
                        DetachTaskLocked(s);
                        Ships.RemoveAt(i);
                    }
                }

                // 2) 收集/更新任务
                BuildTasksLocked(now);

                // 3) 召回：空载任务直接撤销（在飞则到站后停靠待命）
                for (int i = 0; i < Ships.Count; i++)
                {
                    SharedShip s = Ships[i];
                    if (s.Recall && s.TaskKey != 0 && s.CargoCount == 0)
                    {
                        DetachTaskLocked(s);
                        if (!s.Flying) { s.Legs.Clear(); s.LegIndex = 0; s.IdleSinceTick = now; }
                    }
                }

                // 4) 闲置超时 / 召回 → 返港
                HandleIdleReturnLocked(now);

                // 5) 指派任务
                AssignTasksLocked(now);
            }
        }

        private static long MakeTaskKey(int supplyGid, int supplyIdx, int demandGid, int demandIdx)
        {
            return (long)supplyGid | ((long)demandGid << 16) | ((long)(supplyIdx & 0x3F) << 32) | ((long)(demandIdx & 0x3F) << 40);
        }

        private static void BuildTasksLocked(long now)
        {
            GameData data = GameMain.data;
            if (data == null || data.galacticTransport == null || data.galacticTransport.stationPool == null) return;
            GameHistoryData hist = GameMain.history;
            if (hist == null) return;

            GalacticTransport gt = data.galacticTransport;
            StationComponent[] pool = gt.stationPool;
            int cursor = Math.Min(gt.stationCursor, pool.Length);
            int carryMax = Math.Max(1, hist.logisticShipCarries);
            double distScale = DistScale;
            int starveTicks = Math.Max(1, FleetSharePlugin.StarveThresholdTicks != null ? FleetSharePlugin.StarveThresholdTicks.Value : 1800);
            bool warpDrive = hist.logisticShipWarpDrive;
            float warpSpeed = hist.logisticShipWarpSpeedModified;

            HashSet<long> seen = new HashSet<long>();
            List<long> toDrop = null;

            for (int gid = 1; gid < cursor; gid++)
            {
                StationComponent st = pool[gid];
                if (st == null || st.gid != gid || st.id <= 0) continue;
                if (!st.isStellar || st.isCollector || st.isVeinCollector) continue;
                if (!IsAcceptOn(st)) continue;
                int[] offs = st.remotePairOffsets;
                SupplyDemandPair[] pairs = st.remotePairs;
                if (offs == null || pairs == null || offs.Length < 2) continue;

                for (int seg = 0; seg + 1 < offs.Length; seg++)
                {
                    int a = Math.Max(0, Math.Min(offs[seg], pairs.Length));
                    int b = Math.Max(a, Math.Min(offs[seg + 1], pairs.Length));
                    for (int p = a; p < b; p++)
                    {
                        SupplyDemandPair pair = pairs[p];
                        long key = MakeTaskKey(pair.supplyId, pair.supplyIndex, pair.demandId, pair.demandIndex);
                        if (!seen.Add(key)) continue;

                        StationComponent sup = GetStation(pair.supplyId);
                        StationComponent dem = GetStation(pair.demandId);
                        if (sup == null || dem == null || sup == dem) continue;
                        if (!sup.isStellar || !dem.isStellar || sup.isCollector || sup.isVeinCollector || dem.isCollector || dem.isVeinCollector) continue;
                        if (!IsAcceptOn(sup) || !IsAcceptOn(dem)) continue;
                        if (pair.supplyIndex < 0 || pair.supplyIndex >= sup.storage.Length) continue;
                        if (pair.demandIndex < 0 || pair.demandIndex >= dem.storage.Length) continue;

                        int itemId = 0;
                        int rawSupply = 0;
                        lock (sup.storage)
                        {
                            itemId = sup.storage[pair.supplyIndex].itemId;
                            if (itemId > 0) rawSupply = sup.storage[pair.supplyIndex].count;
                        }
                        if (itemId <= 0) continue;

                        int rawGap = 0;
                        int demMax = 0;
                        int demCount = 0;
                        lock (dem.storage)
                        {
                            if (dem.storage[pair.demandIndex].itemId == itemId)
                            {
                                demMax = dem.storage[pair.demandIndex].max;
                                demCount = dem.storage[pair.demandIndex].count;
                                rawGap = demMax - demCount - dem.storage[pair.demandIndex].remoteOrder;
                            }
                        }
                        if (demMax <= 0) continue;

                        int want = Math.Min(rawSupply, rawGap);
                        if (want < 0) want = 0;

                        TaskRec task;
                        if (!Tasks.TryGetValue(key, out task))
                        {
                            if (want <= 0) continue;
                            task = new TaskRec();
                            task.Key = key;
                            task.SupplyGid = pair.supplyId;
                            task.SupplyIdx = pair.supplyIndex;
                            task.DemandGid = pair.demandId;
                            task.DemandIdx = pair.demandIndex;
                            task.ItemId = itemId;
                            task.SinceTick = now;
                            Tasks[key] = task;
                        }

                        task.Want = want;
                        task.ItemId = itemId;

                        // 还能承诺多少：供给余量（扣未装船承诺）与需求缺口（扣未装+在途承诺）取小
                        int supplyRem = rawSupply - task.ReservedOut;
                        int gapRem = rawGap - task.ReservedIn - task.ReservedOut;
                        int remaining = Math.Max(0, Math.Min(supplyRem, gapRem));
                        task.Remaining = remaining;
                        if (remaining <= 0 && task.AssignedShipId == 0)
                        {
                            if (toDrop == null) toDrop = new List<long>();
                            toDrop.Add(key);
                            continue;
                        }

                        double need = 1.0 - (double)demCount / (double)demMax; // 目标港稀缺度
                        if (need < 0.0) need = 0.0; else if (need > 1.0) need = 1.0;
                        double fill = Math.Min(1.0, Math.Max(0, remaining) / (double)carryMax); // 满载可行性
                        double dist = DistPlanets(sup.planetId, dem.planetId);
                        double distF = 1.0 / (1.0 + dist / distScale);
                        double age = Math.Max(0.0, (double)(now - task.SinceTick) / (double)starveTicks);
                        task.Need = need;
                        task.Fill = fill;
                        task.DistF = distF;
                        task.Score = (0.5 * need + 0.3 * fill + 0.2 * distF) * (1.0 + 1.5 * age);
                    }
                }
            }

            if (toDrop != null)
            {
                for (int i = 0; i < toDrop.Count; i++)
                {
                    TaskRec t;
                    if (Tasks.TryGetValue(toDrop[i], out t) && t.AssignedShipId == 0 && t.ReservedOut <= 0 && t.ReservedIn <= 0) Tasks.Remove(toDrop[i]);
                }
            }
        }

        private static void HandleIdleReturnLocked(long now)
        {
            int idleReturn = FleetSharePlugin.IdleReturnTicks != null ? FleetSharePlugin.IdleReturnTicks.Value : 600;
            for (int i = 0; i < Ships.Count; i++)
            {
                SharedShip s = Ships[i];
                if (s.Flying || s.TaskKey != 0) continue;
                if (s.StationGid == s.HubGid) { s.Recall = false; continue; }
                StationComponent hub = GetStation(s.HubGid);
                if (hub == null || !IsShareOn(hub)) continue;
                if (GetStation(s.StationGid) == null) { s.StationGid = s.HubGid; continue; }
                bool due = s.Recall || (idleReturn > 0 && now - s.IdleSinceTick >= idleReturn);
                if (!due) continue;
                RoutePlan plan = RoutePlanner.Plan(s, new int[] { hub.gid }, new LegPurpose[] { LegPurpose.ToHome }, hub.gid);
                if (plan == null || plan.Legs.Count == 0) continue;
                if (hub.energy < plan.TotalEnergy) continue; // 母港没电就先趴着
                s.Legs = plan.Legs;
                s.LegIndex = 0;
                s.LegElapsed = 0.0;
                s.LegPrepared = false;
                s.Flying = true;
                s.Recall = false;
            }
        }

        private static double QuickReach(SharedShip s, StationComponent from, StationComponent to, StationComponent hub)
        {
            double d = DistPlanets(from.planetId, to.planetId);
            GameHistoryData hist = GameMain.history;
            bool canWarp = hist.logisticShipWarpDrive && d >= hub.warpEnableDist && s.WarperCnt > 0;
            return canWarp ? RoutePlanner.WarpTime(d, hist.logisticShipWarpSpeedModified) : RoutePlanner.SailTime(d, hist.logisticShipSailSpeedModified);
        }

        private static void AssignTasksLocked(long now)
        {
            _idleBuf.Clear();
            _pendingBuf.Clear();
            if (Ships.Count == 0 || Tasks.Count == 0) return;

            for (int i = 0; i < Ships.Count; i++)
            {
                SharedShip s = Ships[i];
                if (!s.Flying && s.TaskKey == 0 && !s.Recall) _idleBuf.Add(s);
            }
            if (_idleBuf.Count == 0) return;

            foreach (KeyValuePair<long, TaskRec> kv in Tasks)
            {
                TaskRec t = kv.Value;
                if (t.AssignedShipId == 0 && t.Remaining > 0) _pendingBuf.Add(t);
            }
            if (_pendingBuf.Count == 0) return;

            _pendingBuf.Sort((x, y) => y.Score.CompareTo(x.Score));

            int carryMax = Math.Max(1, GameMain.history.logisticShipCarries);
            int capPerDemand = Math.Max(1, _idleBuf.Count / 2);
            int maxAssign = Math.Min(_idleBuf.Count, 32);
            HashSet<int> used = new HashSet<int>();
            Dictionary<int, int> perDemand = new Dictionary<int, int>();
            int assigned = 0;

            for (int pass = 0; pass < 2 && assigned < maxAssign; pass++)
            {
                for (int ti = 0; ti < _pendingBuf.Count && assigned < maxAssign; ti++)
                {
                    TaskRec task = _pendingBuf[ti];
                    int room = task.Remaining;
                    if (room <= 0) continue;
                    if (pass == 0)
                    {
                        int cnt;
                        perDemand.TryGetValue(task.DemandGid, out cnt);
                        if (cnt >= capPerDemand) continue;
                    }

                    StationComponent sup = GetStation(task.SupplyGid);
                    StationComponent dem = GetStation(task.DemandGid);
                    if (sup == null || dem == null) continue;
                    if (!IsAcceptOn(sup) || !IsAcceptOn(dem)) continue;
                    if (task.SupplyIdx < 0 || task.SupplyIdx >= sup.storage.Length) continue;
                    if (task.DemandIdx < 0 || task.DemandIdx >= dem.storage.Length) continue;

                    int claim = Math.Min(room, carryMax);
                    if (claim <= 0) continue;

                    // 先按“到位时间”粗筛出最可能合适的船，再精确规划
                    _candBuf.Clear();
                    for (int i = 0; i < _idleBuf.Count; i++)
                    {
                        SharedShip s = _idleBuf[i];
                        if (used.Contains(s.Id)) continue;
                        StationComponent sst = GetStation(s.StationGid);
                        StationComponent hub = GetStation(s.HubGid);
                        if (sst == null || hub == null) continue;
                        Cand c;
                        c.ship = s;
                        c.quick = QuickReach(s, sst, sup, hub);
                        _candBuf.Add(c);
                    }
                    if (_candBuf.Count == 0) continue;
                    _candBuf.Sort((x, y) => x.quick.CompareTo(y.quick));

                    SharedShip best = null;
                    RoutePlan bestPlan = null;
                    double bestCost = double.MaxValue;
                    int tryN = Math.Min(8, _candBuf.Count);
                    for (int ci = 0; ci < tryN; ci++)
                    {
                        SharedShip s = _candBuf[ci].ship;
                        int wKey = Math.Max(0, Math.Min(WarperCap, s.WarperCnt));
                        var pkey = (s.StationGid, wKey, task.SupplyGid, task.DemandGid, s.HubGid);
                        RoutePlan plan;
                        if (!PlanCache.TryGetValue(pkey, out plan))
                        {
                            plan = RoutePlanner.Plan(s, new int[] { task.SupplyGid, task.DemandGid }, new LegPurpose[] { LegPurpose.ToSupply, LegPurpose.ToDemand }, s.HubGid);
                            PlanCache[pkey] = plan;
                        }
                        if (plan == null || plan.Legs.Count == 0) continue;
                        if (dem.energy < plan.TotalEnergy) continue; // 需求站付不起能量（与原版派单一致：没电不派）
                        double cost = plan.TotalTime + RoutePlanner.EnergyWeight * (double)plan.TotalEnergy;
                        if (cost < bestCost) { bestCost = cost; best = s; bestPlan = plan; }
                    }
                    if (best == null) continue;

                    // 承诺并起飞
                    task.AssignedShipId = best.Id;
                    task.ReservedOut += claim;
                    task.Remaining = Math.Max(0, task.Remaining - claim);
                    best.TaskKey = task.Key;
                    best.ClaimCount = claim;
                    best.CargoItem = 0;
                    best.CargoCount = 0;
                    best.CargoInc = 0;
                    best.Legs = bestPlan.Legs;
                    best.LegIndex = 0;
                    best.LegElapsed = 0.0;
                    best.LegPrepared = false;
                    best.Flying = true;
                    used.Add(best.Id);
                    assigned++;
                    int c2;
                    perDemand.TryGetValue(task.DemandGid, out c2);
                    perDemand[task.DemandGid] = c2 + 1;
                }
            }
        }

        // ---------------- 原版面板显示修正 ----------------
        public static void PatchInspectorDisplay(UIControlPanelStationInspector ins)
        {
            if (ins == null) return;
            PatchShipCountText(ins.shipCountText, ins.station);
        }

        public static void PatchStationWindowDisplay(UIStationWindow win)
        {
            if (win == null || win.transport == null) return;
            int id = win.stationId;
            if (id <= 0) return;
            StationComponent[] pool = win.transport.stationPool;
            if (pool == null || id >= pool.Length) return;
            StationComponent st = pool[id];
            if (st == null || st.id != id) return;
            PatchShipCountText(win.shipCountText, st);
        }

        public static void PatchShipCountText(UnityEngine.UI.Text text, StationComponent st)
        {
            if (text == null) return;
            if (st == null || !IsStellarUsable(st)) return;
            if (!IsShareOn(st)) return;
            int total = st.idleShipCount + st.workShipCount;
            int away;
            lock (Lock) { away = CountAwayLocked(st.gid); }
            int parkedHome = Math.Max(0, total - away);
            text.text = parkedHome + "/" + total;
        }

        // ---------------- 存档（DSPModSave） ----------------
        private const int SaveMagic = 0x46534852; // "FSHR"
        private const int SaveVersion = 1;

        public static void ResetAll()
        {
            lock (Lock)
            {
                Configs.Clear();
                Ships.Clear();
                Tasks.Clear();
                PlanCache.Clear();
                RefillCache.Clear();
                _refillCacheValid = false;
            }
        }

        public static void Export(BinaryWriter w)
        {
            lock (Lock)
            {
                w.Write(SaveMagic);
                w.Write(SaveVersion);
                w.Write(Configs.Count);
                foreach (KeyValuePair<int, StationCfg> kv in Configs)
                {
                    w.Write(kv.Key);
                    w.Write(kv.Value.PlanetId);
                    w.Write((byte)((kv.Value.Share ? 1 : 0) | (kv.Value.Accept ? 2 : 0)));
                }
                w.Write(Ships.Count);
                for (int i = 0; i < Ships.Count; i++)
                {
                    SharedShip s = Ships[i];
                    w.Write(s.HubGid);
                    w.Write(s.Slot);
                    w.Write(s.Flying);
                    w.Write(s.StationGid);
                    w.Write(s.WarperCnt);
                    w.Write(s.CargoItem);
                    w.Write(s.CargoCount);
                    w.Write(s.CargoInc);
                    w.Write(s.TaskKey);
                    w.Write(s.ClaimCount);
                    w.Write(s.IdleSinceTick);
                    w.Write(s.Recall);
                    w.Write(s.LegIndex);
                    w.Write(s.LegElapsed);
                    w.Write(s.LegPrepared);
                    w.Write(s.CurrentWarp);
                    w.Write(s.Legs.Count);
                    for (int l = 0; l < s.Legs.Count; l++)
                    {
                        Leg lg = s.Legs[l];
                        w.Write(lg.FromGid);
                        w.Write(lg.ToGid);
                        w.Write((byte)lg.Purpose);
                        w.Write(lg.RefillBefore);
                        w.Write(lg.Warp);
                    }
                }
                w.Write(Tasks.Count);
                foreach (KeyValuePair<long, TaskRec> kv in Tasks)
                {
                    TaskRec t = kv.Value;
                    w.Write(t.Key);
                    w.Write(t.SupplyGid);
                    w.Write(t.SupplyIdx);
                    w.Write(t.DemandGid);
                    w.Write(t.DemandIdx);
                    w.Write(t.ItemId);
                    w.Write(t.Want);
                    w.Write(t.ReservedOut);
                    w.Write(t.ReservedIn);
                    w.Write(t.AssignedShipId);
                    w.Write(t.SinceTick);
                }
            }
        }

        public static void Import(BinaryReader r)
        {
            lock (Lock)
            {
                Configs.Clear();
                Ships.Clear();
                Tasks.Clear();
                PlanCache.Clear();
                RefillCache.Clear();
                _refillCacheValid = false;
                try
                {
                    int magic = r.ReadInt32();
                    int ver = r.ReadInt32();
                    if (magic != SaveMagic || ver < 1) return;
                    int cfgN = r.ReadInt32();
                    if (cfgN < 0 || cfgN > 200000) return;
                    for (int i = 0; i < cfgN; i++)
                    {
                        int gid = r.ReadInt32();
                        int planet = r.ReadInt32();
                        byte flags = r.ReadByte();
                        StationCfg c = new StationCfg { PlanetId = planet, Share = (flags & 1) != 0, Accept = (flags & 2) != 0 };
                        Configs[gid] = c;
                    }
                    int shipN = r.ReadInt32();
                    if (shipN < 0 || shipN > 200000) return;
                    for (int i = 0; i < shipN; i++)
                    {
                        SharedShip s = new SharedShip();
                        s.HubGid = r.ReadInt32();
                        s.Slot = r.ReadInt32();
                        s.Flying = r.ReadBoolean();
                        s.StationGid = r.ReadInt32();
                        s.WarperCnt = r.ReadInt32();
                        s.CargoItem = r.ReadInt32();
                        s.CargoCount = r.ReadInt32();
                        s.CargoInc = r.ReadInt32();
                        s.TaskKey = r.ReadInt64();
                        s.ClaimCount = r.ReadInt32();
                        s.IdleSinceTick = r.ReadInt64();
                        s.Recall = r.ReadBoolean();
                        s.LegIndex = r.ReadInt32();
                        s.LegElapsed = r.ReadDouble();
                        s.LegPrepared = r.ReadBoolean();
                        s.CurrentWarp = r.ReadBoolean();
                        int legN = r.ReadInt32();
                        if (legN < 0 || legN > 64) throw new InvalidDataException("bad leg count " + legN);
                        for (int l = 0; l < legN; l++)
                        {
                            Leg lg = new Leg();
                            lg.FromGid = r.ReadInt32();
                            lg.ToGid = r.ReadInt32();
                            lg.Purpose = (LegPurpose)r.ReadByte();
                            lg.RefillBefore = r.ReadInt32();
                            lg.Warp = r.ReadBoolean();
                            s.Legs.Add(lg);
                        }
                        if (s.LegIndex < 0 || s.LegIndex > s.Legs.Count) s.LegIndex = 0;
                        if (s.Flying && s.Legs.Count == 0) s.Flying = false;
                        if (s.WarperCnt < 0) s.WarperCnt = 0;
                        Ships.Add(s);
                    }
                    int taskN = r.ReadInt32();
                    if (taskN < 0 || taskN > 1000000) return;
                    for (int i = 0; i < taskN; i++)
                    {
                        TaskRec t = new TaskRec();
                        t.Key = r.ReadInt64();
                        t.SupplyGid = r.ReadInt32();
                        t.SupplyIdx = r.ReadInt32();
                        t.DemandGid = r.ReadInt32();
                        t.DemandIdx = r.ReadInt32();
                        t.ItemId = r.ReadInt32();
                        t.Want = r.ReadInt32();
                        t.ReservedOut = r.ReadInt32();
                        t.ReservedIn = r.ReadInt32();
                        t.AssignedShipId = r.ReadInt32();
                        t.SinceTick = r.ReadInt64();
                        Tasks[t.Key] = t;
                    }
                    FleetLog.Info("读档：站点配置 " + Configs.Count + "，共享船 " + Ships.Count + "，任务 " + Tasks.Count);
                }
                catch (Exception e)
                {
                    FleetLog.Err("Import", e);
                    Configs.Clear();
                    Ships.Clear();
                    Tasks.Clear();
                }
            }
        }
    }
}
