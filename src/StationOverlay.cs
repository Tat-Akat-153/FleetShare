using System;
using UnityEngine;

namespace FleetShare
{
    /// <summary>
    /// 贴在站点窗口上的 IMGUI 操作条：
    /// 「共享: 开/关」「接受共享: 开/关」「召回船」+ 在途数。
    /// 覆盖两种窗口：旧物流站窗口 UIStationWindow 与控制面板站点检查器 UIControlPanelStationInspector。
    /// 位置按窗口 RectTransform 的实时屏幕矩形计算，贴在窗口上方（顶部放不下则贴下方）。
    /// </summary>
    public static class StationOverlay
    {
        private static bool _ready;
        private static Font _font;
        private static GUIStyle _box, _title, _hint, _btnGrey, _btnOn;
        private static Texture2D _tBox, _tGreyN, _tGreyH, _tGreyD, _tOnN, _tOnH, _tOnD;

        public static void OnGUI()
        {
            if (GameMain.data == null) return;
            try
            {
                if (!_ready) InitStyles();

                UIRoot root = UIRoot.instance;
                if (root == null || root.uiGame == null) return;
                UIGame ui = root.uiGame;

                // 1) 控制面板 → 站点检查器
                UIControlPanelStationInspector ins = null;
                if (ui.controlPanelWindow != null) ins = ui.controlPanelWindow.stationInspector;
                if (ins != null && ins.active && ins.station != null && IsEligible(ins.station))
                {
                    DrawBar(ins.rectTransform, ins.station);
                }

                // 2) 旧物流站窗口
                UIStationWindow win = ui.stationWindow;
                if (win != null && win.active && win.stationId != 0 && win.transport != null)
                {
                    StationComponent[] pool = win.transport.stationPool;
                    int id = win.stationId;
                    if (pool != null && id > 0 && id < pool.Length)
                    {
                        StationComponent st = pool[id];
                        if (st != null && st.id == id && IsEligible(st))
                        {
                            bool sameAsInspector = ins != null && ins.active && ReferenceEquals(ins.station, st);
                            if (!sameAsInspector) DrawBar(win.windowTrans, st);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                FleetLog.Err("StationOverlay.OnGUI", e);
            }
        }

        private static bool IsEligible(StationComponent st)
        {
            return st != null && st.id > 0 && st.isStellar && !st.isCollector && !st.isVeinCollector;
        }

        private static void DrawBar(RectTransform winRt, StationComponent st)
        {
            Rect wr;
            if (!TryGetGuiRect(winRt, out wr)) return;

            const float barH = 36f;
            float barW = Mathf.Clamp(wr.width, 480f, 560f);
            float x = Mathf.Clamp(wr.x, 4f, Mathf.Max(4f, Screen.width - barW - 4f));
            float y = wr.y - barH - 4f;
            if (y < 4f) y = Mathf.Min(Screen.height - barH - 4f, wr.y + wr.height + 4f);
            if (y < 3f) y = 3f;

            bool share = FleetManager.IsShareOn(st);
            bool accept = FleetManager.IsAcceptOn(st);
            int away = 0;
            if (share) lock (FleetManager.Lock) { away = FleetManager.CountAwayLocked(st.gid); }

            GUI.Box(new Rect(x, y, barW, barH), GUIContent.none, _box);
            GUI.Label(new Rect(x + 10f, y + 8f, 80f, 20f), "货船共享", _title);

            if (GUI.Button(new Rect(x + 88f, y + 6f, 96f, 24f), share ? "共享: 开" : "共享: 关", share ? _btnOn : _btnGrey))
            {
                FleetManager.SetShare(st, !share);
            }
            if (GUI.Button(new Rect(x + 190f, y + 6f, 116f, 24f), accept ? "接受共享: 开" : "接受共享: 关", accept ? _btnOn : _btnGrey))
            {
                FleetManager.SetAccept(st, !accept);
            }
            if (share)
            {
                if (GUI.Button(new Rect(x + 312f, y + 6f, 78f, 24f), "召回船", _btnGrey))
                {
                    FleetManager.RecallHub(st.gid);
                }
                GUI.Label(new Rect(x + 398f, y + 8f, 80f, 20f), "在途 " + away, _hint);
            }
            else
            {
                GUI.Label(new Rect(x + 312f, y + 8f, 180f, 20f), "开启共享后本站成为母港", _hint);
            }
        }

        private static bool TryGetGuiRect(RectTransform rt, out Rect gui)
        {
            gui = default(Rect);
            if (rt == null) return false;
            Vector3[] c = new Vector3[4];
            try { rt.GetWorldCorners(c); } catch { return false; }
            Canvas canvas = rt.GetComponentInParent<Canvas>();
            Camera cam = null;
            if (canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay) cam = canvas.worldCamera;
            Vector2 bl = RectTransformUtility.WorldToScreenPoint(cam, c[0]);
            Vector2 tr = RectTransformUtility.WorldToScreenPoint(cam, c[2]);
            float w = tr.x - bl.x;
            float h = tr.y - bl.y;
            if (w < 40f || h < 40f || float.IsNaN(w) || float.IsNaN(h)) return false;
            gui = new Rect(bl.x, Screen.height - tr.y, w, h);
            return true;
        }

        private static Texture2D MakeTex(float r, float g, float b, float a)
        {
            Texture2D t = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            t.SetPixel(0, 0, new Color(r, g, b, a));
            t.Apply();
            t.hideFlags = HideFlags.HideAndDontSave;
            return t;
        }

        private static GUIStyle MakeBtn(Texture2D n, Texture2D h, Texture2D d)
        {
            GUIStyle s = new GUIStyle();
            s.normal.background = n;
            s.hover.background = h;
            s.active.background = d;
            s.focused.background = n;
            s.onNormal.background = n;
            s.normal.textColor = new Color(0.93f, 0.96f, 0.98f, 1f);
            s.hover.textColor = Color.white;
            s.active.textColor = Color.white;
            s.focused.textColor = new Color(0.93f, 0.96f, 0.98f, 1f);
            s.font = _font;
            s.fontSize = 13;
            s.alignment = TextAnchor.MiddleCenter;
            s.border = new RectOffset(0, 0, 0, 0);
            s.margin = new RectOffset(0, 0, 0, 0);
            s.padding = new RectOffset(2, 2, 2, 2);
            return s;
        }

        private static void InitStyles()
        {
            _ready = true;
            try
            {
                _font = Font.CreateDynamicFontFromOSFont(new string[] { "Microsoft YaHei", "Microsoft YaHei UI", "SimHei", "SimSun", "Arial Unicode MS", "Arial" }, 13);
            }
            catch { _font = null; }
            if (_font == null) return;

            _tBox = MakeTex(0.05f, 0.08f, 0.12f, 0.95f);
            _tGreyN = MakeTex(0.16f, 0.21f, 0.28f, 0.98f);
            _tGreyH = MakeTex(0.23f, 0.30f, 0.39f, 0.98f);
            _tGreyD = MakeTex(0.10f, 0.14f, 0.19f, 0.98f);
            _tOnN = MakeTex(0.08f, 0.34f, 0.44f, 0.98f);
            _tOnH = MakeTex(0.11f, 0.43f, 0.54f, 0.98f);
            _tOnD = MakeTex(0.06f, 0.26f, 0.34f, 0.98f);

            _box = new GUIStyle();
            _box.normal.background = _tBox;
            _box.border = new RectOffset(0, 0, 0, 0);

            _title = new GUIStyle();
            _title.font = _font;
            _title.fontSize = 13;
            _title.fontStyle = FontStyle.Bold;
            _title.alignment = TextAnchor.MiddleLeft;
            _title.normal.textColor = new Color(0.55f, 0.86f, 0.95f, 1f);

            _hint = new GUIStyle(_title);
            _hint.fontStyle = FontStyle.Normal;
            _hint.fontSize = 12;
            _hint.normal.textColor = new Color(0.72f, 0.78f, 0.85f, 1f);

            _btnGrey = MakeBtn(_tGreyN, _tGreyH, _tGreyD);
            _btnOn = MakeBtn(_tOnN, _tOnH, _tOnD);
        }
    }
}
