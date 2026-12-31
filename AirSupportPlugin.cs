using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace ColdWatersAirSupport
{
    /// <summary>
    /// 空中支援 mod（仅玩家）。
    ///  - 战术地图上的专用 UI：两个按钮（对舰空袭 / 对潜攻击），各自冷却 30 秒、同类同时只允许 1 批在空中；
    ///  - 点击按钮后在战术地图上左键设置打击点（右键取消），固定翼从地图外沿玩家方向入场；
    ///  - 到点后自行搜索打击点附近的目标：对舰 = 用机载反舰导弹攻击敌水面舰艇；对潜 = 投反潜鱼雷；
    ///  - 弹药打光、或到点后一段时间无目标 → 沿设定方向离场并回收；
    ///  - 冷却时间、执行状态直接显示在按钮上。
    ///
    /// 首个版本只做玩家侧空中支援；敌方对空导弹（防空/空空）拦截我方飞机是下一阶段内容。
    /// </summary>
    [BepInPlugin("com.yuyu.coldwaters.airsupport", "Air Support", "0.1.0")]
    public class AirSupportPlugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;
        internal static bool VerboseLog;
        internal static bool Enabled;

        // ---- 配置（Awake 时从 cfg 读入）----
        internal static string ShipAircraftName;   // 对舰空袭机型（aircraft.txt 的 AircraftObjectReference）
        internal static string SubAircraftName;    // 对潜攻击机型
        internal static float CooldownSeconds;     // 每类出击冷却
        internal static float EntryDistanceUnits;  // 入场点距离打击点的世界单位（1 单位 ≈ 75 码 ≈ 68.6 米）
        internal static float EgressClimbPitchDeg; // 离场爬升仰角（度，接近垂直）
        internal static float EgressClimbAltitude; // 离场爬升到该高度（世界单位 y）即视为脱离战场
        internal static float SamTurnRateScale;    // 敌防空导弹追击支援机时的转向倍率（原版 TurnRate 基础）
        internal static float SamHitRadiusUnits;   // 敌防空导弹对支援机的近炸判定半径（世界单位）
        internal static bool SamGuidanceEnabled;   // 是否接管敌防空导弹对支援机的制导
        internal static float ShipSearchRadiusYards; // 对舰：以打击点为圆心的搜索半径（码）
        internal static float SubSearchRadiusYards;  // 对潜：以打击点为圆心的搜索半径（码）
        internal static float LaunchRangeYards;      // 对舰：进入该距离内开始发射导弹（码）
        internal static float TorpedoDropRadiusUnits;// 对潜：飞机与潜艇水平距离小于该值时投雷（世界单位）
        internal static float SearchTimeSeconds;     // 到点后找不到目标时的盘旋等待时间，超时离场
        internal static float MaxLifetimeSeconds;    // 单架次最长在场时间，超时强制离场
        internal static float SpeedFactor;           // 飞行速度倍率
        internal static float TurnRateDegPerSec;     // 转向速率（度/秒）
        internal static float FlightMaxBankDeg;      // 常规转弯最大滚转坡度（度）
        internal static float FlightRollRateDegPerSec; // 滚转速率（度/秒）
        internal static float FlightPitchRateDegPerSec; // 俯仰速率（度/秒）
        internal static float FlightMaxPitchDeg;     // 常规最大俯仰角（度）
        internal static float MaxCallRangeUnits;     // 打击点距玩家的最大距离（0 = 不限制，落点始终等于鼠标点）
        internal static float AircraftDurability;    // 支援机耐久（供敌方防空导弹判定击落）

        // ---- 编队 ----
        internal static int FormationSize;           // 每次出击的飞机数量（1 = 单机）
        internal static float FormationSpacingUnits;// 编队间距（世界单位）

        // ---- 规避机动 ----
        internal static bool EvadeEnabled;           // 探测到来袭导弹时是否做规避机动
        internal static float EvadeTriggerDistanceUnits; // 导弹进入该距离内触发规避
        internal static float EvadeTurnRateScale;    // 规避时转向速率倍率
        internal static float EvadeIntervalSeconds;  // 左右换向间隔（S 形急转）

        // ---- 热焰弹 ----
        internal static bool FlareEnabled;           // 是否自动释放热焰弹
        internal static int FlareCharges;            // 每架飞机热焰弹总发数
        internal static int FlareBurstSize;          // 每次齐射发数
        internal static float FlareCooldownSeconds;  // 两次齐射间隔
        internal static float FlareReleaseRangeUnits; // 导弹进入该距离自动释放
        internal static float FlareDecoyChance;      // 每发热焰弹诱骗一枚来袭导弹的概率

        // ---- 机载空空导弹（对敌空中单位 / 拦截敌导弹）----
        internal static bool AamEnabled;             // 是否自动使用战机携带的空空导弹
        internal static float AamRangeYards;         // 空空导弹交战距离（码，0 = 自动取武器 SensorRange 与最大射程的较小值）
        internal static float AamTurnRateDegPerSec;  // 空空导弹追踪转向速率（度/秒）
        internal static float AamSpeedFactor;        // 空空导弹速度倍率（乘在武器数据实际速度上）
        internal static float AamFireIntervalSeconds;// 同一架飞机两次发射空空导弹的最小间隔
        internal static float AamFuzeRadiusScale;    // 近炸半径倍率（乘在武器数据 AntiAirInterceptionRadius 上）
        internal static float AamLifetimeSeconds;    // 空空导弹最长飞行时间

        // ---- 电子侦察卫星 ----
        internal static bool SatelliteEnabled;            // 是否启用「电子侦察卫星」按钮与功能
        internal static float SatelliteRadiusKm;          // 侦察半径（公里）
        internal static float SatelliteActivationDelaySeconds; // 选点后多久开始出图（秒）
        internal static float SatelliteDurationSeconds;   // 侦察覆盖持续时间（秒）
        internal static float SatelliteCooldownSeconds;   // 覆盖结束后的再次调用冷却（秒）

        private void Awake()
        {
            Log = Logger;

            Enabled = Config.Bind("General", "Enabled", true,
                "总开关。关闭后不创建 UI、不响应召唤。").Value;
            VerboseLog = Config.Bind("General", "VerboseLog", true,
                "输出每次召唤、入场、投弹、离场等日志到 BepInEx 日志。").Value;

            ShipAircraftName = Config.Bind("Strike", "ShipAircraft", "usn_f18",
                "对舰空袭的默认机型（aircraft.txt 的 AircraftObjectReference）。会被战术地图「机型配置」菜单里的选择覆盖；菜单尚未选择时使用该机型。默认 usn_f18：AGM-88 对舰导弹。").Value;
            SubAircraftName = Config.Bind("Strike", "SubAircraft", "usn_p3c",
                "对潜攻击的默认机型。会被战术地图「机型配置」菜单里的选择覆盖；默认 usn_p3c：mk46 反潜鱼雷 x2。").Value;

            CooldownSeconds = Config.Bind("Timing", "CooldownSeconds", 30f,
                "每类出击的冷却时间（秒），冷却期间按钮显示剩余秒数。").Value;
            EntryDistanceUnits = Config.Bind("Timing", "EntryDistanceUnits", 800f,
                "入场点距打击点的世界单位（1 单位≈75码，800≈60000码）。入场点位于打击点背离入场方向的一侧，即从地图外沿两点确定的直线飞入；若该距离小于对舰开火距离，会自动拉远到开火距离之外，避免出生即开火。").Value;
            EgressClimbPitchDeg = Config.Bind("Timing", "EgressClimbPitchDeg", 80f,
                "离场爬升仰角（度，45~89）。离场时改为按此仰角接近垂直向上爬升。").Value;
            EgressClimbAltitude = Config.Bind("Timing", "EgressClimbAltitude", 1400f,
                "离场爬升到该高度（世界单位 y，海面=1000，巡航=1006）即视为脱离战场并回收。").Value;
            SearchTimeSeconds = Config.Bind("Timing", "SearchTimeSeconds", 20f,
                "到达打击点后找不到目标时，盘旋等待多少秒后离场。").Value;
            MaxLifetimeSeconds = Config.Bind("Timing", "MaxLifetimeSeconds", 30f,
                "巡逻超时（秒）：从“到达航点开始巡逻（OnStation）”起计时，超时强制高飞离场；入场途中不计时。").Value;

            ShipSearchRadiusYards = Config.Bind("Attack", "ShipSearchRadiusYards", 0f,
                "对舰：以每架在场飞机当前位置为圆心、该机雷达距离为半径实时探测敌水面舰艇（雷达搜索到即纳入本架次目标池并预分配，此后目标离开雷达也保持分配，直到沉没）。0（默认）= 跟随出击机型的雷达：aircraft.txt 的 RADAR → sensors.txt 的 RADARRange（radarRange 单位就是码，如 usn_aps-115 = 370400）；大于 0 = 手动指定收窄搜索半径，仍不会超过该机型雷达距离；机型无雷达（RADAR=FALSE）时回退到 20000。探测到的目标数用于编队目标/弹药分摊，并同步到玩家战术地图（数据链）；实际开火距离由 LaunchRangeYards 决定。").Value;
            SubSearchRadiusYards = Config.Bind("Attack", "SubSearchRadiusYards", 15000f,
                "对潜：以每架在场飞机当前位置为圆心、该半径（码）内搜索敌方潜艇，搜索到即预分配。").Value;
            LaunchRangeYards = Config.Bind("Attack", "LaunchRangeYards", 0f,
                "对舰开火距离（码）：飞机与目标距离小于该值即发射反舰导弹。0（默认）= 自动取机载导弹索敌距离（weapons.txt 的 SensorRange）的 95% 并向下取整（如 usn_agm-88 索敌距离 30000 码 → 28500 码，确保发射时目标已在导弹导引头作用距离内）；大于 0 = 手动指定。").Value;
            TorpedoDropRadiusUnits = Config.Bind("Attack", "TorpedoDropRadiusUnits", 5f,
                "对潜：飞机与潜艇水平距离小于该值（世界单位）时投雷。默认 5（大于飞机转弯半径，避免掠过后绕圈）。").Value;

            SpeedFactor = Config.Bind("Flight", "SpeedFactor", 1.0f,
                "飞行速度倍率（1 = 使用机型 CruiseSpeed 换算的原生速度）。").Value;
            TurnRateDegPerSec = Config.Bind("Flight", "TurnRateDegPerSec", 40f,
                "转向速率（度/秒），越小转弯半径越大。").Value;
            FlightMaxBankDeg = Config.Bind("Flight", "MaxBankDeg", 62f,
                "机动飞行时最大滚转坡度（度）：航向偏差越大压坡度越深，用机翼完成转弯（小偏差只做轻微偏航）。").Value;
            FlightRollRateDegPerSec = Config.Bind("Flight", "RollRateDegPerSec", 150f,
                "滚转（压坡度/回平）速率（度/秒）。").Value;
            FlightPitchRateDegPerSec = Config.Bind("Flight", "PitchRateDegPerSec", 32f,
                "俯仰（抬头/低头）速率（度/秒）：用于爬升、俯冲与转弯时拉杆抬头。").Value;
            FlightMaxPitchDeg = Config.Bind("Flight", "MaxPitchDeg", 26f,
                "常规飞行最大俯仰角（度）；离场垂直爬升仍由 EgressClimbPitchDeg 控制。").Value;
            MaxCallRangeUnits = Config.Bind("Flight", "MaxCallRangeUnits", 0f,
                "打击点距玩家的最大世界单位。0（默认）= 不限制，打击点严格等于鼠标点选位置；大于 0 时超出会被沿方向拉回。").Value;
            AircraftDurability = Config.Bind("Flight", "AircraftDurability", 100f,
                "支援机耐久。敌方舰艇防空导弹命中后代理 EpicModPlayerAircraft 的 Durability 归零，架次按被击落结束。").Value;

            FormationSize = Config.Bind("Formation", "FormationSize", 4,
                "每次出击的飞机数量（1 = 单机，默认 4 架编队：长机 + 左右僚机 + 尾机菱形）。每架各自携带机型原始弹药，各自打完各自爬升离场。").Value;
            FormationSpacingUnits = Config.Bind("Formation", "FormationSpacingUnits", 8f,
                "编队间距（世界单位，1 单位≈75 码≈68.6 米）：长机/僚机/尾机的横向与前后距离按此换算。").Value;

            EvadeEnabled = Config.Bind("Evasion", "EvadeEnabled", true,
                "探测到来袭防空导弹时是否做规避机动（对威胁方向做持续急转，并按间隔左右换向做 S 形机动）。").Value;
            EvadeTriggerDistanceUnits = Config.Bind("Evasion", "EvadeTriggerDistanceUnits", 160f,
                "来袭导弹进入该距离（世界单位）内触发规避机动；脱离后保持约 0.8 秒恢复航线。").Value;
            EvadeTurnRateScale = Config.Bind("Evasion", "EvadeTurnRateScale", 2.2f,
                "规避机动时的转向速率倍率（乘在 Flight/TurnRateDegPerSec 上；默认 40×2.2=88°/秒）。").Value;
            EvadeIntervalSeconds = Config.Bind("Evasion", "EvadeIntervalSeconds", 2.0f,
                "规避时每隔多少秒左右换向一次（S 形蛇行急转）。").Value;

            FlareEnabled = Config.Bind("Countermeasures", "FlareEnabled", true,
                "是否在来袭导弹接近时自动释放热焰弹（有视觉火光；被诱骗的导弹会转而追击热焰弹并在远离飞机处自毁）。").Value;
            FlareCharges = Config.Bind("Countermeasures", "FlareCharges", 24,
                "每架飞机携带的热焰弹总发数（每次齐射消耗 FlareBurstSize 发）。").Value;
            FlareBurstSize = Config.Bind("Countermeasures", "FlareBurstSize", 3,
                "每次齐射释放的热焰弹发数（每发各判定一次诱骗概率）。").Value;
            FlareCooldownSeconds = Config.Bind("Countermeasures", "FlareCooldownSeconds", 2.5f,
                "两次热焰弹齐射之间的最小间隔（秒）。").Value;
            FlareReleaseRangeUnits = Config.Bind("Countermeasures", "FlareReleaseRangeUnits", 150f,
                "来袭导弹进入该距离（世界单位）时自动释放热焰弹。").Value;
            FlareDecoyChance = Config.Bind("Countermeasures", "FlareDecoyChance", 0.45f,
                "每发热焰弹诱骗一枚来袭导弹的概率（0~1）；一次齐射多发分别判定，任一发成功即诱骗成功。").Value;

            SamGuidanceEnabled = Config.Bind("Defense", "SamGuidanceEnabled", true,
                "接管敌方防空导弹（如 usn_rim-156a）对支援机的制导：直接锁定支援机实时位置、按提前量追踪、转向速率倍率与近炸判定。false = 完全使用原版制导（原版对高机动支援机几乎打不中）。").Value;
            SamTurnRateScale = Config.Bind("Defense", "SamTurnRateScale", 3.0f,
                "敌防空导弹追击支援机时的转向速率倍率（乘在 weapons.txt 的 TurnRate 上，原版 rim-156a 为 20°/s，×3 = 60°/s）。").Value;
            SamHitRadiusUnits = Config.Bind("Defense", "SamHitRadiusUnits", 0.5f,
                "敌防空导弹对支援机的近炸判定半径（世界单位；1 单位≈75码≈68.6米，0.5≈34米）。采用线段扫掠判定，不会因为 50Hz 物理步长穿过目标而漏判。").Value;

            AamEnabled = Config.Bind("AirToAir", "AamEnabled", true,
                "是否自动使用战机携带的空空导弹：飞行途中自动攻击机载空空导弹射程内的敌方空中单位，并优先拦截来袭的敌方导弹；每个敌方单位只分配 1 发。机型的空空导弹取自 aircraft.txt 的 TorpedoTypes/TorpedoNumbers（HomeSettings 含 AIRCRAFT 或 MISSILE 的 MISSILE 武器，如 usn_f18 的 usn_aim-9 ×2；P-3C 没有空空弹，不参与）。").Value;
            AamRangeYards = Config.Bind("AirToAir", "AamRangeYards", 0f,
                "空空导弹交战距离（码）。0（默认）= 自动取武器数据的 SensorRange 与 WeaponRanges 上限的较小值（usn_aim-9：SensorRange 30000 码）。").Value;
            AamTurnRateDegPerSec = Config.Bind("AirToAir", "AamTurnRateDegPerSec", 90f,
                "空空导弹追踪目标的转向速率（度/秒），越大越难甩脱。").Value;
            AamSpeedFactor = Config.Bind("AirToAir", "AamSpeedFactor", 1.0f,
                "空空导弹飞行速度倍率（乘在武器数据换算后的实际速度上，usn_aim-9 ≈161 单位/秒）。").Value;
            AamFireIntervalSeconds = Config.Bind("AirToAir", "AamFireIntervalSeconds", 1.5f,
                "同一架飞机两次发射空空导弹之间的最小间隔（秒）。").Value;
            AamFuzeRadiusScale = Config.Bind("AirToAir", "AamFuzeRadiusScale", 1.5f,
                "空空导弹近炸判定半径倍率（乘在武器数据 AntiAirInterceptionRadius 上；usn_aim-9 为 48 码≈0.64 单位）。").Value;
            AamLifetimeSeconds = Config.Bind("AirToAir", "AamLifetimeSeconds", 8f,
                "空空导弹最长飞行时间（秒），超时自毁。").Value;

            SatelliteEnabled = Config.Bind("Satellite", "SatelliteEnabled", true,
                "是否启用「电子侦察卫星」：战术地图点击按钮并选点后，在侦察半径内持续绘制所有海面舰艇、敌机和导弹；舰艇强制按最高解析度（舰级名 + 舰种剪影）显示。").Value;
            SatelliteRadiusKm = Config.Bind("Satellite", "SatelliteRadiusKm", 80f,
                "电子侦察卫星侦察半径（公里）。默认 80 km ≈ 87,489 码 ≈ 1165 世界单位。").Value;
            SatelliteActivationDelaySeconds = Config.Bind("Satellite", "SatelliteActivationDelaySeconds", 5f,
                "选点后经过多少秒卫星开始出图（过境延迟），期间按钮显示倒计时；默认 5 秒。").Value;
            SatelliteDurationSeconds = Config.Bind("Satellite", "SatelliteDurationSeconds", 600f,
                "卫星侦察覆盖持续时间（秒，从开始出图起算）；默认 600 秒 = 10 分钟，结束后卫星接触从战术地图移除。").Value;
            SatelliteCooldownSeconds = Config.Bind("Satellite", "SatelliteCooldownSeconds", 0f,
                "卫星覆盖结束后的再次调用冷却（秒）；0（默认）= 结束即可再次调用，但同一时间只允许一颗卫星在工作。").Value;

            try
            {
                Harmony harmony = new Harmony("com.yuyu.coldwaters.airsupport");
                harmony.PatchAll(typeof(AirSupportPlugin).Assembly);
                AirSupportSamPatches.Apply(harmony);
                AirSupportTorpedoPatches.Apply(harmony);
            }
            catch (Exception e)
            {
                Log.LogError("Air Support: Harmony PatchAll failed: " + e);
            }

            Log.LogInfo("Air Support: Awake; enabled=" + Enabled + " shipAircraft=" + ShipAircraftName +
                        " subAircraft=" + SubAircraftName + " cooldown=" + CooldownSeconds + "s");
        }

        private void Update()
        {
            if (!Enabled)
            {
                return;
            }
            try
            {
                AirSupportManager.EnsureCreated();
            }
            catch (Exception e)
            {
                Log.LogWarning("Air Support: EnsureCreated failed: " + e.Message);
            }
        }

        internal static void Trace(string msg)
        {
            if (VerboseLog && Log != null)
            {
                Log.LogInfo("Air Support: " + msg);
            }
        }

        internal static void WarnMsg(string msg)
        {
            if (Log != null)
            {
                Log.LogWarning("Air Support: " + msg);
            }
        }
    }
}
