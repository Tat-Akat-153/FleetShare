using System;
using UnityEngine;

namespace FleetShare
{
    /// <summary>
    /// 共享船飞行模拟与装卸结算（在母港所在星球的 transport 线程内、FleetManager.Lock 保护下运行）。
    /// 坐标系与渲染：复用原版 astroPoses（实时公转）与 GameData.relativePos/relativeRot。
    /// </summary>
    public static class ShipSim
    {
        public const double Dt = 1.0 / 60.0;
        public const double TakeoffDur = 0.5;
        public const double LandDur = 0.5;
        private static readonly Quaternion DockFixRot = new Quaternion(0.70710677f, 0f, 0f, -0.70710677f);

        // ---------------- 主入口（每 tick，每个母港） ----------------
        public static void TickHubLocked(StationComponent hub, long now)
        {
            GameData data = GameMain.data;
            if (data == null || data.galaxy == null) return;
            AstroData[] astro = data.galaxy.astrosData;
            if (astro == null) return;
            VectorLF3 relPos = data.relativePos;
            Quaternion relRot = data.relativeRot;

            for (int i = 0; i < FleetManager.Ships.Count; i++)
            {
                SharedShip s = FleetManager.Ships[i];
                if (s.HubGid != hub.gid) continue;
                try
                {
                    if (s.Flying) Advance(s, hub, astro, now);
                    if (s.Flying) WriteFlyingPose(hub, s, astro, ref relPos, ref relRot);
                    else if (s.StationGid != hub.gid) WriteDockPose(hub, s, astro, ref relPos, ref relRot);
                    // StationGid == hub.gid 且停靠：原版 ShipRenderersOnTick 已把它画在母港船盘上，不覆盖
                }
                catch (Exception e)
                {
                    FleetLog.Err("ShipSim.Tick", e);
                }
            }
        }

        // ---------------- 推进 ----------------
        private static void Advance(SharedShip s, StationComponent hub, AstroData[] astro, long now)
        {
            if (s.LegIndex < 0 || s.LegIndex >= s.Legs.Count) { Park(s, s.StationGid, now); return; }
            Leg leg = s.Legs[s.LegIndex];
            if (!s.LegPrepared)
            {
                if (!BeginLeg(s, leg, hub)) { Park(s, s.StationGid, now); return; }
            }
            s.LegElapsed += Dt;
            double total = TakeoffDur + s.LegTravelTime + LandDur;
            if (s.LegElapsed < total) return;

            s.LegElapsed = 0.0;
            s.LegPrepared = false;

            StationComponent to = FleetManager.GetStation(leg.ToGid);
            if (to == null)
            {
                // 目标站已经不存在（被拆）：放弃任务，船回母港
                FleetManager.DetachTaskLocked(s);
                s.Legs.Clear();
                s.LegIndex = 0;
                s.StationGid = hub.gid;
                s.Flying = false;
                s.IdleSinceTick = now;
                s.Recall = false;
                return;
            }
            s.StationGid = to.gid;
            bool more = OnArrive(s, leg, to, hub, now);
            if (!more)
            {
                s.Flying = false;
                return;
            }
            s.LegIndex++;
            if (s.LegIndex >= s.Legs.Count)
            {
                s.Flying = false;
                s.Legs.Clear();
                s.LegIndex = 0;
                s.IdleSinceTick = now;
            }
            else
            {
                s.Flying = true;
                s.LegPrepared = false;
                s.LegElapsed = 0.0;
            }
        }

        private static void Park(SharedShip s, int stationGid, long now)
        {
            s.Flying = false;
            s.Legs.Clear();
            s.LegIndex = 0;
            s.LegElapsed = 0.0;
            s.LegPrepared = false;
            s.StationGid = stationGid;
            s.IdleSinceTick = now;
            FleetManager.DetachTaskLocked(s);
        }

        /// <summary>返回 true 表示还有后续航段要飞。</summary>
        private static bool OnArrive(SharedShip s, Leg leg, StationComponent to, StationComponent hub, long now)
        {
            switch (leg.Purpose)
            {
                case LegPurpose.ToSupply:
                    HandleLoad(s, to, hub, now);
                    if (s.TaskKey == 0) return false; // 装货失败/任务失效：HandleLoad 已清腿
                    break;
                case LegPurpose.ToDemand:
                    HandleUnload(s, to, now);
                    return false;
                case LegPurpose.Refill:
                    break;
                case LegPurpose.ToHome:
                    s.Legs.Clear();
                    s.LegIndex = 0;
                    s.IdleSinceTick = now;
                    if (to.gid == hub.gid) s.Recall = false;
                    return false;
            }
            if (s.LegIndex + 1 >= s.Legs.Count)
            {
                s.Legs.Clear();
                s.LegIndex = 0;
                s.IdleSinceTick = now;
                return false;
            }
            return true;
        }

        // ---------------- 起飞 / 能量 / 翘曲器 ----------------
        private static bool BeginLeg(SharedShip s, Leg leg, StationComponent hub)
        {
            StationComponent from = FleetManager.GetStation(leg.FromGid);
            StationComponent to = FleetManager.GetStation(leg.ToGid);
            if (from == null) { leg.FromGid = s.StationGid; from = FleetManager.GetStation(s.StationGid); }
            if (from == null || to == null) return false;

            // 起飞前按计划在本站补翘曲器（受站库存与船上限约束）
            if (leg.RefillBefore > 0)
            {
                int want = Math.Min(leg.RefillBefore, Math.Max(0, FleetManager.WarperCap - s.WarperCnt));
                if (want > 0)
                {
                    int take = 0;
                    lock (from.storage)
                    {
                        take = Math.Min(want, Math.Max(0, from.warperCount));
                        if (take > 0) from.warperCount -= take;
                    }
                    s.WarperCnt += take;
                }
            }

            GameHistoryData hist = GameMain.history;
            float sail = hist.logisticShipSailSpeedModified;
            float warpS = hist.logisticShipWarpSpeedModified;
            bool warpDrive = hist.logisticShipWarpDrive;
            double dist = FleetManager.DistPlanets(from.planetId, to.planetId);

            bool canWarp = leg.Warp && warpDrive && dist >= hub.warpEnableDist && s.WarperCnt > 0
                           && (hub.tripRangeShips <= 0.0 || dist <= hub.tripRangeShips);
            if (canWarp) s.WarperCnt--;

            s.CurrentWarp = canWarp;
            s.LegDist = dist;
            s.LegTravelTime = from.gid == to.gid ? 0.25 : (canWarp ? RoutePlanner.WarpTime(dist, warpS) : RoutePlanner.SailTime(dist, sail));
            s.LegSpeed = canWarp ? warpS : sail;
            s.LegElapsed = -TakeoffDur;
            s.LegPrepared = true;

            long cost = hub.CalcTripEnergyCost(dist, sail, canWarp);
            if (cost > 0)
            {
                StationComponent payer = PayerFor(s, leg, hub);
                if (payer != null) payer.energy = Math.Max(0L, payer.energy - cost);
            }
            return true;
        }

        private static StationComponent PayerFor(SharedShip s, Leg leg, StationComponent hub)
        {
            if (leg.Purpose != LegPurpose.ToHome && s.TaskKey != 0)
            {
                TaskRec t;
                if (FleetManager.Tasks.TryGetValue(s.TaskKey, out t))
                {
                    StationComponent dem = FleetManager.GetStation(t.DemandGid);
                    if (dem != null) return dem;
                }
            }
            return hub;
        }

        // ---------------- 装货 / 卸货 ----------------
        private static void HandleLoad(SharedShip s, StationComponent sup, StationComponent hub, long now)
        {
            TaskRec task = null;
            long tk = s.TaskKey;
            if (tk != 0) FleetManager.Tasks.TryGetValue(tk, out task);

            if (task == null || task.SupplyGid != sup.gid || task.SupplyIdx < 0 || task.SupplyIdx >= sup.storage.Length)
            {
                // 任务已失效或站点不匹配：放弃
                s.Legs.Clear();
                s.LegIndex = 0;
                s.IdleSinceTick = now;
                FleetManager.DetachTaskLocked(s);
                return;
            }

            int itemId = 0;
            int available = 0;
            lock (sup.storage)
            {
                itemId = sup.storage[task.SupplyIdx].itemId;
                if (itemId == task.ItemId) available = Math.Max(0, sup.storage[task.SupplyIdx].count);
            }

            int carryMax = Math.Max(1, GameMain.history.logisticShipCarries);
            int planClaim = s.ClaimCount;
            int load = Math.Min(Math.Min(planClaim, carryMax), available);
            if (load < 0) load = 0;

            int incTake = 0;
            if (load > 0)
            {
                lock (sup.storage)
                {
                    int cnt = sup.storage[task.SupplyIdx].count;
                    if (sup.storage[task.SupplyIdx].itemId == task.ItemId && cnt > 0)
                    {
                        if (load > cnt) load = cnt;
                        int per = cnt > 0 ? sup.storage[task.SupplyIdx].inc / cnt : 0;
                        incTake = per * load;
                        if (incTake > sup.storage[task.SupplyIdx].inc) incTake = sup.storage[task.SupplyIdx].inc;
                        if (incTake < 0) incTake = 0;
                        sup.storage[task.SupplyIdx].count = cnt - load;
                        sup.storage[task.SupplyIdx].inc -= incTake;
                    }
                    else
                    {
                        load = 0;
                    }
                }
            }

            // 承诺量结算：未装上的部分从 ReservedOut 释放
            task.ReservedOut = Math.Max(0, task.ReservedOut - planClaim);
            if (task.AssignedShipId != s.Id) task.AssignedShipId = s.Id;

            if (load <= 0)
            {
                s.Legs.Clear();
                s.LegIndex = 0;
                s.IdleSinceTick = now;
                FleetManager.DetachTaskLocked(s);
                return;
            }

            task.ReservedIn += load;
            s.ClaimCount = load;
            s.CargoItem = itemId;
            s.CargoCount = load;
            s.CargoInc = incTake;
        }

        private static void HandleUnload(SharedShip s, StationComponent dem, long now)
        {
            TaskRec task = null;
            long tk = s.TaskKey;
            if (tk != 0) FleetManager.Tasks.TryGetValue(tk, out task);

            int loaded = s.CargoCount;
            int itemId = s.CargoItem;
            int cargoInc = s.CargoInc;
            int delivered = 0;

            if (loaded > 0 && task != null && task.DemandGid == dem.gid && task.DemandIdx >= 0 && task.DemandIdx < dem.storage.Length)
            {
                lock (dem.storage)
                {
                    if (dem.storage[task.DemandIdx].itemId == itemId)
                    {
                        int space = Math.Max(0, dem.storage[task.DemandIdx].max - dem.storage[task.DemandIdx].count);
                        delivered = Math.Min(space, loaded);
                        if (delivered > 0)
                        {
                            int incAdd = delivered == loaded ? cargoInc : (int)((long)cargoInc * delivered / Math.Max(1, loaded));
                            dem.storage[task.DemandIdx].count += delivered;
                            dem.storage[task.DemandIdx].inc += incAdd;
                        }
                    }
                }
            }

            if (task != null)
            {
                int reserved = Math.Min(task.ReservedIn, loaded > 0 ? loaded : task.ReservedIn);
                task.ReservedIn = Math.Max(0, task.ReservedIn - reserved);
                if (task.AssignedShipId == s.Id) task.AssignedShipId = 0;
                FleetManager.CleanupTaskLocked(task);
            }

            s.TaskKey = 0;
            s.ClaimCount = 0;
            s.CargoItem = 0;
            s.CargoCount = 0;
            s.CargoInc = 0;
            s.Legs.Clear();
            s.LegIndex = 0;
            s.IdleSinceTick = now;
            if (delivered < loaded)
            {
                FleetLog.ErrOnce("unload_overflow", "卸货时需求站空间不足，多余 " + (loaded - delivered) + " 个物品被丢弃（需求站: gid " + dem.gid + "）");
            }
        }

        // ---------------- 坐标与渲染 ----------------
        private static VectorLF3 DockPoint(StationComponent st, AstroData[] astro, out Quaternion dockRot)
        {
            AstroData ad = astro[st.planetId];
            Vector3 dock = st.shipDockPos;
            float mag = dock.magnitude;
            Vector3 norm = mag > 1e-5f ? dock / mag : Vector3.zero;
            Vector3 local = dock + norm * (-14.4f);
            VectorLF3 upos;
            ad.PositionU(ref local, out upos);
            dockRot = ad.uRot * (st.shipDockRot * DockFixRot);
            return upos;
        }

        private static void ComputePose(SharedShip s, Leg leg, StationComponent hub, AstroData[] astro,
            out VectorLF3 upos, out Quaternion urot, out Vector3 uvel, out float animZ, out float animW)
        {
            StationComponent from = FleetManager.GetStation(leg.FromGid) ?? hub;
            StationComponent to = FleetManager.GetStation(leg.ToGid) ?? hub;
            Quaternion fromRot, toRot;
            VectorLF3 fromP = DockPoint(from, astro, out fromRot);
            VectorLF3 toP = DockPoint(to, astro, out toRot);

            animZ = 0f;
            animW = 0f;
            uvel = Vector3.zero;

            // 原地装货的 0 距离航段：原地停靠完成
            if (from.gid == to.gid)
            {
                upos = fromP;
                urot = fromRot;
                return;
            }

            VectorLF3 fromUp = fromP - astro[from.planetId].uPos;
            double fm = fromUp.magnitude;
            if (fm > 1e-6) fromUp = fromUp / fm; else fromUp = new VectorLF3(0.0, 1.0, 0.0);

            double t = s.LegElapsed;
            if (t < 0.0)
            {
                // 起飞：垂直升空 25m
                double k = Mathf.Clamp01((float)((t + TakeoffDur) / TakeoffDur));
                double ek = k * k * (3.0 - 2.0 * k);
                upos = fromP + fromUp * (25.0 * ek);
                urot = fromRot;
                animZ = (float)k;
                return;
            }

            double travel = Math.Max(1e-6, s.LegTravelTime);
            if (t < travel)
            {
                // 巡航（可含翘曲段：速度已在 LegTravelTime 中体现）
                double frac = t / travel;
                if (frac < 0.0) frac = 0.0; else if (frac > 1.0) frac = 1.0;
                VectorLF3 d = toP - fromP;
                double dm = d.magnitude;
                upos = fromP + d * frac;
                if (dm > 1e-3)
                {
                    VectorLF3 dir = d / dm;
                    urot = Quaternion.LookRotation(new Vector3((float)dir.x, (float)dir.y, (float)dir.z), Vector3.up);
                    uvel = new Vector3((float)dir.x, (float)dir.y, (float)dir.z) * (float)s.LegSpeed;
                }
                else
                {
                    urot = fromRot;
                }
                if (s.CurrentWarp)
                {
                    float w = (float)(frac * 4.0);
                    if (w > 1f) w = 1f;
                    animW = w;
                }
                return;
            }
            else
            {
                // 降落：从 25m 处置于对接点上方
                double k = Mathf.Clamp01((float)((t - travel) / LandDur));
                double ek = k * k * (3.0 - 2.0 * k);
                VectorLF3 toUp = toP - astro[to.planetId].uPos;
                double tm = toUp.magnitude;
                if (tm > 1e-6) toUp = toUp / tm; else toUp = new VectorLF3(0.0, 1.0, 0.0);
                upos = toP + toUp * (25.0 * (1.0 - ek));
                urot = toRot;
                animZ = (float)(1.0 - k);
                return;
            }
        }

        private static void WriteFlyingPose(StationComponent hub, SharedShip s, AstroData[] astro, ref VectorLF3 relPos, ref Quaternion relRot)
        {
            if (hub.shipRenderers == null || s.Slot < 0 || s.Slot >= hub.shipRenderers.Length) return;
            if (s.LegIndex < 0 || s.LegIndex >= s.Legs.Count) return;
            Leg leg = s.Legs[s.LegIndex];
            VectorLF3 upos;
            Quaternion urot;
            Vector3 uvel;
            float az, aw;
            ComputePose(s, leg, hub, astro, out upos, out urot, out uvel, out az, out aw);
            ApplyRender(hub, s, ref upos, ref urot, ref uvel, az, aw, ref relPos, ref relRot, true);
        }

        private static void WriteDockPose(StationComponent hub, SharedShip s, AstroData[] astro, ref VectorLF3 relPos, ref Quaternion relRot)
        {
            if (hub.shipRenderers == null || s.Slot < 0 || s.Slot >= hub.shipRenderers.Length) return;
            StationComponent st = FleetManager.GetStation(s.StationGid);
            if (st == null || st.planetId < 0 || st.planetId >= astro.Length) return;
            Quaternion drot;
            VectorLF3 upos = DockPoint(st, astro, out drot);
            // 多船停在同一站时，沿对接点法线做一点错位，避免完全重叠
            Vector3 dock = st.shipDockPos;
            float mag = dock.magnitude;
            if (mag > 1e-5f)
            {
                Vector3 norm = dock / mag;
                float lift = 7.27f + (s.Slot % 10) * 0.9f;
                Vector3 local = dock + norm * (-14.4f + lift);
                AstroData ad = astro[st.planetId];
                ad.PositionU(ref local, out upos);
            }
            Vector3 zero = Vector3.zero;
            ApplyRender(hub, s, ref upos, ref drot, ref zero, 0f, 0f, ref relPos, ref relRot, false);
        }

        private static void ApplyRender(StationComponent hub, SharedShip s, ref VectorLF3 upos, ref Quaternion urot, ref Vector3 uvel,
            float animZ, float animW, ref VectorLF3 relPos, ref Quaternion relRot, bool flying)
        {
            int slot = s.Slot;
            hub.shipRenderers[slot].gid = hub.gid;
            hub.shipRenderers[slot].SetPose(ref upos, ref urot, ref relPos, ref relRot, ref uvel, s.CargoCount > 0 ? s.CargoItem : 0);
            hub.shipRenderers[slot].anim = new Vector4(0f, 0f, animZ, animW);
            if (hub.shipUIRenderers != null && slot < hub.shipUIRenderers.Length)
            {
                hub.shipUIRenderers[slot].gid = hub.gid;
                float spd = flying ? (float)s.LegSpeed : 0f;
                hub.shipUIRenderers[slot].SetPose(ref upos, ref urot, (float)s.LegDist, spd, s.CargoCount > 0 ? s.CargoItem : 0);
            }
            if (hub.renderShipCount < slot + 1) hub.renderShipCount = slot + 1;
        }
    }
}
