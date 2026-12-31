using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ColdWatersAirSupport
{
    /// <summary>
    /// 接管敌方防空导弹（EpicModSurfaceToAirMissile 的 SearchForTarget / MissileHome 两个状态）对支援机的制导。
    ///
    /// 原版对支援机几乎打不中的原因：
    ///  1) SearchForTarget 先飞向 initialWaypoint（= 发射瞬间支援机的位置，已过期），指到 12.5° 内才开始在 60° 锥形/400 单位内搜索；
    ///  2) MissileHome 要求目标始终在导弹鼻锥 sensorAngles[0]（rim-156a = 60°）内，否则 target = null 丢锁回 SearchForTarget；
    ///  3) rim-156a 速度 ≈16.8 单位/秒、TurnRate 20°/s → 最小转弯半径 ≈48 单位，而支援机在 30 单位半径上以 40°/s 盘旋，导弹转不过来；
    ///  4) 命中判定是每个物理步（50Hz）做一次 dist <= 0.1456 单位的点判定，导弹一步走 0.34 单位，会直接穿过判定球。
    ///
    /// 这里只对「FiredAt / target 是支援机」的导弹生效：发射后直接锁定支援机实时位置、按提前量追踪、按倍率提高转向速率、
    /// 用线段扫掠做近炸判定。原版对玩家其它飞机的行为不变。
    ///（EpicModSurfaceToAirMissile 是 internal 类型，全部通过反射访问。）
    /// </summary>
    internal static class AirSupportSamPatches
    {
        private static Type missileType;
        private static FieldInfo searchMissileField;
        private static FieldInfo homeMissileField;
        private static PropertyInfo propRigidbody;
        private static PropertyInfo propWeapon;
        private static PropertyInfo propIsDestroyed;
        private static FieldInfo fieldFiredAt;
        private static FieldInfo fieldTarget;
        private static bool patched;

        // 每枚导弹上一物理步的位置（用于扫掠近炸判定）与是否已打印过锁定的日志
        private static readonly Dictionary<object, Vector3> lastPositions = new Dictionary<object, Vector3>();
        private static readonly HashSet<object> loggedLock = new HashSet<object>();

        // 导弹 → 当前锁定的支援机对象（供支援机做威胁感知 / 热焰弹诱骗）
        private static readonly Dictionary<object, GameObject> missileTargets = new Dictionary<object, GameObject>();
        // 被热焰弹诱骗的导弹 → 诱饵点（追到点或超时后自毁，不再伤害飞机）
        private static readonly Dictionary<object, Vector3> decoyPoints = new Dictionary<object, Vector3>();
        private static readonly Dictionary<object, float> decoyTimes = new Dictionary<object, float>();

        internal static void Apply(Harmony harmony)
        {
            if (patched)
            {
                return;
            }
            patched = true;
            try
            {
                Assembly asm = typeof(Enemy_AntiAirMissile).Assembly;
                missileType = asm.GetType("EpicModSurfaceToAirMissile");
                Type searchType = asm.GetType("SearchForTarget");
                Type homeType = asm.GetType("MissileHome");
                if (missileType == null || searchType == null || homeType == null)
                {
                    AirSupportPlugin.WarnMsg("sam patch: type not found (missile=" + (missileType != null) + " search=" + (searchType != null) + " home=" + (homeType != null) + ")");
                    return;
                }
                searchMissileField = searchType.GetField("missile", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                homeMissileField = homeType.GetField("missile", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                propRigidbody = missileType.GetProperty("Rigidbody", BindingFlags.Instance | BindingFlags.Public);
                propWeapon = missileType.GetProperty("DatabaseWeaponData", BindingFlags.Instance | BindingFlags.Public);
                propIsDestroyed = missileType.GetProperty("IsDestroyed", BindingFlags.Instance | BindingFlags.Public);
                fieldFiredAt = missileType.GetField("FiredAt", BindingFlags.Instance | BindingFlags.Public);
                fieldTarget = missileType.GetField("target", BindingFlags.Instance | BindingFlags.Public);
                MethodInfo searchTick = searchType.GetMethod("Tick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                MethodInfo homeTick = homeType.GetMethod("Tick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (searchTick == null || homeTick == null || searchMissileField == null || homeMissileField == null ||
                    propRigidbody == null || propWeapon == null || propIsDestroyed == null || fieldFiredAt == null || fieldTarget == null)
                {
                    AirSupportPlugin.WarnMsg("sam patch: required member missing (searchTick=" + (searchTick != null) + " homeTick=" + (homeTick != null) +
                                             " rb=" + (propRigidbody != null) + " weapon=" + (propWeapon != null) + " destroyed=" + (propIsDestroyed != null) +
                                             " firedAt=" + (fieldFiredAt != null) + " target=" + (fieldTarget != null) + ")");
                    return;
                }
                harmony.Patch(searchTick, prefix: new HarmonyMethod(typeof(AirSupportSamPatches).GetMethod("SearchTickPrefix", BindingFlags.Static | BindingFlags.NonPublic)));
                harmony.Patch(homeTick, prefix: new HarmonyMethod(typeof(AirSupportSamPatches).GetMethod("HomeTickPrefix", BindingFlags.Static | BindingFlags.NonPublic)));

                MethodInfo launch = typeof(Enemy_AntiAirMissile).GetMethod("LaunchMissile", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(EpicModPlayerAircraft) }, null);
                if (launch != null)
                {
                    harmony.Patch(launch, prefix: new HarmonyMethod(typeof(AirSupportSamPatches).GetMethod("SamLaunchPrefix", BindingFlags.Static | BindingFlags.NonPublic)));
                }
                AirSupportPlugin.Trace("sam patch applied: searchTick=" + (searchTick != null) + " homeTick=" + (homeTick != null) + " launch=" + (launch != null));
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("sam patch apply failed: " + e);
            }
        }

        // 敌方舰艇防空导弹发射日志（仅当目标是支援机）
        private static void SamLaunchPrefix(Enemy_AntiAirMissile __instance, EpicModPlayerAircraft targetAircraft)
        {
            try
            {
                if (!AirSupportPlugin.VerboseLog || targetAircraft == null)
                {
                    return;
                }
                AirSupportAircraft ac = AirSupportAircraft.Find(targetAircraft.gameObject);
                if (ac == null)
                {
                    return;
                }
                string wname = "?";
                string shipName = "?";
                float distY = 0f;
                Vessel ship = __instance != null ? __instance.parentVessel : null;
                if (ship != null)
                {
                    shipName = ship.name;
                    distY = Vector3.Distance(ship.transform.position, ac.transform.position) * GameDataManager.yardsScale;
                    try
                    {
                        int wid = ship.databaseshipdata.antiAirMissileType;
                        if (wid >= 0 && wid < UIFunctions.globaluifunctions.database.databaseweapondata.Length)
                        {
                            wname = UIFunctions.globaluifunctions.database.databaseweapondata[wid].weaponPrefabName;
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
                AirSupportPlugin.Trace("sam launched: " + wname + " from " + shipName + " at " + ac.DisplayName + " dist=" + distY.ToString("F0") + "yd");
            }
            catch (Exception)
            {
            }
        }

        // SearchForTarget.Tick：原版朝过期的 initialWaypoint 飞再锥形搜索；对支援机直接锁定实时位置
        private static bool SearchTickPrefix(object __instance)
        {
            try
            {
                if (!AirSupportPlugin.SamGuidanceEnabled)
                {
                    return true;
                }
                object missile = GetMissile(__instance, searchMissileField);
                if (missile == null)
                {
                    return true;
                }
                GameObject firedAt = fieldFiredAt.GetValue(missile) as GameObject;
                AirSupportAircraft ac = AirSupportAircraft.Find(firedAt);
                if (ac == null)
                {
                    return true; // 不是打支援机的导弹 → 原版逻辑
                }
                if (ac.IsDone || ac.IsShotDown)
                {
                    return true; // 支援机已结束架次，交回原版处理脱靶后的飞行
                }
                fieldTarget.SetValue(missile, ac.gameObject);
                missileTargets[missile] = ac.gameObject;
                if (loggedLock.Add(missile))
                {
                    Transform mt = ((Component)missile).transform;
                    float d = Vector3.Distance(mt.position, ac.transform.position) * GameDataManager.yardsScale;
                    AirSupportPlugin.Trace("sam lock: " + WeaponName(missile) + " -> " + ac.DisplayName + " dist=" + d.ToString("F0") + "yd");
                }
                return false;
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("sam SearchTickPrefix error: " + e.Message);
                return true;
            }
        }

        // MissileHome.Tick：对支援机的专用追踪（提前量 + 转向倍率 + 扫掠近炸）；被热焰弹诱骗的导弹改追诱饵点
        private static bool HomeTickPrefix(object __instance)
        {
            try
            {
                if (!AirSupportPlugin.SamGuidanceEnabled)
                {
                    return true;
                }
                object missile = GetMissile(__instance, homeMissileField);
                if (missile == null)
                {
                    return true;
                }
                Rigidbody rb = propRigidbody.GetValue(missile, null) as Rigidbody;
                DatabaseWeaponData w = propWeapon.GetValue(missile, null) as DatabaseWeaponData;
                if (rb == null || w == null)
                {
                    return true;
                }
                Vector3 decoyPos;
                if (decoyPoints.TryGetValue(missile, out decoyPos))
                {
                    return TickDecoyed(missile, rb, w, decoyPos);
                }
                GameObject targetGo = fieldTarget.GetValue(missile) as GameObject;
                if (targetGo == null)
                {
                    // 目标已被销毁（比如支援机刚被击落回收）：原版这里会直接访问已销毁的 transform 抛异常，安全地放掉锁定
                    fieldTarget.SetValue(missile, null);
                    ForgetMissile(missile);
                    return false;
                }
                AirSupportAircraft ac = AirSupportAircraft.Find(targetGo);
                if (ac == null)
                {
                    return true; // 不是支援机 → 原版行为
                }
                if (ac.IsDone || ac.IsShotDown)
                {
                    // 目标已击落/离场：放掉锁定，状态机下一步自动回到 SearchForTarget
                    fieldTarget.SetValue(missile, null);
                    ForgetMissile(missile);
                    return false;
                }
                missileTargets[missile] = ac.gameObject;
                if (lastPositions.Count > 96)
                {
                    PurgeDestroyed();
                }
                Transform mt = ((Component)missile).transform;
                float dt = Time.deltaTime;
                if (dt <= 0f)
                {
                    dt = Time.fixedDeltaTime;
                }
                float speed = w.actualActiveRunSpeed;
                float mag = rb.velocity.magnitude;
                if (mag < speed)
                {
                    rb.AddRelativeForce(new Vector3(0f, 0f, speed * 0.05f), ForceMode.Acceleration);
                }
                else if (mag > speed)
                {
                    rb.AddRelativeForce(new Vector3(0f, 0f, 0f - speed * 0.05f), ForceMode.Acceleration);
                }

                Vector3 pos = mt.position;
                Vector3 tpos = ac.transform.position;
                float dist = Vector3.Distance(pos, tpos);

                // 线段扫掠近炸：检查上一物理步到这一物理步之间与支援机的最近距离，避免高速穿过判定球漏判
                float hitR = Mathf.Max(0.15f, AirSupportPlugin.SamHitRadiusUnits);
                Vector3 prev;
                bool hasPrev = lastPositions.TryGetValue(missile, out prev);
                lastPositions[missile] = pos;
                float nearest = hasPrev ? PointSegmentDistance(tpos, prev, pos) : dist;
                if (nearest <= hitR || dist <= hitR)
                {
                    float d = Mathf.Min(nearest, dist);
                    EpicModPlayerAircraft proxy = targetGo.GetComponent<EpicModPlayerAircraft>();
                    if (proxy != null && proxy.State != "WaitOnDeck")
                    {
                        proxy.Durability = 0f;
                    }
                    propIsDestroyed.SetValue(missile, true, null);
                    ForgetMissile(missile);
                    AirSupportPlugin.Trace("sam hit: " + WeaponName(missile) + " hit " + ac.DisplayName + " slot=" + ac.SlotIndex +
                                          " missDist=" + d.ToString("F2") + "u (" + (d * 75f).ToString("F0") + "yd)");
                    return false;
                }

                // 提前量追踪
                Vector3 tvel = ac.Velocity;
                float mspeed = Mathf.Max(1f, mag > 0.1f ? mag : speed);
                float leadT = Mathf.Clamp(dist / mspeed, 0f, 8f);
                Vector3 aim = tpos + tvel * leadT;
                Vector3 to = aim - pos;
                if (to.sqrMagnitude > 0.0001f)
                {
                    Quaternion want = Quaternion.LookRotation(to);
                    float effTurn = w.turnRate * Mathf.Max(1f, AirSupportPlugin.SamTurnRateScale);
                    rb.MoveRotation(Quaternion.RotateTowards(mt.rotation, want, dt * effTurn));
                }
                rb.velocity = mt.forward * rb.velocity.magnitude;
                return false;
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("sam HomeTickPrefix error: " + e.Message);
                return true;
            }
        }

        // 被诱骗的导弹：飞向诱饵点，抵达或超时后自毁，不伤害任何飞机
        private static bool TickDecoyed(object missile, Rigidbody rb, DatabaseWeaponData w, Vector3 decoyPos)
        {
            try
            {
                Transform mt = ((Component)missile).transform;
                float dt = Time.deltaTime;
                if (dt <= 0f)
                {
                    dt = Time.fixedDeltaTime;
                }
                float speed = w.actualActiveRunSpeed;
                float mag = rb.velocity.magnitude;
                if (mag < speed)
                {
                    rb.AddRelativeForce(new Vector3(0f, 0f, speed * 0.05f), ForceMode.Acceleration);
                }
                else if (mag > speed)
                {
                    rb.AddRelativeForce(new Vector3(0f, 0f, 0f - speed * 0.05f), ForceMode.Acceleration);
                }
                Vector3 pos = mt.position;
                Vector3 to = decoyPos - pos;
                float dist = to.magnitude;
                float hitR = Mathf.Max(0.2f, AirSupportPlugin.SamHitRadiusUnits * 2f);
                float t0;
                if (!decoyTimes.TryGetValue(missile, out t0))
                {
                    t0 = Time.time;
                    decoyTimes[missile] = t0;
                }
                if (dist <= hitR || Time.time - t0 > 10f)
                {
                    string wn = w != null ? w.weaponPrefabName : "?";
                    propIsDestroyed.SetValue(missile, true, null);
                    ForgetMissile(missile);
                    AirSupportPlugin.Trace("sam decoyed expire: " + wn + " self-destruct at decoy point");
                    return false;
                }
                if (to.sqrMagnitude > 0.0001f)
                {
                    Quaternion want = Quaternion.LookRotation(to.normalized);
                    float effTurn = w.turnRate * Mathf.Max(1f, AirSupportPlugin.SamTurnRateScale);
                    rb.MoveRotation(Quaternion.RotateTowards(mt.rotation, want, dt * effTurn));
                }
                rb.velocity = mt.forward * rb.velocity.magnitude;
                return false;
            }
            catch (Exception e)
            {
                AirSupportPlugin.WarnMsg("sam TickDecoyed error: " + e.Message);
                decoyPoints.Remove(missile);
                decoyTimes.Remove(missile);
                return true;
            }
        }

        private static void ForgetMissile(object missile)
        {
            lastPositions.Remove(missile);
            loggedLock.Remove(missile);
            missileTargets.Remove(missile);
            decoyPoints.Remove(missile);
            decoyTimes.Remove(missile);
        }

        // 供支援机做威胁感知：返回指向该机且尚未被诱骗的最近导弹距离（无威胁返回 float.MaxValue）
        internal static float NearestThreatDistance(GameObject aircraftGo, Vector3 pos, out Vector3 threatPos)
        {
            threatPos = Vector3.zero;
            float best = float.MaxValue;
            if (aircraftGo == null || missileTargets.Count == 0)
            {
                return best;
            }
            List<object> dead = null;
            foreach (KeyValuePair<object, GameObject> kv in missileTargets)
            {
                object m = kv.Key;
                if ((m as UnityEngine.Object) == null)
                {
                    if (dead == null)
                    {
                        dead = new List<object>();
                    }
                    dead.Add(m);
                    continue;
                }
                if (kv.Value != aircraftGo)
                {
                    continue;
                }
                if (decoyPoints.ContainsKey(m))
                {
                    continue; // 已被热焰弹骗走的导弹不再算威胁
                }
                Transform mt = ((Component)m).transform;
                float d = Vector3.Distance(mt.position, pos);
                if (d < best)
                {
                    best = d;
                    threatPos = mt.position;
                }
            }
            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++)
                {
                    ForgetMissile(dead[i]);
                }
            }
            return best;
        }

        // 释放热焰弹时调用：对正在锁定该机、距离在范围内且尚未被诱骗的导弹逐发掷骰子判定诱骗
        internal static int TryDecoyMissiles(GameObject aircraftGo, Vector3 acPos, int flareCount, float chancePerFlare,
                                            float rangeUnits, out int totalInRange)
        {
            totalInRange = 0;
            int spoofed = 0;
            if (aircraftGo == null || missileTargets.Count == 0)
            {
                return 0;
            }
            float p = Mathf.Clamp01(chancePerFlare);
            int rolls = Mathf.Max(1, flareCount);
            List<object> keys = new List<object>(missileTargets.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                object m = keys[i];
                GameObject tgt;
                if (!missileTargets.TryGetValue(m, out tgt) || tgt != aircraftGo)
                {
                    continue;
                }
                if ((m as UnityEngine.Object) == null)
                {
                    ForgetMissile(m);
                    continue;
                }
                if (decoyPoints.ContainsKey(m))
                {
                    continue;
                }
                Transform mt = ((Component)m).transform;
                float d = Vector3.Distance(mt.position, acPos);
                if (d > rangeUnits)
                {
                    continue;
                }
                totalInRange++;
                bool ok = false;
                for (int r = 0; r < rolls; r++)
                {
                    if (UnityEngine.Random.value < p)
                    {
                        ok = true;
                        break;
                    }
                }
                if (ok)
                {
                    Vector3 dp = acPos + UnityEngine.Random.insideUnitSphere * 2f;
                    dp.y -= 0.5f;
                    decoyPoints[m] = dp;
                    decoyTimes[m] = Time.time;
                    spoofed++;
                    AirSupportPlugin.Trace("sam spoofed: " + WeaponName(m) + " decoyed by flare dist=" +
                                          (d * GameDataManager.yardsScale).ToString("F0") + "yd");
                }
            }
            return spoofed;
        }

        // 支援机离场/被击落时调用：清掉指向它的导弹映射（威胁感知不再看到已消失的飞机）
        internal static void OnAircraftRemoved(GameObject aircraftGo)
        {
            if (aircraftGo == null || missileTargets.Count == 0)
            {
                return;
            }
            List<object> remove = null;
            foreach (KeyValuePair<object, GameObject> kv in missileTargets)
            {
                if (kv.Value == aircraftGo)
                {
                    if (remove == null)
                    {
                        remove = new List<object>();
                    }
                    remove.Add(kv.Key);
                }
            }
            if (remove != null)
            {
                for (int i = 0; i < remove.Count; i++)
                {
                    missileTargets.Remove(remove[i]);
                }
            }
        }

        private static object GetMissile(object state, FieldInfo field)
        {
            if (state == null || field == null)
            {
                return null;
            }
            return field.GetValue(state);
        }

        private static string WeaponName(object m)
        {
            try
            {
                DatabaseWeaponData w = propWeapon.GetValue(m, null) as DatabaseWeaponData;
                return w != null ? w.weaponPrefabName : "?";
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private static float PointSegmentDistance(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float len2 = ab.sqrMagnitude;
            if (len2 < 1e-8f)
            {
                return Vector3.Distance(p, a);
            }
            float t = Vector3.Dot(p - a, ab) / len2;
            if (t < 0f)
            {
                t = 0f;
            }
            else if (t > 1f)
            {
                t = 1f;
            }
            Vector3 c = a + ab * t;
            return Vector3.Distance(p, c);
        }

        private static void PurgeDestroyed()
        {
            try
            {
                List<object> dead = null;
                foreach (object k in lastPositions.Keys)
                {
                    if ((k as UnityEngine.Object) == null)
                    {
                        if (dead == null)
                        {
                            dead = new List<object>();
                        }
                        dead.Add(k);
                    }
                }
                if (dead != null)
                {
                    for (int i = 0; i < dead.Count; i++)
                    {
                        lastPositions.Remove(dead[i]);
                    }
                }
                List<object> dead2 = null;
                foreach (object k in loggedLock)
                {
                    if ((k as UnityEngine.Object) == null)
                    {
                        if (dead2 == null)
                        {
                            dead2 = new List<object>();
                        }
                        dead2.Add(k);
                    }
                }
                if (dead2 != null)
                {
                    for (int i = 0; i < dead2.Count; i++)
                    {
                        loggedLock.Remove(dead2[i]);
                    }
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
