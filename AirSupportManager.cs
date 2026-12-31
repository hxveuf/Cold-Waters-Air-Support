using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace ColdWatersAirSupport
{
    internal enum SupportMission
    {
        ShipStrike = 0,
        SubStrike = 1
    }

    /// <summary>
    /// 空中支援管理器：战术地图专用 UI（两颗按钮 + 冷却/状态文字）、点选打击点、召唤飞机。
    /// 全部引用都在每帧重新获取并做空判断，切关卡后自动重建 UI。
    /// </summary>
    internal class AirSupportManager : MonoBehaviour
    {
        internal static AirSupportManager Instance;

        private TacticalMap uiMap;
        private GameObject canvasRoot;
        private RectTransform panelRect;
        private Button shipBtn;
        private Button subBtn;
        private Button satBtn;
        private Text shipLabel;
        private Text subLabel;
        private Text satLabel;

        // 可折叠「机型配置」菜单：位于三颗按钮上方，单列大卡片（飞机型号 + 速度 + 可用武装），点击即切换该任务使用的机型
        private class CfgRow
        {
            internal AirSupportOption option;
            internal Button button;
            internal Text nameLabel;
            internal Text weaponsLabel;
            internal Text speedLabel;
            internal bool shownSelected;
        }

        private class CfgElement
        {
            internal bool isHeader;
            internal Text header;
            internal CfgRow row;
        }

        private Button cfgToggle;
        private Text cfgToggleLabel;
        private bool cfgExpanded;
        private GameObject cfgListRoot;
        private RectTransform cfgListRect;
        private Text cfgHeaderShip;
        private Text cfgHeaderSub;
        private readonly List<CfgRow> cfgRows = new List<CfgRow>();
        private readonly List<CfgElement> cfgElements = new List<CfgElement>();
        private int cfgBuiltVersion = -1;
        private float cfgRowHeight = 38f;
        private float cfgListOffsetY = 86f;

        // 面板宽度/左边距：动态对齐原生左下「敌我信息框」（画布单位）
        private float panelWidth = 267f;
        private float panelLeft = 8f;
        private float lastBasePx = -1f;
        private const float MinPanelWidth = 240f;
        private const float MaxPanelWidth = 330f;
        private const float FallbackPanelWidth = 267f;

        private float shipCooldown;
        private float subCooldown;
        private AirSupportSortie shipFlight;
        private AirSupportSortie subFlight;

        private bool placing;
        private SupportMission placingMission;
        private bool repicking;             // 架次执行中：在地图上重标最终航点（单击即改，右键取消）
        private SupportMission repickMission;
        private bool satPicking;            // 电子侦察卫星：等待玩家在地图上选侦察中心点
        private bool pickHasFirst;          // 已点第一点（入场方向起点），等待第二点（航点）
        private Vector3 pickFirstWp;        // 第一点的世界坐标（y=1000）
        private RectTransform pickArrow;    // 两点选点时的动态箭头（方向 = 第一点 → 鼠标）
        private RectTransform pickDotA;
        private RectTransform pickDotB;
        private Sprite pickArrowSprite;
        private bool warnedArrowDiff;

        private GameObject shipMarker;
        private GameObject subMarker;
        private GameObject probe;
        private static Font uiFont;
        private CanvasScaler uiScaler;
        private float currentScale = 1f;
        private float lastLoggedLayoutY = -999f;
        private bool warnedPickDiff;

        internal static void EnsureCreated()
        {
            if (Instance != null)
            {
                return;
            }
            GameObject go = new GameObject("AirSupportManager");
            UnityEngine.Object.DontDestroyOnLoad(go);
            Instance = go.AddComponent<AirSupportManager>();
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
        }

        private static TacticalMap GetTacticalMap()
        {
            UIFunctions uf = UIFunctions.globaluifunctions;
            if (uf == null || uf.playerfunctions == null || uf.playerfunctions.sensormanager == null)
            {
                return null;
            }
            return uf.playerfunctions.sensormanager.tacticalmap;
        }

        private void Update()
        {
            try
            {
                Tick();
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("manager update error: " + e);
            }
        }

        private void Tick()
        {
            if (!AirSupportPlugin.Enabled)
            {
                if (canvasRoot != null || uiMap != null)
                {
                    DestroyUi();
                }
                return;
            }

            TacticalMap tm = GetTacticalMap();
            if (tm == null)
            {
                if (canvasRoot != null || uiMap != null)
                {
                    DestroyUi();
                }
                return;
            }

            if (tm != uiMap)
            {
                DestroyUi();
                uiMap = tm;
                BuildUi();
            }

            float dt = Time.unscaledDeltaTime;
            if (shipCooldown > 0f)
            {
                shipCooldown = Mathf.Max(0f, shipCooldown - dt);
            }
            if (subCooldown > 0f)
            {
                subCooldown = Mathf.Max(0f, subCooldown - dt);
            }
            // 编队全部飞机结束（击落/爬升脱离/超时）后释放架次，UI 与地图标记随之恢复
            if (shipFlight != null && !shipFlight.IsActive)
            {
                shipFlight = null;
            }
            if (subFlight != null && !subFlight.IsActive)
            {
                subFlight = null;
            }

            PlayerFunctions pf = UIFunctions.globaluifunctions != null ? UIFunctions.globaluifunctions.playerfunctions : null;
            // 只认“关卡内 + 全屏战术地图”：主菜单残留的 background/静态状态全部排除，HUD 小地图模式也不显示、不可选点。
            bool fullMapOpen = AddFields.levelLoaded && TacticalMap.tacMapEnabled && tm.background != null && tm.background.activeSelf;

            if (canvasRoot != null && canvasRoot.activeSelf != fullMapOpen)
            {
                canvasRoot.SetActive(fullMapOpen);
            }
            if (!fullMapOpen && placing)
            {
                CancelPlacement("地图关闭");
            }
            if (!fullMapOpen && repicking)
            {
                CancelRepick("地图关闭");
            }
            if (!fullMapOpen && satPicking)
            {
                CancelSatPick("地图关闭");
            }
            if (repicking)
            {
                AirSupportSortie rf = repickMission == SupportMission.ShipStrike ? shipFlight : subFlight;
                if (rf == null)
                {
                    CancelRepick("sortie ended");
                }
            }
            if (fullMapOpen)
            {
                SyncUiScale(pf);
                UpdatePanelLayout(fullMapOpen);
                EnsureCfgMenu();
            }

            if (placing && fullMapOpen)
            {
                if (Input.GetMouseButtonDown(1))
                {
                    CancelPlacement("右键取消");
                }
                else if (Input.GetMouseButtonDown(0))
                {
                    if (IsPointerOverOwnPanel())
                    {
                        AirSupportPlugin.Trace("pick ignored: over own panel");
                    }
                    else
                    {
                        Vector3 rawWp = MouseToWorld(tm);
                        if (rawWp != Vector3.zero)
                        {
                            rawWp.y = 1000f;
                            if (!pickHasFirst)
                            {
                                // 第 1 点：入场方向起点（只定方向，不限范围）
                                pickFirstWp = rawWp;
                                pickHasFirst = true;
                                EnsurePickVisuals();
                                AirSupportPlugin.Trace("pick point 1 (direction start): wp=" + pickFirstWp +
                                                       " mouse=" + Input.mousePosition + " zoomFactor=" + tm.zoomFactor);
                            }
                            else
                            {
                                // 第 2 点：最终航点；入场方向 = 第 1 点 → 第 2 点
                                Vector3 wp = ClampToCallRange(rawWp);
                                Vector3 a = pickFirstWp;
                                Vector3 d = wp - a;
                                d.y = 0f;
                                bool realDir = d.sqrMagnitude >= 4f;
                                Vector3 dir = realDir ? d.normalized : FallbackEntryDir(wp);
                                SupportMission m = placingMission;
                                placing = false;
                                pickHasFirst = false;
                                HidePickVisuals();
                                AirSupportPlugin.Trace("pick: point1=" + a + " point2=" + wp + " dir=" + dir +
                                                       " (" + (realDir ? "two points" : "points too close, fallback player->waypoint dir") + ")" +
                                                       " mouse=" + Input.mousePosition + " zoomFactor=" + tm.zoomFactor +
                                                       " orthFactor=" + tm.orthFactor);
                                Launch(tm, m, wp, dir, a);
                            }
                        }
                        else
                        {
                            AirSupportPlugin.WarnMsg("pick failed: MouseToWorld returned zero at " + Input.mousePosition);
                        }
                    }
                }
                if (placing && pickHasFirst)
                {
                    UpdatePickArrow(tm);
                }
            }

            // 执行中重标最终航点：左键单击地图即改航点、右键取消；箭头从当前航点指向鼠标（新的飞行方向）
            if (repicking && fullMapOpen)
            {
                if (Input.GetMouseButtonDown(1))
                {
                    CancelRepick("右键取消");
                }
                else if (Input.GetMouseButtonDown(0))
                {
                    if (IsPointerOverOwnPanel())
                    {
                        AirSupportPlugin.Trace("retarget pick ignored: over own panel");
                    }
                    else
                    {
                        Vector3 rawWp = MouseToWorld(tm);
                        if (rawWp != Vector3.zero)
                        {
                            rawWp.y = 1000f;
                            Vector3 wp = ClampToCallRange(rawWp);
                            SupportMission m = repickMission;
                            repicking = false;
                            HidePickVisuals();
                            AirSupportPlugin.Trace("retarget pick: " + m + " new wp=" + wp + " mouse=" + Input.mousePosition +
                                                   " zoomFactor=" + tm.zoomFactor + " orthFactor=" + tm.orthFactor);
                            ApplyWaypoint(m, wp);
                        }
                        else
                        {
                            AirSupportPlugin.WarnMsg("retarget pick failed: MouseToWorld returned zero at " + Input.mousePosition);
                        }
                    }
                }
                if (repicking)
                {
                    UpdateRepickArrow(tm);
                }
            }

            // 电子侦察卫星：左键单击地图选侦察中心点，右键取消
            if (satPicking && fullMapOpen)
            {
                if (Input.GetMouseButtonDown(1))
                {
                    CancelSatPick("右键取消");
                }
                else if (Input.GetMouseButtonDown(0))
                {
                    if (IsPointerOverOwnPanel())
                    {
                        AirSupportPlugin.Trace("satellite pick ignored: over own panel");
                    }
                    else
                    {
                        Vector3 rawWp = MouseToWorld(tm);
                        if (rawWp != Vector3.zero)
                        {
                            rawWp.y = 1000f;
                            Vector3 wp = ClampToCallRange(rawWp);
                            satPicking = false;
                            AirSupportPlugin.Trace("satellite pick: center=" + wp + " mouse=" + Input.mousePosition +
                                                   " zoomFactor=" + tm.zoomFactor + " orthFactor=" + tm.orthFactor);
                            AirSupportSatellite.Begin(wp);
                        }
                        else
                        {
                            AirSupportPlugin.WarnMsg("satellite pick failed: MouseToWorld returned zero at " + Input.mousePosition);
                        }
                    }
                }
            }

            // 航点标记随缩放刷新；架次结束即清除
            if (shipFlight == null)
            {
                if (shipMarker != null)
                {
                    UnityEngine.Object.Destroy(shipMarker);
                    shipMarker = null;
                }
            }
            else if (shipMarker != null)
            {
                UpdateMarkerPos(shipMarker, shipFlight.StrikePoint, tm);
            }
            if (subFlight == null)
            {
                if (subMarker != null)
                {
                    UnityEngine.Object.Destroy(subMarker);
                    subMarker = null;
                }
            }
            else if (subMarker != null)
            {
                UpdateMarkerPos(subMarker, subFlight.StrikePoint, tm);
            }

            RefreshUi();
            AirSupportDatalink.Tick();
            AirSupportSatellite.Tick(tm);
            AirSupportTorpedoPatches.PurgeIfNeeded();
        }

        // ======================= UI =======================

        private static Font GetFont()
        {
            if (uiFont != null)
            {
                return uiFont;
            }
            try
            {
                uiFont = Font.CreateDynamicFontFromOSFont(new string[] { "Microsoft YaHei", "Microsoft YaHei UI", "SimHei", "Arial" }, 24);
            }
            catch (Exception)
            {
                uiFont = null;
            }
            if (uiFont == null)
            {
                try
                {
                    uiFont = Resources.GetBuiltinResource<Font>("Arial.ttf");
                }
                catch (Exception)
                {
                }
            }
            return uiFont;
        }

        private void BuildUi()
        {
            canvasRoot = new GameObject("AirSupportCanvas");
            Canvas canvas = canvasRoot.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 30000;
            CanvasScaler scaler = canvasRoot.AddComponent<CanvasScaler>();
            // 固定像素模式，scaleFactor 每帧同步为游戏 HUD 的 hudScaler.scaleFactor（hud size 设置）
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
            scaler.scaleFactor = 1f;
            uiScaler = scaler;
            currentScale = 1f;
            canvasRoot.AddComponent<GraphicRaycaster>();

            if (EventSystem.current == null)
            {
                GameObject es = new GameObject("AirSupportEventSystem");
                es.AddComponent<EventSystem>();
                es.AddComponent<StandaloneInputModule>();
            }

            GameObject panel = new GameObject("Panel", typeof(RectTransform));
            panel.transform.SetParent(canvasRoot.transform, false);
            panelRect = (RectTransform)panel.transform;
            panelRect.anchorMin = new Vector2(0f, 0f);
            panelRect.anchorMax = new Vector2(0f, 0f);
            panelRect.pivot = new Vector2(0f, 0f);
            panelRect.anchoredPosition = new Vector2(panelLeft, 140f);
            panelRect.sizeDelta = new Vector2(panelWidth, 90f);
            Image bg = panel.AddComponent<Image>();
            bg.color = new Color(0.02f, 0.06f, 0.10f, 0.55f);
            bg.raycastTarget = false;

            shipBtn = MakeButton(panel.transform, "ShipBtn", new Vector2(8f, 8f), new Vector2(80f, 42f), OnShipClicked, out shipLabel, 12);
            subBtn = MakeButton(panel.transform, "SubBtn", new Vector2(92f, 8f), new Vector2(80f, 42f), OnSubClicked, out subLabel, 12);
            satBtn = MakeButton(panel.transform, "SatBtn", new Vector2(176f, 8f), new Vector2(80f, 42f), OnSatClicked, out satLabel, 12);

            // 按钮上方：可折叠的「机型配置」菜单开关（展开后在开关上方列出对舰/对潜可用机型与武装）
            cfgToggle = MakeButton(panel.transform, "CfgToggle", new Vector2(8f, 54f), new Vector2(panelWidth - 16f, 28f), OnCfgToggleClicked, out cfgToggleLabel, 12);
            cfgToggleLabel.alignment = TextAnchor.MiddleLeft;
            RectTransform trt = (RectTransform)cfgToggleLabel.transform;
            trt.offsetMin = new Vector2(8f, 2f);
            trt.offsetMax = new Vector2(-8f, -2f);
            cfgExpanded = false;
            cfgBuiltVersion = -1;

            AirSupportPlugin.Trace("UI built");
        }

        // 机型配置列表：数据表就绪或刷新后重建一次（单列大卡片：飞机型号 + 速度 + 可用武装，点击即选为该任务机型）
        private void EnsureCfgMenu()
        {
            if (panelRect == null)
            {
                return;
            }
            Database db = UIFunctions.globaluifunctions != null ? UIFunctions.globaluifunctions.database : null;
            if (db == null)
            {
                return;
            }
            AirSupportLoadout.EnsureBuilt(db);
            if (cfgListRoot != null && cfgBuiltVersion == AirSupportLoadout.Version)
            {
                return;
            }
            BuildCfgList();
            RebuildLayout();
        }

        private static void Place(RectTransform rt, float x, float y, float w, float h)
        {
            if (rt == null)
            {
                return;
            }
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.zero;
            rt.pivot = Vector2.zero;
            rt.anchoredPosition = new Vector2(x, y);
            rt.sizeDelta = new Vector2(w, h);
        }

        private void BuildCfgList()
        {
            if (cfgListRoot != null)
            {
                UnityEngine.Object.Destroy(cfgListRoot);
                cfgListRoot = null;
            }
            cfgRows.Clear();
            cfgElements.Clear();
            cfgListRect = null;
            cfgHeaderShip = null;
            cfgHeaderSub = null;
            cfgBuiltVersion = AirSupportLoadout.Version;

            int shipCount = 0;
            int subCount = 0;
            for (int i = 0; i < AirSupportLoadout.Options.Count; i++)
            {
                if (AirSupportLoadout.Options[i].mission == SupportMission.ShipStrike) shipCount++;
                else subCount++;
            }
            if (shipCount + subCount <= 0)
            {
                return;
            }

            cfgListRoot = new GameObject("CfgList", typeof(RectTransform));
            cfgListRoot.transform.SetParent(panelRect, false);
            cfgListRect = (RectTransform)cfgListRoot.transform;
            cfgListRect.anchorMin = Vector2.zero;
            cfgListRect.anchorMax = Vector2.zero;
            cfgListRect.pivot = Vector2.zero;
            cfgListRect.anchoredPosition = new Vector2(0f, cfgListOffsetY);
            cfgListRect.sizeDelta = new Vector2(MenuWidthTarget, 0f);
            Image lbg = cfgListRoot.AddComponent<Image>();
            lbg.color = new Color(0.02f, 0.06f, 0.10f, 0.72f);
            lbg.raycastTarget = false;

            cfgHeaderShip = MakeCfgHeader("对舰空袭机型", new Color(1f, 0.72f, 0.45f, 0.95f));
            cfgHeaderSub = MakeCfgHeader("对潜攻击机型", new Color(0.55f, 0.90f, 0.86f, 0.95f));
            cfgHeaderShip.gameObject.SetActive(false);
            cfgHeaderSub.gameObject.SetActive(false);

            bool shipHeaderAdded = false;
            bool subHeaderAdded = false;
            for (int i = 0; i < AirSupportLoadout.Options.Count; i++)
            {
                AirSupportOption o = AirSupportLoadout.Options[i];
                if (o.mission == SupportMission.ShipStrike && !shipHeaderAdded)
                {
                    shipHeaderAdded = true;
                    cfgHeaderShip.gameObject.SetActive(true);
                    cfgElements.Add(new CfgElement { isHeader = true, header = cfgHeaderShip });
                }
                else if (o.mission == SupportMission.SubStrike && !subHeaderAdded)
                {
                    subHeaderAdded = true;
                    cfgHeaderSub.gameObject.SetActive(true);
                    cfgElements.Add(new CfgElement { isHeader = true, header = cfgHeaderSub });
                }
                CfgRow row = MakeCfgRow(o);
                cfgRows.Add(row);
                cfgElements.Add(new CfgElement { isHeader = false, row = row });
            }
            AirSupportPlugin.Trace("loadout menu rows built: rows=" + cfgRows.Count + " ship=" + shipCount + " sub=" + subCount +
                                   " elements=" + cfgElements.Count + " panelWidth=" + panelWidth.ToString("0.#"));
        }

        private Text MakeCfgHeader(string text, Color color)
        {
            Text t = MakeText(cfgListRoot.transform, "CfgHeader", text, 13, TextAnchor.MiddleLeft);
            t.color = color;
            return t;
        }

        private CfgRow MakeCfgRow(AirSupportOption o)
        {
            AirSupportOption captured = o;
            Text nameLabel;
            Button b = MakeButton(cfgListRoot.transform, "Cfg_" + o.mission + "_" + o.prefabName,
                Vector2.zero, new Vector2(420f, 44f), delegate { OnOptionClicked(captured); }, out nameLabel, 14);
            nameLabel.alignment = TextAnchor.MiddleLeft;
            nameLabel.fontSize = 14;
            nameLabel.color = new Color(0.92f, 0.96f, 1f, 1f);
            nameLabel.text = o.displayName;

            Text speed = MakeText(b.transform, "Speed", o.speedText, 13, TextAnchor.MiddleRight);
            speed.color = new Color(0.62f, 0.90f, 1f, 1f);
            RectTransform srt = (RectTransform)speed.transform;
            srt.anchorMin = new Vector2(1f, 1f);
            srt.anchorMax = new Vector2(1f, 1f);
            srt.pivot = new Vector2(1f, 1f);
            srt.anchoredPosition = new Vector2(-10f, -2f);
            srt.sizeDelta = new Vector2(96f, 21f);

            Text weapons = MakeText(b.transform, "Weapons", o.weaponsLine, 12, TextAnchor.MiddleLeft);
            weapons.supportRichText = true;
            weapons.horizontalOverflow = HorizontalWrapMode.Overflow;

            CfgRow cr = new CfgRow();
            cr.option = o;
            cr.button = b;
            cr.nameLabel = nameLabel;
            cr.weaponsLabel = weapons;
            cr.speedLabel = speed;
            cr.shownSelected = false;
            return cr;
        }

        private const float HeaderH = 20f;
        private const float MenuWidthTarget = 470f;

        // 统一布局：按 panelWidth 排按钮、折叠开关与配置卡片；卡片高度自适应可用屏幕高度
        private void RebuildLayout()
        {
            if (panelRect == null)
            {
                return;
            }
            float W = panelWidth;
            float pad = 8f;
            float gap = 4f;
            float bh = 42f;
            float by = 8f;
            float bw = (W - pad * 2f - gap * 2f) / 3f;
            Place(shipBtn != null ? (RectTransform)shipBtn.transform : null, pad, by, bw, bh);
            Place(subBtn != null ? (RectTransform)subBtn.transform : null, pad + bw + gap, by, bw, bh);
            Place(satBtn != null ? (RectTransform)satBtn.transform : null, pad + (bw + gap) * 2f, by, bw, bh);
            float ty = by + bh + 4f;
            float th = 28f;
            Place(cfgToggle != null ? (RectTransform)cfgToggle.transform : null, pad, ty, W - pad * 2f, th);
            cfgListOffsetY = ty + th + 4f;

            int n = cfgRows.Count;
            float s = Mathf.Max(0.01f, currentScale);
            float basePx = lastBasePx > 0f ? lastBasePx : 144f * s;
            float availUnits = (Screen.height - basePx - 10f * s) / s;
            // 展开的机型菜单不受左下信息框宽度限制：固定更宽的单列卡片（仍限制在屏幕内）
            float screenWUnits = Screen.width / s;
            float menuW = Mathf.Min(MenuWidthTarget, Mathf.Max(W, screenWUnits - panelLeft - 12f));
            if (menuW < W)
            {
                menuW = W;
            }

            float rowH = 44f;
            if (n > 0)
            {
                float need = cfgListOffsetY + 2f + HeaderH + 2f + n * (rowH + 2f) + 4f;
                if (need > availUnits && availUnits > 240f)
                {
                    float fit = Mathf.Floor((availUnits - cfgListOffsetY - 2f - HeaderH - 2f - 4f) / n) - 2f;
                    rowH = Mathf.Clamp(fit, 36f, 44f);
                }
            }
            cfgRowHeight = rowH;

            float bodyH = 2f;
            for (int i = 0; i < cfgElements.Count; i++)
            {
                CfgElement el = cfgElements[i];
                bodyH += (el.isHeader ? HeaderH : rowH) + 2f;
            }
            bodyH += 2f; // 底部留白

            if (cfgListRoot != null && cfgListRect != null && n > 0)
            {
                cfgListRect.anchoredPosition = new Vector2(0f, cfgListOffsetY);
                cfgListRect.sizeDelta = new Vector2(menuW, bodyH);
                float cursor = bodyH - 2f;
                float colW = menuW - pad * 2f;
                for (int i = 0; i < cfgElements.Count; i++)
                {
                    CfgElement el = cfgElements[i];
                    if (el.isHeader)
                    {
                        Place((RectTransform)el.header.transform, pad + 4f, cursor - HeaderH, colW - 8f, HeaderH);
                        cursor -= HeaderH + 2f;
                    }
                    else
                    {
                        CfgRow r = el.row;
                        Place((RectTransform)r.button.transform, pad, cursor - rowH, colW, rowH);
                        // 第一行：机型名（左） + 速度（右）；第二行：可用武装
                        RectTransform nrt = (RectTransform)r.nameLabel.transform;
                        nrt.anchorMin = Vector2.zero;
                        nrt.anchorMax = Vector2.one;
                        nrt.offsetMin = new Vector2(12f, rowH - 22f);
                        nrt.offsetMax = new Vector2(-108f, -1f);
                        RectTransform wrt = (RectTransform)r.weaponsLabel.transform;
                        wrt.anchorMin = Vector2.zero;
                        wrt.anchorMax = Vector2.one;
                        wrt.offsetMin = new Vector2(12f, 3f);
                        wrt.offsetMax = new Vector2(-10f, -(rowH - 20f));
                        cursor -= rowH + 2f;
                    }
                }
            }

            bool expanded = cfgExpanded && n > 0 && cfgListRoot != null;
            float panelH = expanded ? (cfgListOffsetY + bodyH + 2f) : (cfgListOffsetY + 4f);
            Vector2 wantSize = new Vector2(W, panelH);
            if ((panelRect.sizeDelta - wantSize).sqrMagnitude > 0.01f)
            {
                panelRect.sizeDelta = wantSize;
            }
            if (cfgListRoot != null && cfgListRoot.activeSelf != expanded)
            {
                cfgListRoot.SetActive(expanded);
            }
        }

        private void OnCfgToggleClicked()
        {
            cfgExpanded = !cfgExpanded;
            RebuildLayout();
            AirSupportPlugin.Trace("loadout menu " + (cfgExpanded ? "expanded" : "collapsed"));
        }

        private void OnOptionClicked(AirSupportOption o)
        {
            if (o == null)
            {
                return;
            }
            bool changed = AirSupportLoadout.Select(o);
            ApplyCfgSelectionVisual(false);
            AirSupportPlugin.Trace("loadout selected: " + o.mission + " aircraft=" + o.prefabName + " (" + o.displayName + ")" +
                                   " weapon=" + o.weaponName + "x" + o.ammo + " changed=" + changed);
        }

        private void ApplyCfgSelectionVisual(bool force)
        {
            AirSupportOption selShip = AirSupportLoadout.GetSelected(SupportMission.ShipStrike);
            AirSupportOption selSub = AirSupportLoadout.GetSelected(SupportMission.SubStrike);
            for (int i = 0; i < cfgRows.Count; i++)
            {
                CfgRow r = cfgRows[i];
                if (r == null || r.button == null || r.nameLabel == null)
                {
                    continue;
                }
                bool sel = r.option == selShip || r.option == selSub;
                if (!force && r.shownSelected == sel)
                {
                    continue;
                }
                r.shownSelected = sel;
                r.nameLabel.text = (sel ? "● " : "") + r.option.displayName;
                r.nameLabel.color = sel ? new Color(1f, 0.86f, 0.45f, 1f) : new Color(0.92f, 0.96f, 1f, 1f);
                ColorBlock cb = r.button.colors;
                cb.normalColor = sel ? new Color(0.26f, 0.42f, 0.22f, 0.98f) : new Color(0.11f, 0.25f, 0.38f, 0.95f);
                cb.highlightedColor = sel ? new Color(0.32f, 0.52f, 0.26f, 1f) : new Color(0.20f, 0.42f, 0.60f, 0.98f);
                cb.pressedColor = new Color(0.09f, 0.20f, 0.30f, 1f);
                r.button.colors = cb;
            }
        }


        private static Text MakeText(Transform parent, string name, string text, int size, TextAnchor anchor)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            Text t = go.AddComponent<Text>();
            Font f = GetFont();
            if (f != null)
            {
                t.font = f;
            }
            t.fontSize = size;
            t.alignment = anchor;
            t.color = new Color(0.92f, 0.96f, 1f, 1f);
            t.text = text;
            t.raycastTarget = false;
            t.horizontalOverflow = HorizontalWrapMode.Overflow;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            return t;
        }

        private static Button MakeButton(Transform parent, string name, Vector2 pos, Vector2 size, UnityEngine.Events.UnityAction onClick, out Text label, int fontSize)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            RectTransform rt = (RectTransform)go.transform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.zero;
            rt.pivot = Vector2.zero;
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;

            Image img = go.AddComponent<Image>();
            img.color = Color.white;
            Button b = go.AddComponent<Button>();
            b.targetGraphic = img;
            ColorBlock cb = b.colors;
            cb.normalColor = new Color(0.13f, 0.28f, 0.42f, 0.95f);
            cb.highlightedColor = new Color(0.20f, 0.42f, 0.60f, 0.98f);
            cb.pressedColor = new Color(0.09f, 0.20f, 0.30f, 1f);
            cb.disabledColor = new Color(0.16f, 0.16f, 0.16f, 0.60f);
            cb.colorMultiplier = 1f;
            cb.fadeDuration = 0.05f;
            b.colors = cb;
            b.onClick.AddListener(onClick);

            label = MakeText(go.transform, "Label", "", fontSize, TextAnchor.MiddleCenter);
            RectTransform lrt = (RectTransform)label.transform;
            lrt.anchorMin = Vector2.zero;
            lrt.anchorMax = Vector2.one;
            lrt.pivot = new Vector2(0.5f, 0.5f);
            lrt.offsetMin = new Vector2(4f, 2f);
            lrt.offsetMax = new Vector2(-4f, -2f);
            return b;
        }

        private void RefreshUi()
        {
            if (shipLabel == null || subLabel == null)
            {
                return;
            }
            bool shipBusy = shipFlight != null;
            bool subBusy = subFlight != null;
            bool satEnabled = AirSupportPlugin.SatelliteEnabled;

            shipLabel.text = ButtonLabel("对舰空袭", StatusText(shipBusy, shipCooldown,
                placing && placingMission == SupportMission.ShipStrike, repicking && repickMission == SupportMission.ShipStrike));
            subLabel.text = ButtonLabel("对潜攻击", StatusText(subBusy, subCooldown,
                placing && placingMission == SupportMission.SubStrike, repicking && repickMission == SupportMission.SubStrike));
            if (satLabel != null)
            {
                satLabel.text = ButtonLabel("侦察卫星", SatelliteStatus());
            }

            if (shipBtn != null)
            {
                // 执行中时按钮不锁死：再点一次进入「重标最终航点」模式
                shipBtn.interactable = !placing && !repicking && !satPicking && (shipBusy || shipCooldown <= 0f);
            }
            if (subBtn != null)
            {
                subBtn.interactable = !placing && !repicking && !satPicking && (subBusy || subCooldown <= 0f);
            }
            if (satBtn != null)
            {
                satBtn.interactable = satEnabled && !placing && !repicking && !satPicking &&
                                      AirSupportSatellite.IsIdle && AirSupportSatellite.CooldownRemaining <= 0f;
            }
            if (cfgToggleLabel != null)
            {
                if (cfgExpanded)
                {
                    cfgToggleLabel.text = "▼ 机型配置（点击收起）";
                }
                else
                {
                    AirSupportOption so = AirSupportLoadout.GetSelected(SupportMission.ShipStrike);
                    AirSupportOption uo = AirSupportLoadout.GetSelected(SupportMission.SubStrike);
                    cfgToggleLabel.text = "▶ 机型配置  对舰:" + (so != null ? so.shortName : "-") +
                                          "  对潜:" + (uo != null ? uo.shortName : "-");
                }
            }
            ApplyCfgSelectionVisual(false);
        }

        private static string FormatTime(float seconds)
        {
            int s = Mathf.Max(0, Mathf.CeilToInt(seconds));
            return (s / 60) + ":" + (s % 60).ToString("00");
        }

        private string SatelliteStatus()
        {
            if (satPicking)
            {
                return "选点…";
            }
            if (AirSupportSatellite.Phase == AirSupportSatellite.SatPhase.Pending)
            {
                return "过境 " + Mathf.CeilToInt(AirSupportSatellite.PendingRemaining) + "s";
            }
            if (AirSupportSatellite.Phase == AirSupportSatellite.SatPhase.Active)
            {
                return FormatTime(AirSupportSatellite.ActiveRemaining);
            }
            if (AirSupportSatellite.CooldownRemaining > 0f)
            {
                return "等待 " + Mathf.CeilToInt(AirSupportSatellite.CooldownRemaining) + "s";
            }
            if (!AirSupportPlugin.SatelliteEnabled)
            {
                return "已关闭";
            }
            return "";
        }

        // 按钮两行文案：第一行任务名（12px），第二行状态（10px，无状态时单行居中）
        private static string ButtonLabel(string name, string status)
        {
            if (string.IsNullOrEmpty(status))
            {
                return "<size=12>" + name + "</size>";
            }
            return "<size=12>" + name + "</size>\n<size=10>" + status + "</size>";
        }

        private static string StatusText(bool busy, float cooldown, bool placingThis, bool repickingThis)
        {
            if (repickingThis)
            {
                return "重标…";
            }
            if (placingThis)
            {
                return "选点…";
            }
            if (busy)
            {
                return "可重标";
            }
            if (cooldown > 0f)
            {
                return "冷却 " + Mathf.CeilToInt(cooldown) + "s";
            }
            return "";
        }

        // 左下角布局：全屏战术地图时放在原生“敌我信息框”正上方，左右与宽度对齐该信息框（按 HUD 缩放同步）
        private void UpdatePanelLayout(bool fullMapOpen)
        {
            if (panelRect == null)
            {
                return;
            }
            float s = Mathf.Max(0.01f, currentScale);
            float basePx = -1f;
            float leftPx = -1f;
            float widthPx = -1f;
            string via = "";
            try
            {
                if (fullMapOpen)
                {
                    GetInfoBoxMetrics(out leftPx, out basePx, out widthPx, out via);
                }
            }
            catch (Exception)
            {
            }
            float widthUnits = FallbackPanelWidth;
            float leftUnits = 8f;
            bool measured = basePx > 0f && basePx < Screen.height - 40f;
            if (measured)
            {
                if (widthPx > 0f)
                {
                    widthUnits = Mathf.Clamp(widthPx / s, MinPanelWidth, MaxPanelWidth);
                }
                if (leftPx >= 0f)
                {
                    leftUnits = leftPx / s;
                }
            }
            else
            {
                basePx = 144f * s;
            }
            lastBasePx = basePx;

            bool dirty = false;
            if (Mathf.Abs(panelWidth - widthUnits) > 0.5f)
            {
                panelWidth = widthUnits;
                dirty = true;
            }
            if (Mathf.Abs(panelLeft - leftUnits) > 0.5f)
            {
                panelLeft = leftUnits;
                dirty = true;
            }
            Vector2 want = new Vector2(panelLeft, (basePx + 10f * s) / s);
            if ((panelRect.anchoredPosition - want).sqrMagnitude > 0.01f)
            {
                panelRect.anchoredPosition = want;
            }
            if (dirty)
            {
                RebuildLayout();
            }
            if (dirty || Mathf.Abs(want.y - lastLoggedLayoutY) > 8f)
            {
                lastLoggedLayoutY = want.y;
                AirSupportPlugin.Trace("panel layout: fullMap=" + fullMapOpen + " basePx=" + basePx.ToString("0.0") +
                                       " infoW=" + widthPx.ToString("0.0") + "px via=" + (via.Length > 0 ? via : "fallback") +
                                       " -> panel left=" + leftUnits.ToString("0.0") + " w=" + widthUnits.ToString("0.0") +
                                       " y=" + want.y.ToString("0.0") + " scale=" + s.ToString("0.00") +
                                       " screen=" + Screen.width + "x" + Screen.height);
            }
        }

        // 让自建 UI 的缩放跟随游戏 HUD（Options 里的 hud size），字号/按钮大小与原生信息框观感一致
        private void SyncUiScale(PlayerFunctions pf)
        {
            float s = 1f;
            try
            {
                if (pf != null && pf.hudScaler != null && pf.hudScaler.scaleFactor > 0.1f)
                {
                    s = Mathf.Clamp(pf.hudScaler.scaleFactor, 0.75f, 2f);
                }
            }
            catch (Exception)
            {
            }
            currentScale = s;
            if (uiScaler != null && !Mathf.Approximately(uiScaler.scaleFactor, s))
            {
                uiScaler.scaleFactor = s;
            }
        }

        // 原生左下“敌我信息框”的屏幕像素范围：left/top/width。
        // 从 ownShipData（第一列文字）向上找带背景图的容器（信息框外框），并避开全屏/半屏父级。
        private static bool GetInfoBoxMetrics(out float leftPx, out float topPx, out float widthPx, out string via)
        {
            leftPx = topPx = widthPx = -1f;
            via = "";
            try
            {
                PlayerFunctions pf = UIFunctions.globaluifunctions != null ? UIFunctions.globaluifunctions.playerfunctions : null;
                if (pf == null || pf.ownShipData == null)
                {
                    return false;
                }
                RectTransform own = pf.ownShipData.rectTransform;
                if (own == null)
                {
                    return false;
                }
                float ox0, oy0, ox1, oy1;
                if (!GetRectScreenBounds(own, out ox0, out oy0, out ox1, out oy1))
                {
                    return false;
                }
                float ownH = oy1 - oy0;
                float ownW = Mathf.Max(1f, ox1 - ox0);

                float bestTop = oy1;
                float bestLeft = ox0;
                float bestW = ownW;
                string bestVia = "ownShipData";
                bool bestHasImg = own.GetComponent<Image>() != null;

                Transform t = own.parent;
                for (int i = 0; i < 7 && t != null; i++, t = t.parent)
                {
                    RectTransform prt = t as RectTransform;
                    if (prt == null)
                    {
                        continue;
                    }
                    float x0, y0, x1, y1;
                    if (!GetRectScreenBounds(prt, out x0, out y0, out x1, out y1))
                    {
                        continue;
                    }
                    float w = x1 - x0;
                    float h = y1 - y0;
                    if (w > Screen.width * 0.5f || h > Screen.height * 0.6f)
                    {
                        break; // 到全屏画布了，停止向上
                    }
                    if (h < ownH * 0.9f || w < ownW * 0.95f || w < 60f)
                    {
                        continue;
                    }
                    bool hasImg = prt.GetComponent<Image>() != null;
                    // 顶边更高（或同一高度但更宽的带框容器）优先；带背景图的容器（信息框外框）优先于纯文字列
                    bool better;
                    if (y1 > bestTop + 2f)
                    {
                        better = true;
                    }
                    else if (Mathf.Abs(y1 - bestTop) <= 2f)
                    {
                        better = (hasImg && !bestHasImg) || (hasImg == bestHasImg && w > bestW + 1f) ||
                                 (!hasImg && !bestHasImg && w > bestW + 1f);
                    }
                    else
                    {
                        better = false;
                    }
                    if (better)
                    {
                        bestTop = y1;
                        bestLeft = x0;
                        bestW = w;
                        bestVia = t.name;
                        bestHasImg = hasImg;
                    }
                }
                if (bestTop < 30f || bestTop > Screen.height - 20f)
                {
                    return false;
                }
                leftPx = bestLeft;
                topPx = bestTop;
                widthPx = bestW;
                via = bestVia;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool GetRectScreenBounds(RectTransform rt, out float xMin, out float yMin, out float xMax, out float yMax)
        {
            xMin = yMin = float.MaxValue;
            xMax = yMax = float.MinValue;
            if (rt == null)
            {
                return false;
            }
            Canvas c = rt.GetComponentInParent<Canvas>();
            Camera cam = c != null && c.renderMode != RenderMode.ScreenSpaceOverlay ? c.worldCamera : null;
            Vector3[] corners = new Vector3[4];
            rt.GetWorldCorners(corners);
            for (int i = 0; i < 4; i++)
            {
                Vector3 sp = RectTransformUtility.WorldToScreenPoint(cam, corners[i]);
                if (sp.x < xMin) xMin = sp.x;
                if (sp.x > xMax) xMax = sp.x;
                if (sp.y < yMin) yMin = sp.y;
                if (sp.y > yMax) yMax = sp.y;
            }
            return xMax > xMin && yMax > yMin;
        }

        private bool IsPointerOverOwnPanel()
        {
            try
            {
                return panelRect != null && RectTransformUtility.RectangleContainsScreenPoint(panelRect, Input.mousePosition, null);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void DestroyUi()
        {
            if (canvasRoot != null)
            {
                UnityEngine.Object.Destroy(canvasRoot);
            }
            canvasRoot = null;
            panelRect = null;
            uiScaler = null;
            currentScale = 1f;
            shipBtn = null;
            subBtn = null;
            satBtn = null;
            shipLabel = null;
            subLabel = null;
            satLabel = null;
            cfgToggle = null;
            cfgToggleLabel = null;
            cfgListRoot = null;
            cfgListRect = null;
            cfgHeaderShip = null;
            cfgHeaderSub = null;
            cfgRows.Clear();
            cfgElements.Clear();
            cfgBuiltVersion = -1;
            cfgExpanded = false;
            if (shipMarker != null)
            {
                UnityEngine.Object.Destroy(shipMarker);
                shipMarker = null;
            }
            if (subMarker != null)
            {
                UnityEngine.Object.Destroy(subMarker);
                subMarker = null;
            }
            if (probe != null)
            {
                UnityEngine.Object.Destroy(probe);
                probe = null;
            }
            uiMap = null;
            placing = false;
            repicking = false;
            satPicking = false;
            AirSupportSatellite.Reset("ui destroyed");
            pickHasFirst = false;
            pickArrow = null;
            pickDotA = null;
            pickDotB = null;
            pickArrowSprite = null;
            warnedArrowDiff = false;
            lastLoggedLayoutY = -999f;
            AirSupportDatalink.ClearAll();
        }

        // ======================= 按钮回调 =======================

        private void OnShipClicked()
        {
            if (shipFlight != null)
            {
                BeginRepick(SupportMission.ShipStrike);
                return;
            }
            BeginPlacement(SupportMission.ShipStrike);
        }

        private void OnSubClicked()
        {
            if (subFlight != null)
            {
                BeginRepick(SupportMission.SubStrike);
                return;
            }
            BeginPlacement(SupportMission.SubStrike);
        }

        private void OnSatClicked()
        {
            if (!AirSupportPlugin.SatelliteEnabled)
            {
                return;
            }
            if (!AirSupportSatellite.IsIdle || AirSupportSatellite.CooldownRemaining > 0f)
            {
                return;
            }
            if (placing || repicking)
            {
                return;
            }
            satPicking = true;
            AirSupportPlugin.Trace("satellite placement started: radius=" + AirSupportSatellite.RadiusKm.ToString("0.#") + "km");
        }

        private void CancelSatPick(string reason)
        {
            if (!satPicking)
            {
                return;
            }
            satPicking = false;
            AirSupportPlugin.Trace("satellite placement cancelled: " + reason);
        }

        // 执行中重标最终航点：按钮再次点击后进入，下一次左键地图点击即改航点
        private void BeginRepick(SupportMission m)
        {
            AirSupportSortie fl = m == SupportMission.ShipStrike ? shipFlight : subFlight;
            if (fl == null)
            {
                return;
            }
            placing = false;
            satPicking = false;
            pickHasFirst = false;
            HidePickVisuals();
            repicking = true;
            repickMission = m;
            AirSupportPlugin.Trace("retarget re-pick started: " + m + " current=" + fl.StrikePoint);
        }

        private void CancelRepick(string reason)
        {
            if (!repicking)
            {
                return;
            }
            repicking = false;
            HidePickVisuals();
            AirSupportPlugin.Trace("retarget cancelled: " + reason);
        }

        // 改最终航点：架次航点与编队内仍执行任务的飞机一起改道，地图标记随 StrikePoint 每帧刷新到新位置
        private void ApplyWaypoint(SupportMission m, Vector3 wp)
        {
            AirSupportSortie fl = m == SupportMission.ShipStrike ? shipFlight : subFlight;
            if (fl == null)
            {
                AirSupportPlugin.WarnMsg("retarget ignored: no active sortie for " + m);
                return;
            }
            Vector3 old = fl.StrikePoint;
            int retargeted = fl.SetStrikePoint(wp);
            AirSupportPlugin.Trace("waypoint retargeted: " + m + " old=" + old + " new=" + wp +
                                   " moved=" + Vector3.Distance(old, wp).ToString("F0") +
                                   " aircraft=" + retargeted + "/" + fl.TotalCount);
        }

        private void BeginPlacement(SupportMission m)
        {
            if (m == SupportMission.ShipStrike)
            {
                if (shipFlight != null || shipCooldown > 0f)
                {
                    return;
                }
            }
            else if (subFlight != null || subCooldown > 0f)
            {
                return;
            }
            placing = true;
            placingMission = m;
            repicking = false;
            satPicking = false;
            pickHasFirst = false;
            HidePickVisuals();
            AirSupportPlugin.Trace("placement started: " + m);
        }

        private void CancelPlacement(string reason)
        {
            if (!placing)
            {
                return;
            }
            placing = false;
            pickHasFirst = false;
            HidePickVisuals();
            AirSupportPlugin.Trace("placement cancelled: " + reason);
        }

        private static bool PointerOverUi()
        {
            try
            {
                return EventSystem.current != null && EventSystem.current.IsPointerOverGameObject();
            }
            catch (Exception)
            {
                return false;
            }
        }

        // ======================= 地图坐标 =======================

        // 鼠标屏幕点 → 世界坐标（y=1000 海面）。
        // 关键：返回的世界坐标必须和图标/标记的放置公式 localPosition = wp * zoomFactor 严格互逆，
        // 所以直接对图标容器 tacmapscroller 的平面做屏幕射线求交，再 InverseTransformPoint 回本地坐标。
        // 这样无论 Canvas 是 World Space 还是 Overlay、Scroller 是否被平移或缩放，落点都精确落在鼠标下。
        private Vector3 MouseToWorld(TacticalMap tm)
        {
            try
            {
                float z = tm.zoomFactor;
                if (Mathf.Abs(z) < 0.0001f)
                {
                    z = 1f;
                }
                Transform scroller = tm.tacmapscroller;
                Camera cam = tm.tacmapCanvas != null ? tm.tacmapCanvas.worldCamera : null;
                Vector3 wpRay = Vector3.zero;
                if (scroller != null && cam != null)
                {
                    Ray ray = cam.ScreenPointToRay(new Vector3(Input.mousePosition.x, Input.mousePosition.y, 0f));
                    Plane plane = new Plane(scroller.forward, scroller.position);
                    float dist;
                    if (plane.Raycast(ray, out dist))
                    {
                        Vector3 hit = ray.GetPoint(dist);
                        Vector3 localInScroller = scroller.InverseTransformPoint(hit);
                        wpRay = new Vector3(localInScroller.x / z, 1000f, localInScroller.y / z);
                    }
                }
                Vector3 wpNative = NativeMouseToWorld(tm, z);
                if (wpRay != Vector3.zero)
                {
                    if (wpNative != Vector3.zero && (wpNative - wpRay).sqrMagnitude > 4f && !warnedPickDiff)
                    {
                        warnedPickDiff = true;
                        AirSupportPlugin.WarnMsg("pick chain mismatch: ray=" + wpRay + " native=" + wpNative +
                                                 " zoomFactor=" + z + " scrollerPos=" + (scroller != null ? scroller.position.ToString() : "?") +
                                                 " scrollerScale=" + (scroller != null ? scroller.lossyScale.ToString() : "?"));
                    }
                    return wpRay;
                }
                return wpNative;
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("MouseToWorld failed: " + e.Message);
                return Vector3.zero;
            }
        }

        // 原生 Place NavMarker 的坐标链（旧实现），保留作射线不可用时的兜底与对照。
        private Vector3 NativeMouseToWorld(TacticalMap tm, float z)
        {
            try
            {
                RectTransform rt = tm.tacmapCanvas != null ? tm.tacmapCanvas.transform as RectTransform : null;
                if (rt == null)
                {
                    return Vector3.zero;
                }
                Vector2 local;
                if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(rt,
                        new Vector2(Input.mousePosition.x, Input.mousePosition.y),
                        tm.tacmapCanvas.worldCamera, out local))
                {
                    return Vector3.zero;
                }
                Vector3 canvasWorld = rt.TransformPoint(local);
                if (tm.waypointMarker != null)
                {
                    Vector3 savedWp = tm.waypointMarker.position;
                    tm.waypointMarker.position = canvasWorld;
                    Vector3 lm = tm.waypointMarker.localPosition;
                    tm.waypointMarker.position = savedWp;
                    return new Vector3(lm.x / z, 1000f, lm.y / z);
                }
                if (probe == null && tm.hazardIcons != null)
                {
                    Database db = UIFunctions.globaluifunctions != null ? UIFunctions.globaluifunctions.database : null;
                    if (db != null && db.blankTransform != null)
                    {
                        probe = UnityEngine.Object.Instantiate(db.blankTransform, Vector3.zero, Quaternion.identity) as GameObject;
                        if (probe != null)
                        {
                            probe.name = "AirSupportProbe";
                            probe.transform.SetParent(tm.hazardIcons, false);
                        }
                    }
                }
                if (probe == null)
                {
                    return Vector3.zero;
                }
                Vector3 saved = probe.transform.position;
                probe.transform.position = canvasWorld;
                Vector3 lm2 = probe.transform.localPosition;
                probe.transform.position = saved;
                return new Vector3(lm2.x / z, 1000f, lm2.y / z);
            }
            catch (Exception)
            {
                return Vector3.zero;
            }
        }

        private static Vector3 ClampToCallRange(Vector3 wp)
        {
            wp.y = 1000f;
            try
            {
                Vessel player = GameDataManager.playervesselsonlevel != null && GameDataManager.playervesselsonlevel.Length > 0 ? GameDataManager.playervesselsonlevel[0] : null;
                if (player == null)
                {
                    return wp;
                }
                Vector3 pp = player.transform.position;
                pp.y = 1000f;
                Vector3 d = wp - pp;
                d.y = 0f;
                float maxR = AirSupportPlugin.MaxCallRangeUnits;
                if (maxR > 1f && d.magnitude > maxR)
                {
                    d = d.normalized * maxR;
                    wp = pp + d;
                    wp.y = 1000f;
                }
            }
            catch (Exception)
            {
            }
            return wp;
        }

        private void UpdateMarkerPos(GameObject marker, Vector3 wp, TacticalMap tm)
        {
            if (marker == null || tm == null)
            {
                return;
            }
            marker.transform.localPosition = new Vector3(wp.x * tm.zoomFactor, wp.z * tm.zoomFactor, -5f);
            // 与原生 ScaleHazards() 一致：标记尺寸 = 8 * orthFactor，随战术地图缩放变大/变小
            RectTransform rt = marker.transform as RectTransform;
            if (rt != null)
            {
                float sz = 8f * tm.orthFactor;
                if (Mathf.Abs(rt.sizeDelta.x - sz) > 0.01f)
                {
                    rt.sizeDelta = new Vector2(sz, sz);
                }
            }
        }

        private GameObject CreateMarker(TacticalMap tm, Vector3 wp, Color color)
        {
            try
            {
                Database db = UIFunctions.globaluifunctions.database;
                if (db == null || db.blankTransform == null || tm.hazardIcons == null)
                {
                    return null;
                }
                GameObject go = UnityEngine.Object.Instantiate(db.blankTransform, Vector3.zero, Quaternion.identity) as GameObject;
                if (go == null)
                {
                    return null;
                }
                go.name = "AirSupportWaypoint";
                go.transform.SetParent(tm.hazardIcons, false);
                if (go.GetComponent<CanvasRenderer>() == null)
                {
                    go.AddComponent<CanvasRenderer>();
                }
                Image img = go.GetComponent<Image>();
                if (img == null)
                {
                    img = go.AddComponent<Image>();
                }
                if (TacticalMapIcon.mapIconSprites != null && TacticalMapIcon.mapIconSprites.Length > 4 && TacticalMapIcon.mapIconSprites[4] != null)
                {
                    img.sprite = TacticalMapIcon.mapIconSprites[4];
                }
                img.color = color;
                img.raycastTarget = false;
                UpdateMarkerPos(go, wp, tm);
                return go;
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("marker create failed: " + e.Message);
                return null;
            }
        }

        // ======================= 两点选点：动态方向箭头 =======================

        private void EnsurePickVisuals()
        {
            if (pickArrow != null || canvasRoot == null)
            {
                return;
            }
            try
            {
                pickArrowSprite = BuildArrowSprite();
                pickArrow = MakePickImage("PickArrow", pickArrowSprite, new Color(1f, 0.72f, 0.28f, 0.92f), new Vector2(0f, 0.5f));
                pickDotA = MakePickImage("PickDotA", null, new Color(1f, 0.42f, 0.22f, 0.95f), new Vector2(0.5f, 0.5f));
                pickDotB = MakePickImage("PickDotB", null, new Color(1f, 0.95f, 0.55f, 0.95f), new Vector2(0.5f, 0.5f));
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("pick arrow create failed: " + e.Message);
                pickArrow = null;
            }
        }

        private RectTransform MakePickImage(string name, Sprite sprite, Color color, Vector2 pivot)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(canvasRoot.transform, false);
            RectTransform rt = (RectTransform)go.transform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.zero;
            rt.pivot = pivot;
            rt.anchoredPosition = Vector2.zero;
            Image img = go.AddComponent<Image>();
            img.sprite = sprite;
            img.color = color;
            img.raycastTarget = false;
            go.SetActive(false);
            return rt;
        }

        // 程序生成箭头贴图：杆 + 三角箭头，沿 +X 指向；pivot 在左端中点，便于以起点为轴旋转/拉伸
        private static Sprite BuildArrowSprite()
        {
            const int W = 128;
            const int H = 32;
            Texture2D tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            Color32[] px = new Color32[W * H];
            Color32 clear = new Color32(255, 255, 255, 0);
            Color32 white = new Color32(255, 255, 255, 255);
            for (int i = 0; i < px.Length; i++)
            {
                px[i] = clear;
            }
            int shaftEnd = 92;
            for (int y = 12; y < 20; y++)
            {
                for (int x = 1; x < shaftEnd; x++)
                {
                    px[y * W + x] = white;
                }
            }
            for (int x = shaftEnd; x < W - 1; x++)
            {
                float t = (x - shaftEnd) / (float)(W - 2 - shaftEnd);
                int half = Mathf.Max(1, Mathf.RoundToInt(Mathf.Lerp(15f, 0.5f, t)));
                for (int y = 16 - half; y <= 16 + half; y++)
                {
                    if (y >= 0 && y < H)
                    {
                        px[y * W + x] = white;
                    }
                }
            }
            tex.SetPixels32(px);
            tex.Apply();
            return Sprite.Create(tex, new Rect(0f, 0f, W, H), new Vector2(0f, 0.5f), 100f);
        }

        private void HidePickVisuals()
        {
            if (pickArrow != null && pickArrow.gameObject != null)
            {
                pickArrow.gameObject.SetActive(false);
            }
            if (pickDotA != null && pickDotA.gameObject != null)
            {
                pickDotA.gameObject.SetActive(false);
            }
            if (pickDotB != null && pickDotB.gameObject != null)
            {
                pickDotB.gameObject.SetActive(false);
            }
        }

        // 世界坐标 → 屏幕像素：MouseToWorld 的逆变换（图标容器本地 (wp.x*z, wp.z*z) → 世界 → 屏幕）
        private static bool TryWorldToScreen(TacticalMap tm, Vector3 wp, out Vector2 px)
        {
            px = Vector2.zero;
            try
            {
                if (tm == null || tm.tacmapscroller == null)
                {
                    return false;
                }
                float z = tm.zoomFactor;
                if (Mathf.Abs(z) < 0.0001f)
                {
                    z = 1f;
                }
                Transform scroller = tm.tacmapscroller;
                Vector3 local = new Vector3(wp.x * z, wp.z * z, 0f);
                Vector3 world = scroller.TransformPoint(local);
                Camera cam = tm.tacmapCanvas != null ? tm.tacmapCanvas.worldCamera : null;
                Vector3 sp = RectTransformUtility.WorldToScreenPoint(cam, world);
                if (float.IsNaN(sp.x) || float.IsNaN(sp.y) || (Mathf.Abs(sp.x) < 0.01f && Mathf.Abs(sp.y) < 0.01f))
                {
                    return false;
                }
                px = new Vector2(sp.x, sp.y);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // 选第 2 点（航点）期间：从第 1 点画一支指向鼠标的箭头，实时提示飞机入场方向
        private void UpdatePickArrow(TacticalMap tm)
        {
            if (pickArrow == null)
            {
                EnsurePickVisuals();
            }
            if (pickArrow == null || pickDotA == null || pickDotB == null)
            {
                return;
            }
            Vector2 a;
            Vector2 b;
            Vector3 mouseWp = Vector3.zero;
            bool okA = TryWorldToScreen(tm, pickFirstWp, out a);
            if (okA)
            {
                mouseWp = MouseToWorld(tm);
            }
            if (!okA || mouseWp == Vector3.zero || !TryWorldToScreen(tm, mouseWp, out b))
            {
                HidePickVisuals();
                return;
            }
            float s = Mathf.Max(0.01f, currentScale);
            if (!warnedArrowDiff)
            {
                Vector3 mp = Input.mousePosition;
                float ex = mp.x - b.x;
                float ey = mp.y - b.y;
                if (ex * ex + ey * ey > 25f)
                {
                    warnedArrowDiff = true;
                    AirSupportPlugin.WarnMsg("arrow preview off by " + (Mathf.Sqrt(ex * ex + ey * ey)).ToString("F0") + "px: mouse=" + mp +
                                             " calc=" + b + " wp=" + mouseWp + " zoomFactor=" + tm.zoomFactor +
                                             " scrollerPos=" + (tm.tacmapscroller != null ? tm.tacmapscroller.position.ToString() : "?"));
                }
            }
            pickDotA.gameObject.SetActive(true);
            pickDotA.anchoredPosition = a / s;
            pickDotA.sizeDelta = new Vector2(12f, 12f) / s;

            pickDotB.gameObject.SetActive(true);
            pickDotB.anchoredPosition = b / s;
            pickDotB.sizeDelta = new Vector2(12f, 12f) / s;

            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 8f)
            {
                pickArrow.gameObject.SetActive(false);
                return;
            }
            pickArrow.gameObject.SetActive(true);
            pickArrow.anchoredPosition = a / s;
            pickArrow.sizeDelta = new Vector2(len / s, 26f / s);
            pickArrow.localRotation = Quaternion.Euler(0f, 0f, Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg);
        }

        // 重标最终航点期间：从当前航点画一支指向鼠标的箭头（显示改道后的新飞行方向），并标出当前航点与鼠标点
        private void UpdateRepickArrow(TacticalMap tm)
        {
            AirSupportSortie fl = repickMission == SupportMission.ShipStrike ? shipFlight : subFlight;
            if (fl == null)
            {
                CancelRepick("sortie ended");
                return;
            }
            if (pickArrow == null)
            {
                EnsurePickVisuals();
            }
            if (pickArrow == null || pickDotA == null || pickDotB == null)
            {
                return;
            }
            Vector3 from = fl.StrikePoint;
            from.y = 1000f;
            Vector2 a;
            Vector2 b;
            Vector3 mouseWp = Vector3.zero;
            bool okA = TryWorldToScreen(tm, from, out a);
            if (okA)
            {
                mouseWp = MouseToWorld(tm);
            }
            if (!okA || mouseWp == Vector3.zero || !TryWorldToScreen(tm, mouseWp, out b))
            {
                HidePickVisuals();
                return;
            }
            float s = Mathf.Max(0.01f, currentScale);
            pickDotA.gameObject.SetActive(true);
            pickDotA.anchoredPosition = a / s;
            pickDotA.sizeDelta = new Vector2(12f, 12f) / s;

            pickDotB.gameObject.SetActive(true);
            pickDotB.anchoredPosition = b / s;
            pickDotB.sizeDelta = new Vector2(12f, 12f) / s;

            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 8f)
            {
                pickArrow.gameObject.SetActive(false);
                return;
            }
            pickArrow.gameObject.SetActive(true);
            pickArrow.anchoredPosition = a / s;
            pickArrow.sizeDelta = new Vector2(len / s, 26f / s);
            pickArrow.localRotation = Quaternion.Euler(0f, 0f, Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg);
        }

        // ======================= 召唤 =======================

        private void Launch(TacticalMap tm, SupportMission m, Vector3 wp, Vector3 dir, Vector3 dirFrom)
        {
            bool ok = DoLaunch(tm, m, wp, dir, dirFrom);
            if (!ok)
            {
                AirSupportPlugin.WarnMsg("launch failed: " + m);
            }
        }

        // 入场方向兜底：两点重合/未给出时，沿用旧规则（玩家指向落点）
        private static Vector3 FallbackEntryDir(Vector3 wp)
        {
            Vector3 dir = Vector3.forward;
            try
            {
                Vessel player = GameDataManager.playervesselsonlevel != null && GameDataManager.playervesselsonlevel.Length > 0 ? GameDataManager.playervesselsonlevel[0] : null;
                if (player != null)
                {
                    Vector3 pp = player.transform.position;
                    pp.y = 1000f;
                    dir = wp - pp;
                    dir.y = 0f;
                    if (dir.sqrMagnitude < 1f)
                    {
                        dir = player.transform.forward;
                        dir.y = 0f;
                    }
                }
                if (dir.sqrMagnitude < 0.0001f)
                {
                    dir = Vector3.forward;
                }
            }
            catch (Exception)
            {
                dir = Vector3.forward;
            }
            dir.Normalize();
            return dir;
        }

        private bool DoLaunch(TacticalMap tm, SupportMission m, Vector3 wp, Vector3 dir, Vector3 dirFrom)
        {
            UIFunctions uf = UIFunctions.globaluifunctions;
            if (uf == null || uf.database == null || uf.vesselbuilder == null)
            {
                return false;
            }
            Vessel player = GameDataManager.playervesselsonlevel != null && GameDataManager.playervesselsonlevel.Length > 0 ? GameDataManager.playervesselsonlevel[0] : null;
            if (player == null)
            {
                return false;
            }
            Database db = uf.database;
            // 优先使用可折叠菜单里选中的机型配置（机型 + 任务武器 + 备弹）；未选/数据缺失时回退到 cfg 默认机型
            AirSupportLoadout.EnsureBuilt(db);
            AirSupportOption opt = AirSupportLoadout.GetSelected(m);
            string prefabName;
            int aircraftID = -1;
            int weaponID = -1;
            int ammo = 0;
            if (opt != null)
            {
                prefabName = opt.prefabName;
                aircraftID = opt.aircraftID;
                weaponID = opt.weaponID;
                ammo = opt.ammo;
            }
            else
            {
                prefabName = m == SupportMission.ShipStrike ? AirSupportPlugin.ShipAircraftName : AirSupportPlugin.SubAircraftName;
                for (int i = 0; i < db.databaseaircraftdata.Length; i++)
                {
                    DatabaseAircraftData d = db.databaseaircraftdata[i];
                    if (d != null && string.Equals(d.aircraftPrefabName, prefabName, StringComparison.OrdinalIgnoreCase))
                    {
                        aircraftID = i;
                        break;
                    }
                }
                if (aircraftID < 0)
                {
                    AirSupportPlugin.WarnMsg("aircraft not found in database: " + prefabName);
                    return false;
                }
                DatabaseAircraftData dd = db.databaseaircraftdata[aircraftID];
                if (dd.torpedoIDs != null && dd.torpedoIDs.Length > 0)
                {
                    int pick = 0;
                    if (m == SupportMission.ShipStrike)
                    {
                        for (int i = 0; i < dd.torpedoIDs.Length; i++)
                        {
                            int wid = dd.torpedoIDs[i];
                            if (wid < 0 || wid >= db.databaseweapondata.Length)
                            {
                                continue;
                            }
                            DatabaseWeaponData w = db.databaseweapondata[wid];
                            if (w != null && w.homeSettings != null && Array.IndexOf(w.homeSettings, "SHIP") >= 0)
                            {
                                pick = i;
                                break;
                            }
                        }
                    }
                    weaponID = dd.torpedoIDs[pick];
                    ammo = dd.torpedoNumbers != null && pick < dd.torpedoNumbers.Length ? dd.torpedoNumbers[pick] : 1;
                }
            }
            if (aircraftID < 0 || aircraftID >= db.databaseaircraftdata.Length)
            {
                AirSupportPlugin.WarnMsg("aircraft not found in database: " + prefabName);
                return false;
            }
            DatabaseAircraftData data = db.databaseaircraftdata[aircraftID];
            if (data.aircraftType != "FIXED WING")
            {
                AirSupportPlugin.WarnMsg("not a fixed wing aircraft: " + prefabName + " type=" + data.aircraftType);
                return false;
            }
            if (data.torpedoIDs == null || data.torpedoIDs.Length == 0)
            {
                AirSupportPlugin.WarnMsg("aircraft has no weapons: " + prefabName);
                return false;
            }
            if (weaponID < 0 || weaponID >= db.databaseweapondata.Length || db.databaseweapondata[weaponID] == null)
            {
                AirSupportPlugin.WarnMsg("weapon not found for " + prefabName);
                return false;
            }
            if (ammo <= 0)
            {
                AirSupportPlugin.WarnMsg("weapon ammo is 0 for " + prefabName + " weapon=" + db.databaseweapondata[weaponID].weaponPrefabName);
                return false;
            }

            // 入场方向 = 两点选点确定的直线方向（第 1 点 → 第 2 点）；退化时回退为玩家指向落点
            dir.y = 0f;
            if (dir.sqrMagnitude < 0.0001f)
            {
                dir = FallbackEntryDir(wp);
            }
            dir.Normalize();
            // 出生点 = 第 1 个选点（dirFrom），编队以该点为中心、朝第 2 点方向展开；
            // 若未提供第 1 点（dirFrom 为零向量，理论上不会发生），退回旧规则：航点反方向 EntryDistanceUnits 处。
            DatabaseWeaponData wdata = weaponID >= 0 && weaponID < db.databaseweapondata.Length ? db.databaseweapondata[weaponID] : null;
            float attackYards = AirSupportPlugin.LaunchRangeYards;
            if (attackYards <= 0f && wdata != null)
            {
                float seeker = wdata.sensorRange;
                if (seeker <= 0f && wdata.actualSensorRange > 0f)
                {
                    seeker = wdata.actualSensorRange * GameDataManager.yardsScale;
                }
                if (seeker > 0f)
                {
                    attackYards = Mathf.Floor(seeker * 0.95f);
                }
            }
            Vector3 entry = dirFrom;
            entry.y = 0f;
            if (entry.sqrMagnitude < 0.0001f)
            {
                entry = wp - dir * Mathf.Max(1f, AirSupportPlugin.EntryDistanceUnits);
            }
            entry.y = 1000f;
            float entryDist = Vector3.Distance(entry, wp);

            int groupSize = Mathf.Clamp(AirSupportPlugin.FormationSize, 1, 8);
            float spacing = Mathf.Max(0.5f, AirSupportPlugin.FormationSpacingUnits);
            AirSupportSortie sortie = new AirSupportSortie(m, wp);
            int created = 0;
            for (int slot = 0; slot < groupSize; slot++)
            {
                Vector3 offset = FormationOffset(slot, groupSize, spacing, dir);
                Vector3 spawnPos = entry + offset;
                spawnPos.y = 1000f;
                GameObject go;
                try
                {
                    go = uf.vesselbuilder.CreateAircraft(aircraftID, spawnPos, Quaternion.LookRotation(dir, Vector3.up), false);
                }
                catch (Exception e)
                {
                    AirSupportPlugin.WarnMsg("CreateAircraft failed at slot " + slot + ": " + e.Message);
                    continue;
                }
                if (go == null)
                {
                    AirSupportPlugin.WarnMsg("CreateAircraft returned null for " + prefabName + " at slot " + slot);
                    continue;
                }
                try
                {
                    Aircraft ai = go.GetComponent<Aircraft>();
                    if (ai != null)
                    {
                        UnityEngine.Object.DestroyImmediate(ai);
                    }
                    SensorData sd = go.GetComponent<SensorData>();
                    if (sd != null)
                    {
                        UnityEngine.Object.DestroyImmediate(sd);
                    }
                    SphereCollider sc = go.GetComponent<SphereCollider>();
                    if (sc != null)
                    {
                        UnityEngine.Object.DestroyImmediate(sc);
                    }
                    Rigidbody rb = go.GetComponent<Rigidbody>();
                    if (rb != null)
                    {
                        rb.useGravity = false;
                        rb.isKinematic = true;
                    }
                }
                catch (Exception e)
                {
                    AirSupportPlugin.WarnMsg("strip AI components failed: " + e.Message);
                }

                AirSupportAircraft ac = go.AddComponent<AirSupportAircraft>();
                ac.Init(m, wp, aircraftID, weaponID, ammo, player, slot, groupSize, offset, sortie);
                sortie.Add(ac);
                created++;
            }
            if (created <= 0)
            {
                AirSupportPlugin.WarnMsg("sortie failed: no aircraft created for " + prefabName);
                return false;
            }

            if (m == SupportMission.ShipStrike)
            {
                shipFlight = sortie;
                shipCooldown = AirSupportPlugin.CooldownSeconds;
                if (shipMarker == null)
                {
                    shipMarker = CreateMarker(tm, wp, new Color(1f, 0.45f, 0.25f, 1f));
                }
            }
            else
            {
                subFlight = sortie;
                subCooldown = AirSupportPlugin.CooldownSeconds;
                if (subMarker == null)
                {
                    subMarker = CreateMarker(tm, wp, new Color(0.30f, 0.95f, 0.80f, 1f));
                }
            }
            AirSupportPlugin.Trace("sortie launched: " + m + " aircraft=" + prefabName + " count=" + created + "/" + groupSize +
                                  " spacing=" + spacing.ToString("F1") + " weapon=" +
                                  db.databaseweapondata[weaponID].weaponPrefabName + " ammoPerAircraft=" + ammo + " wp=" + wp +
                                  " dir=" + dir + " from=" + dirFrom + " entry=" + entry +
                                  " entryDist=" + entryDist.ToString("F0") + " attackRange=" + attackYards.ToString("F0") + "yd");
            return true;
        }

        // 编队位（以飞行方向 dir 为前向）：长机在前，左右僚机，尾机在后；多余的按两列梯队向后排。
        // 返回世界空间偏移（y=0），让各机在入场、飞向打击点时保持菱形队形。
        private static Vector3 FormationOffset(int index, int count, float spacing, Vector3 dir)
        {
            if (count <= 1)
            {
                return Vector3.zero;
            }
            float s = spacing;
            Vector3 right = new Vector3(dir.z, 0f, -dir.x);
            if (right.sqrMagnitude < 0.0001f)
            {
                right = Vector3.right;
            }
            else
            {
                right.Normalize();
            }
            float lat = 0f;
            float fwd = 0f;
            switch (index)
            {
                case 0:
                    fwd = 0.7f * s;
                    break;
                case 1:
                    lat = -s;
                    break;
                case 2:
                    lat = s;
                    break;
                case 3:
                    fwd = -0.7f * s;
                    break;
                case 4:
                    lat = -2f * s;
                    fwd = -0.7f * s;
                    break;
                case 5:
                    lat = 2f * s;
                    fwd = -0.7f * s;
                    break;
                case 6:
                    fwd = -1.4f * s;
                    break;
                case 7:
                    lat = -s;
                    fwd = -1.4f * s;
                    break;
                default:
                    lat = Mathf.Ceil(index / 2f) * s * ((index % 2 == 0) ? 1f : -1f);
                    fwd = -1.4f * s;
                    break;
            }
            Vector3 off = right * lat + dir * fwd;
            off.y = 0f;
            return off;
        }
    }
}
