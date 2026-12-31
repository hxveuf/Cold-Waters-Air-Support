using System;
using UnityEngine;
using UnityEngine.UI;

namespace ColdWatersAirSupport
{
    /// <summary>
    /// 电子侦察卫星：
    ///  - 玩家在战术地图选一个中心点后，卫星 5 秒（可配）后过境开始出图，持续 10 分钟（可配）；
    ///  - 侦察半径默认 80 km（可配），期间持续扫描圆内所有海面舰艇、敌机（含直升机）和敌方导弹（含 SAM），
    ///    通过 AirSupportDatalink 以真实位置实时绘制到战术地图；舰艇强制最高解析度（舰级名 + 舰种剪影）；
    ///  - 地图上用覆盖圆环标出侦察范围（过境等待期闪烁为黄色，覆盖中为青色）；
    ///  - 一枚卫星同一时间只能存在一颗；覆盖结束后仅由卫星发现、未被数据链/雷达再次确认的接触会被移除。
    /// </summary>
    internal static class AirSupportSatellite
    {
        internal enum SatPhase
        {
            Idle = 0,
            Pending = 1,   // 已选点，等待过境出图（默认 5s）
            Active = 2     // 覆盖中（默认 600s）
        }

        private static SatPhase phase = SatPhase.Idle;
        private static Vector3 center = new Vector3(0f, 1000f, 0f);
        private static float timer;
        private static float cooldownTimer;

        // ---- 覆盖圆环视觉 ----
        private static GameObject ringGo;
        private static Image ringImage;
        private static TacticalMap ringMap;
        private static Sprite ringSprite;
        private static Texture2D ringTex;

        internal static SatPhase Phase
        {
            get { return phase; }
        }

        internal static bool IsIdle
        {
            get { return phase == SatPhase.Idle; }
        }

        internal static Vector3 Center
        {
            get { return center; }
        }

        internal static float PendingRemaining
        {
            get { return phase == SatPhase.Pending ? Mathf.Max(0f, timer) : 0f; }
        }

        internal static float ActiveRemaining
        {
            get { return phase == SatPhase.Active ? Mathf.Max(0f, timer) : 0f; }
        }

        internal static float CooldownRemaining
        {
            get { return Mathf.Max(0f, cooldownTimer); }
        }

        internal static float RadiusKm
        {
            get { return Mathf.Max(0.1f, AirSupportPlugin.SatelliteRadiusKm); }
        }

        internal static float RadiusYards
        {
            get { return RadiusKm * 1093.6133f; }
        }

        internal static float RadiusUnits
        {
            get { return RadiusYards / Mathf.Max(0.001f, GameDataManager.yardsScale); }
        }

        internal static void Begin(Vector3 wp)
        {
            if (phase != SatPhase.Idle || cooldownTimer > 0f)
            {
                return;
            }
            wp.y = 1000f;
            center = wp;
            float delay = Mathf.Max(0f, AirSupportPlugin.SatelliteActivationDelaySeconds);
            float duration = Mathf.Max(1f, AirSupportPlugin.SatelliteDurationSeconds);
            phase = SatPhase.Pending;
            timer = delay;
            AirSupportDatalink.TickSatellite(false, center, RadiusYards);
            AirSupportPlugin.Trace("satellite launched: center=" + center +
                                   " radius=" + RadiusKm.ToString("0.#") + "km (" + RadiusYards.ToString("F0") + "yd ≈ " +
                                   RadiusUnits.ToString("F0") + "u) delay=" + delay.ToString("0.#") + "s duration=" + duration.ToString("0.#") + "s");
            if (delay <= 0f)
            {
                EnterActive();
            }
        }

        private static void EnterActive()
        {
            phase = SatPhase.Active;
            timer = Mathf.Max(1f, AirSupportPlugin.SatelliteDurationSeconds);
            // 立即执行一次卫星扫描（TickSatellite 内部会立刻扫描并建立接触）
            AirSupportDatalink.TickSatellite(true, center, RadiusYards);
            AirSupportPlugin.Trace("satellite online: center=" + center +
                                   " radius=" + RadiusKm.ToString("0.#") + "km (" + RadiusYards.ToString("0") + "yd)" +
                                   " duration=" + timer.ToString("0") + "s" +
                                   " contacts ships=" + AirSupportDatalink.SatelliteShipCount +
                                   " air=" + AirSupportDatalink.SatelliteAirCount +
                                   " missiles=" + AirSupportDatalink.SatelliteMissileCount);
        }

        private static void Finish(string reason)
        {
            if (phase == SatPhase.Idle)
            {
                return;
            }
            phase = SatPhase.Idle;
            timer = 0f;
            cooldownTimer = Mathf.Max(0f, AirSupportPlugin.SatelliteCooldownSeconds);
            AirSupportDatalink.TickSatellite(false, center, RadiusYards);
            DestroyRing();
            AirSupportPlugin.Trace("satellite finished: " + reason + " center=" + center +
                                   " cooldown=" + cooldownTimer.ToString("0") + "s");
        }

        internal static void Reset(string reason)
        {
            if (phase != SatPhase.Idle)
            {
                phase = SatPhase.Idle;
                timer = 0f;
                AirSupportDatalink.TickSatellite(false, center, RadiusYards);
            }
            cooldownTimer = 0f;
            DestroyRing();
        }

        // 每帧由 AirSupportManager.Tick 调用（无论全屏战术地图是否打开，卫星时间照常流逝）
        internal static void Tick(TacticalMap tm)
        {
            float dt = Time.deltaTime;
            if (cooldownTimer > 0f)
            {
                cooldownTimer = Mathf.Max(0f, cooldownTimer - dt);
            }
            if (phase == SatPhase.Pending)
            {
                timer -= dt;
                if (timer <= 0f)
                {
                    EnterActive();
                }
            }
            else if (phase == SatPhase.Active)
            {
                timer -= dt;
                if (timer <= 0f)
                {
                    Finish("duration elapsed");
                }
            }

            bool active = phase == SatPhase.Active;
            if (active || phase == SatPhase.Pending)
            {
                AirSupportDatalink.TickSatellite(active, center, RadiusYards);
            }

            UpdateRing(tm);
        }

        // ======================= 覆盖圆环（战术地图内） =======================

        private static void EnsureRingSprite()
        {
            if (ringSprite != null)
            {
                return;
            }
            // 细边线：512 贴图里只有约 1.4px 的描边（占直径 ~0.27%），放大到全屏也不糊成粗边；
            // 用平滑覆盖率做抗锯齿，内部保留很淡的填充（alpha 12/255）。
            const int S = 512;
            const float C = S * 0.5f;
            const float ROUT = 254.4f; // 外缘半径
            const float RIN = 253.0f;  // 内缘半径（描边宽 1.4px）
            ringTex = new Texture2D(S, S, TextureFormat.RGBA32, false);
            ringTex.wrapMode = TextureWrapMode.Clamp;
            ringTex.filterMode = FilterMode.Bilinear;
            Color32[] px = new Color32[S * S];
            Color32 clear = new Color32(255, 255, 255, 0);
            for (int y = 0; y < S; y++)
            {
                for (int x = 0; x < S; x++)
                {
                    float dx = x + 0.5f - C;
                    float dy = y + 0.5f - C;
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    float covOut = Mathf.Clamp01(ROUT - d + 0.5f);
                    float covIn = Mathf.Clamp01(d - RIN + 0.5f);
                    float stroke = covOut * covIn;
                    float fill = d < RIN ? 0.05f : 0f;
                    float a = Mathf.Max(stroke, fill);
                    if (a <= 0.002f)
                    {
                        px[y * S + x] = clear;
                    }
                    else
                    {
                        px[y * S + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * 255f));
                    }
                }
            }
            ringTex.SetPixels32(px);
            ringTex.Apply();
            ringSprite = Sprite.Create(ringTex, new Rect(0f, 0f, S, S), new Vector2(0.5f, 0.5f), 100f);
        }

        private static void EnsureRing(TacticalMap tm)
        {
            if (ringGo != null && ringMap == tm)
            {
                return;
            }
            DestroyRing();
            if (tm == null || tm.tacmapscroller == null)
            {
                return;
            }
            try
            {
                EnsureRingSprite();
                ringGo = new GameObject("AirSupportSatelliteRing", typeof(RectTransform));
                ringGo.transform.SetParent(tm.tacmapscroller, false);
                ringImage = ringGo.AddComponent<Image>();
                ringImage.sprite = ringSprite;
                ringImage.raycastTarget = false;
                ringImage.type = Image.Type.Simple;
                ringMap = tm;
                ringGo.SetActive(false);
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("satellite ring create failed: " + e.Message);
                ringGo = null;
                ringImage = null;
                ringMap = null;
            }
        }

        private static void DestroyRing()
        {
            if (ringGo != null)
            {
                UnityEngine.Object.Destroy(ringGo);
            }
            ringGo = null;
            ringImage = null;
            ringMap = null;
        }

        private static void UpdateRing(TacticalMap tm)
        {
            if (phase == SatPhase.Idle)
            {
                if (ringGo != null)
                {
                    DestroyRing();
                }
                return;
            }
            if (tm == null || tm.tacmapscroller == null)
            {
                return;
            }
            EnsureRing(tm);
            if (ringGo == null || ringImage == null)
            {
                return;
            }
            try
            {
                if (ringGo.transform.parent != tm.tacmapscroller)
                {
                    ringGo.transform.SetParent(tm.tacmapscroller, false);
                }
                if (!ringGo.activeSelf)
                {
                    ringGo.SetActive(true);
                }
                float z = tm.zoomFactor;
                if (Mathf.Abs(z) < 0.0001f)
                {
                    z = 1f;
                }
                RectTransform rt = ringGo.transform as RectTransform;
                if (rt != null)
                {
                    rt.localPosition = new Vector3(center.x * z, center.z * z, -4f);
                    rt.localScale = Vector3.one;
                    float diameter = 2f * RadiusUnits * z;
                    Vector2 sz = new Vector2(diameter, diameter);
                    if ((rt.sizeDelta - sz).sqrMagnitude > 0.01f)
                    {
                        rt.sizeDelta = sz;
                    }
                }
                if (phase == SatPhase.Pending)
                {
                    float pulse = 0.55f + 0.35f * Mathf.Sin(Time.unscaledTime * 6f);
                    ringImage.color = new Color(1f, 0.78f, 0.30f, pulse);
                }
                else
                {
                    ringImage.color = new Color(0.35f, 0.85f, 1f, 1f);
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
