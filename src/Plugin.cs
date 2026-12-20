using System;
using System.IO;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using crecheng.DSPModSave;

namespace FleetShare
{
    /// <summary>
    /// FleetShare（货船共享）入口：站点开关、母港共享船队、带翘曲器补给的路线规划与全局调度。
    /// 设计文档：design/详细设计-v2.md；可行性：feasibility/货船共享-可行性评估.md。
    /// </summary>
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInDependency("crecheng.DSPModSave", BepInDependency.DependencyFlags.SoftDependency)]
    public class FleetSharePlugin : BaseUnityPlugin, IModCanSave
    {
        public const string PluginGuid = "workbuddy.dsp.fleetshare";
        public const string PluginName = "FleetShare 货船共享";
        public const string PluginVersion = "0.3.1";

        internal static FleetSharePlugin Instance { get; private set; }
        internal static ManualLogSource Log { get; private set; }

        internal static ConfigEntry<KeyCode> PanelHotkey;
        internal static ConfigEntry<KeyCode> DiagHotkey;
        internal static ConfigEntry<int> SchedulerIntervalTicks;
        internal static ConfigEntry<int> IdleReturnTicks;
        internal static ConfigEntry<int> StarveThresholdTicks;
        internal static ConfigEntry<int> WarperRefillMax;
        internal static ConfigEntry<double> DistScale;
        internal static ConfigEntry<bool> AllowAnyStationRefill;

        private Harmony _harmony;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            PanelHotkey = Config.Bind("UI", "FleetPanelHotkey", KeyCode.F9,
                "打开/关闭船队面板的快捷键（面板内含每站开关、召回、归还）。");
            DiagHotkey = Config.Bind("Diagnostics", "DumpStationsHotkey", KeyCode.F8,
                "把当前存档里所有星际物流站的船位/计数写入日志（只读诊断）。");

            SchedulerIntervalTicks = Config.Bind("Dispatch", "SchedulerIntervalTicks", 30,
                "调度器结算间隔（tick，60 tick = 1 秒）。");
            IdleReturnTicks = Config.Bind("Dispatch", "IdleReturnTicks", 600,
                "共享船在异站待命超过该 tick 数后自动返港；0 表示不自动返港。");
            StarveThresholdTicks = Config.Bind("Dispatch", "StarveThresholdTicks", 1800,
                "老化/保底时间尺度：某站任务等待达到该 tick 数时，评分额外放大 1.5 倍，保证不会被长期饿死。");
            WarperRefillMax = Config.Bind("Warper", "ShipWarperCapacity", 2,
                "共享船自负翘曲器上限（原版一次取 2 个），有效范围 1–2。");
            DistScale = Config.Bind("Dispatch", "DistanceScale", 5000000.0,
                "距离衰减尺度（游戏内坐标单位）：距离因子 = 1 / (1 + 距离 / 该值)。");
            AllowAnyStationRefill = Config.Bind("Warper", "AllowAnyStationRefill", false,
                "是否允许共享船从任意星际站（而不仅是打开「共享/接受共享」的网络成员站）取翘曲器。");

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(typeof(FleetSharePlugin).Assembly);

            Log.LogInfo(PluginName + " v" + PluginVersion + " loaded. 按 " + PanelHotkey.Value + " 打开船队面板。");
        }

        private void OnDestroy()
        {
            if (_harmony != null)
            {
                _harmony.UnpatchSelf();
                _harmony = null;
            }
        }

        private void Update()
        {
            if (GameMain.data == null)
            {
                FleetPanel.Visible = false;
                return;
            }
            try
            {
                if (PanelHotkey != null && Input.GetKeyDown(PanelHotkey.Value)) FleetPanel.Toggle();
                if (DiagHotkey != null && Input.GetKeyDown(DiagHotkey.Value)) DumpStations();
            }
            catch (Exception e)
            {
                FleetLog.Err("Update", e);
            }
        }

        private void OnGUI()
        {
            FleetPanel.OnGUI();
            StationOverlay.OnGUI();
        }

        // ---------------- DSPModSave ----------------
        public void Export(BinaryWriter w)
        {
            try { FleetManager.Export(w); }
            catch (Exception e) { FleetLog.Err("Plugin.Export", e); }
        }

        public void Import(BinaryReader r)
        {
            try { FleetManager.Import(r); }
            catch (Exception e) { FleetLog.Err("Plugin.Import", e); }
        }

        public void IntoOtherSave()
        {
            FleetManager.ResetAll();
        }

        // ---------------- 只读诊断 ----------------
        internal static void DumpStations()
        {
            GameData data = GameMain.data;
            if (data == null || data.galacticTransport == null || data.galacticTransport.stationPool == null)
            {
                Log.LogInfo("[Diag] 当前不在存档中，无法诊断。");
                return;
            }

            GalacticTransport gt = data.galacticTransport;
            int cursor = Math.Min(gt.stationCursor, gt.stationPool.Length);
            int total = 0, stellar = 0, withShips = 0;
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("[Diag] ===== 星际物流站扫描 =====");
            lock (FleetManager.Lock)
            {
                for (int gid = 1; gid < cursor; gid++)
                {
                    StationComponent st = gt.stationPool[gid];
                    if (st == null || st.gid != gid || st.id <= 0) continue;
                    total++;
                    if (!st.isStellar || st.isCollector || st.isVeinCollector) continue;
                    stellar++;
                    int shipSlots = st.workShipDatas != null ? st.workShipDatas.Length : 0;
                    int idleBits = PopCount(st.idleShipIndices);
                    int workBits = PopCount(st.workShipIndices);
                    if (st.idleShipCount + st.workShipCount > 0) withShips++;
                    sb.Append("gid=").Append(gid)
                      .Append(" planet=").Append(st.planetId)
                      .Append(" slots=").Append(shipSlots)
                      .Append(" idle=").Append(st.idleShipCount).Append("(bits ").Append(idleBits).Append(')')
                      .Append(" work=").Append(st.workShipCount).Append("(bits ").Append(workBits).Append(')')
                      .Append(" warper=").Append(st.warperCount).Append('/').Append(st.warperMaxCount)
                      .Append(" energy=").Append(st.energy)
                      .Append(" share=").Append(FleetManager.IsShareOn(st) ? 1 : 0)
                      .Append(" accept=").Append(FleetManager.IsAcceptOn(st) ? 1 : 0)
                      .AppendLine();
                }
            }
            sb.Append("[Diag] 站点总数=").Append(total).Append(" 星际站=").Append(stellar).Append(" 带船星际站=").Append(withShips)
              .Append(" 共享船队=").Append(FleetManager.Ships.Count).Append(" 任务=").Append(FleetManager.Tasks.Count);
            Log.LogInfo(sb.ToString());
        }

        internal static int PopCount(ulong bits)
        {
            int n = 0;
            while (bits != 0) { bits &= bits - 1; n++; }
            return n;
        }
    }
}
