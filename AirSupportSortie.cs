using System;
using System.Collections.Generic;
using UnityEngine;

namespace ColdWatersAirSupport
{
    /// <summary>
    /// 一次出击（一个编队）的句柄与任务分配器：
    ///  - 统一扫描打击点周围搜索半径内的敌方目标；
    ///  - 按规则把目标与弹药分给编队内各机（写入每架飞机的 orders）：
    ///      * 目标数 <= 4：每架飞机攻击一个目标（飞机多于目标时平均分配飞机；目标多于飞机时按 N<t 的兜底拆分）；
    ///      * 目标数 > 4：每目标先保底 4 枚，剩余导弹再平均分配；
    ///      * 只有一个目标：对舰只派一架飞机攻击，其余僚机标记 stand-down（途中继续飞往航点，到达航点/已在航点则直接撤离）；
    ///        对潜则集中攻击——全部飞机都去打这艘潜艇，各机按 slot 从潜艇四周不同方位切入投雷；
    ///  - 目标列表或可执行飞机数量变化时自动重算（例如某架被击落、目标沉没）。
    ///  - 每次扫描到的目标都通过 AirSupportDatalink 同步到玩家战术地图（数据链）。
    /// 飞机飞行途中（Ingress）即可接收分配并开火，不需要先到航点。
    /// </summary>
    internal class AirSupportSortie
    {
        internal readonly SupportMission Mission;
        // 最终航点/打击点：出击后仍可由玩家在地图上重标（SetStrikePoint），飞机随之转向飞往新航点
        private Vector3 strikePoint;
        private readonly List<AirSupportAircraft> aircraft = new List<AirSupportAircraft>();

        private readonly List<Vessel> currentTargets = new List<Vessel>();
        private readonly List<Vessel> lastTargets = new List<Vessel>();
        // 雷达已发现的目标池：雷达搜索到的目标立即纳入并预分配；之后即使目标飞出雷达也保留到它沉没/失效
        private readonly List<Vessel> detected = new List<Vessel>();
        private readonly HashSet<int> contactLogged = new HashSet<int>();
        private float lastPlanTime = -999f;
        private bool planBuilt;
        private int lastActiveCount = -1;
        private int planRevision;

        // 单目标特例：记住已派出的唯一攻击机与目标，避免该机打完/离场后又把同一目标分给下一架
        private Vessel singleHandledTarget;
        private AirSupportAircraft singleAttacker;

        internal Vector3 StrikePoint
        {
            get { return strikePoint; }
        }

        internal AirSupportSortie(SupportMission m, Vector3 wp)
        {
            Mission = m;
            strikePoint = wp;
        }

        // 玩家在地图上重标最终航点：更新架次航点，并让编队里仍在执行任务（Ingress/OnStation）的飞机转向新航点；
        // 已进入 Egress 爬升离场的飞机不再回头。返回实际改道的飞机数。
        internal int SetStrikePoint(Vector3 wp)
        {
            wp.y = 1000f;
            Vector3 old = strikePoint;
            if ((wp - old).sqrMagnitude < 0.01f)
            {
                return 0;
            }
            strikePoint = wp;
            int retargeted = 0;
            for (int i = 0; i < aircraft.Count; i++)
            {
                AirSupportAircraft ac = aircraft[i];
                if (ac != null && ac.RetargetWaypoint(wp))
                {
                    retargeted++;
                }
            }
            AirSupportPlugin.Trace("sortie waypoint moved: " + Mission + " old=" + old + " new=" + wp +
                                   " dist=" + Vector3.Distance(old, wp).ToString("F0") + " retargeted=" + retargeted + "/" + aircraft.Count);
            return retargeted;
        }

        internal int TotalCount
        {
            get { return aircraft.Count; }
        }

        internal void Add(AirSupportAircraft ac)
        {
            if (ac != null)
            {
                aircraft.Add(ac);
            }
        }

        // 还有任意一架在场且未结束 → 架次进行中
        internal bool IsActive
        {
            get
            {
                for (int i = 0; i < aircraft.Count; i++)
                {
                    AirSupportAircraft ac = aircraft[i];
                    if (ac != null && !ac.IsDone)
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        internal int AliveCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < aircraft.Count; i++)
                {
                    AirSupportAircraft ac = aircraft[i];
                    if (ac != null && !ac.IsDone)
                    {
                        n++;
                    }
                }
                return n;
            }
        }

        // ======================= 计划刷新 =======================

        internal void RefreshPlan(AirSupportAircraft caller, SupportMission mission)
        {
            float now = Time.time;
            if (planBuilt && now - lastPlanTime < 0.35f)
            {
                return;
            }
            lastPlanTime = now;

            ScanTargets(mission, caller);
            List<AirSupportAircraft> active = new List<AirSupportAircraft>();
            for (int i = 0; i < aircraft.Count; i++)
            {
                AirSupportAircraft ac = aircraft[i];
                if (ac != null && ac.CanTakeOrders)
                {
                    active.Add(ac);
                }
            }

            bool changed = !planBuilt || active.Count != lastActiveCount || currentTargets.Count != lastTargets.Count;
            if (!changed)
            {
                for (int i = 0; i < currentTargets.Count; i++)
                {
                    if (!ReferenceEquals(currentTargets[i], lastTargets[i]))
                    {
                        changed = true;
                        break;
                    }
                }
            }
            if (!changed)
            {
                return;
            }

            planRevision++;
            lastActiveCount = active.Count;
            lastTargets.Clear();
            for (int i = 0; i < currentTargets.Count; i++)
            {
                lastTargets.Add(currentTargets[i]);
            }
            BuildPlan(active);
            planBuilt = true;
        }

        private static bool MatchesMission(Vessel v, SupportMission mission)
        {
            if (v == null || v.isSinking || v.databaseshipdata == null)
            {
                return false;
            }
            string t = v.databaseshipdata.shipType;
            if (mission == SupportMission.SubStrike)
            {
                return t == "SUBMARINE";
            }
            return t != "SUBMARINE" && t != "BIOLOGIC" && t != "OILRIG" && v.transform.position.y > 999.9f;
        }

        // 雷达探测：以每架仍在任务中的飞机（Ingress/OnStation）为圆心、该机自己的雷达/搜索半径为半径。
        // 一旦雷达扫到目标就立刻纳入目标池（预分配）——此后目标即使离开雷达范围也保持分配，直到沉没。
        private void ScanTargets(SupportMission mission, AirSupportAircraft caller)
        {
            currentTargets.Clear();
            // 已发现目标清理（沉没/销毁即移出）
            for (int i = detected.Count - 1; i >= 0; i--)
            {
                if (!MatchesMission(detected[i], mission))
                {
                    detected.RemoveAt(i);
                }
            }
            Vessel[] arr = GameDataManager.enemyvesselsonlevel;
            if (arr != null)
            {
                float scale = GameDataManager.yardsScale;
                for (int i = 0; i < arr.Length; i++)
                {
                    Vessel v = arr[i];
                    if (!MatchesMission(v, mission) || detected.Contains(v))
                    {
                        continue;
                    }
                    for (int a = 0; a < aircraft.Count; a++)
                    {
                        AirSupportAircraft ac = aircraft[a];
                        if (ac == null || !ac.CanTakeOrders)
                        {
                            continue;
                        }
                        float r = ac.SearchRadiusYards;
                        if (r <= 0f)
                        {
                            continue;
                        }
                        float distUnits = XZDist(ac.transform.position, v.transform.position);
                        if (distUnits <= r / scale)
                        {
                            detected.Add(v);
                            if (contactLogged.Add(v.GetInstanceID()))
                            {
                                AirSupportPlugin.Trace("radar contact: " + v.name + " by slot=" + ac.SlotIndex +
                                                       " dist=" + (distUnits * scale).ToString("F0") + "yd" +
                                                       " radar=" + r.ToString("F0") + "yd -> pre-assigned");
                            }
                            break;
                        }
                    }
                }
            }
            for (int i = 0; i < detected.Count; i++)
            {
                currentTargets.Add(detected[i]);
            }
            if (currentTargets.Count > 1)
            {
                currentTargets.Sort(delegate(Vessel a, Vessel b)
                {
                    float da = XZDist(a.transform.position, StrikePoint);
                    float db = XZDist(b.transform.position, StrikePoint);
                    return da.CompareTo(db);
                });
            }
            // 数据链：把本次雷达/搜索发现的目标同步到玩家潜艇的战术地图（每个目标只记一次日志）
            if (currentTargets.Count > 0)
            {
                AirSupportDatalink.ReportTargets(currentTargets, Mission == SupportMission.SubStrike ? "SubStrike" : "ShipStrike");
            }
        }

        // ======================= 分摊规则 =======================

        private void BuildPlan(List<AirSupportAircraft> active)
        {
            int n = active.Count;
            int t = currentTargets.Count;
            if (n == 0)
            {
                return;
            }

            if (t == 0)
            {
                singleHandledTarget = null;
                singleAttacker = null;
                for (int i = 0; i < n; i++)
                {
                    active[i].SetOrders(new List<AirSupportAircraft.TargetOrder>(), false);
                }
                AirSupportPlugin.Trace("plan r" + planRevision + ": no target in radius (active=" + n + ")");
                return;
            }

            if (t == 1)
            {
                if (Mission == SupportMission.SubStrike)
                {
                    BuildSingleSubPlan(active, currentTargets[0]);
                }
                else
                {
                    BuildSingleTargetPlan(active, currentTargets[0]);
                }
                return;
            }

            // 非单目标情况：清掉单目标记忆
            singleHandledTarget = null;
            singleAttacker = null;

            if (t <= 4)
            {
                BuildSmallMultiPlan(active, t);
                return;
            }

            BuildManyTargetsPlan(active, t);
        }

        // 单目标：只派一架飞机攻击；其余僚机 stand-down（途中继续飞往航点，到达航点/已在航点即撤离）
        private void BuildSingleTargetPlan(List<AirSupportAircraft> active, Vessel target)
        {
            int n = active.Count;
            if (!ReferenceEquals(singleHandledTarget, target))
            {
                singleHandledTarget = target;
                singleAttacker = null;
                for (int i = 0; i < n; i++)
                {
                    if (active[i].RemainingAmmo > 0)
                    {
                        singleAttacker = active[i];
                        break;
                    }
                }
            }

            int attackerSlot = -1;
            for (int i = 0; i < n; i++)
            {
                AirSupportAircraft ac = active[i];
                if (ac == singleAttacker && ac.RemainingAmmo > 0)
                {
                    List<AirSupportAircraft.TargetOrder> orders = new List<AirSupportAircraft.TargetOrder>();
                    orders.Add(new AirSupportAircraft.TargetOrder(target, ac.RemainingAmmo));
                    ac.SetOrders(orders, false);
                    attackerSlot = ac.SlotIndex;
                }
                else
                {
                    ac.SetOrders(new List<AirSupportAircraft.TargetOrder>(), true);
                }
            }
            AirSupportPlugin.Trace("plan r" + planRevision + ": single target=" + target.name +
                                  " attackerSlot=" + attackerSlot +
                                  (singleAttacker == null ? " (no attacker available: all stand down)" : ", other aircraft stand down (en-route continue / on-station egress)"));
        }

        // 对潜单目标：集中攻击——所有可用飞机全部打这艘潜艇，不设 stand-down；
        // 各机在 AirSupportAircraft 里按 slot 分到 360°/N 的不同方位，从潜艇四周切入投雷。
        private void BuildSingleSubPlan(List<AirSupportAircraft> active, Vessel target)
        {
            singleHandledTarget = null;
            singleAttacker = null;
            int n = active.Count;
            int assigned = 0;
            int totalShots = 0;
            for (int i = 0; i < n; i++)
            {
                AirSupportAircraft ac = active[i];
                int shots = ac.RemainingAmmo;
                List<AirSupportAircraft.TargetOrder> orders = new List<AirSupportAircraft.TargetOrder>();
                if (shots > 0)
                {
                    orders.Add(new AirSupportAircraft.TargetOrder(target, shots));
                    assigned++;
                    totalShots += shots;
                }
                ac.SetOrders(orders, false);
            }
            AirSupportPlugin.Trace("plan r" + planRevision + ": single submarine target=" + target.name +
                                  " concentrated attack: aircraft=" + assigned + "/" + n + " torpedoes=" + totalShots +
                                  " bearings spread around target (slot*360/N)");
        }

        // 2~4 个目标：每架飞机攻击一个目标（飞机多于目标时按 slot 轮流分到各目标；飞机少于目标时拆给多目标）
        private void BuildSmallMultiPlan(List<AirSupportAircraft> active, int t)
        {
            int n = active.Count;
            if (n >= t)
            {
                for (int i = 0; i < n; i++)
                {
                    AirSupportAircraft ac = active[i];
                    Vessel tgt = currentTargets[i % t];
                    int shots = ac.RemainingAmmo;
                    List<AirSupportAircraft.TargetOrder> orders = new List<AirSupportAircraft.TargetOrder>();
                    if (shots > 0)
                    {
                        orders.Add(new AirSupportAircraft.TargetOrder(tgt, shots));
                    }
                    ac.SetOrders(orders, false);
                }
            }
            else
            {
                // 飞机比目标少（如 FormationSize 调小）：每架飞机分到多个目标，弹药在这些目标间平均拆
                for (int i = 0; i < n; i++)
                {
                    AirSupportAircraft ac = active[i];
                    List<int> myTargets = new List<int>();
                    for (int ti = i; ti < t; ti += n)
                    {
                        myTargets.Add(ti);
                    }
                    int total = ac.RemainingAmmo;
                    int k = myTargets.Count;
                    int baseShots = k > 0 ? total / k : 0;
                    int rem = k > 0 ? total % k : 0;
                    List<AirSupportAircraft.TargetOrder> orders = new List<AirSupportAircraft.TargetOrder>();
                    for (int j = 0; j < k; j++)
                    {
                        int shots = baseShots + (j < rem ? 1 : 0);
                        if (shots > 0)
                        {
                            orders.Add(new AirSupportAircraft.TargetOrder(currentTargets[myTargets[j]], shots));
                        }
                    }
                    ac.SetOrders(orders, false);
                }
            }
            AirSupportPlugin.Trace("plan r" + planRevision + ": targets=" + t + " aircraft=" + n + " (<=4 targets: one target per aircraft)");
        }

        // >4 个目标：每目标先分 4 枚，剩余导弹再平均分配（除不尽时靠前的目标各多 1 枚）
        private void BuildManyTargetsPlan(List<AirSupportAircraft> active, int t)
        {
            int n = active.Count;
            int totalShots = 0;
            for (int i = 0; i < n; i++)
            {
                totalShots += active[i].RemainingAmmo;
            }
            int[] quotas = ComputeQuotas(totalShots, t);
            int ti = 0;
            for (int i = 0; i < n; i++)
            {
                AirSupportAircraft ac = active[i];
                int left = ac.RemainingAmmo;
                List<AirSupportAircraft.TargetOrder> orders = new List<AirSupportAircraft.TargetOrder>();
                while (left > 0)
                {
                    while (ti < t && quotas[ti] <= 0)
                    {
                        ti++;
                    }
                    if (ti >= t)
                    {
                        break;
                    }
                    int take = Math.Min(left, quotas[ti]);
                    if (take <= 0)
                    {
                        ti++;
                        continue;
                    }
                    orders.Add(new AirSupportAircraft.TargetOrder(currentTargets[ti], take));
                    quotas[ti] -= take;
                    left -= take;
                }
                ac.SetOrders(orders, false);
            }
            AirSupportPlugin.Trace("plan r" + planRevision + ": targets=" + t + " aircraft=" + n + " totalShots=" + totalShots +
                                  " (each target base 4, remainder spread evenly)");
        }

        private static int[] ComputeQuotas(int totalShots, int targetCount)
        {
            int[] quotas = new int[targetCount];
            if (targetCount <= 0)
            {
                return quotas;
            }
            int baseShots;
            int extra;
            if (totalShots >= targetCount * 4)
            {
                baseShots = 4;
                int rem = totalShots - targetCount * 4;
                baseShots += rem / targetCount;
                extra = rem % targetCount;
            }
            else
            {
                baseShots = totalShots / targetCount;
                extra = totalShots % targetCount;
            }
            for (int i = 0; i < targetCount; i++)
            {
                quotas[i] = baseShots + (i < extra ? 1 : 0);
            }
            return quotas;
        }

        private static float XZDist(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x;
            float dz = a.z - b.z;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }
    }
}
