using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ColdWatersAirSupport
{
    /// <summary>
    /// 修正对舰导弹「全部扑向同一艘舰」的问题：
    /// 原版 Torpedo.CheckTargetInSensorCone() 在 interceptMode == "SHIP" 时完全不看发射时指定的目标，
    /// 而是按舰队优先级重新挑目标（航母优先 → 巡洋舰 → 其它 → aquiredByASM 最少的），
    /// 或者取传感器锥内 targetsList 的第一个；于是 4 架飞机朝 7 艘舰各打各的，导弹飞近后却全部改追同一艘航母。
    ///
    /// 这里在导弹发射时登记「这枚导弹 → 指定目标舰」，用 Prefix 在每帧选目标时直接锁定它：
    /// 指定目标还在就强制 targetTransform = 该舰，并返回 true；目标已沉没/移除则清掉登记交回原版逻辑。
    /// 只影响本 mod 发射的导弹（按 Torpedo 实例登记）。
    /// </summary>
    internal static class AirSupportTorpedoPatches
    {
        private static readonly Dictionary<Torpedo, Vessel> forcedTargets = new Dictionary<Torpedo, Vessel>();
        private static readonly HashSet<Torpedo> logged = new HashSet<Torpedo>();
        private static int purgeCounter;
        private static MethodInfo checkAnglesMethod;
        private static string lastAngleError;

        internal static void Apply(Harmony harmony)
        {
            try
            {
                MethodInfo m = typeof(Torpedo).GetMethod("CheckTargetInSensorCone", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (m == null)
                {
                    AirSupportPlugin.WarnMsg("torpedo target patch: CheckTargetInSensorCone not found");
                    return;
                }
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(AirSupportTorpedoPatches).GetMethod("CheckTargetPrefix", BindingFlags.Static | BindingFlags.NonPublic)));
                // 原版 CheckTargetInSensorCone 选中目标后会调用 CheckWithinSensorAngles(target) 来把
                // torpedoGuidance 对准目标（含提前量与高度修正）；我们跳过原函数时必须自己调它，
                // 否则 torpedoGuidance 停留在初始航点/起飞俯冲姿态，导弹会扎海自毁。
                checkAnglesMethod = typeof(Torpedo).GetMethod("CheckWithinSensorAngles", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (checkAnglesMethod == null)
                {
                    AirSupportPlugin.WarnMsg("torpedo target patch: CheckWithinSensorAngles not found");
                }
                AirSupportPlugin.Trace("torpedo target patch applied");
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("torpedo target patch apply failed: " + e);
            }
        }

        // 发射对舰导弹时登记：这枚导弹只能追 targetShip
        internal static void TrackMissile(Torpedo missile, Vessel targetShip)
        {
            if (missile == null || targetShip == null)
            {
                return;
            }
            forcedTargets[missile] = targetShip;
        }

        private static bool CheckTargetPrefix(Torpedo __instance, ref bool __result)
        {
            try
            {
                if (__instance == null || forcedTargets.Count == 0)
                {
                    return true;
                }
                Vessel tgt;
                if (!forcedTargets.TryGetValue(__instance, out tgt))
                {
                    return true;
                }
                if (tgt == null || tgt.isSinking || !tgt.gameObject.activeInHierarchy)
                {
                    // 目标已击沉/不存在：释放登记，交回原版逻辑（原版会自寻其它目标或自毁）
                    forcedTargets.Remove(__instance);
                    logged.Remove(__instance);
                    return true;
                }
                Transform tt = tgt.transform;
                __instance.targetTransform = tt;
                // 与原版 SHIP 锁定分支一致的巡航高度跟随（船体 y≈1000）；下限 1000.06 防止目标 y 略低时
                // 巡航高度落到海面以下（原版 y<1000 且 timer>2s 会判定入水自爆）。
                __instance.cruiseYValue = Mathf.Max(1000.06f, tt.position.y + 0.04f);
                // 关键：原版选中目标后会在 CheckWithinSensorAngles 里把 torpedoGuidance 对准目标（含提前量/俯仰），
                // 跳过原函数时必须补上这一步，否则导弹保持发射瞬间朝下 22° 的俯仰角，几秒内坠海自毁。
                if (checkAnglesMethod != null)
                {
                    try
                    {
                        checkAnglesMethod.Invoke(__instance, new object[] { tt });
                    }
                    catch (Exception e)
                    {
                        string msg = e.InnerException != null ? e.InnerException.Message : e.Message;
                        if (msg != lastAngleError)
                        {
                            lastAngleError = msg;
                            AirSupportPlugin.WarnMsg("torpedo steering invoke failed: " + msg);
                        }
                    }
                }
                __result = true;
                if (logged.Add(__instance) && AirSupportPlugin.VerboseLog)
                {
                    string wn = __instance.databaseweapondata != null ? __instance.databaseweapondata.weaponPrefabName : "?";
                    float d = Vector3.Distance(__instance.transform.position, tt.position) * GameDataManager.yardsScale;
                    AirSupportPlugin.Trace("missile homing: " + wn + " -> " + tgt.name + " dist=" + d.ToString("F0") + "yd");
                }
                return false;
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("torpedo target prefix error: " + e.Message);
                return true;
            }
        }

        // 清理已销毁导弹的登记（定期调用，避免字典里积累已销毁的 Unity 对象）
        internal static void PurgeIfNeeded()
        {
            if (forcedTargets.Count == 0)
            {
                return;
            }
            purgeCounter++;
            if (purgeCounter < 120)
            {
                return;
            }
            purgeCounter = 0;
            try
            {
                List<Torpedo> dead = null;
                foreach (Torpedo k in forcedTargets.Keys)
                {
                    if (k == null)
                    {
                        if (dead == null)
                        {
                            dead = new List<Torpedo>();
                        }
                        dead.Add(k);
                    }
                }
                if (dead != null)
                {
                    for (int i = 0; i < dead.Count; i++)
                    {
                        forcedTargets.Remove(dead[i]);
                        logged.Remove(dead[i]);
                    }
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
