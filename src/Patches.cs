using System;
using HarmonyLib;

namespace FleetShare
{
    /// <summary>开启「共享船队」的站不再走原版派单。</summary>
    [HarmonyPatch(typeof(StationComponent), nameof(StationComponent.DetermineDispatch))]
    internal static class Patch_DetermineDispatch
    {
        private static bool Prefix(StationComponent __instance)
        {
            try { return !FleetManager.IsShareOn(__instance); }
            catch (Exception e) { FleetLog.Err("Patch_DetermineDispatch", e); return true; }
        }
    }

    /// <summary>母港每 tick 末尾（原版刚重写完渲染缓冲）：收编同步 + 推进共享船 + 覆盖渲染姿态。</summary>
    [HarmonyPatch(typeof(StationComponent), nameof(StationComponent.ShipRenderersOnTick))]
    internal static class Patch_ShipRenderersOnTick
    {
        private static void Postfix(StationComponent __instance)
        {
            try { FleetManager.HubTick(__instance); }
            catch (Exception e) { FleetLog.Err("Patch_ShipRenderersOnTick", e); }
        }
    }

    /// <summary>主线程：调度器（每 N tick）。</summary>
    [HarmonyPatch(typeof(GalacticTransport), nameof(GalacticTransport.GameTick))]
    internal static class Patch_GalacticTransportGameTick
    {
        private static void Postfix(long __0)
        {
            FleetManager.OnGalacticTick(__0);
        }
    }

    /// <summary>站点被拆除：清理母港/任务引用。</summary>
    [HarmonyPatch(typeof(GalacticTransport), nameof(GalacticTransport.RemoveStationComponent))]
    internal static class Patch_GalacticRemoveStation
    {
        private static void Postfix(int __0)
        {
            FleetManager.OnStationRemoved(__0);
        }
    }

    /// <summary>原版站点面板的船数显示：母港改为 停靠待命/总数。</summary>
    [HarmonyPatch(typeof(UIControlPanelStationInspector), "UpdateDelivery")]
    internal static class Patch_InspectorUpdateDelivery
    {
        private static void Postfix(UIControlPanelStationInspector __instance)
        {
            try { FleetManager.PatchInspectorDisplay(__instance); }
            catch (Exception e) { FleetLog.Err("Patch_InspectorUpdateDelivery", e); }
        }
    }

    /// <summary>旧物流站窗口的船数显示：母港改为 停靠待命/总数。</summary>
    [HarmonyPatch(typeof(UIStationWindow), "_OnUpdate")]
    internal static class Patch_UIStationWindowUpdate
    {
        private static void Postfix(UIStationWindow __instance)
        {
            try { FleetManager.PatchStationWindowDisplay(__instance); }
            catch (Exception e) { FleetLog.Err("Patch_UIStationWindowUpdate", e); }
        }
    }
}
