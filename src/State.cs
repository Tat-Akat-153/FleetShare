using System.Collections.Generic;

namespace FleetShare
{
    /// <summary>航段目的。</summary>
    public enum LegPurpose : byte
    {
        ToSupply = 0, // 到达后从本站供给槽装货
        ToDemand = 1, // 到达后向本站需求槽卸货
        Refill = 2,   // 纯翘曲器补给停靠（不装卸货）
        ToHome = 3,   // 返回母港
    }

    /// <summary>一段直飞航程（已由路线规划器算好，含起飞前在本站补几个翘曲器）。</summary>
    public class Leg
    {
        public int FromGid;
        public int ToGid;
        public LegPurpose Purpose;
        public int RefillBefore; // 起飞前在 FromGid 取用的翘曲器数量（0..2）
        public bool Warp;        // 计划使用翘曲（执行时若翘曲器不足会自动降级为亚光速）
    }

    /// <summary>共享船（由母港船位 idle 位收编而来；状态全部在 mod 层）。</summary>
    public class SharedShip
    {
        public int HubGid;
        public int Slot;
        public int Id { get { return (HubGid << 8) | (Slot & 0xFF); } }

        public bool Flying;          // false: 停靠（StationGid 处）；true: 正在飞索 Legs[LegIndex]
        public int StationGid;       // 不在飞时停靠的站；在飞时 = 当前航段起点（近似）
        public List<Leg> Legs = new List<Leg>();
        public int LegIndex;
        public double LegElapsed;
        public bool LegPrepared;
        public bool CurrentWarp;
        public double LegTravelTime;
        public double LegDist;
        public double LegSpeed;

        public int WarperCnt;        // 船自负翘曲器 0..2
        public int CargoItem;
        public int CargoCount;
        public int CargoInc;

        public long TaskKey;         // 正在执行的任务 Key（0 = 无）
        public int ClaimCount;       // 本任务承诺运量（装船后改为实装量）
        public long IdleSinceTick;
        public bool Recall;          // 被召回：当前任务（若已载货）完成后返港

        public bool AtHome(int hubGid) { return !Flying && StationGid == hubGid; }
    }

    /// <summary>候选中转任务：供给站槽 → 需求站槽（由原版 remotePairs 去重得到）。</summary>
    public class TaskRec
    {
        public long Key;
        public int SupplyGid, SupplyIdx, DemandGid, DemandIdx, ItemId;
        public int Want;             // 毛可运量 = min(供给现存, 需求缺口)（展示用）
        public int Remaining;        // 本轮还能承诺的量（已扣 mod 承诺；运行时每轮重算）
        public int ReservedOut;      // 已承诺、尚未装船
        public int ReservedIn;       // 已装船、尚未送达
        public int AssignedShipId;   // 0 = 未指派
        public long SinceTick;
        public double Score, Need, Fill, DistF;
    }

    /// <summary>站点级开关（按 gid 存；planetId 用于校验 gid 复用）。</summary>
    public class StationCfg
    {
        public int PlanetId;
        public bool Share;   // 共享船队：本站成为母港
        public bool Accept;  // 接受共享船：共享船可为本站供需服务
    }
}
