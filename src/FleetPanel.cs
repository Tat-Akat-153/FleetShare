using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace FleetShare
{
    /// <summary>船队面板（IMGUI，F9 开关）与站点开关列表。</summary>
    public static class FleetPanel
    {
        public static bool Visible;

        private static bool _stylesReady;
        private static GUIStyle _winStyle, _labelStyle, _smallStyle, _btnStyle, _titleStyle;
        private static Font _font;
        private static Rect _windowRect = new Rect(70f, 70f, 960f, 680f);
        private static Vector2 _scroll;
        private static int _tab;
        private static readonly StringBuilder _sb = new StringBuilder(8192);
        private static readonly List<StationComponent> _stations = new List<StationComponent>();
        private static readonly List<TaskRec> _taskView = new List<TaskRec>();

        public static void Toggle()
        {
            Visible = !Visible;
        }

        private static void EnsureStyles()
        {
            if (_stylesReady) return;
            try
            {
                _font = Font.CreateDynamicFontFromOSFont(new string[] { "Microsoft YaHei", "Microsoft YaHei UI", "SimHei", "SimSun", "Arial Unicode MS", "Arial" }, 13);
            }
            catch { _font = null; }

            _winStyle = new GUIStyle(GUI.skin.window);
            if (_font != null) _winStyle.font = _font;
            _winStyle.fontSize = 13;

            _labelStyle = new GUIStyle(GUI.skin.label);
            if (_font != null) _labelStyle.font = _font;
            _labelStyle.fontSize = 13;
            _labelStyle.wordWrap = true;
            _labelStyle.normal.textColor = new Color(0.92f, 0.94f, 0.97f, 1f);

            _smallStyle = new GUIStyle(_labelStyle);
            _smallStyle.fontSize = 12;
            _smallStyle.normal.textColor = new Color(0.78f, 0.82f, 0.88f, 1f);

            _titleStyle = new GUIStyle(_labelStyle);
            _titleStyle.fontSize = 14;
            _titleStyle.fontStyle = FontStyle.Bold;

            _btnStyle = new GUIStyle(GUI.skin.button);
            if (_font != null) _btnStyle.font = _font;
            _btnStyle.fontSize = 13;
            _btnStyle.wordWrap = false;

            _stylesReady = true;
        }

        public static void OnGUI()
        {
            if (!Visible) return;
            if (GameMain.data == null) { Visible = false; return; }
            try
            {
                EnsureStyles();
                _windowRect = GUI.Window(918273, _windowRect, WindowFunc, " 货船共享 · 船队面板（F9 开关） ", _winStyle);
            }
            catch (Exception e)
            {
                FleetLog.Err("FleetPanel.OnGUI", e);
            }
        }

        private static void WindowFunc(int id)
        {
            try { DrawBody(); }
            catch (Exception e) { FleetLog.Err("FleetPanel.DrawBody", e); }
            GUI.DragWindow(new Rect(0f, 0f, 10000f, 22f));
        }

        private static string PurposeName(LegPurpose p)
        {
            switch (p)
            {
                case LegPurpose.ToSupply: return "取货";
                case LegPurpose.ToDemand: return "送货";
                case LegPurpose.Refill: return "补翘曲器";
                case LegPurpose.ToHome: return "返港";
            }
            return "?";
        }

        private static void FormatFleetLine(SharedShip s)
        {
            Leg cur = s.Flying && s.LegIndex >= 0 && s.LegIndex < s.Legs.Count ? s.Legs[s.LegIndex] : null;
            string state;
            if (s.Flying && cur != null)
                state = "飞往 gid" + cur.ToGid + "（" + PurposeName(cur.Purpose) + (s.CurrentWarp ? "·翘曲" : "·亚光速") + "）";
            else if (s.StationGid == s.HubGid)
                state = "母港停靠待命";
            else
                state = "停靠 gid" + s.StationGid + " 待命";

            string cargo = s.CargoCount > 0 ? ("载货 " + s.CargoCount + " × 物品" + s.CargoItem) : "空载";
            string taskStr = "";
            if (s.TaskKey != 0)
            {
                TaskRec t;
                if (FleetManager.Tasks.TryGetValue(s.TaskKey, out t))
                    taskStr = " | 任务 " + t.SupplyGid + "→" + t.DemandGid + " 物品" + t.ItemId + " 承诺" + s.ClaimCount;
                else
                    taskStr = " | 任务(失效)";
            }
            string recall = s.Recall ? " | [召回中]" : "";
            _sb.Append("船 #").Append(s.HubGid).Append('-').Append(s.Slot)
               .Append("  ").Append(state)
               .Append("  ").Append(cargo)
               .Append("  翘曲器x").Append(s.WarperCnt)
               .Append(taskStr).Append(recall)
               .AppendLine();
        }

        private static void BuildFleetText()
        {
            _sb.Length = 0;
            if (FleetManager.Ships.Count == 0)
            {
                _sb.AppendLine("当前没有共享船。");
                _sb.AppendLine("到「站点开关」页把某个星际物流站的「共享」打开，再把物流运输船（5002）放入该站，它就会被收编为共享船。");
                return;
            }
            for (int i = 0; i < FleetManager.Ships.Count; i++) FormatFleetLine(FleetManager.Ships[i]);
        }

        private static void BuildTaskText()
        {
            _sb.Length = 0;
            _taskView.Clear();
            foreach (KeyValuePair<long, TaskRec> kv in FleetManager.Tasks) _taskView.Add(kv.Value);
            if (_taskView.Count == 0)
            {
                _sb.AppendLine("当前没有候选运输任务（需要两端站点都打开「接受共享船」，且存在远程供需配对与库存缺口）。");
                return;
            }
            _taskView.Sort((a, b) => b.Score.CompareTo(a.Score));
            int n = Math.Min(_taskView.Count, 80);
            long now = FleetManager.CurrentTick;
            for (int i = 0; i < n; i++)
            {
                TaskRec t = _taskView[i];
                int room = t.Remaining;
                long wait = now - t.SinceTick; if (wait < 0) wait = 0;
                _sb.Append("[").Append(t.Score.ToString("0.000")).Append("] ")
                   .Append("稀缺 ").Append(t.Need.ToString("0.00"))
                   .Append(" 满载 ").Append(t.Fill.ToString("0.00"))
                   .Append(" 距离 ").Append(t.DistF.ToString("0.00"))
                   .Append(" 等待 ").Append(wait).Append("t")
                   .Append(" | 供 gid").Append(t.SupplyGid).Append(':').Append(t.SupplyIdx)
                   .Append(" → 需 gid").Append(t.DemandGid).Append(':').Append(t.DemandIdx)
                   .Append(" 物品").Append(t.ItemId)
                   .Append(" 可运").Append(Math.Max(0, room))
                   .Append("（承诺 未装").Append(t.ReservedOut).Append("/在途").Append(t.ReservedIn).Append("）")
                   .Append(t.AssignedShipId != 0 ? " 已派船" : " 待指派")
                   .AppendLine();
            }
            if (_taskView.Count > n) _sb.AppendLine("... 其余 ").Append(_taskView.Count - n).Append(" 条未显示");
        }

        private static void DrawBody()
        {
            int total, parkedHome, away, flying, taskCount, pendingCount;
            lock (FleetManager.Lock)
            {
                total = FleetManager.Ships.Count;
                parkedHome = away = flying = 0;
                for (int i = 0; i < FleetManager.Ships.Count; i++)
                {
                    SharedShip s = FleetManager.Ships[i];
                    if (s.Flying) { flying++; away++; }
                    else if (s.StationGid == s.HubGid) parkedHome++;
                    else away++;
                }
                taskCount = FleetManager.Tasks.Count;
                pendingCount = 0;
                foreach (KeyValuePair<long, TaskRec> kv in FleetManager.Tasks)
                {
                    TaskRec t = kv.Value;
                    if (t.AssignedShipId == 0 && t.Remaining > 0) pendingCount++;
                }
            }

            GUILayout.Label("共享船 " + total + " 艘（母港停靠 " + parkedHome + " · 外出/在途 " + away + "，其中飞行 " + flying + "）    任务 " + taskCount + "（待指派 " + pendingCount + "）    tick " + FleetManager.CurrentTick, _titleStyle);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("全部召回", _btnStyle, GUILayout.Width(90f), GUILayout.Height(26f))) FleetManager.RecallAll();
            if (GUILayout.Button("归还全部共享船并关闭共享", _btnStyle, GUILayout.Width(210f), GUILayout.Height(26f))) FleetManager.ReturnAllToPlayer();
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("关闭", _btnStyle, GUILayout.Width(70f), GUILayout.Height(26f))) Visible = false;
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button((_tab == 0 ? "● " : "") + "船队", _btnStyle, GUILayout.Width(100f))) _tab = 0;
            if (GUILayout.Button((_tab == 1 ? "● " : "") + "站点开关", _btnStyle, GUILayout.Width(120f))) _tab = 1;
            if (GUILayout.Button((_tab == 2 ? "● " : "") + "任务队列", _btnStyle, GUILayout.Width(120f))) _tab = 2;
            GUILayout.EndHorizontal();

            if (_tab == 1)
            {
                DrawStationTab();
                return;
            }

            lock (FleetManager.Lock)
            {
                if (_tab == 0) BuildFleetText();
                else BuildTaskText();
            }

            _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));
            GUILayout.Label(_sb.ToString(), _labelStyle, GUILayout.ExpandWidth(true));
            GUILayout.EndScrollView();

            if (_tab == 0)
                GUILayout.Label("提示：关闭「共享」会把该站的共享船立刻放回本站船盘并按原版逻辑运行；取回/清空/拆站会由原版按 5002 退还并自动释放收编。", _smallStyle);
        }

        private static void DrawStationTab()
        {
            _stations.Clear();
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
                    _stations.Add(st);
                }
            }

            if (_stations.Count == 0)
            {
                GUILayout.Label("当前存档没有可用的星际物流站。", _labelStyle);
                return;
            }
            GUILayout.Label("每个星际物流站两个开关：「共享」= 本站船并入共享船队并成为母港；「接受共享」= 允许共享船为本站的供需运输。开启「共享」时会自动打开「接受共享」。", _smallStyle);

            _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));
            for (int i = 0; i < _stations.Count; i++)
            {
                StationComponent st = _stations[i];
                bool share = FleetManager.IsShareOn(st);
                bool accept = FleetManager.IsAcceptOn(st);
                int slots = st.workShipDatas != null ? st.workShipDatas.Length : 0;
                int away = 0;
                if (share) lock (FleetManager.Lock) { away = FleetManager.CountAwayLocked(st.gid); }
                string info = "gid " + st.gid + " · 行星 " + st.planetId + " · 船位 " + (st.idleShipCount + st.workShipCount) + "/" + slots + " · 翘曲器 " + st.warperCount;
                if (share) info += " · 外出 " + away;

                GUILayout.BeginHorizontal();
                GUILayout.Label(info, _smallStyle, GUILayout.Width(430f));
                if (GUILayout.Button(share ? "共享: 开" : "共享: 关", _btnStyle, GUILayout.Width(86f)))
                {
                    FleetManager.SetShare(st, !share);
                }
                if (GUILayout.Button(accept ? "接受共享: 开" : "接受共享: 关", _btnStyle, GUILayout.Width(120f)))
                {
                    FleetManager.SetAccept(st, !accept);
                }
                if (share)
                {
                    if (GUILayout.Button("召回船", _btnStyle, GUILayout.Width(76f))) FleetManager.RecallHub(st.gid);
                }
                GUILayout.EndHorizontal();
            }
            GUILayout.EndScrollView();
        }
    }
}
