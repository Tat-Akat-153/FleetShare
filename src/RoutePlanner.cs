using System;
using System.Collections.Generic;

namespace FleetShare
{
    public class RoutePlan
    {
        public List<Leg> Legs = new List<Leg>();
        public double TotalTime;
        public long TotalEnergy;
        public double TotalCost;
    }

    /// <summary>
    /// 带翘曲器状态的扩展图最短路（Dijkstra）：
    /// 节点 = (已到达的航点数 i, 当前站 gid, 船载翘曲器 w)；
    /// 边 = 直飞（可翘则消耗 1 个翘曲器）、在本站补 1 个翘曲器、已在航点站的零代价标记。
    /// 补给站只在“顺路/更省”时才会被选进路线。
    /// </summary>
    public static class RoutePlanner
    {
        public const double EnergyWeight = 0.6e-6; // 每 1e6 能量折算 0.6 秒代价

        private struct Edge
        {
            public bool IsFly;
            public bool IsVisit; // 零代价标记到达（不产生航段）
            public int From, To;
            public bool Warp;
            public double Time;
            public long Energy;
            public LegPurpose Purpose;
        }

        public static double SailTime(double d, double sailSpeed)
        {
            if (d <= 0.0) return 0.25;
            double v = Math.Max(1.0, sailSpeed);
            double a = v / 2.0;          // 约 2 秒加到全速
            double dAcc = v * v / a;     // 加减速合计距离
            if (d >= dAcc) return d / v + v / a;
            return 2.0 * Math.Sqrt(d / a);
        }

        public static double WarpTime(double d, double warpSpeed)
        {
            if (d <= 0.0) return 0.25;
            double v = Math.Max(10.0, warpSpeed);
            return 4.0 + d / v;          // 含起跳/退出与曲率加速的近似
        }

        private static long StateKey(int i, int g, int w)
        {
            return ((long)i << 40) | ((long)g << 2) | (uint)w;
        }

        private static void DecodeState(long key, out int i, out int g, out int w)
        {
            w = (int)(key & 3L);
            g = (int)((key >> 2) & 0x3FFFFFFFL);
            i = (int)(key >> 40);
        }

        /// <summary>
        /// 从 ship 当前停靠站出发，依次经过 waypoints（各航点按其 purposes 处理）。
        /// 返回 null 表示当前条件下不可达（超距/站点失效等）。
        /// </summary>
        public static RoutePlan Plan(SharedShip ship, int[] waypoints, LegPurpose[] purposes, int hubGid)
        {
            GameData data = GameMain.data;
            if (data == null || waypoints == null || purposes == null || waypoints.Length == 0 || waypoints.Length != purposes.Length) return null;
            StationComponent hub = FleetManager.GetStation(hubGid); if (hub == null) return null;
            StationComponent startSt = FleetManager.GetStation(ship.StationGid); if (startSt == null) return null;

            int W = waypoints.Length;
            for (int q = 0; q < W; q++) if (FleetManager.GetStation(waypoints[q]) == null) return null;

            int cap = FleetManager.WarperCap;
            GameHistoryData hist = GameMain.history;
            float sail = hist.logisticShipSailSpeedModified;
            float warpS = hist.logisticShipWarpSpeedModified;
            bool warpDrive = hist.logisticShipWarpDrive;
            double range = hub.tripRangeShips;
            double warpMin = hub.warpEnableDist;
            bool startAtSupply = startSt.gid == waypoints[0] && purposes[0] == LegPurpose.ToSupply;

            List<StationComponent> refillCand = FleetManager.CollectRefillStations();

            var dist = new Dictionary<long, double>(128);
            var parent = new Dictionary<long, long>(128);
            var pedge = new Dictionary<long, Edge>(128);
            var done = new HashSet<long>();
            var open = new List<long>(64);

            int startW = Math.Max(0, Math.Min(cap, ship.WarperCnt));
            long startKey = StateKey(0, startSt.gid, startW);
            dist[startKey] = 0.0;
            open.Add(startKey);

            Action<long, double, long, Edge> relax = delegate(long nk, double nc, long from, Edge e)
            {
                double old;
                if (dist.TryGetValue(nk, out old) && old <= nc + 1e-9) return;
                dist[nk] = nc;
                parent[nk] = from;
                pedge[nk] = e;
                if (!done.Contains(nk)) open.Add(nk);
            };

            Action<long, int, int, int, double, int, LegPurpose> tryFly = delegate(long cur, int i, int g, int w, double bc, int toGid, LegPurpose purpose)
            {
                StationComponent from = FleetManager.GetStation(g);
                StationComponent to = FleetManager.GetStation(toGid);
                if (from == null || to == null || from.gid == to.gid) return;
                double d = FleetManager.DistPlanets(from.planetId, to.planetId);
                if (range > 0.0 && d > range) return;
                bool canWarp = warpDrive && d >= warpMin && w >= 1;
                double t = canWarp ? WarpTime(d, warpS) : SailTime(d, sail);
                long energy = hub.CalcTripEnergyCost(d, sail, canWarp);
                double add = t + EnergyWeight * (double)energy;
                int ni = (i < W && toGid == waypoints[i]) ? i + 1 : i;
                int nw = canWarp ? w - 1 : w;
                Edge e = new Edge { IsFly = true, IsVisit = false, From = g, To = toGid, Warp = canWarp, Time = t, Energy = energy, Purpose = purpose };
                relax(StateKey(ni, toGid, nw), bc + add, cur, e);
            };

            long goalKey = -1;
            double goalCost = double.MaxValue;

            while (open.Count > 0)
            {
                int bi = -1;
                double bc = double.MaxValue;
                for (int k = 0; k < open.Count; k++)
                {
                    long key = open[k];
                    if (done.Contains(key)) continue;
                    double c;
                    if (!dist.TryGetValue(key, out c)) continue;
                    if (c < bc) { bc = c; bi = k; }
                }
                if (bi < 0) break;
                long cur = open[bi];
                open[bi] = open[open.Count - 1];
                open.RemoveAt(open.Count - 1);
                if (!done.Add(cur)) continue;

                int i, g, w;
                DecodeState(cur, out i, out g, out w);
                if (i >= W) { goalKey = cur; goalCost = bc; break; }

                // 已经位于下一航点站：零代价标记到达（站点本身由飞入的航段处理）
                if (g == waypoints[i])
                {
                    Edge ve = new Edge { IsFly = false, IsVisit = true };
                    relax(StateKey(i + 1, g, w), bc, cur, ve);
                }

                // 在本站补 1 个翘曲器
                if (w < cap)
                {
                    StationComponent gs = FleetManager.GetStation(g);
                    if (gs != null && gs.warperCount > 0 && FleetManager.CanRefillAt(gs))
                    {
                        Edge re = new Edge { IsFly = false, IsVisit = false };
                        relax(StateKey(i, g, w + 1), bc + 0.001, cur, re);
                    }
                }

                // 飞往下一航点
                if (i < W && g != waypoints[i])
                {
                    tryFly(cur, i, g, w, bc, waypoints[i], purposes[i]);
                }

                // 顺路去有翘曲器的站补给（只有省时/更划算时 Dijkstra 才会选）
                // 注意：已经位于待到达的航点站时，必须先做零代价“到达”标记，不能直接飞走（否则会重复触发该航点动作）
                if (w < cap && !(i < W && g == waypoints[i]))
                {
                    for (int r = 0; r < refillCand.Count; r++)
                    {
                        StationComponent rc = refillCand[r];
                        if (rc == null || rc.gid == g) continue;
                        if (i < W && rc.gid == waypoints[i]) continue;
                        tryFly(cur, i, g, w, bc, rc.gid, LegPurpose.Refill);
                    }
                }
            }

            if (goalKey < 0) return null;

            var edges = new List<Edge>();
            long k2 = goalKey;
            long pk;
            while (parent.TryGetValue(k2, out pk))
            {
                edges.Add(pedge[k2]);
                k2 = pk;
            }
            edges.Reverse();

            RoutePlan plan = new RoutePlan();
            int pendingRefill = 0;
            for (int e = 0; e < edges.Count; e++)
            {
                Edge ed = edges[e];
                if (!ed.IsFly)
                {
                    if (!ed.IsVisit) pendingRefill++;
                    continue;
                }
                Leg leg = new Leg
                {
                    FromGid = ed.From,
                    ToGid = ed.To,
                    Warp = ed.Warp,
                    Purpose = ed.Purpose,
                    RefillBefore = Math.Min(cap, pendingRefill)
                };
                pendingRefill = 0;
                plan.Legs.Add(leg);
                plan.TotalTime += ed.Time;
                plan.TotalEnergy += ed.Energy;
            }

            // 船已经停在供货站：补一个 0 距离的装货航段，让模拟器走正常的“到站装货”流程
            if (startAtSupply)
            {
                plan.Legs.Insert(0, new Leg { FromGid = startSt.gid, ToGid = startSt.gid, Purpose = LegPurpose.ToSupply, Warp = false, RefillBefore = 0 });
                plan.TotalTime += 0.25;
            }

            if (plan.Legs.Count == 0) return null;
            plan.TotalCost = plan.TotalTime + EnergyWeight * (double)plan.TotalEnergy;
            return plan;
        }
    }
}
